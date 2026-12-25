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

/// <summary>Слив опыта в режиме «Бить мобов»: снимки подставного мира, который отвечает на вызовы как игра.</summary>
public class ExpDrainBehaviorTests
{
    private const int Arrow = 125;
    private static readonly ClassSkills Skills = new() { HealPet = 330, RevivePet = 329, DefaultAttack = 299, NotAttack = [167, 329, 330] };

    private readonly FakeWorld _world = new();
    private readonly FakeActions _actions = new();
    private readonly List<LogEntry> _log = [];
    private readonly BotSettings _settings = new();
    private IBotRunner? _brain;
    private FakeDriver? _driver;

    /// <summary>Водитель-подделка (<see cref="FakeDriver"/>): походы — «drive …» в журнале вызовов, итог задаёт тест.</summary>
    private FakeDriver Driver => _driver ??= new(_actions, _world) { Teleport = true };

    /// <summary>Местность нового пути (<see cref="FakeLand"/>): своя — до первого хода мозга.</summary>
    private Land? _land = FakeLand.Flat();

    private int _seen;
    private Position _town = new(300, 0, 0);
    private string? _stop;

    /// <summary>Игра «засчитывает» выстрел (скилл уходит на перезарядку).</summary>
    private bool _hits = true;

    /// <summary>«Ближний город» срабатывает.</summary>
    private bool _revives = true;

    /// <summary>Этих мобов игра в цель не берёт.</summary>
    private readonly HashSet<uint> _unselectable = [];

    // Кто-то посреди дела из нескольких шагов (банк)
    private sealed class Holder : IBehavior, IMultiStepBehavior
    {
        public string? InMiddle { get; set; }
        public string Name => "дело";
        public string? Status => null;
        public bool Tick(BrainContext context) => false;
        public void OnOutcome(BrainContext context, ActionOutcome outcome) { }
        public void Reset() { }
    }

    private sealed class ListSink(List<LogEntry> entries) : ILogSink
    {
        public void Write(LogEntry entry) => entries.Add(entry);
    }

    // Отметка «слив идёт» в памяти, а не в файле
    private sealed class Mark : IExpDrainMark
    {
        public bool Active { get; set; }
        public void Set(bool active) => Active = active;
    }

    private readonly Mark _mark = new();
    // Убийца по чату — игрок
    private bool _byPlayer;
    private readonly List<string> _alerts = [];

    public ExpDrainBehaviorTests()
    {
        _settings.Target.KillMobs = false;
        _settings.Pet.Enabled = false;
        _settings.Potions.MpPercent = 0;
        _settings.Target.NoStartTrip = true; // «Старт» в центр фарма не летит: здесь — про слив
        _settings.Potions.UseHp = false;
        _settings.Combat.UseSkill = true;
        _settings.Combat.AttackSkillId = Arrow;
        _settings.ExpDrain.Enabled = true;
        _settings.ExpDrain.MaxLevel = 10;
        _settings.ExpDrain.StartPercent = 80;
        _settings.ExpDrain.TargetPercent = 10;
        _settings.ExpDrain.Mobs = 2;
        _settings.ExpDrain.FlightHeight = 23;
        _world.Level = 10;
        _world.Exp = 900;
        _world.ExpToLevel = 1000;
        _world.AddSkill(Arrow);
    }

    private IBotRunner Brain
    {
        get
        {
            if (_brain is not null)
                return _brain;
            return UseBrain(BotModes.Create(BotMode.FarmMobs, Runner(), Skills, _settings, BrainLog(), random: new Random(1),
                drainMark: _mark, alert: _alerts.Add, land: _land, killedByPlayer: _ => _byPlayer));
        }
    }

    private ActionRunner Runner() => new(new GameControl(_actions, driver: Driver), NullLogger.Instance);
    private ILogger BrainLog() => new Logger { MinLevel = LogLevel.Debug }.AddSink(new ListSink(_log)).For("мозг");

    private IBotRunner UseBrain(IBotRunner brain)
    {
        _brain = brain;
        _brain.StopRequested += reason => _stop = reason;
        return _brain;
    }

