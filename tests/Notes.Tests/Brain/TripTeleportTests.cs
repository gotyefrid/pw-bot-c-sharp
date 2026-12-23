using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.Brain;
using Notes.Core.Logging;
using Notes.Core.Profiles;
using Notes.Core.Settings;
using Notes.Core.Travel;
using Notes.Core.World;
using Notes.Tests.Fakes;
using Xunit;

namespace Notes.Tests.Brain;

/// <summary>Дальний поход режима (после смерти, «Старт») идёт через мастера телепортации, если так заметно быстрее (<see cref="TeleportRide"/>).</summary>
public class TripTeleportTests
{
    private static readonly ClassSkills Skills = new() { HealPet = 330, RevivePet = 329, DefaultAttack = 299, NotAttack = [167, 329, 330] };
    private static readonly Position Town = new(300, 0, 0);
    private const int MasterTid = 4000;

    private readonly FakeWorld _world = new() { OpenWaypoints = [7] };
    private readonly FakeActions _actions = new();
    private readonly List<LogEntry> _log = [];
    private readonly BotSettings _settings = new();
    private readonly List<TeleportMaster> _masters = [];
    private IBotRunner? _brain;
    private FakeDriver? _driver;
    private int _seen;
    // Мастер переносит (false — берёт просьбу и ничего не делает)
    private bool _masterWorks = true;
    private Position _pointAt;
    // Воскрес уже в полёте
    private bool _flying;
    // Мастер отвечает на «привет» с этого времени (окно открывается); null — окна не знаем
    private DateTime? _answersFrom;

    private FakeDriver Driver => _driver ??= new(_actions, _world) { Teleport = true };

    private sealed class ListSink(List<LogEntry> entries) : ILogSink
    {
        public void Write(LogEntry entry) => entries.Add(entry);
    }

    public TripTeleportTests()
    {
        _settings.Target.KillMobs = false;
        _settings.Pet.Enabled = false;
        _settings.Potions.MpPercent = 0;
        _settings.Potions.UseHp = false;
        _settings.Target.ReviveAndReturn = true;
        _settings.Target.TravelHeight = 30;
        _settings.Target.NoStartTrip = true;
    }

    // Центр фарма в farmX м по оси X; мастер стоит у города в 40 м от перса, его точка — в 100 м от центра
    private void Setup(float farmX)
    {
        var farm = new Position(farmX, 0, 0);
        _settings.Target.FarmPoints = [FarmPoint.At("Поляна", farm)];
        _settings.Target.FarmCenter = "Поляна";
        _pointAt = new Position(farmX - 100, 0, 0);
        var master = new Position(Town.X + 40, 0, 0);
        _masters.Add(new TeleportMaster(MasterTid, "Мастер", master, [new TeleportPoint(2, 7, "У поляны", _pointAt, 200)]));
        _world.Npcs.Add(new NpcInfo(0x80104000, 0x80104000, NpcKind.Npc, NpcState.Standing, 0, master, "Мастер", 0) { Tid = MasterTid });
    }

    private IBotRunner Brain => _brain ??= BotModes.Create(BotMode.FarmMobs, new ActionRunner(new GameControl(_actions, driver: Driver), NullLogger.Instance),
        Skills, _settings, new Logger { MinLevel = LogLevel.Debug }.AddSink(new ListSink(_log)).For("мозг"), random: new Random(1), land: FakeLand.Flat(),
        masters: _ => _masters);

    private void Tick()
    {
        Brain.Tick(_world.Wait(0.25).Snapshot());
        foreach (var call in _actions.Calls.Skip(_seen).ToList())
        {
            if (call == "revive-town")
            {
                _world.Hp = _world.MaxHp;
                _world.Position = Town;
                _world.Flying = _flying;
            }
            else if (_answersFrom is { } from && (call == "npc-hello" || call.StartsWith("talk ")))
                _world.NpcDialogOpen = _world.Snapshot().Time >= from;
            else if (call == "teleport 2" && _masterWorks)
                _world.Position = _pointAt;
        }
        _seen = _actions.Calls.Count;
    }

