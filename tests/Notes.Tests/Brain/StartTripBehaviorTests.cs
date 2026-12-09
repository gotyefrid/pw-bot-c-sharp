using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.Brain;
using Notes.Core.Logging;
using Notes.Core.Navigation;
using Notes.Core.Profiles;
using Notes.Core.Settings;
using Notes.Core.Travel;
using Notes.Core.World;
using Notes.Tests.Fakes;
using Xunit;

namespace Notes.Tests.Brain;

/// <summary>«Старт» вдали от центра фарма: долететь до него, потом фармить.</summary>
public class StartTripBehaviorTests
{
    private static readonly ClassSkills Skills = new() { HealPet = 330, RevivePet = 329, DefaultAttack = 299, NotAttack = [167, 329, 330] };

    private readonly FakeWorld _world = new();
    private readonly FakeActions _actions = new();
    private readonly List<LogEntry> _log = [];
    private readonly BotSettings _settings = new();
    private IBotRunner? _brain;
    private FakeDriver? _driver;

    /// <summary>Водитель-подделка (<see cref="FakeDriver"/>): походы — «drive …» в журнале вызовов, итог задаёт тест.</summary>
    private FakeDriver Driver => _driver ??= new(_actions, _world);

    /// <summary>Местность нового пути (<see cref="FakeLand"/>): своя — до первого хода мозга.</summary>
    private Land? _land = FakeLand.Flat();

    private PathPlanner? _planner;
    private int _seen;
    private int _flown;
    private int _walked;
    // Слез с полётника — падает к земле на столько метров за шаг (0 — сразу на земле)
    private float _fallStep;
    // Столько нажатий «Полёт» в воздухе игра не примет (перс так и висит)
    private int _ignoredLandings;

    private sealed class ListSink(List<LogEntry> entries) : ILogSink
    {
        public void Write(LogEntry entry) => entries.Add(entry);
    }

    public StartTripBehaviorTests()
    {
        _settings.Target.KillMobs = false;
        _settings.Pet.Enabled = false;
        _settings.Potions.MpPercent = 0;
        _settings.Potions.UseHp = false;
        _settings.Target.TravelHeight = 23;
    }

    private void FarmAt(Position p, bool flying = false)
    {
        _settings.Target.FarmPoints = [FarmPoint.At("Поляна", p, flying)];
        _settings.Target.FarmCenter = "Поляна";
    }

    private IBotRunner Brain => _brain ??= BotModes.Create(BotMode.FarmMobs, new ActionRunner(new GameControl(_actions, driver: Driver), NullLogger.Instance),
        Skills, _settings, new Logger { MinLevel = LogLevel.Debug }.AddSink(new ListSink(_log)).For("мозг"), random: new Random(1), planner: _planner, land: _land);