    // Свой набор: первым — тот, кто бывает посреди дела, дальше — как у фарма
    private void UseBrainWith(Holder holder)
    {
        var context = new BrainContext(Runner(), Skills, BrainLog(), new Random(1)) { Settings = _settings.Clone(), Land = _land };
        var home = new FarmHome();
        var afterDeath = new DeathReturnBehavior();
        var combat = new CombatBehavior();
        UseBrain(new BotBrain(context, [home, holder, afterDeath, new ExpDrainBehavior(new DeathDrain(afterDeath), home.FarmSpot), combat], combat));
    }

    private IEnumerable<string> NewCalls => _actions.Calls.Skip(_seen);

    // Шаг мозга, потом ответ «игры» на то, что он отправил
    private void Tick(double seconds = 0.25)
    {
        Brain.Tick(_world.Wait(seconds).Snapshot());
        foreach (var call in _actions.Calls.Skip(_seen).ToList())
        {
            var parts = call.Split(' ');
            switch (parts[0])
            {
                case "select" when _unselectable.Contains(Convert.ToUInt32(parts[1], 16)):
                    break;
                case "select":
                    _world.TargetWid = Convert.ToUInt32(parts[1], 16);
                    _world.SetCooldown(Arrow, 0); // пока выбирали, прошлая перезарядка кончилась
                    break;
                case "unselect":
                    _world.TargetWid = 0;
                    break;
                case "apply" when _hits:
                    _world.SetCooldown(Arrow, 3000);
                    break;
                case "recall":
                    _world.SetPet(1, summoned: false);
                    break;
                case "revive-town" when _revives:
                    _world.Hp = _world.MaxHp;
                    _world.Position = _town;
                    break;
            }
        }
        _seen = _actions.Calls.Count;
    }

    private void TickFor(double seconds)
    {
        for (var t = 0.0; t < seconds; t += 0.25)
            Tick();
    }

    private bool Logged(string text) => _log.Any(e => e.Message.Contains(text));

    private IEnumerable<string> Drives => _actions.Calls.Where(c => c.StartsWith("drive"));

    // Высота перелёта последнего похода, как в памяти
    private float? Cruise => Driver.Options?.Air?.Cruise;

    private void AddGroundMobs()
    {
        _world.Npcs.Add(new NpcInfo(0x80000001, 0x80000001, NpcKind.Mob, NpcState.Standing, 0, new Position(5, 200, 0), "Змея", 0));
        _world.AddMob(0x80000002, "Волк", 10);
        _world.AddMob(0x80000003, "Медведь", 20);
        _world.AddMob(0x80000004, "Далёкий", 60);
    }

    // Собрать 2 мобов и встать ждать смерти
    private void PullTwo()
    {
        AddGroundMobs();
        TickFor(3);
        Assert.Contains("unselect", _actions.Calls);
    }

    // Было: одну пчелу выбирали в цель 6,5 часа
    [Fact]
    public void MobThatIsNotSelectedIsLeftForNext()
    {
        _unselectable.Add(0x80000002);
        AddGroundMobs();

        // Один сбор (следующий, через 10 с покоя, пробует всех заново)
        TickFor(15);

        Assert.Equal(MobPull.SelectTries, _actions.Calls.Count(c => c == "select 80000002"));
        Assert.Contains("apply 125 80000003", _actions.Calls);
        Assert.True(Logged("собрал"));
    }

    [Fact]
    public void NoMobSelectedGivesUp()
    {
        _unselectable.UnionWith([0x80000001, 0x80000002, 0x80000003, 0x80000004]);
        AddGroundMobs();

        // 4 моба по 5 попыток в цель (2 с), потом минута «рядом нет мобов»
        TickFor(120);

        Assert.DoesNotContain(_actions.Calls, c => c.StartsWith("apply"));
        Assert.True(Logged("Слив опыта брошен: рядом нет подходящих мобов"));
    }

    [Fact]
    public void DrainSetsMarkAndClearsItWhenDone()
    {
        PullTwo();
        Assert.True(_mark.Active);

        _world.Hp = 0;
        _world.Exp = 50;
        TickFor(12);

        Assert.True(Logged("Слив опыта закончен"));
        Assert.False(_mark.Active);
    }

    // Бота перезапустили посреди слива: опыт уже ниже порога, но выше цели — сливаем дальше
    [Fact]
    public void MarkContinuesDrainBelowThreshold()
    {
        _mark.Active = true;
        _world.Exp = 500;
        AddGroundMobs();

        TickFor(3);

        Assert.True(Logged("Слив опыта не закончен: опыт 50,0 %"));
        Assert.Contains("select 80000002", _actions.Calls);
    }