    private void TickFor(double seconds)
    {
        for (var t = 0.0; t < seconds; t += 0.25)
            Tick();
    }

    private void Die()
    {
        _world.Hp = 0;
        TickFor(1);
        TickFor(25);
    }

    private bool Logged(string text) => _log.Any(e => e.Message.Contains(text));

    private IEnumerable<string> Drives => _actions.Calls.Where(c => c.StartsWith("drive") && !c.Contains("отпущен") && !c.Contains("стоять") && !c.Contains("цель"));

    [Fact]
    public void AfterDeathMasterNearby_AsksForPointThenFliesFromIt()
    {
        // Фарм в 2 км от города: пешком ~550 с, через мастера в 40 м и точку в 100 м от места ~55 с
        Setup(2300);

        Die();

        var calls = _actions.Calls;
        var ask = calls.IndexOf("teleport 2");
        Assert.True(ask > 0, string.Join("; ", calls));
        Assert.StartsWith("drive (340,0; 0,0; h 0,0) дальность", calls.Skip(calls.IndexOf("revive-town")).First(c => c.StartsWith("drive")));
        // К месту — только после переноса, и уже от точки
        Assert.DoesNotContain(calls.Take(ask), c => c.StartsWith("drive (2300"));
        Assert.Equal("drive (2300,0; 0,0; h 0,0) воздух сесть — места", Drives.Last());
        Assert.True(Logged("Дальний поход (места) — телепорт:"));
        Assert.True(Logged("Вернулся на место"));
    }

    [Fact]
    public void SwitchOff_WalksAsBefore()
    {
        Setup(2300);
        _settings.Walk.Teleport = false;

        Die();

        Assert.DoesNotContain("teleport 2", _actions.Calls);
        Assert.Equal(["drive (2300,0; 0,0; h 0,0) воздух сесть — места"], Drives.Where(d => d.Contains("2300")));
        Assert.True(Logged("Вернулся на место"));
    }

    [Fact]
    public void MasterRefuses_AsksFewTimesThenWalksWithoutLoop()
    {
        Setup(2300);
        _masterWorks = false;

        Die();
        TickFor(30);

        Assert.Equal(NpcDealTries, _actions.Calls.Count(c => c == "teleport 2"));
        Assert.True(Logged("не вышел"));
        Assert.Equal("drive (2300,0; 0,0; h 0,0) воздух сесть — места", Drives.Last());
        Assert.True(Logged("Вернулся на место"));
    }

    private const int NpcDealTries = 3;

    // Мастер рядом долго не открывает окно (пинг, подвисла игра): просим его же, ни точку, ни мастера не откладываем, пешком не уходим
    [Fact]
    public void MasterSilent_AsksAgainUntilHeAnswers()
    {
        Setup(2300);
        _world.NpcDialogOpen = false;
        _answersFrom = _world.Snapshot().Time.AddSeconds(150);

        Die();
        TickFor(100);
        Assert.DoesNotContain("teleport 2", _actions.Calls);
        Assert.DoesNotContain(Drives, d => d.Contains("2300"));
        Assert.True(Logged("не начался"));
        // С паузой, а не каждый ход
        Assert.InRange(_actions.Calls.Count(c => c == "npc-hello"), 10, 40);

        TickFor(60);
        Assert.Single(_actions.Calls, c => c == "teleport 2");
        Assert.False(Logged("её не прошу"));
        Assert.True(Logged("Вернулся на место"));
    }

    // Молчит дольше срока обычного похода — своим ходом; в следующем походе просим его и ту же точку снова
    [Fact]
    public void MasterSilentTooLong_GoesOwnWay_NextTripAsksHimAgain()
    {
        Setup(2300);
        _world.NpcDialogOpen = false;
        _answersFrom = DateTime.MaxValue;

        Die();
        TickFor(DriveAction.DefaultTimeout.TotalSeconds + 30);
        Assert.True(Logged("не вышло поговорить с Мастер за 15 мин"));
        Assert.True(Logged("Вернулся на место"));
        Assert.DoesNotContain("teleport 2", _actions.Calls);

        _answersFrom = DateTime.MinValue;
        Die();
        TickFor(DeathReturnBehavior.PauseStep.TotalSeconds + 30);
        Assert.Single(_actions.Calls, c => c == "teleport 2");
    }

