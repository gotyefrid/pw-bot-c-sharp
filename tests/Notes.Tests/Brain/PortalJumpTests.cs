using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.Brain;
using Notes.Core.Brain.Follow;
using Notes.Core.Logging;
using Notes.Core.Profiles;
using Notes.Core.Settings;
using Notes.Core.Travel;
using Notes.Core.World;
using Notes.Tests.Fakes;
using Xunit;

namespace Notes.Tests.Brain;

/// <summary>Перенос в дальнем пути (<see cref="PortalJump"/>): когда начинаем, чем кончилось и сколько раз пробуем.</summary>
public sealed class PortalJumpTests
{
    private const int Portal = 167, Heal = 115;
    private const string Cast = "apply 167 0";
    private static readonly Position Town = new(4500, 0, 0), Far = new(5000, 0, 0);

    private readonly FakeWorld _world = new() { Name = "Персонаж", Wid = 0x100, OpenWaypoints = [7] };
    private readonly FakeActions _actions = new();
    private readonly FakeDriver _driver;
    private readonly List<LogEntry> _log = [];
    private readonly Walker _walker = new();
    private readonly BotSettings _settings = new();
    private readonly ClassSkills _skills = new() { TownPortal = Portal, Heal = [new HealDefault { Skill = Heal, Below = 50 }], Revive = [18] };
    private readonly List<TeleportMaster> _masters = [];
    private Position? _town = Town;
    private readonly JumpMemory _jumps = new();
    private BrainContext _context;
    private BotBrain _brain;

    private sealed class ListSink(List<LogEntry> entries) : ILogSink
    {
        public void Write(LogEntry entry) => entries.Add(entry);
    }

    private sealed class Walker : IBehavior
    {
        public Position Goal = Far;
        public string Name => "ходок";
        public string? Status => null;
        public bool Tick(BrainContext c) => DriveWalk.To(c, Goal, new DriveOptions { What = "цели" });
        public void OnOutcome(BrainContext c, ActionOutcome outcome) { }
        public void Reset() { }
    }

    public PortalJumpTests()
    {
        _settings.Walk.PortalSkill = true;
        _world.AddSkill(Portal);
        _world.AddSkill(Heal);
        _driver = new FakeDriver(_actions, _world);
        (_context, _brain) = Create();
    }

    private (BrainContext, BotBrain) Create()
    {
        var runner = new ActionRunner(new GameControl(_actions, driver: _driver), NullLogger.Instance);
        var context = new BrainContext(runner, _skills, new Logger { MinLevel = LogLevel.Debug }.AddSink(new ListSink(_log)).For("мозг"), new Random(1))
            { Settings = _settings, Land = FakeLand.Flat(), Masters = _ => _masters, TownPoint = _ => _town, Teleport = new WayTeleport(_jumps) };
        return (context, new BotBrain(context, [new PartyHealBehavior(new LeaderBoard(), _ => true), new PartyBuffBehavior(), _walker], _walker));
    }

    private void Tick(double seconds = 0.25)
    {
        for (var passed = 0.0; passed < seconds; passed += 0.25)
            _brain.Tick(_world.Wait(0.25).Snapshot());
    }

    private int Casts => _actions.Calls.Count(c => c == Cast);
    private bool Logged(string part) => _log.Any(e => e.Message.Contains(part));
    private bool Warned(string part) => _log.Any(e => e.Level == LogLevel.Warning && e.Message.Contains(part));
    private string LastDrive => _actions.Calls.Last(c => c.StartsWith("drive ("));

    private void Mate(int hp) => _world.Party = new PartyInfo(_world.Wid,
        [new PartyMember(_world.Wid, "", 10, 0, 0, 0, 0, null), new PartyMember(0x200, "Бета", 10, hp, 1000, 100, 100, new Position(10, 0, 0))]);

    // Начали и стоим в подготовке
    private void Begin()
    {
        Tick(3);
        Assert.Equal(1, Casts);
    }