    [Fact]
    public void MarkWithExpAtTargetIsCleared()
    {
        _mark.Active = true;
        _world.Exp = 50;
        AddGroundMobs();

        TickFor(2);

        Assert.False(_mark.Active);
        Assert.Empty(_actions.Calls);
    }

    [Fact]
    public void MarkIsClearedWhenDrainIsOff()
    {
        _mark.Active = true;
        _settings.ExpDrain.Enabled = false;

        TickFor(1);

        Assert.False(_mark.Active);
    }

    // Перезапуск с отметкой не у фарма: на точке для смертей нет мобов из списка — стоим, почему — в лог и в Telegram (раз в 30 мин);
    // отметка остаётся, через 5 мин — снова
    [Fact]
    public void GaveUpAtDeathPointKeepsMarkAndAlerts()
    {
        _mark.Active = true;
        _world.Exp = 500;
        _settings.Target.FarmRadius = 30;
        _settings.Target.FarmPoints = [FarmPoint.At("Фарм", new Position(0, 0, 0))];
        _settings.Target.FarmCenter = "Фарм";
        _settings.ExpDrain.DeathPoints = [FarmPoint.At("Смерть", new Position(100, 0, 0))];
        _settings.ExpDrain.DeathPoint = "Смерть";
        _settings.ExpDrain.DeathMobNames = ["Бес"];
        _world.Position = new Position(100, 0, 0);
        _world.Npcs.Add(new NpcInfo(0x80000009, 0x80000009, NpcKind.Mob, NpcState.Standing, 0, new Position(104, 0, 0), "Бык", 0));

        TickFor(65);

        var alert = Assert.Single(_alerts);
        Assert.Contains("жду Бес, а рядом Бык", alert);
        Assert.Contains("до фарма 100 м", alert);
        Assert.True(_mark.Active);
        Assert.DoesNotContain(_actions.Calls, c => c.StartsWith("select"));

        TickFor(6 * 60);
        Assert.Equal(2, _log.Count(e => e.Message.Contains("Слив опыта не закончен")));
        Assert.Single(_alerts);
    }

    // «Старт» вдали от точки для смертей, слив не закончен — летим сразу туда
    [Fact]
    public void StartWithMarkFliesToDeathPoint()
    {
        _settings.Target.NoStartTrip = false;
        _mark.Active = true;
        _world.Exp = 500;
        _settings.ExpDrain.DeathPoints = [FarmPoint.At("Смерть", new Position(100, 0, 0))];
        _settings.ExpDrain.DeathPoint = "Смерть";

        TickFor(1);

        Assert.True(Logged("Пора сливать опыт — точка для смертей «Смерть» в 100 м"));
    }

    // Убили по пути на точку для смертей (слив ещё не начался) — встаём и летим туда же, а не на фарм
    [Fact]
    public void KilledOnWayToDeathPointFliesBackThere()
    {
        _settings.Target.NoStartTrip = false;
        _settings.Target.ReviveAndReturn = true;
        _mark.Active = true;
        _world.Exp = 500;
        _settings.ExpDrain.DeathPoints = [FarmPoint.At("Смерть", new Position(100, 0, 0))];
        _settings.ExpDrain.DeathPoint = "Смерть";

        TickFor(1);
        Assert.True(Logged("Пора сливать опыт"));
        _world.Hp = 0;
        _world.Exp = 450;
        TickFor(15);

        Assert.True(Logged("Лечу на место, 200 м"));
        Assert.True(_world.Position.HorizontalDistanceTo(new Position(100, 0, 0)) <= 5);
    }

    [Fact]
    public void BelowThresholdDoesNothing()
    {
        _world.Exp = 790;
        AddGroundMobs();

        TickFor(2);

        Assert.Empty(_actions.Calls);
    }

    [Fact]
    public void PullsGroundMobsOneShotEachThenWaitsForDeath()
    {
        PullTwo();

        Assert.Equal(["select 80000002", "apply 125 80000002", "select 80000003", "apply 125 80000003", "unselect"], _actions.Calls);
        Assert.Contains("жду смерти", Brain.Status);
    }

    [Fact]
    public void PetIsRecalledFirst()
    {
        _settings.Pet.Enabled = true;
        _world.SetPet(1);
        AddGroundMobs();

        TickFor(1);

        Assert.Equal("recall", _actions.Calls[0]);
        Assert.DoesNotContain(_actions.Calls, c => c.StartsWith("summon"));
    }

