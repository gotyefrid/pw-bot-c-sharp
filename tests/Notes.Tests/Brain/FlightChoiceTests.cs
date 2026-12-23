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
using Notes.Tests.Travel;
using Xunit;

namespace Notes.Tests.Brain;

/// <summary>«Использовать полёт», «путь более, м»: дорога длиннее порога — лётом, хоть пешком и быстрее (<see cref="FlightChoice"/>).</summary>
public class FlightChoiceTests
{
    private const int Portal = 167;
    private Position? _town;
    private readonly FakeWorld _world = new() { Flying = false, HasFlyer = true, OpenWaypoints = [7] };
    private readonly FakeActions _actions = new();
    private readonly FakeDriver _driver;
    private readonly List<LogEntry> _log = [];
    private readonly Walker _walker = new();
    private readonly BotSettings _settings = new();
    private readonly List<TeleportMaster> _masters = [];
    private Land _land = FakeLand.Flat();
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
        _context = new BrainContext(runner, new ClassSkills { TownPortal = Portal }, new Logger { MinLevel = LogLevel.Debug }.AddSink(new ListSink(_log)).For("мозг"), new Random(1))
            { Settings = _settings, LandNow = () => _land, Masters = _ => _masters, TownPoint = _ => _town };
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
    public void DidNotTakeOff_WalksTenMinutes_InDungeonAfterSecondTimeUntilExit(bool dungeon)
    {
        _world.Map = dungeon ? new MapInfo(108, "a08", "Подземелье") : new MapInfo(1, MapInfo.MainWorld, null);
        for (var i = 0; i < 2; i++)
        {
            Go(500 + 50 * i);
            Assert.True(Flies);
            _driver.Finish(DriveStatus.Failed, "не взлетел за 2 раза");
            Tick(1);
            Assert.False(Flies);
            _world.Wait(11 * 60);
        }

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
    public void GoalWalksAway_FlightRefused_OneTakeOff()
    {
        // Ведущий идёт 2 м/с, полёт к нему каждый раз отказывает в воздухе: сели — и дальше пешком, а не взлёт через каждые 10 м
        var (takeOffs, landings, seen) = (0, 0, 0);
        for (var t = 0.0; t < 120; t += 0.25)
        {
            Go(200 + (float)(2 * t));
            foreach (var call in _actions.Calls.Skip(seen).Where(c => c.StartsWith("drive (") && c.Contains("воздух")).ToList())
                if (call.Contains("посадке"))
                {
                    landings++;
                    _world.Flying = false;
                    _driver.Finish(DriveStatus.Arrived);
                }
                else
                {
                    takeOffs++;
                    _world.Flying = true;
                    _driver.Finish(DriveStatus.Failed, "застрял 6 раз");
                }
            seen = _actions.Calls.Count;
        }

        Assert.Equal((1, 1), (takeOffs, landings));
        Assert.False(Flies);
    }

    [Theory]
    [InlineData(60, false)]
    [InlineData(400, true)]
    public void FlightRefused_ThenFight_GoalMovedAsFarAsItCouldRun_StaysOnFoot(float moved, bool flies)
    {
        // Десять секунд ход был у боя, ведущий отбежал — тот же поход, пешком; так далеко уйти он не мог — новое место
        Refuse(500);
        Go(502);
        _world.Wait(10);
        Go(502 + moved);

        Assert.Equal(flies, Flies);
    }

    [Fact]
    public void FlightRefused_ThenFight_OtherPlaceOfSameQuest_Flies_FirstStillRemembered()
    {
        // Места из справочника не ходят: отказ у одного не переезжает на соседнее с тем же «к кому»
        Refuse(500);
        _world.Wait(20);
        Go(620);
        Assert.True(Flies);

        Go(500);
        Assert.False(Flies);
    }

    [Fact]
    public void FlightRefused_ThenNoWayOnFoot_FliesAgain_ThenFinal()
    {
        Refuse(500);
        _world.Position = new Position(20, 0, 0);
        _driver.Finish(DriveStatus.Failed, "не дойти");
        Tick(0.5);
        Assert.True(Flies);
        Assert.Equal(new Position(500, 0, 0), _driver.State.Goal);
        Assert.True(_context.Flight.NoWayOnFoot(_context, new Position(500, 0, 0), "цели"));

        // Откажет и этот полёт — это уже «не дойти»: не садимся и не идём пешком по кругу
        _world.Flying = true;
        _driver.Finish(DriveStatus.Failed, "застрял 6 раз");
        Tick(0.5);
        Assert.False(_driver.Options!.Land);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NowhereToLand_WaterBelow_SwimsUnlessMobsThere(bool mob)
    {
        _land = FakeLand.Flat(-30, Bricks.Pool(-100, -100, 200, 0));
        if (mob)
            _world.Replace(_world.AddMob(0x300, "Акула", 5), m => m with { Aggressive = true, AggroRadius = 12 });
        _world.Position = new Position(0, 20, 0);
        Go(500);
        _world.Flying = true;
        _driver.Finish(DriveStatus.Failed, "застрял 6 раз");
        Tick(0.5);
        Assert.True(_driver.Options!.Land);

        // Сначала — на сушу, её нет — в воду под собой
        _driver.Finish(DriveStatus.Failed, "под персом вода — садиться негде ближе 40 м");
        Tick(0.5);
        Assert.Equal(!mob, _driver.Options!.Dive);
        if (mob)
            return;
        Assert.Equal(new Position(0, -1, 0), _driver.State.Goal);

        (_world.Flying, _world.InWater, _world.Position) = (false, true, new Position(0, -1, 0));
        _driver.Finish(DriveStatus.Arrived);
        Tick(0.5);
        Assert.False(Flies);
        Assert.Equal(new Position(500, 0, 0), _driver.State.Goal);
    }

    [Fact]
    public void TwoPlacesRefused_BothRemembered()
    {
        Refuse(500);
        Refuse(-500);
        Go(500);
        Assert.False(Flies);
        Go(-500);
        Assert.False(Flies);
    }

    // Взлетел к месту, полёт отказал в воздухе, сел
    private void Refuse(float x)
    {
        Go(x);
        Assert.True(Flies);
        _world.Flying = true;
        _driver.Finish(DriveStatus.Failed, "застрял 6 раз");
        Tick(0.5);
        _world.Flying = false;
        _driver.Finish(DriveStatus.Arrived);
        Tick(0.5);
        Assert.False(Flies);
    }

    [Fact]
    public void GoalRuns_SlowEstimateIsAwaited()
    {
        // Ведущий бежит 5 м/с, оценка считается 2,5 с — дождаться её, а не заказывать новую каждые 10 м
        var pending = new TaskCompletionSource<(float?, float?)>();
        _driver.EstimateTasks = (_, _) => pending.Task;
        for (var t = 0.0; t < 2.5; t += 0.25)
            Go(200 + (float)(5 * t));
        Assert.False(Flies);
        Assert.Equal(1, _driver.Asked);

        pending.SetResult((20f, 25f));
        Go(212);
        Assert.True(Flies);
        Assert.Equal(1, _driver.Asked);
    }

    [Fact]
    public void AirWayGoneWhileTakingOff_Walks()
    {
        Go(150);
        Assert.True(Flies);
        _driver.Estimates = (_, _) => (20f, null);
        Go(158);
        Go(162);

        Assert.False(Flies);
    }

    [Fact]
    public void LimitBelowThirtyMetres_AppliesToNearGoal()
    {
        _settings.Walk.FlyFrom = 10;
        Go(20);
        Assert.True(Flies);
    }

    [Fact]
    public void OwnTime_NearOrRefused_IsOnFoot()
    {
        Refuse(500);
        Assert.Equal(60f, _context.Flight.Own(_context, new Position(500, 0, 0), (60, 5, 500)));
        Assert.Equal(6.5f, _context.Flight.Own(_context, new Position(-500, 0, 0), (60, 5, 500)));
        // Рядом (20 м) взлетать не будет, хоть лётом и быстрее; дорога туда длиннее порога — будет
        Assert.Equal(60f, _context.Flight.Own(_context, new Position(20, 0, 0), (60, 5, 90)));
        Assert.Equal(6.5f, _context.Flight.Own(_context, new Position(20, 0, 0), (60, 5, 150)));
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

        Assert.Equal(rides, Rides);
        Assert.False(Flies);
    }

    private bool Rides => _log.Any(e => e.Message.StartsWith("Путь к цели — телепорт:"));

    [Theory]
    [InlineData(100, false)]
    [InlineData(9999, true)]
    public void Teleport_LegFromPoint_CountedByLimit(int from, bool rides)
    {
        // Своим ходом 91,5 с. От точки 100 м (дорога 140): бегом 27 с, медленным полётом 51,5 — с ним телепорт уже не быстрее на 30 с
        (_settings.Walk.FlyFrom, _world.FlySpeed) = (from, 2);
        _masters.Add(new TeleportMaster(4000, "Мастер", new Position(20, 0, 0), [new TeleportPoint(2, 7, "У цели", new Position(900, 0, 0), 0)]));
        _driver.Estimates = (_, to) => to.X > 100 ? (null, 90f) : (5f, 9f);
        Go(1000);
        Tick(0.5);

        Assert.Equal(rides, Rides);
    }

    [Theory]
    [InlineData(100, false)]
    [InlineData(9999, true)]
    public void Teleport_LegToMaster_CountedByLimit(int from, bool rides)
    {
        // Своим ходом 101,5 с. До мастера дорога 150 м: пешком 10 с, лётом 100 — к нему пойдём так, как велит порог
        _settings.Walk.FlyFrom = from;
        _masters.Add(new TeleportMaster(4000, "Мастер", new Position(120, 0, 0), [new TeleportPoint(2, 7, "У цели", new Position(940, 0, 0), 0)]));
        _driver.Roads = (_, _) => 150;
        _driver.Estimates = (_, to) => to.X > 200 ? (null, 100f) : (10f, 100f);
        Go(1000);
        Tick(0.5);

        Assert.Equal(rides, Rides);
    }

    [Theory]
    [InlineData(100, false)]
    [InlineData(9999, true)]
    public void Portal_LegFromTown_CountedByLimit(int from, bool jumps)
    {
        // Своим ходом 116,5 с. От города 100 м: бегом 27 с, медленным полётом 51,5 — с ним портал уже не быстрее на минуту
        (_settings.Walk.FlyFrom, _world.FlySpeed) = (from, 2);
        _settings.Walk.PortalSkill = true;
        _world.AddSkill(Portal);
        _town = new Position(900, 0, 0);
        _driver.Estimates = (_, _) => (null, 115f);
        Go(1000);
        Tick(0.5);

        Assert.Equal(jumps, _log.Any(e => e.Message.Contains("«Городской портал» быстрее")));
    }
}