    private void Land(Position at)
    {
        _world.Position = at;
        _world.SetCooldown(Portal, 3_600_000);
        Tick();
    }

    [Fact]
    public void Success_StandsWhilePreparing_ThenWalksFromTown()
    {
        Begin();
        Tick(9);
        Assert.Equal(1, Casts);
        Assert.DoesNotContain(_actions.Calls, c => c.StartsWith("drive ("));

        Land(new Position(4510, 5, 0));
        Tick(1);

        Assert.StartsWith("drive (5000,0", LastDrive);
        Assert.True(Logged("куда ждали"));
        Assert.True(Logged("прогноз"));
        Assert.True(Logged("откат скилла 1:00:00"));
        // Дошли — сверка прогноза
        _world.Position = new Position(4990, 0, 0);
        Tick();
        Assert.True(Logged("у цели через"));
        Assert.DoesNotContain(_log, e => e.Level >= LogLevel.Warning);
    }

    [Fact]
    public void Off_WalksAsBefore()
    {
        _settings.Walk.PortalSkill = false;
        _settings.Walk.Teleport = false;
        Tick();

        // Первый же ход — поход к цели, в логе ни строки о переносах
        Assert.Equal(["drive (5000,0; 0,0; h 0,0) — цели"], _actions.Calls);
        Assert.False(Logged("ортал"));
        Tick(30);
        Assert.Equal(0, Casts);
    }

    [Fact]
    public void DefaultsAreOff() => Assert.False(new BotSettings().Walk is { PortalSkill: true } or { PortalScroll: true } or { PortalRune: true });

    [Theory]
    [InlineData("откат")]
    [InlineData("не изучен")]
    [InlineData("города не знаем")]
    [InlineData("подземелье")]
    [InlineData("город рядом")]
    [InlineData("цель близко")]
    public void NotReady_Walks(string why)
    {
        switch (why)
        {
            case "откат": _world.SetCooldown(Portal, 60_000); break;
            case "не изучен": _world.Skills.Clear(); break;
            case "города не знаем": _town = null; break;
            case "подземелье": _world.Map = new MapInfo(120, "a20", null); break;
            case "город рядом": _town = new Position(20, 0, 0); break;
            case "цель близко": _walker.Goal = new Position(100, 0, 0); break;
        }
        Tick(5);

        Assert.Equal(0, Casts);
        Assert.Contains(_actions.Calls, c => c.StartsWith("drive ("));
    }

    [Fact]
    public void NotMoved_SecondTry_ThenOffForHalfAnHour()
    {
        Begin();
        Tick(15);
        Assert.Equal(1, Casts);
        // Срок вышел, скилл не в откате — вторая и последняя
        Tick(8);
        Assert.Equal(2, Casts);
        Tick(25);
        Assert.True(Warned("2-й раз подряд, 30 мин"));
        // Срок вышел сам — отменять в игре нечего
        Assert.DoesNotContain("cancel", _actions.Calls);
        Assert.StartsWith("drive (5000,0", LastDrive);
        Tick(28 * 60);
        Assert.Equal(2, Casts);
    }

    [Fact]
    public void NotMoved_SkillOnCooldown_WalksWithoutSecondTry()
    {
        Begin();
        _world.SetCooldown(Portal, 3_600_000);
        Tick(60);

        Assert.Equal(1, Casts);
        Assert.True(Warned("не перенесло"));
        Assert.StartsWith("drive (5000,0", LastDrive);
    }

    [Fact]
    public void WrongPlace_WarnsAndDecidesFromThere_NoRepeat()
    {
        Begin();
        _world.Position = new Position(-3000, 0, 0);
        Tick(5);

        Assert.True(Warned("а ждали в (4500; 0; h 0)"));
        Assert.StartsWith("drive (5000,0", LastDrive);
        // Скилл не в откате, цель другая — всё равно отложен
        _walker.Goal = new Position(8000, 0, 0);
        Tick(60);
        Assert.Equal(1, Casts);
    }