    [Fact]
    public void PetRecallWaitsForGround_NotLost()
    {
        // Начали слив в падении: отзыв ждёт земли, а не теряется (слив шёл бы с петом)
        _settings.Pet.Enabled = true;
        _world.SetPet(1);
        AddGroundMobs();
        _world.JumpSpeed = -5;
        _world.Position = new Position(0, 3, 0);
        TickFor(0.25);
        Assert.Empty(_actions.Calls);

        (_world.Position, _world.JumpSpeed) = (new Position(0, 0, 0), 0);
        TickFor(1);
        Assert.Equal("recall", _actions.Calls[0]);
    }

    [Fact]
    public void InterruptedCastIsShotAgainThenNextMob()
    {
        _hits = false;
        AddGroundMobs();

        // Каст сбивают — по одному мобу до 10 выстрелов (5 с на каждый), потом следующий
        TickFor(60);

        Assert.Equal(MobPull.ShotsPerMob, _actions.Calls.Count(c => c == "apply 125 80000002"));
        Assert.Contains("select 80000003", _actions.Calls);
    }

    [Fact]
    public void DeathDuringDrainRevivesInTownAndFliesBackHigh()
    {
        PullTwo();
        _world.Hp = 0;
        _world.Exp = 700;

        TickFor(1.5);
        Assert.Null(_stop);
        Assert.DoesNotContain("revive-town", NewCalls);

        TickFor(1);
        Assert.Contains("revive-town", _actions.Calls);
        TickFor(3);
        Assert.Contains(_log, e => e.Message.Contains("смерть сняла 200 опыта"));

        TickFor(2);
        // Перелётом на 23 (230 в памяти) и сесть на месте
        Assert.Equal(["drive (0,0; 0,0; h 0,0) воздух сесть — места"], Drives);
        Assert.Equal(230, Cruise);

        TickFor(3);
        Assert.False(_world.Flying);
        Assert.True(_world.Position.HorizontalDistanceTo(new Position(0, 0, 0)) <= 5);
        Assert.True(Logged("на месте — собираю мобов"));
        Assert.Null(_stop);
    }

    [Fact]
    public void DrainEndsWhenExpBelowTarget()
    {
        PullTwo();
        _world.Hp = 0;
        _world.Exp = 50;

        TickFor(12);

        Assert.True(Logged("Слив опыта закончен"));
        Assert.Equal(1, _actions.Calls.Count(c => c == "unselect"));
        Assert.Null(Brain.Status is { } s && s.Contains("слив") ? s : null);
    }

    [Fact]
    public void DeathOutsideDrainStopsBot()
    {
        _world.Exp = 500;
        _world.Hp = 0;

        Tick();

        Assert.Equal("персонаж погиб", _stop);
    }

    [Fact]
    public void DeathsWithoutExpLossTurnDrainOff()
    {
        for (var death = 0; death < 2; death++)
        {
            if (death == 0)
                PullTwo();
            else
                TickFor(3);
            _world.Hp = 0;
            TickFor(12);
        }

        Assert.True(Logged("2 смерти подряд не сняли опыт"));
        Assert.True(Logged("Слив опыта закончен"));
        var calls = _actions.Calls.Count;
        TickFor(5);
        Assert.Equal(calls, _actions.Calls.Count);
    }

    // Было: игроки убили 2 раза подряд у места слива — слив выключился, перс фармил дальше и прокачался на 2 уровня
    [Fact]
    public void DeathsByPlayerDoNotTurnDrainOff()
    {
        _byPlayer = true;
        for (var death = 0; death < 2; death++)
        {
            if (death == 0)
                PullTwo();
            else
                TickFor(3);
            _world.Hp = 0;
            TickFor(12);
        }

        Assert.True(Logged("убил игрок — смерть не в счёт"));
        Assert.False(Logged("не сняли опыт"));
        Assert.False(Logged("Слив опыта закончен"));
    }

    [Fact]
    public void DrainOffStopsBotNearLevelUp()
    {
        DeathsWithoutExpLossTurnDrainOff();
        _world.Exp = 995;

        TickFor(1);

        Assert.Contains("слив опыта выключен (2 смерти подряд не сняли опыт)", _stop);
    }

