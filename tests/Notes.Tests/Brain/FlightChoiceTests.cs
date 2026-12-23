using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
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

/// <summary>«Использовать полёт», «путь более, м»: дорога длиннее порога — лётом, хоть пешком и быстрее (<see cref="FlightChoice"/>).</summary>
public class FlightChoiceTests
{
    private readonly FakeWorld _world = new() { Flying = false, HasFlyer = true, OpenWaypoints = [7] };
    private readonly FakeActions _actions = new();
    private readonly FakeDriver _driver;
    private readonly List<LogEntry> _log = [];
    private readonly Walker _walker = new();
    private readonly BotSettings _settings = new();
    private readonly List<TeleportMaster> _masters = [];
    private readonly BrainContext _context;
    private readonly BotBrain _brain;

    private sealed class ListSink(List<LogEntry> entries) : ILogSink
    {
        public void Write(LogEntry entry) => entries.Add(entry);
    }

    private sealed class Walker : IBehavior
    {
        public Position Goal;
        public string Name => "ходок";
        public string? Status => null;
        public bool Tick(BrainContext c) => DriveWalk.To(c, Goal, new DriveOptions { What = "цели" });
        public void OnOutcome(BrainContext c, ActionOutcome outcome) { }
        public void Reset() { }
    }

    public FlightChoiceTests()
    {
        _settings.Walk.UseFlight = true;
        _driver = new FakeDriver(_actions, _world);
        var runner = new ActionRunner(new GameControl(_actions, driver: _driver), NullLogger.Instance);
        _context = new BrainContext(runner, new ClassSkills(), new Logger { MinLevel = LogLevel.Debug }.AddSink(new ListSink(_log)).For("мозг"), new Random(1))
            { Settings = _settings, Land = FakeLand.Flat(), Masters = _ => _masters };
        _brain = new BotBrain(_context, [_walker], _walker);
        // Пешком быстрее: без порога бот шёл бы
        _driver.Estimates = (_, _) => (20f, 25f);
    }

    private void Go(float x, float? road = null)
    {
        _walker.Goal = new Position(x, 0, 0);
        if (road is { } m)
            _driver.Roads = (_, _) => m;
        Tick();
    }

    private void Tick(double seconds = 0.25)
    {
        for (var passed = 0.0; passed < seconds; passed += 0.25)
            _brain.Tick(_world.Wait(0.25).Snapshot());
    }

    private bool Flies => _driver.Options!.Air is not null;
    private int Drives => _actions.Calls.Count(c => c.StartsWith("drive (") && !c.Contains("стоять"));

    [Theory]
    [InlineData(100, 100f, false)]
    [InlineData(100, 100.5f, true)]
    [InlineData(250, 240f, false)]
    [InlineData(250, 260f, true)]
    [InlineData(0, 40f, true)]
    public void RoadLongerThanLimit_Flies_ThoughWalkingIsFaster(int from, float road, bool flies)
    {
        // По прямой 60 м: судим по дороге
        _settings.Walk.FlyFrom = from;
        Go(60, road);

        Assert.Equal(flies, Flies);
        Assert.Equal(1, _driver.Asked);
    }

    [Fact]
    public void ShortRoad_FlyingMuchFaster_FliesAsBefore()
    {
        _driver.Estimates = (_, _) => (30f, 5f);
        Go(60, 80);
        Assert.True(Flies);
    }

    [Fact]
    public void SwitchedOff_WalksAndDoesNotAsk()
    {
        _settings.Walk.UseFlight = false;
        Go(500);

        Assert.False(Flies);
        Assert.Equal(0, _driver.Asked);
    }

    [Theory]
    [InlineData("нет полётника")]
    [InlineData("в воде")]
    [InlineData("лётного пути нет")]
    public void CannotFly_Walks(string why)
    {
        if (why == "нет полётника")
            _world.HasFlyer = false;
        else if (why == "в воде")
            _world.InWater = true;
        else
            _driver.Estimates = (_, _) => (20f, null);
        Go(500);

        Assert.False(Flies);
    }

    [Fact]
    public void DecidedOncePerTrip()
    {
        // Дорога у порога: идём пешком до конца, хоть с нового места она и длиннее; второй оценки нет
        Go(95);
        _driver.Roads = (_, _) => 150;
        for (var x = 1; x < 90; x++)
        {
            _world.Position = new Position(x, 0, 0);
            Tick();
        }

        Assert.False(Flies);
        Assert.Equal(1, Drives);
        Assert.Equal(1, _driver.Asked);
    }

    [Fact]
    public void GoalWalksAway_NoTakeOffAtLimit_FarBeyond_Flies()
    {
        // Ведущий уходит от идущего пешком: у порога не взлетаем, дальше порога с запасом — летим
        Go(95);
        for (var x = 98; x <= 145; x += 3)
            Go(x);
        Assert.False(Flies);

        for (var x = 148; x <= 175; x += 3)
            Go(x);
        Assert.True(Flies);
        Assert.Equal(2, Drives);
    }