    [Fact]
    public void SameGoalNotReached_NoSecondJump()
    {
        Begin();
        Land(Town);
        // Увело далеко назад, а скилл снова готов: по кругу не прыгаем
        _world.Position = new Position(0, 0, 0);
        _world.SetCooldown(Portal, 0);
        Tick(120);

        Assert.Equal(1, Casts);
    }

    [Fact]
    public void SameGoalNotReached_DecidedAnew_StillNoSecondJump()
    {
        Begin();
        Land(Town);
        _world.Position = new Position(0, 0, 0);
        _world.SetCooldown(Portal, 0);
        // Новый поход: к той же цели решают заново — держит только память «к ней уже прыгали»
        _context.Teleport.NewTrip();
        Tick(60);
        Assert.Equal(1, Casts);

        // Дошли — к ней снова можно
        _world.Position = new Position(4950, 0, 0);
        Tick();
        _world.Position = new Position(0, 0, 0);
        _context.Teleport.NewTrip();
        Tick(5);
        Assert.Equal(2, Casts);
    }

    // Чужое поведение выше похода: срочное дело с телом и «посреди дела» мозга
    private sealed class Rival : IBehavior
    {
        public bool Urgent;
        public string? InMiddle;
        public string Name => "соперник";
        public string? Status => null;
        public bool Tick(BrainContext c)
        {
            InMiddle = c.InMiddle;
            // Как лечение пета: срочный каст
            if (Urgent)
                c.Send(new SkillAction(Heal, 0, approach: false, "лечение пета", null) { Priority = ActionPriority.Urgent });
            return false;
        }
        public void OnOutcome(BrainContext c, ActionOutcome outcome) { }
        public void Reset() { }
    }

    [Fact]
    public void UrgentPetHeal_DoesNotBreakPreparation_OthersSeeWeAreBusy()
    {
        var rival = new Rival();
        _brain = new BotBrain(_context, [rival, _walker], _walker);
        Tick();
        Assert.Null(rival.InMiddle);
        Begin();
        rival.Urgent = true;
        Tick(9);

        Assert.Equal("переношусь", rival.InMiddle);
        Assert.DoesNotContain(_actions.Calls, c => c.StartsWith("cast") || c == "cancel");
    }

    [Fact]
    public void StillMoving_NotStartedUntilStands()
    {
        // Идёт к ближней цели, она сменилась дальней — а перса ещё несёт
        _walker.Goal = new Position(100, 0, 0);
        for (var i = 1; i <= 20; i++)
        {
            if (i == 5)
                _walker.Goal = Far;
            _world.Position = new Position(i, 0, 0);
            Tick();
        }
        Assert.Equal(0, Casts);
        Tick(2);
        Assert.Equal(1, Casts);
    }

    [Fact]
    public void PlaceBlinked_NotALanding()
    {
        Begin();
        Tick(9);
        // Загрузка: место на миг чужое, потом — город
        _world.Position = new Position(-3000, 0, 0);
        Tick(1);
        Land(Town);

        Assert.False(Warned("а ждали"));
        Assert.True(Logged("куда ждали"));
    }

    // Поход режима (после смерти, ремонт): перенос решает тот же автопуть
    private sealed class Tripper : IBehavior
    {
        public Trip? Trip;
        public bool Stop;
        public string Name => "поход";
        public string? Status => null;
        public bool Tick(BrainContext c)
        {
            if (Stop)
            {
                Trip?.Cancel(c);
                Trip = null;
                return false;
            }
            Trip ??= new Trip(c, new Spot(Far, TripEnd.Ground), 0, walkUpTo: 600, what: "места");
            return Trip.Step(c) == TripStep.Going;
        }
        public void OnOutcome(BrainContext c, ActionOutcome outcome) => Trip?.OnOutcome(c, outcome);
        public void Reset() { }
    }