    // Шаг мозга, потом ответ «игры» на то, что он отправил
    private void Tick()
    {
        if (_world.Flying == false && _world.Position.Height > 0)
            _world.Position = _world.Position with { Height = Math.Max(0, _world.Position.Height - _fallStep) };
        Brain.Tick(_world.Wait(0.25).Snapshot());
        foreach (var call in _actions.Calls.Skip(_seen).ToList())
        {
            switch (call.Split(' ')[0])
            {
                // Отказ клиента — не взлетели
                case "fly-toggle" when _world.Flying == true && _ignoredLandings > 0:
                    _ignoredLandings--;
                    break;
                case "fly-toggle" when !_actions.Refuse.Contains("fly-toggle"):
                    _world.Flying = _world.Flying != true;
                    if (_world.Flying == false && _fallStep == 0)
                        _world.Position = _world.Position with { Height = 0 };
                    break;
                case "fly":
                    _world.Position = _actions.FlyPoints[_flown++];
                    // С падением: полёт до земли не опускает — висит над ней
                    if (_fallStep > 0)
                        _world.Position = _world.Position with { Height = Math.Max(_world.Position.Height, 100) };
                    break;
                case "move":
                    _world.Position = _actions.MovePoints[_walked++];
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

    // Место уже прочитано (как после подгрузки на старте): путь к центру сразу нашим путём
    private void Preload()
    {
        var goal = _settings.Target.FarmPoints.FirstOrDefault()?.Position;
        if (goal is not { } g)
            return;
        while (!_planner!.ReadyToward(_world.Position, g))
            System.Threading.Thread.Sleep(5);
    }

    private sealed class FlatSpace : IAirSpace
    {
        public float? Ground(float x, float y) => 0;
        public bool Blocked(float x, float h, float y, float radius) => false;
    }

    [Fact]
    public void NearStartWalksToCenterInsteadOfFlying()
    {
        // Центр на земле в 80 м (ближе «пешком, если ближе» — 150): идём нашим путём, не взлетаем
        _planner = new PathPlanner((_, _, _, _) => new FlatSpace());
        FarmAt(new Position(80, 0, 0));
        Preload();

        TickFor(5);

        Assert.DoesNotContain("fly-toggle", _actions.Calls);
        Assert.Contains("move (80,0; 0,0; h 0,0)", _actions.Calls);
        Assert.True(Logged("иду туда пешком"));
        Assert.True(Logged("Дошёл"));
    }

    // Нашего пути нет (место не прочитано, «Умно» выключено) — автопутём игры; дошли — всё, а не команда «идти» на месте каждый шаг
    [Fact]
    public void GameRouteWalkEndsAtCenter()
    {
        _planner = new PathPlanner((_, _, _, _) => new FlatSpace());
        _settings.Walk.Smart = false;
        FarmAt(new Position(80, 0, 0));

        TickFor(5);

        Assert.Single(_actions.Calls, c => c.StartsWith("move"));
        Assert.True(Logged("Дошёл"));
    }

    [Fact]
    public void FarStartTakesOffClimbsAndLandsAtCenter()
    {
        FarmAt(new Position(500, 0, 0));

        TickFor(10);

        Assert.Equal("fly-toggle", _actions.Calls[0]);
        Assert.Equal(new Position(0, 230, 0), _actions.FlyPoints[0]);
        Assert.True(_world.Position.HorizontalDistanceTo(new Position(500, 0, 0)) <= FlightTrip.Arrived);
        Assert.False(_world.Flying);
        Assert.True(Logged("Долетел"));
    }

    [Fact]
    public void FarStartFliesByOurPathAndLands()
    {
        // Центр в 500 м: взлёт, дальше наш путь по этапам (без подъёма столбом на высоту полёта), над центром — сесть
        _planner = new PathPlanner((_, _, _, _) => new FlatSpace());
        FarmAt(new Position(500, 0, 0));
        Preload();

        TickFor(60);

        Assert.Equal("fly-toggle", _actions.Calls[0]);
        Assert.NotEqual(new Position(0, 230, 0), _actions.FlyPoints[0]);
        Assert.True(Logged("Наш путь до места"));
        Assert.True(_world.Position.HorizontalDistanceTo(new Position(500, 0, 0)) <= FlightTrip.Arrived);
        Assert.False(_world.Flying);
        Assert.True(Logged("Долетел"));
    }

    // Было: слез с полётника — сразу «долетел» (потом — через 5 с), а перс ещё падал, и призыв пета в падении не срабатывал
    [Fact]
    public void AfterLandingWaitsUntilFallEnds()
    {
        // С 100 по 3 за шаг — ~8 с падения
        _fallStep = 3;
        FarmAt(new Position(500, 0, 0));

        // Взлёт и посадка — два нажатия «Полёт»
        for (var i = 0; i < 40 && _actions.Calls.Count(x => x == "fly-toggle") < 2; i++)
            Tick();
        Assert.False(_world.Flying);
        Assert.True(_world.Position.Height > 0);

        while (_world.Position.Height > 0)
        {
            Assert.False(Logged("Долетел"));
            Tick();
        }
        TickFor(1);
        Assert.True(Logged("Долетел"));
    }

    // Было: «сесть» не подтвердилось — путь всё равно «на месте», перс висел на 65 м и часами выбирал моба в цель
    [Fact]
    public void LandingIgnoredIsPressedAgain()
    {
        _ignoredLandings = 2;
        FarmAt(new Position(500, 0, 0));

        TickFor(60);

        Assert.False(_world.Flying);
        Assert.Equal(4, _actions.Calls.Count(x => x == "fly-toggle"));
        Assert.True(Logged("Не сел"));
        Assert.True(Logged("Долетел"));
    }

    [Fact]
    public void NeverLandsIsNotArrived()
    {
        _ignoredLandings = int.MaxValue;
        FarmAt(new Position(500, 0, 0));

        TickFor(120);

        Assert.True(_world.Flying);
        // Поездка бросила посадку; поза у фарма потом пробует сесть ещё, раз в 30 с
        Assert.True(_actions.Calls.Count(x => x == "fly-toggle") >= 1 + FlightTrip.LandFails);
        Assert.True(Logged("не смог сесть"));
        Assert.False(Logged("Долетел"));
    }

    [Fact]
    public void FlyingPointHoversAtItsHeight()
    {
        FarmAt(new Position(500, 300, 0), flying: true);

        TickFor(10);

        Assert.True(_world.Flying);
        Assert.Equal(new Position(500, 300, 0), _world.Position);
    }

    [Fact]
    public void WithoutFlightWalksSmart()
    {
        _actions.Capabilities = Capabilities.All.Without(Capability.FlyTo, "нет полёта в точку");
        FarmAt(new Position(500, 0, 0));

        TickFor(2);

        Assert.Contains(_actions.Calls, c => c.StartsWith("move") && c.EndsWith("автопуть"));
        Assert.Empty(_actions.FlyPoints);
        Assert.Equal(new Position(500, 0, 0), _world.Position);
    }

    [Fact]
    public void NearGroundPointFliesAndLands()
    {
        // С полётом — всегда перелётом, даже в 80 м: пешком по прямой — в дом или в гору
        FarmAt(new Position(80, 0, 0));

        TickFor(10);

        Assert.Equal("fly-toggle", _actions.Calls[0]);
        Assert.Contains(_actions.FlyPoints, p => p.Height == 230);
        Assert.False(_world.Flying);
        Assert.True(_world.Position.HorizontalDistanceTo(new Position(80, 0, 0)) <= FlightTrip.Arrived);
    }

    // Было: в 10 м от центра на земле взлетал и садился почти туда же
    [Fact]
    public void GroundPointInsideFarmRadiusStays()
    {
        _settings.Target.FarmRadius = 60;
        FarmAt(new Position(50, 0, 0));

        TickFor(3);

        Assert.DoesNotContain(_actions.Calls, c => c.StartsWith("fly") || c.StartsWith("move"));
        Assert.False(Logged("лечу туда"));
    }

    [Fact]
    public void GroundPointOutsideFarmRadiusFlies()
    {
        _settings.Target.FarmRadius = 30;
        FarmAt(new Position(50, 0, 0));

        TickFor(10);

        Assert.Equal("fly-toggle", _actions.Calls[0]);
        Assert.True(_world.Position.HorizontalDistanceTo(new Position(50, 0, 0)) <= FlightTrip.Arrived);
    }

    // Радиус не задан — «на месте» ближе NearCenter (15 м)
    [Fact]
    public void NoFarmRadiusStaysNearCenter()
    {
        _settings.Target.FarmRadius = 0;
        FarmAt(new Position(10, 0, 0));
        TickFor(3);
        Assert.Empty(_actions.Calls);

        _brain = null;
        FarmAt(new Position(500, 0, 0));
        TickFor(1);
        Assert.Equal("fly-toggle", _actions.Calls[0]);
    }

    // В воде над центром на земле — не «на земле»: летим, как раньше
    [Fact]
    public void InWaterInsideRadiusStillGoes()
    {
        _world.InWater = true;
        FarmAt(new Position(20, 0, 0));

        TickFor(1);

        Assert.True(Logged("лечу туда"));
    }

    [Fact]
    public void WithoutFlyerWalksEvenFar()
    {
        // Полётника нет — пешком всегда, хоть дальше «пешком, если ближе»
        _planner = new PathPlanner((_, _, _, _) => new FlatSpace());
        _world.HasFlyer = false;
        FarmAt(new Position(300, 0, 0));
        Preload();

        TickFor(3);

        Assert.DoesNotContain(_actions.Calls, c => c.StartsWith("fly"));
        Assert.Contains("move (300,0; 0,0; h 0,0)", _actions.Calls);
        Assert.True(Logged("иду туда пешком"));
    }

    [Fact]
    public void FlyingOverGroundPointLands()
    {
        _world.Flying = true;
        _world.Position = new Position(0, 100, 0);
        FarmAt(new Position(2, 0, 0));

        TickFor(3);

        Assert.Contains("fly-toggle", _actions.Calls);
        Assert.False(_world.Flying);
    }

    [Fact]
    public void AtGroundPointStays()
    {
        FarmAt(new Position(2, 0, 0));

        TickFor(3);

        Assert.Empty(_actions.Calls);
    }

    [Fact]
    public void NearAirPointOnGroundTakesOffToItsHeight()
    {
        _world.HasFlyer = true;
        FarmAt(new Position(30, 260, 0), flying: true);

        TickFor(10);

        Assert.Equal("fly-toggle", _actions.Calls[0]);
        Assert.True(_world.Flying);
        Assert.Equal(new Position(30, 260, 0), _world.Position);
    }

    [Fact]
    public void NearAirPointAlreadyFlyingFliesToIt()
    {
        _world.HasFlyer = true;
        _world.Flying = true;
        _world.Position = new Position(0, 250, 0);
        FarmAt(new Position(30, 260, 0), flying: true);

        TickFor(10);

        Assert.DoesNotContain("fly-toggle", _actions.Calls);
        Assert.True(_world.Flying);
        Assert.Equal(new Position(30, 260, 0), _world.Position);
    }

    [Fact]
    public void AtAirPointFlyingStays()
    {
        _world.HasFlyer = true;
        _world.Flying = true;
        _world.Position = new Position(1, 258, 0);
        FarmAt(new Position(0, 260, 0), flying: true);

        TickFor(3);

        Assert.Empty(_actions.Calls);
    }

    [Fact]
    public void StartPointCenterDoesNotFly()
    {
        TickFor(3);

        Assert.DoesNotContain(_actions.Calls, c => c.StartsWith("fly"));
    }

    [Fact]
    public void TooFarWarnsAndStays()
    {
        FarmAt(new Position(5000, 0, 0));

        TickFor(3);

        Assert.Empty(_actions.Calls);
        Assert.True(Logged("слишком далеко"));
    }

    [Fact]
    public void OnlyOncePerStart()
    {
        FarmAt(new Position(500, 0, 0));
        TickFor(10);
        var calls = _actions.Calls.Count;

        _world.Position = new Position(0, 0, 0);
        TickFor(3);

        Assert.Equal(calls, _actions.Calls.Count);
    }

    // Слив опыта стоит раньше, но в воздухе на полпути не начинается
    [Fact]
    public void ExpDrainWaitsUntilArrived()
    {
        _settings.ExpDrain.Enabled = true;
        _settings.ExpDrain.MaxLevel = 10;
        _settings.ExpDrain.StartPercent = 80;
        _world.Level = 10;
        _world.Exp = 900;
        _world.ExpToLevel = 1000;
        FarmAt(new Position(500, 0, 0));

        Tick();

        Assert.Equal("fly-toggle", _actions.Calls[0]);
        Assert.False(Logged("сливаю"));
        TickFor(10);
        Assert.True(Logged("Долетел"));
        Assert.True(Logged("сливаю"));
    }

    // Было: слив ждал, пока перелёт решит, а бой тем временем брал моба — слив начинался только после боя
    [Fact]
    public void NearStartDrainsBeforeFight()
    {
        _settings.Target.KillMobs = true;
        _settings.ExpDrain.Enabled = true;
        _settings.ExpDrain.MaxLevel = 10;
        _settings.ExpDrain.StartPercent = 80;
        _world.Level = 10;
        _world.Exp = 900;
        _world.ExpToLevel = 1000;
        _world.AddMob(0x80000002, "Волк", 10);
        _world.HasFlyer = false;
        FarmAt(new Position(20, 0, 0));

        Tick();

        Assert.True(Logged("сливаю"));
        Assert.False(Logged("Бой:"));
    }

    [Fact]
    public void NoFlyerWalksWithoutPressingFly()
    {
        _world.HasFlyer = false;
        FarmAt(new Position(500, 0, 0));

        TickFor(2);

        Assert.DoesNotContain("fly-toggle", _actions.Calls);
        Assert.StartsWith("move", _actions.Calls[0]);
        Assert.True(Logged("Полётника нет — иду пешком"));
    }

    // Полётник надет, а взлёт не вышел — жмём снова, пешком не идём
    [Fact]
    public void FlyerOnRetriesTakeoffEndlessly()
    {
        _world.HasFlyer = true;
        _actions.Refuse.Add("fly-toggle");
        FarmAt(new Position(500, 0, 0));

        TickFor(60);

        Assert.True(_actions.Calls.Count(c => c == "fly-toggle") >= 10);
        Assert.DoesNotContain(_actions.Calls, c => c.StartsWith("move"));
    }

    [Fact]
    public void UnknownFlyerFailedTakeoffWalks()
    {
        _actions.Refuse.Add("fly-toggle");
        FarmAt(new Position(500, 0, 0));

        TickFor(3);

        Assert.Contains(_actions.Calls, c => c.StartsWith("move"));
    }

    // Пора сливать и есть точка для смертей — сразу туда, а не на фарм; слив начинается там, на фарм вернёт сам
    [Fact]
    public void DrainDueFliesStraightToDeathPoint()
    {
        _settings.ExpDrain.Enabled = true;
        _settings.ExpDrain.MaxLevel = 10;
        _settings.ExpDrain.StartPercent = 80;
        _settings.ExpDrain.DeathPoints = [FarmPoint.At("Смерть", new Position(0, 0, 400))];
        _settings.ExpDrain.DeathPoint = "Смерть";
        _world.Level = 10;
        _world.Exp = 900;
        _world.ExpToLevel = 1000;
        FarmAt(new Position(20, 0, 0));

        TickFor(10);

        Assert.True(Logged("точка для смертей «Смерть» в 400 м"));
        Assert.True(_world.Position.HorizontalDistanceTo(new Position(0, 0, 400)) <= FlightTrip.Arrived);
        Assert.True(Logged("сливаю"));
    }
}