    [Fact]
    public void DrainOffStillStopsAboveMaxLevel()
    {
        DeathsWithoutExpLossTurnDrainOff();
        _world.Level = 11;

        TickFor(1);

        Assert.Contains("выше уровня слива опыта (10)", _stop);
    }

    [Fact]
    public void LevelAboveMaxStopsBot()
    {
        _world.Level = 11;
        AddGroundMobs();

        TickFor(1);

        Assert.Empty(_actions.Calls);
        Assert.Contains("выше уровня слива опыта (10)", _stop);
        Assert.True(Logged("бот остановлен"));
    }

    [Fact]
    public void NoReviveOnServerOnlyWarns()
    {
        _actions.Capabilities = Capabilities.All.Without(Capability.ReviveInTown, "нет функции");
        AddGroundMobs();

        TickFor(1);

        Assert.Empty(_actions.Calls);
        Assert.True(Logged("на этом сервере не работает"));
    }

    [Fact]
    public void InAirTakesFlyingMobsAndDoesNotLand()
    {
        _world.Flying = true;
        _world.Position = new Position(0, 200, 0);
        AddGroundMobs();

        TickFor(3);
        Assert.Equal("select 80000001", _actions.Calls[0]);

        _world.Hp = 0;
        _world.Flying = false;
        _world.Exp = 700;
        TickFor(12);

        Assert.True(Logged("на месте — собираю мобов"));
        Assert.True(_world.Flying);
        Assert.Equal(new Position(0, 200, 0), _world.Position);
    }

    [Fact]
    public void NoMobsAroundAbandonsAndFarmsOn()
    {
        TickFor(61);

        Assert.True(Logged("Слив опыта брошен"));
        Assert.Null(_stop);
    }

    // Было: слив бросался при 99,3 %, бот фармил дальше и апнул уровень
    [Fact]
    public void NoMobsNearLevelUpStopsBot()
    {
        _world.Exp = 995;

        TickFor(61);

        Assert.NotNull(_stop);
        Assert.Contains("фармить дальше нельзя", _stop);
    }

    [Fact]
    public void DisabledWhileDeadStillFliesBackThenFarms()
    {
        PullTwo();
        _world.Hp = 0;
        _world.Exp = 700;
        Tick();
        _settings.ExpDrain.Enabled = false;
        Brain.UpdateSettings(_settings);

        TickFor(12);

        Assert.Null(_stop);
        Assert.True(_world.Position.HorizontalDistanceTo(new Position(0, 0, 0)) <= 5);
        Assert.True(Logged("Слив опыта выключен"));
    }

    [Fact]
    public void WithoutFlightWalksBack()
    {
        _actions.Capabilities = Capabilities.All.Without(Capability.FlyTo, "нет полёта в точку");
        PullTwo();
        _world.Hp = 0;
        _world.Exp = 700;

        TickFor(12);

        Assert.Equal(["drive (0,0; 0,0; h 0,0) — места"], Drives);
        Assert.True(Logged("на месте — собираю мобов"));
        Assert.Null(_stop);
    }

    [Fact]
    public void FarPlaceReturnsToo()
    {
        _town = new Position(5000, 0, 0);
        PullTwo();
        _world.Hp = 0;

        TickFor(8);

        Assert.Null(_stop);
        Assert.NotEmpty(Drives);
    }

    [Fact]
    public void ReviveThatDoesNotWorkStopsBot()
    {
        _revives = false;
        PullTwo();
        _world.Hp = 0;

        TickFor(40);

        Assert.Equal(DeathReturnBehavior.ReviveAttempts, _actions.Calls.Count(c => c == "revive-town"));
        Assert.Equal("персонаж погиб", _stop);
    }

    [Fact]
    public void NobodyHitsPullsAgain()
    {
        PullTwo();

        TickFor(11);

        Assert.True(Logged("никто не бьёт"));
        Assert.Equal(2, _actions.Calls.Count(c => c == "select 80000002"));
    }

    [Fact]
    public void TargetNotBelowStartOnlyWarns()
    {
        _settings.ExpDrain.TargetPercent = 85;
        AddGroundMobs();

        TickFor(1);

        Assert.Empty(_actions.Calls);
        Assert.True(Logged("не меньше"));
    }