    private Tripper OnTrip()
    {
        (_world.Flying, _world.HasFlyer) = (false, true);
        var tripper = new Tripper();
        _brain = new BotBrain(_context, [tripper], tripper);
        return tripper;
    }

    [Fact]
    public void Trip_SeesLanding_NearGoalWalks()
    {
        OnTrip();
        Begin();
        Land(Town);
        Tick(1);

        // От города 500 м — ближе «пешком до»: без перелёта
        Assert.Equal("drive (5000,0; 0,0; h 0,0) — места", LastDrive);
    }

    [Fact]
    public void TripCancelled_JumpCancelledInGame()
    {
        var tripper = OnTrip();
        Begin();
        tripper.Stop = true;
        Tick();

        Assert.Contains("cancel", _actions.Calls);
        Assert.True(Logged("поход отменён"));
    }

    [Fact]
    public void DroppedJump_ThenMasterCarried_NotOurLanding()
    {
        var master = new Position(40, 0, 0);
        _masters.Add(new(4000, "Мастер", master, [new TeleportPoint(2, 7, "У цели", new Position(4900, 0, 0), 0)]));
        _world.Npcs.Add(new NpcInfo(0x80104000, 0x80104000, NpcKind.Npc, NpcState.Standing, 0, master, "Мастер", 0) { Tid = 4000 });
        // Сначала прыжок (мастера «нет»), потом бросили и увёз мастер
        var hidden = _masters.ToList();
        _masters.Clear();
        Begin();
        _walker.Goal = new Position(100, 0, 0);
        Tick();
        _masters.AddRange(hidden);
        _walker.Goal = Far;
        _driver.Teleport = true;
        for (var i = 0; i < 60 && !_actions.Calls.Contains("teleport 2"); i++)
            Tick();
        Assert.Contains("teleport 2", _actions.Calls);
        _driver.Teleport = false;
        _world.Position = new Position(4900, 0, 0);
        Tick(10);

        Assert.False(Warned("а ждали"));
        Assert.DoesNotContain(_log, e => e.Message.Contains("«Городской портал»: не перенесло"));
    }

    [Fact]
    public void MobNear_NotStarted_LaterStarts()
    {
        var mob = _world.AddMob(0x300, "Волк", 10);
        _world.Replace(mob, m => m with { Aggressive = true, AggroRadius = 12 });
        Tick(5);

        Assert.Equal(0, Casts);
        Assert.True(Logged("рядом агрессивный моб (Волк)"));
        Assert.StartsWith("drive (5000,0", LastDrive);

        _world.Npcs.Clear();
        Tick(20);
        Assert.Equal(1, Casts);
    }

    [Fact]
    public void DecidedAgainAfterPause_EstimateFromHere()
    {
        // Полёт включён: оценку спрашивают каждый ход, сама она не устареет
        _settings.Walk.UseFlight = true;
        (_world.Flying, _world.HasFlyer) = (false, true);
        _driver.Estimates = (from, to) => (from.HorizontalDistanceTo(to) / 5, null);
        var mob = _world.AddMob(0x300, "Волк", 10);
        _world.Replace(mob, m => m with { Aggressive = true, AggroRadius = 12 });
        Tick(10);
        _world.Npcs.Clear();
        _world.Position = new Position(40, 0, 0);
        Tick(2);
        _world.Position = new Position(75, 0, 0);
        Tick(10);

        Assert.True(Logged("против ~1000 с"));
        Assert.Contains(_log, e => e.Message.Contains("начинаю в (75") && e.Message.Contains("против ~985 с"));
    }