    // Просьба ушла, а перенесло позже, чем её ждали (4 с), — уже за повторным «приветом»: мы у точки, а не «мастер молчит, идём к нему обратно»
    [Theory]
    [InlineData(2)]
    [InlineData(4.5)]
    [InlineData(6)]
    [InlineData(10)]
    public void TransferredLate_GoesOnFromPoint(double late)
    {
        Setup(2300);
        _world.NpcDialogOpen = false;
        (_answersFrom, _masterWorks) = (DateTime.MinValue, false);
        _world.Hp = 0;
        for (var t = 0.0; t < 40 && !_actions.Calls.Contains("teleport 2"); t += 0.25)
            Tick();
        _answersFrom = DateTime.MaxValue;
        _world.NpcDialogOpen = false;
        TickFor(late);

        var before = _actions.Calls.Count;
        _world.Position = _pointAt;
        _world.Npcs.Clear();
        TickFor(30);

        Assert.Single(_actions.Calls, c => c == "teleport 2");
        Assert.DoesNotContain(_actions.Calls.Skip(before), c => c.StartsWith("drive") && c.Contains("Мастер"));
        Assert.True(Logged("Вернулся на место"));
    }

    // Мастер виден, а водитель до него не доходит: срок идёт и тогда, потом своим ходом
    [Fact]
    public void MasterSeenButUnreachable_GoesOwnWayAfterLimit()
    {
        Setup(2300);
        Driver.Teleport = false;
        _world.Hp = 0;
        for (var t = 0.0; t < DriveAction.DefaultTimeout.TotalSeconds + 60 && !Drives.Any(d => d.Contains("2300")); t += 0.25)
        {
            Tick();
            if (Driver.State is { Done: false, What: "Мастер" })
                Driver.Finish(DriveStatus.Failed, "не дойти");
        }

        Assert.True(Logged("не вышло поговорить с Мастер за 15 мин"));
        Assert.Contains(Drives, d => d.Contains("2300"));
    }

    // К мастеру летели издалека, последние метры вела игра — и не довела или окно не открылось: летим сами тут же, прошлый подлёт не в счёт
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FlewFromAfar_GameFails_FliesItself(bool stuck)
    {
        Setup(2300);
        _flying = true;
        Driver.Teleport = false;
        _world.NpcDialogOpen = false;
        _answersFrom = DateTime.MaxValue;
        var near = new Position(Town.X + 28, 0, 0);
        _world.Hp = 0;
        bool Talked() => _actions.Calls.Any(c => c.StartsWith("talk "));
        int ToMaster() => Drives.Count(d => d.Contains("Мастер"));
        for (var t = 0.0; t < 60 && ToMaster() < 2; t += 0.25)
        {
            Tick();
            if (ToMaster() == 1)
                _world.Position = stuck && Talked() && _world.Position.X == near.X ? near with { X = near.X + 0.5f } : near;
        }

        Assert.Single(_actions.Calls, c => c.StartsWith("talk "));
        Assert.Equal(2, ToMaster());
        Assert.False(Logged("не долететь"));
        Assert.False(Logged("не начался"));
    }

    private void FlyingNearMaster()
    {
        Setup(2300);
        _flying = true;
        var master = new Position(Town.X + 12, 0, 0);
        _masters[0] = _masters[0] with { At = master };
        _world.Npcs[0] = _world.Npcs[0] with { Position = master };
    }