    [Fact]
    public void GoalWalksAwayWhileTakingOff_KeepsFlying()
    {
        // Новая оценка ещё считается — взлёт не бросаем
        Go(150);
        Assert.True(Flies);
        _driver.EstimateTasks = (_, _) => new TaskCompletionSource<(float?, float?)>().Task;
        Go(158);
        Go(162);

        Assert.True(Flies);
        Assert.Equal(1, Drives);
    }

    [Fact]
    public void GoalNear_LongRoadSeenOnTheWay_Flies()
    {
        // Другой ярус: по прямой 20 м — не считаем; водитель нашёл дорогу в 220 м — взлетаем
        Go(20, 220);
        Assert.False(Flies);
        Assert.Equal(0, _driver.Asked);

        _driver.Route(new Position(0, 0, 0), new Position(60, 0, 0), new Position(20, 0, 0));
        Tick(0.5);
        Assert.False(Flies);
        _driver.Route(new Position(0, 0, 0), new Position(120, 0, 0), new Position(20, 0, 0));
        Tick(0.5);
        Assert.Equal(1, _driver.Asked);
        Assert.True(Flies);
    }

    [Fact]
    public void GoalNear_ShortRoad_NotEvenAsked()
    {
        Go(20);
        _driver.Route(new Position(0, 0, 0), new Position(20, 0, 0));
        Tick(1);

        Assert.False(Flies);
        Assert.Equal(0, _driver.Asked);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DidNotTakeOff_WalksTenMinutes_InDungeonUntilExit(bool dungeon)
    {
        _world.Map = dungeon ? new MapInfo(108, "a08", "Подземелье") : new MapInfo(1, MapInfo.MainWorld, null);
        Go(500);
        Assert.True(Flies);
        _driver.Finish(DriveStatus.Failed, "не взлетел за 2 раза");
        Tick(1);
        Assert.False(Flies);

        _world.Wait(11 * 60);
        Go(700);
        Assert.Equal(!dungeon, Flies);

        _world.Map = new MapInfo(1, MapInfo.MainWorld, null);
        Go(900);
        Assert.True(Flies);
    }

    [Fact]
    public void FlightRefusedInAir_LandsAndWalks_NoSecondTakeOff()
    {
        Go(500);
        _world.Flying = true;
        _driver.Finish(DriveStatus.Failed, "не долететь: цель в теле");
        Tick(0.5);
        Assert.True(_driver.Options!.Land);

        _world.Flying = false;
        _driver.Finish(DriveStatus.Arrived);
        Tick(60);
        Assert.False(Flies);
    }

    [Fact]
    public void OwnTime_IsOfTheWayWeReallyGo()
    {
        Tick();
        var goal = new Position(300, 0, 0);
        float? Own(float? ground, float? air, float? road, bool? useFlight = null) => _context.Flight.Own(_context, goal, (ground, air, road), useFlight);

        // Дальше порога — лётом (со взлётом), хоть пешком и быстрее; ближе — пешком, пока лётом не быстрее заметно
        Assert.Equal(41.5f, Own(20, 40, 101));
        Assert.Equal(20f, Own(20, 40, 100));
        Assert.Equal(44f, Own(44, 40, 90));
        Assert.Equal(41.5f, Own(60, 40, 90));
        // Лётного пути нет — пешком; пешего — лётом
        Assert.Equal(20f, Own(20, null, 101));
        Assert.Equal(41.5f, Own(null, 40, null));
        // Дальний поход режима летит всегда; пеший — никогда
        Assert.Equal(41.5f, Own(20, 40, 50, useFlight: true));
        Assert.Equal(20f, Own(20, 40, 500, useFlight: false));
        _settings.Walk.UseFlight = false;
        Assert.Equal(20f, Own(20, 40, 101));
    }

    [Theory]
    [InlineData(100, true)]
    [InlineData(9999, false)]
    public void Teleport_ComparedWithTheWayWeReallyGo(int from, bool rides)
    {
        // Пешком 60 с, лётом 90: телепорт (~40 с) заметно быстрее полёта, но не пешего пути
        _settings.Walk.FlyFrom = from;
        _masters.Add(new TeleportMaster(4000, "Мастер", new Position(20, 0, 0), [new TeleportPoint(2, 7, "У цели", new Position(940, 0, 0), 0)]));
        _driver.Estimates = (_, to) => to.X > 100 ? (60f, 90f) : (5f, 9f);
        Go(1000);
        Tick(0.5);

        Assert.Equal(rides, _log.Any(e => e.Message.StartsWith("Путь к цели — телепорт:")));
        Assert.False(Flies);
    }
}