    [Fact]
    public void SkillReadyMidWay_EstimateFromHere()
    {
        // Мастера выключены, полёт включён, скилл в откате: шли пешком, не решая
        (_settings.Walk.Teleport, _settings.Walk.UseFlight) = (false, true);
        (_world.Flying, _world.HasFlyer) = (false, true);
        _driver.Estimates = (from, to) => (from.HorizontalDistanceTo(to) / 5, null);
        _world.SetCooldown(Portal, 60_000);
        Tick(2);
        _world.Position = new Position(40, 0, 0);
        Tick(2);
        _world.Position = new Position(75, 0, 0);
        Tick(1);
        _world.SetCooldown(Portal, 0);
        Tick(3);

        Assert.Contains(_log, e => e.Message.Contains("начинаю в (75") && e.Message.Contains("против ~985 с"));
    }

    [Fact]
    public void Attacked_WhilePreparing_BodyFreed_NoSecondUntilTimeout()
    {
        Begin();
        Tick(3);
        _world.AddMob(0x300, "Волк", 2, _world.Wid);
        Tick();

        Assert.True(Logged("напал Волк"));
        Assert.DoesNotContain("портал", _context.Runner.BodyBusy(_context.World) ?? "");
        // Отбились сразу: пока прошлый ещё может сработать, второй не начинаем
        _world.Npcs.Clear();
        Tick(10);
        Assert.Equal(1, Casts);
        // И не выбираем его снова, а идём
        Assert.StartsWith("drive (5000,0", _actions.Calls.Last());
        Assert.Single(_log, e => e.Message.Contains("«Городской портал» быстрее"));
    }

    [Fact]
    public void PausedBeforeStart_DecidedAnew()
    {
        _world.NpcDialogOpen = true;
        Tick(1);
        _world.Wait(5).NpcDialogOpen = false;
        Tick(1);

        Assert.Equal(2, _log.Count(e => e.Message.Contains("«Городской портал» быстрее")));
        Assert.Equal(1, Casts);
    }

    [Fact]
    public void LateLanding_AfterDrop_IsStillOurs()
    {
        Begin();
        Tick(9);
        _world.AddMob(0x300, "Волк", 2, _world.Wid);
        Tick();
        _world.Npcs.Clear();
        Land(Town);

        Assert.True(Logged("куда ждали (хотя напал Волк"));
        Assert.Equal(1, _context.Teleport.Arrivals);
        Tick(1);
        Assert.StartsWith("drive (5000,0", LastDrive);
    }

    [Fact]
    public void NpcWindow_ClosedFirst()
    {
        _world.NpcDialogOpen = true;
        Tick(1);
        Assert.Equal(0, Casts);
        Assert.Contains("npc-back", _actions.Calls);

        _world.NpcDialogOpen = false;
        Tick(3);
        Assert.Equal(1, Casts);
    }

    [Fact]
    public void SwitchedOffBeforeStart_NotStarted()
    {
        // Окно NPC не закрывается — начать не успели
        _world.NpcDialogOpen = true;
        Tick(1);
        _settings.Walk.PortalSkill = false;
        _world.NpcDialogOpen = false;
        Tick(5);
        Assert.Equal(0, Casts);
    }

    [Fact]
    public void GoalChanged_Dropped()
    {
        Begin();
        _walker.Goal = new Position(100, 0, 0);
        Tick(1);

        Assert.True(Logged("цель сменилась"));
        Assert.StartsWith("drive (100,0", LastDrive);
    }

    // Каст виден, как в игре: пока он идёт, исполнитель шагнуть не даст — без отмены перс стоял бы и улетел в город
    [Theory]
    [InlineData("цель")]
    [InlineData("стоп")]
    [InlineData("напали")]
    public void Dropped_CancelsCastInGame(string why)
    {
        Begin();
        _world.CastingSkillId = Portal;
        Tick(3);
        Assert.DoesNotContain("cancel", _actions.Calls);

        switch (why)
        {
            case "цель": _walker.Goal = new Position(100, 0, 0); Tick(); break;
            case "стоп": _brain.Reset(); break;
            case "напали": _world.AddMob(0x300, "Волк", 2, _world.Wid); Tick(); break;
        }
        Assert.Single(_actions.Calls, c => c == "cancel");
        if (why == "стоп")
            return;
        // Каст в игре кончился — перс пошёл
        _world.CastingSkillId = 0;
        Tick(1);
        Assert.Equal(1, Casts);
        Assert.StartsWith(why == "цель" ? "drive (100,0" : "drive (5000,0", LastDrive);
    }