    [Fact]
    public void WaitsWhileSomeoneIsInTheMiddle()
    {
        var holder = new Holder { InMiddle = "убираю в банк" };
        UseBrainWith(holder);
        AddGroundMobs();

        TickFor(2);
        Assert.Empty(_actions.Calls);

        holder.InMiddle = null;
        TickFor(1);
        Assert.Contains("select 80000002", _actions.Calls);
    }

    [Fact]
    public void AttackSkillIsUsedEvenWhenFightIsWithoutSkill()
    {
        _settings.Combat.UseSkill = false;
        AddGroundMobs();

        TickFor(2);

        Assert.Contains("apply 125 80000002", _actions.Calls);
    }

    [Fact]
    public void NormalAttackCountsOnlyWhenMobTargetsUs()
    {
        _settings.Combat.AttackSkillId = 0;
        AddGroundMobs();

        TickFor(5);
        Assert.Contains("attack", _actions.Calls);
        Assert.DoesNotContain("select 80000003", _actions.Calls);

        var wolf = _world.Npcs.First(n => n.Wid == 0x80000002);
        _world.Npcs[_world.Npcs.IndexOf(wolf)] = wolf with { TargetWid = FakeWorld.HostWid, State = NpcState.Attacking };
        TickFor(1);
        Assert.Contains("select 80000003", _actions.Calls);
    }

    [Fact]
    public void SecondDeathAtDeathPointThenBackToFarm()
    {
        _settings.Target.UseMobList = true;
        _settings.Target.MobNames = ["Волк"];
        _settings.ExpDrain.DeathPoints = [FarmPoint.At("Смерть", new Position(100, 0, 0))];
        _settings.ExpDrain.DeathPoint = "Смерть";
        // В точке для смертей — моб не из списка фарма: там фильтр фарма ни при чём
        _world.Npcs.Add(new NpcInfo(0x80000009, 0x80000009, NpcKind.Mob, NpcState.Standing, 0, new Position(104, 0, 0), "Чужак", 0));
        AddGroundMobs();

        // Первая смерть — на месте фарма; список мобов фарма для слива ни при чём
        TickFor(3);
        Assert.Contains("select 80000002", _actions.Calls);
        Assert.Contains("select 80000003", _actions.Calls);
        _world.Hp = 0;
        _world.Exp = 700;

        // Опыта ещё много — летим в точку для смертей
        TickFor(12);
        Assert.True(_world.Position.HorizontalDistanceTo(new Position(100, 0, 0)) <= 5);
        Assert.Contains("select 80000009", _actions.Calls);

        // Слили — на место фарма
        _world.Hp = 0;
        _world.Exp = 50;
        TickFor(12);
        Assert.True(_world.Position.HorizontalDistanceTo(new Position(0, 0, 0)) <= 5);
        Assert.True(Logged("Слив опыта закончен"));
        Assert.Null(_stop);
    }

    // Умерли у фарма — к месту слива в первый раз на своей высоте; умерли на месте слива — на обычной; слили — на фарм на своей
    [Fact]
    public void DrainFlightsUseOwnHeights()
    {
        _settings.ExpDrain.FirstFlightHeight = 30;
        _settings.ExpDrain.FlightHeight = 23;
        _settings.ExpDrain.FarmFlightHeight = 40;
        _settings.ExpDrain.DeathPoints = [FarmPoint.At("Смерть", new Position(100, 0, 0))];
        _settings.ExpDrain.DeathPoint = "Смерть";
        _world.Npcs.Add(new NpcInfo(0x80000009, 0x80000009, NpcKind.Mob, NpcState.Standing, 0, new Position(104, 0, 0), "Чужак", 0));
        PullTwo();

        // Первая смерть — у фарма: к точке для смертей на 30
        _world.Hp = 0;
        _world.Exp = 700;
        TickFor(12);
        Assert.True(_world.Position.HorizontalDistanceTo(new Position(100, 0, 0)) <= 5);
        Assert.Equal(300, Cruise);

        // Умерли на точке для смертей, опыта ещё много — обратно туда на 23
        _world.Hp = 0;
        _world.Exp = 600;
        TickFor(12);
        Assert.True(_world.Position.HorizontalDistanceTo(new Position(100, 0, 0)) <= 5);
        Assert.Equal(230, Cruise);

        // Слили — на фарм на 40
        _world.Hp = 0;
        _world.Exp = 50;
        TickFor(12);
        Assert.True(_world.Position.HorizontalDistanceTo(new Position(0, 0, 0)) <= 5);
        Assert.Equal(400, Cruise);
    }