    // В полёте подход к мастеру ведёт игра, по прямой. «Камень грез» на прямой — сквозь него сервер не пускает: летим сами
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FlyingToMaster_StoneOnTheLine_FliesItself(bool stone)
    {
        FlyingNearMaster();
        if (stone)
            _world.Npcs.Add(new NpcInfo(0x80107000, 0x80107000, NpcKind.Npc, NpcState.Standing, 0, new Position(Town.X + 5, 0, 1), "Камень грез", 0)
                { Tid = NavNpc.DreamStone });

        Die();

        Assert.Equal(!stone, _actions.Calls.Any(c => c.StartsWith("talk ")));
        Assert.Equal(stone, Drives.Any(d => d.Contains("воздух дальность") && d.Contains("Мастер")));
        Assert.Contains("teleport 2", _actions.Calls);
    }

    // Игра повела и не довела (упёрлась, топчется на месте): летим сами, точку не теряем
    [Fact]
    public void GameDoesNotBringToMaster_FliesItself()
    {
        FlyingNearMaster();

        _world.Hp = 0;
        for (var t = 0.0; t < 60; t += 0.25)
        {
            Tick();
            if (_actions.Calls.Any(c => c.StartsWith("talk ")) && !Drives.Any(d => d.Contains("Мастер")) && _world.Position.X < 1000)
                _world.Position = Town with { X = Town.X + (_world.Position.X > Town.X ? 0 : 0.5f) };
        }

        Assert.Single(_actions.Calls, c => c.StartsWith("talk "));
        Assert.True(Logged("игра не довела до NPC — лечу сам"));
        Assert.Contains("teleport 2", _actions.Calls);
        Assert.False(Logged("её не прошу"));
    }

    // Решает автопуть (WayTeleport, одно на мозг): точку, которую мастер не дал в одном походе, в следующем не просим — но решаем заново
    [Fact]
    public void MasterRefused_NextTripDecidesAgainWithoutThatPoint()
    {
        Setup(2300);
        _masterWorks = false;
        Die();
        TickFor(30);
        var decided = _log.Count(e => e.Message.StartsWith("Дальний поход (места) — "));

        // Вторая смерть подряд — пауза в городе перед вылетом
        Die();
        TickFor(DeathReturnBehavior.PauseStep.TotalSeconds + 30);

        Assert.Equal(NpcDealTries, _actions.Calls.Count(c => c == "teleport 2"));
        Assert.Equal(decided + 1, _log.Count(e => e.Message.StartsWith("Дальний поход (места) — ")));
        Assert.Equal(2, _log.Count(e => e.Message.Contains("Вернулся на место")));
    }

    // Отказ помним не до остановки бота: через RefuseFor точку просим снова (отказ мог быть сбоем)
    [Fact]
    public void MasterRefused_AfterRefuseFor_AsksAgain()
    {
        Setup(2300);
        _masterWorks = false;
        Die();
        TickFor(30);
        Assert.Equal(NpcDealTries, _actions.Calls.Count(c => c == "teleport 2"));

        _masterWorks = true;
        _world.Wait(TeleportRide.RefuseFor.TotalSeconds);
        Die();
        TickFor(DeathReturnBehavior.PauseStep.TotalSeconds + 30);

        Assert.Equal(NpcDealTries + 1, _actions.Calls.Count(c => c == "teleport 2"));
        Assert.Equal(2, _log.Count(e => e.Message.Contains("Вернулся на место")));
    }

    // Погиб посреди разговора с мастером: телепорт брошен сразу (иначе «говорю с мастером» держит ремонт и окна до следующего похода),
    // после воскрешения — решаем заново
    [Fact]
    public void DiedTalkingToMaster_RideDropped_DecidesAgain()
    {
        Setup(2300);
        _world.Hp = 0;
        TickFor(1);
        for (var t = 0.0; t < 30 && !_actions.Calls.Contains("npc-hello"); t += 0.25)
            Tick();
        Assert.Contains("npc-hello", _actions.Calls);

        _world.Hp = 0;
        Tick();
        Assert.True(Logged("Телепорт: перс погиб — бросаю"));

        TickFor(DeathReturnBehavior.PauseStep.TotalSeconds + 30);
        Assert.Equal(2, _log.Count(e => e.Message.StartsWith("Дальний поход (места) — ")));
        Assert.True(Logged("Вернулся на место"));
    }