    [Fact]
    public void Landed_NothingToCancel()
    {
        Begin();
        Land(Town);
        Tick(30);
        Assert.DoesNotContain("cancel", _actions.Calls);
    }

    [Fact]
    public void GoalChangedTwice_NotAFailure_StillJumps()
    {
        for (var i = 1; i <= 2; i++)
        {
            _walker.Goal = Far;
            Tick(3);
            Assert.Equal(i, Casts);
            _walker.Goal = new Position(100, 0, 0);
            Tick(25);
        }
        Assert.DoesNotContain(_log, e => e.Level >= LogLevel.Warning);

        _walker.Goal = Far;
        Tick(3);
        Assert.Equal(3, Casts);
    }

    [Fact]
    public void Died_CountsAsFailure()
    {
        Begin();
        _world.Hp = 0;
        Tick();

        Assert.True(Warned("перс погиб"));
    }

    [Fact]
    public void Buff_DoesNotBreakPreparation()
    {
        _world.AddSkill(300);
        _world.MyBuffs = [];
        _settings.Buffs.Enabled = true;
        _settings.Buffs.Rows = [new BuffRow { SkillId = 300, SkillName = "Аура", Buff = 9, Where = BuffWhere.Self }];
        // Баф сначала на месте — начинаем перенос; потом спал
        _world.MyBuffs = [9];
        Begin();
        var before = _actions.Calls.Count;
        _world.MyBuffs = [];
        Tick(9);

        // Ни каста, ни шага, ни отмены: стоим до конца
        Assert.DoesNotContain(_actions.Calls.Skip(before), c => c.StartsWith("cast") || c.StartsWith("drive") || c == "cancel");

        Land(Town);
        Tick(5);
        Assert.Contains(_actions.Calls.Skip(before), c => c.StartsWith("cast"));
    }

    [Theory]
    [InlineData(50, "cast 115 200")]
    [InlineData(0, "cast 18 200")]
    public void MateNeedsHealer_JumpCancelled_Cast(int hp, string cast)
    {
        _world.AddSkill(18);
        Mate(1000);
        Begin();
        _world.CastingSkillId = Portal;
        Tick(1);
        Mate(hp);
        Tick();
        Assert.Contains("cancel", _actions.Calls);

        _world.CastingSkillId = 0;
        Tick();
        _world.TargetWid = 0x200;
        Tick(1);
        Assert.Contains(cast, _actions.Calls);
        // Сами бросили — не неудача
        Tick(25);
        Assert.False(Warned("портал"));
    }

    private const uint ScrollTid = 2100;
    private int Used => _actions.Calls.Count(c => c.StartsWith("use "));

    private void Scrolls(int count)
    {
        _settings.Walk.PortalScroll = true;
        _world.Scrolls.Add(ScrollTid);
        _world.Bag.Add(new InventoryItem(5, ScrollTid, 9, count, null, null));
    }

    [Fact]
    public void Scroll_SkillReady_SkillFirst()
    {
        Scrolls(3);
        Begin();

        Assert.Equal(0, Used);
    }

    [Fact]
    public void Scroll_SkillOnCooldown_OneSpent()
    {
        Scrolls(3);
        _world.SetCooldown(Portal, 60_000);
        Tick(10);
        Assert.Equal((0, 1), (Casts, Used));

        _world.Consume(5);
        Land(Town);
        Assert.True(Logged("в сумке 2 (было 3)"));
        Tick(60);
        Assert.Equal(1, Used);
    }

    [Fact]
    public void Scroll_Off_NotSpent()
    {
        Scrolls(3);
        _settings.Walk.PortalScroll = false;
        _world.SetCooldown(Portal, 60_000);
        Tick(60);

        Assert.Equal((0, 0), (Casts, Used));
    }