    // Точки для смертей нет — умираем у фарма каждый раз: к месту слива всегда «в первый раз»
    [Fact]
    public void WithoutDeathPointEveryFlightIsFirst()
    {
        _settings.ExpDrain.FirstFlightHeight = 30;
        _settings.ExpDrain.FlightHeight = 23;
        PullTwo();

        for (var exp = 700; exp >= 600; exp -= 100)
        {
            var drives = Drives.Count();
            _world.Hp = 0;
            _world.Exp = exp;
            TickFor(12);
            Assert.Equal(drives + 1, Drives.Count());
            Assert.Equal(300, Cruise);
        }
    }

    // Файл от прошлой версии — новых высот нет: как «к месту слива»
    [Fact]
    public void OldFileFarmFlightHeightIsDrainHeight()
    {
        var settings = SettingsJson.Parse("""{ "expDrain": { "flightHeight": 31 } }""");

        Assert.Equal(31, settings.ExpDrain.FarmFlightHeight);
        Assert.Equal(31, settings.ExpDrain.FirstFlightHeight);
    }

    [Fact]
    public void OneDeathEnoughFliesStraightToFarm()
    {
        _settings.ExpDrain.DeathPoints = [FarmPoint.At("Смерть", new Position(100, 0, 0))];
        _settings.ExpDrain.DeathPoint = "Смерть";
        PullTwo();
        _world.Hp = 0;
        _world.Exp = 50;

        TickFor(12);

        Assert.True(_world.Position.HorizontalDistanceTo(new Position(0, 0, 0)) <= 5);
        Assert.DoesNotContain(Drives, d => d.StartsWith("drive (100,0;"));
        Assert.True(Logged("Слив опыта закончен"));
    }

    [Fact]
    public void PullsNearestMobsWhateverFarmListAndDistance()
    {
        // Список фарма — только волки, а их рядом нет; ближайшие — медведь и далёкий (60 м): берём их, слив не ждёт
        _settings.Target.UseMobList = true;
        _settings.Target.MobNames = ["Волк"];
        _world.AddMob(0x80000003, "Медведь", 20);
        _world.AddMob(0x80000004, "Далёкий", 60);

        TickFor(3);

        Assert.Equal(["select 80000003", "apply 125 80000003", "select 80000004", "apply 125 80000004", "unselect"], _actions.Calls);
        Assert.True(Logged("от любых мобов"));
    }

    // Прежнее «от земных / летающих / водных» — теперь «от любых», список пуст
    [Fact]
    public void OldHabitatSettingReadsAsAny()
    {
        var s = SettingsJson.Parse("{ \"expDrain\": { \"deathMobs\": \"Air\" } }");
        Assert.Empty(s.ExpDrain.DeathMobNames);
    }

    // Было: «от летающих», а у фарма только земные — слив бросался раз за разом, перс фармил дальше и апнул уровень
    [Fact]
    public void AtFarmDiesFromAnyMobsWhateverList()
    {
        _settings.ExpDrain.DeathMobNames = ["Чужак"];
        AddGroundMobs();

        TickFor(3);

        Assert.Empty(Drives);
        Assert.Contains("select 80000002", _actions.Calls);
        Assert.False(Logged("Слив опыта брошен"));
    }

    [Fact]
    public void AtDeathPointOnlyListedMobs()
    {
        _settings.ExpDrain.DeathPoints = [FarmPoint.At("Смерть", new Position(100, 0, 0))];
        _settings.ExpDrain.DeathPoint = "Смерть";
        _settings.ExpDrain.DeathMobNames = ["Свой"];
        _world.Npcs.Add(new NpcInfo(0x80000008, 0x80000008, NpcKind.Mob, NpcState.Standing, 0, new Position(102, 0, 0), "Чужак", 0));
        _world.Npcs.Add(new NpcInfo(0x80000009, 0x80000009, NpcKind.Mob, NpcState.Standing, 0, new Position(106, 0, 0), "Свой", 0));
        AddGroundMobs();

        TickFor(3);
        _world.Hp = 0;
        _world.Exp = 700;
        TickFor(12);

        Assert.True(_world.Position.HorizontalDistanceTo(new Position(100, 0, 0)) <= 5);
        Assert.Contains("select 80000009", _actions.Calls);
        Assert.DoesNotContain("select 80000008", _actions.Calls);
    }
}