    [Fact]
    public void TwoMasters_RidesWithChange()
    {
        // Мастер у города ведёт только в другой город (на полпути), тамошний мастер — к поляне
        var farm = new Position(3200, 0, 0);
        _settings.Target.FarmPoints = [FarmPoint.At("Поляна", farm)];
        _settings.Target.FarmCenter = "Поляна";
        _world.OpenWaypoints = [7, 8];
        var (first, city, second) = (new Position(Town.X + 40, 0, 0), new Position(1500, 0, 0), new Position(1540, 0, 0));
        _pointAt = city;
        _masters.Add(new TeleportMaster(MasterTid, "Мастер", first, [new TeleportPoint(2, 7, "Город", city, 200)]));
        _masters.Add(new TeleportMaster(MasterTid + 1, "Мастер города", second, [new TeleportPoint(3, 8, "У поляны", new Position(3100, 0, 0), 200)]));
        _world.Npcs.Add(new NpcInfo(0x80104000, 0x80104000, NpcKind.Npc, NpcState.Standing, 0, first, "Мастер", 0) { Tid = MasterTid });
        _world.Npcs.Add(new NpcInfo(0x80106000, 0x80106000, NpcKind.Npc, NpcState.Standing, 0, second, "Мастер города", 0) { Tid = MasterTid + 1 });

        _world.Hp = 0;
        TickFor(1);
        for (var t = 0.0; t < 60; t += 0.25)
        {
            Tick();
            if (_actions.Calls.Contains("teleport 3") && _world.Position.X < 3000)
                _world.Position = new Position(3100, 0, 0);
        }

        var calls = _actions.Calls;
        Assert.True(calls.IndexOf("teleport 2") > 0 && calls.IndexOf("teleport 3") > calls.IndexOf("teleport 2"), string.Join("; ", calls));
        Assert.True(Logged("с пересадкой «У поляны»"));
        Assert.True(Logged("Вернулся на место"));
    }

    [Fact]
    public void GoalNear_NoTeleport()
    {
        // Центр в 100 м от города: ближе порога, мастера не ищем
        Setup(400);

        Die();

        Assert.DoesNotContain("teleport 2", _actions.Calls);
        Assert.DoesNotContain(_log, e => e.Message.Contains("Дальний поход"));
        Assert.Equal("drive (400,0; 0,0; h 0,0) воздух сесть — места", Drives.Last());
    }

    [Fact]
    public void Attacked_NoTeleport()
    {
        Setup(2300);
        _world.Npcs.Add(new NpcInfo(0x80105000, 0x80105000, NpcKind.Mob, NpcState.Standing, FakeWorld.HostWid, new Position(310, 0, 0), "Волк", 0) { Tid = 1 });

        Die();

        Assert.DoesNotContain("teleport 2", _actions.Calls);
        Assert.True(Logged("на нас напали — телепорт не ищу"));
        Assert.Equal("drive (2300,0; 0,0; h 0,0) воздух сесть — места", Drives.Last());
    }

    [Fact]
    public void MasterFarByRealPath_GoesOwnWay()
    {
        // Мастер в 40 м по прямой, а пешком к нему по оценке водителя 600 с (стоит на плато над ущельем) — не к нему, своим ходом
        Setup(2300);
        Driver.Estimates = (from, to) => from.HorizontalDistanceTo(to) > 1000 ? (null, null) : (600f, null);

        Die();

        Assert.DoesNotContain("teleport 2", _actions.Calls);
        Assert.DoesNotContain(Drives, d => d.Contains("Мастер"));
        Assert.True(Logged("пешком: телепорт не быстрее заметно"));
    }

    private static readonly Position NearMaster = new(Town.X + 40, 0, 0);