    [Fact]
    public void Scroll_NotMoved_SecondAfterCooldown_NoThird()
    {
        Scrolls(5);
        _settings.Walk.PortalSkill = false;
        Tick(3);
        Assert.Equal(1, Used);
        // Срок вышел на 20 с, откат предмета — 30 с: пока своим ходом
        Tick(23);
        Assert.Equal(1, Used);
        Assert.StartsWith("drive (5000,0", LastDrive);
        Tick(10);
        Assert.Equal(2, Used);
        Tick(25 * 60);
        Assert.Equal(2, Used);
    }

    [Fact]
    public void Scroll_GoneWithoutJump_OffAtOnce()
    {
        Scrolls(5);
        _settings.Walk.PortalSkill = false;
        Tick(3);
        _world.Consume(5);
        Tick(60);

        Assert.True(Warned("потрачен зря"));
        Assert.Equal(1, Used);
    }

    // «Стоп» и «Старт»: мозг новый, память переносов — прежняя
    private void Restart()
    {
        _brain.Reset();
        (_context, _brain) = Create();
    }

    [Fact]
    public void Restart_ItemNotSpentAgainAtOnce()
    {
        Scrolls(5);
        _settings.Walk.PortalSkill = false;
        Tick(3);
        Assert.Equal(1, Used);
        Restart();
        Tick(25);
        Assert.Equal(1, Used);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void FailedTwice_OtherCharacterStartsClean_SameDoesNot(bool other, bool restart)
    {
        Tick(50);
        Assert.Equal(2, Casts);
        Assert.True(Warned("2-й раз подряд"));

        if (other)
            _world.Wid = 0x101;
        if (restart)
            Restart();
        Tick(5);
        Assert.Equal(other ? 3 : 2, Casts);
    }

    [Fact]
    public void OtherCharacter_FewerScrolls_NotCountedAsSpent()
    {
        Scrolls(5);
        _settings.Walk.PortalSkill = false;
        Tick(3);
        _brain.Reset();
        _world.Wid = 0x101;
        _world.Consume(5);
        (_context, _brain) = Create();
        Tick(30);

        Assert.False(Warned("потрачен зря"));
    }

    [Fact]
    public void Restart_HourLater_OldStartForgotten()
    {
        Scrolls(5);
        _settings.Walk.PortalSkill = false;
        Tick(3);
        _brain.Reset();
        _world.Wait(3600).Consume(5);
        (_context, _brain) = Create();
        Tick(3);

        Assert.False(Warned("потрачен зря"));
        Assert.Equal(2, Used);
    }

    [Fact]
    public void Restart_WrongTownRemembered()
    {
        Begin();
        _world.Position = new Position(-3000, 0, 0);
        Tick(5);
        Restart();
        Tick(60);
        Assert.Equal(1, Casts);
    }

    [Fact]
    public void Restart_JumpFinishedMeanwhile_IsOurs()
    {
        Scrolls(5);
        _settings.Walk.PortalSkill = false;
        Tick(3);
        _brain.Reset();
        _world.Consume(5);
        _world.Position = Town;
        (_context, _brain) = Create();
        Tick(60);

        Assert.True(Logged("куда ждали (хотя бот остановлен"));
        Assert.False(Warned("потрачен зря"));
        Assert.Equal(1, Used);
    }

    [Fact]
    public void WrongTown_ScrollIsOffToo()
    {
        Scrolls(5);
        Begin();
        _world.SetCooldown(Portal, 3_600_000);
        _world.Position = new Position(-3000, 0, 0);
        Tick(5);
        _walker.Goal = new Position(8000, 0, 0);
        Tick(60);

        Assert.Equal(0, Used);
    }

    // Две руны (в сумке ценная первой), точка 7 у цели
    private void Runes(int map = 1)
    {
        (_settings.Walk.PortalRune, _settings.Walk.PortalSkill) = (true, false);
        _world.WayRunes.AddRange([36905, 69449]);
        _world.Bag.Add(new InventoryItem(5, 69449, 9, 4, null, null));
        _world.Bag.Add(new InventoryItem(6, 36905, 9, 9, null, null));
        _world.Waypoints.Add(new TeleportPoint(0, 7, "У цели", new Position(4900, 0, 0), 0, map));
        _world.Waypoints.Add(new TeleportPoint(0, 8, "Закрытая", new Position(4990, 0, 0), 0, map));
    }

    private List<string> RunesUsed => _actions.Calls.Where(c => c.StartsWith("rune ")).ToList();

    [Fact]
    public void Rune_OpenPointNearGoal_CheapRuneFirst()
    {
        Runes();
        Tick(10);
        Assert.Equal(["rune 36905 7"], RunesUsed);

        _world.Consume(6);
        Land(new Position(4900, 0, 0));
        Tick(60);
        Assert.True(Logged("в сумке 12 (было 13)"));
        Assert.Equal(1, RunesUsed.Count);
    }

    [Theory]
    [InlineData("другая карта")]
    [InlineData("открытые неизвестны")]
    [InlineData("выключена")]
    [InlineData("меньше двух минут")]
    public void Rune_NotSpent(string why)
    {
        Runes(why == "другая карта" ? 137 : 1);
        if (why == "открытые неизвестны")
            _world.OpenWaypoints = null;
        if (why == "выключена")
            _settings.Walk.PortalRune = false;
        // 300 м до цели: 84 с своим ходом, точка у самой цели
        if (why == "меньше двух минут")
        {
            _walker.Goal = new Position(300, 0, 0);
            _world.Waypoints[0] = _world.Waypoints[0] with { Position = new Position(290, 0, 0) };
        }
        Tick(60);

        Assert.Empty(RunesUsed);
    }

    // «Следовать» тратит только свой проверенный список; автопуть — свои руны, на 1.4.6/1.3.6 проверенная последней
    [Fact]
    public void Profile_FollowSpendsOnlyItsRune_WaySpendsItLast()
    {
        var packets = new ProfileCatalog().Load("comeback146").Data.Packets;
        Assert.Equal([69449u], packets.TeleportRunes);
        Assert.Equal((59410u, 69449u), (packets.WayRunes[0], packets.WayRunes.Last()));
        var comeback136 = new ProfileCatalog().Load("comeback136").Data.Packets;
        Assert.Equal([36905u], comeback136.TeleportRunes);
        Assert.Equal(packets.WayRunes, comeback136.WayRunes);
        var pwclassic = new ProfileCatalog().Load("pwclassic136").Data.Packets;
        Assert.Equal([14351u], pwclassic.TeleportRunes);
        Assert.Equal([14351u, 26651u], pwclassic.WayRunes);
        foreach (var other in new[] { comeback136, pwclassic })
            Assert.Contains(other.TeleportRunes[0], other.WayRunes);
    }

    [Fact]
    public void RuneAndScroll_ShareCooldown()
    {
        // Портал в город ведёт дальше от цели, но руна сорвалась: сразу следом портал не тратим
        Runes();
        Scrolls(3);
        Tick(3);
        Assert.Single(RunesUsed);
        Tick(23);
        Assert.Equal((1, 0), (RunesUsed.Count, Used));
    }

    [Fact]
    public void AfterLanding_MasterOfTownTaken()
    {
        // До цели от города 3000 м; мастер в городе переносит к ней
        _walker.Goal = new Position(7500, 0, 0);
        _masters.Add(new(4000, "Мастер", new Position(4540, 0, 0), [new TeleportPoint(2, 7, "У цели", new Position(7480, 0, 0), 0)]));
        Begin();
        Land(Town);
        Tick(1);

        Assert.StartsWith("drive (4540,0", LastDrive);
        Assert.Equal(1, Casts);
    }
}