    [Fact]
    public void MasterFarByRealPath_TakesAnotherMaster()
    {
        // К ближнему мастеру пешком 600 с (на плато), второй в 60 м по ту сторону — через него
        Setup(2300);
        var second = new Position(Town.X - 60, 0, 0);
        _masters.Add(new TeleportMaster(MasterTid + 1, "Второй мастер", second, [new TeleportPoint(2, 7, "У поляны", _pointAt, 200)]));
        _world.Npcs.Add(new NpcInfo(0x80104001, 0x80104001, NpcKind.Npc, NpcState.Standing, 0, second, "Второй мастер", 0) { Tid = MasterTid + 1 });
        Driver.Estimates = (_, to) => to.HorizontalDistanceTo(NearMaster) < 1 ? (600f, null) : (null, null);

        Die();

        Assert.Contains("teleport 2", _actions.Calls);
        Assert.Contains(Drives, d => d.Contains("Второй мастер"));
        Assert.DoesNotContain(Drives, d => d.Contains("— Мастер"));
    }

    [Fact]
    public void MasterEstimatePending_DecidesWhenItComes()
    {
        // Оценка до мастера считается — ни к мастеру, ни пешком; пришла (600 с) — своим ходом
        Setup(2300);
        var pending = new System.Threading.Tasks.TaskCompletionSource<(float? Ground, float? Air)>();
        Driver.EstimateTasks = (_, to) => to.HorizontalDistanceTo(NearMaster) < 1 ? pending.Task : null;
        _world.Hp = 0;
        TickFor(4);

        Assert.Empty(Drives);
        Assert.False(Logged("Дальний поход (места) —"));

        pending.SetResult((600f, null));
        TickFor(2);

        Assert.True(Logged("пешком: телепорт не быстрее заметно"));
        Assert.DoesNotContain("teleport 2", _actions.Calls);
    }

    [Fact]
    public void MasterEstimateTooLong_StraightLineAsBefore()
    {
        // Оценка до мастера не приходит дольше 5 с — плечо по прямой (40 м): телепорт
        Setup(2300);
        Driver.EstimateTasks = (_, to) => to.HorizontalDistanceTo(NearMaster) < 1 ? new System.Threading.Tasks.TaskCompletionSource<(float?, float?)>().Task : null;

        Die();

        Assert.Contains("teleport 2", _actions.Calls);
    }

    [Fact]
    public void MovedWhileDeciding_MasterEstimateAskedAgain()
    {
        // Решали, оценка до мастера не пришла, перс сдвинулся — старую не ждём: спрашиваем заново от нового места
        Setup(2300);
        var asked = 0;
        Driver.EstimateTasks = (_, to) => to.HorizontalDistanceTo(NearMaster) >= 1 ? null
            : ++asked == 1 ? new System.Threading.Tasks.TaskCompletionSource<(float?, float?)>().Task
            : System.Threading.Tasks.Task.FromResult<(float?, float?)>((10f, null));
        _world.Hp = 0;
        for (var t = 0.0; t < 30 && asked == 0; t += 0.25)
            Tick();
        Assert.Equal(1, asked);

        _world.Position = new Position(Town.X + 10, 0, 0);
        TickFor(1);
        Assert.Equal(2, asked);

        TickFor(25);
        Assert.Contains("teleport 2", _actions.Calls);
    }

    [Fact]
    public void FlyingShoulders_TeleportWhereRunningOnesWouldWalk()
    {
        // Водитель: своим ходом лётом 80 с (со взлётом 81,5). Плечи бегом (40 и 100 м) — ~53 с, не быстрее на 30 с; лётом — ~43 с
        Setup(2300);
        // 80 с — до дальнего места; до мастера в 40 м оценки нет — плечо по прямой
        Driver.Estimates = (from, to) => from.HorizontalDistanceTo(to) > 1000 ? (null, 80f) : (null, null);

        Die();

        Assert.Contains("teleport 2", _actions.Calls);
        Assert.True(Logged("Дальний поход (места) — телепорт:"));
    }
}
