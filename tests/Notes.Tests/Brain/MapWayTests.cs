using System;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.Brain;
using Notes.Core.Logging;
using Notes.Core.Profiles;
using Notes.Core.Settings;
using Notes.Core.Travel;
using Notes.Core.World;
using Notes.Tests.Fakes;
using Notes.Tests.GameFiles;
using Xunit;

namespace Notes.Tests.Brain;

/// <summary>Переход между картами в автопути (<see cref="MapWay"/>): цель на другой карте — сначала к двери туда.</summary>
public sealed class MapWayTests
{
    private static readonly MapInfo World = new(1, "world", "Большой мир");
    private static readonly MapInfo Cave = new(106, "a06", "Волчья нора");
    private static readonly MapInfo Other = new(107, "a07", "Змеиная яма");

    private readonly FakeWorld _world = new() { Name = "Персонаж" };
    private readonly FakeActions _actions = new();
    private readonly Walker _walker = new();
    private readonly MapWay _way = new(GameMapsTests.Sample());
    private readonly BotBrain _brain;

    // Идёт к точке на карте Map, каждый ход
    private sealed class Walker : IBehavior
    {
        public Position Goal = new(-200, 330, 250);
        public int? Map = 106;
        public string Name => "ходок";
        public string? Status => null;
        public bool Tick(BrainContext c) => DriveWalk.To(c, Goal, new DriveOptions { What = "волку", Map = Map });
        public void OnOutcome(BrainContext c, ActionOutcome outcome) { }
        public void Reset() { }
    }

    public MapWayTests()
    {
        var runner = new ActionRunner(new GameControl(_actions, driver: new FakeDriver(_actions, _world)), NullLogger.Instance);
        var context = new BrainContext(runner, new ClassSkills(), NullLogger.Instance, new Random(1))
            { Settings = new BotSettings(), Land = FakeLand.Flat(), MapWay = _way };
        _brain = new BotBrain(context, [_walker], _walker);
    }

    private WorldState Tick(MapInfo map)
    {
        var w = _world.Wait(0.25).Snapshot() with { Map = map };
        _brain.Tick(w);
        return w;
    }

    private string[] Drives => _actions.Calls.Where(c => c.StartsWith("drive (")).ToArray();

    [Fact]
    public void From_world_goes_to_entrance_and_change_is_ordered()
    {
        var w = Tick(World);

        Assert.Equal(["drive (-303,4; 708,2; h 310,9) — входу в Волчья нора"], Drives);
        Assert.True(_way.Expects(106, w.Time));
        Assert.False(_way.Expects(1, w.Time));
        Assert.False(_way.Expects(106, w.Time + TimeSpan.FromMinutes(1)));
    }

    [Fact]
    public void Inside_world_goal_goes_to_exit()
    {
        _walker.Map = 1;
        _walker.Goal = new Position(-250, 300, 800);

        var w = Tick(Cave);

        Assert.Equal(["drive (-398,2; 317,4; h 336,5) — выходу из Волчья нора"], Drives);
        Assert.True(_way.Expects(1, w.Time));
    }

    [Fact]
    public void On_goal_map_goes_to_goal_itself()
    {
        var w = Tick(Cave);

        Assert.Equal(["drive (-200,0; 250,0; h 330,0) — волку"], Drives);
        Assert.False(_way.Expects(106, w.Time));
    }

    [Fact]
    public void No_way_to_goal_map_does_not_walk()
    {
        // Из «ямы» на карту норы переходов нет — не идём (точка — в координатах другой карты)
        Tick(Other);

        Assert.Empty(Drives);
    }

    [Fact]
    public void Door_above_host_level_is_not_a_way()
    {
        // Вход в нору — с 30 уровня, перс 10-го: к двери не идём (стоял бы в ящике по кругу), строка в лог
        var maps = new Notes.Core.GameFiles.GameMaps(new System.Collections.Generic.Dictionary<int, (string, string)> { [106] = ("a06", "Волчья нора") },
            [new Notes.Core.GameFiles.MapTransfer(106, 1, 30, new Position(-303, 311, 708), new Position(10, 10, 10), default)]);
        var runner = new ActionRunner(new GameControl(_actions, driver: new FakeDriver(_actions, _world)), NullLogger.Instance);
        var brain = new BotBrain(new BrainContext(runner, new ClassSkills(), NullLogger.Instance, new Random(1))
            { Settings = new BotSettings(), Land = FakeLand.Flat(), MapWay = new MapWay(maps) }, [_walker], _walker);
        _world.Level = 10;

        brain.Tick(_world.Wait(0.25).Snapshot() with { Map = World });
        Assert.Empty(Drives);

        _world.Level = 30;
        brain.Tick(_world.Wait(0.25).Snapshot() with { Map = World });
        Assert.Equal(["drive (-303,0; 708,0; h 311,0) — входу в Волчья нора"], Drives);
    }

    [Fact]
    public void Door_straight_into_next_door_goal_map_is_ordered_too()
    {
        // Мир → могильник (102) → курган (108): дверь могильника высаживает прямо в ящик кургана, хода на 102 не было
        var way = new MapWay(new Notes.Core.GameFiles.GameMaps(new System.Collections.Generic.Dictionary<int, (string, string)> { [102] = ("a02", "Могильник"), [108] = ("a08", "Курган") },
        [
            new Notes.Core.GameFiles.MapTransfer(102, 1, 0, new Position(1823, 284, 2067), new Position(2.5f, 2.5f, 2.5f), new Position(75, 223, -21)),
            new Notes.Core.GameFiles.MapTransfer(108, 102, 0, new Position(75, 223, -21), new Position(5, 5, 5), new Position(-25, 333, -71)),
        ]));
        var runner = new ActionRunner(new GameControl(_actions, driver: new FakeDriver(_actions, _world)), NullLogger.Instance);
        var brain = new BotBrain(new BrainContext(runner, new ClassSkills(), NullLogger.Instance, new Random(1))
            { Settings = new BotSettings(), Land = FakeLand.Flat(), MapWay = way }, [_walker], _walker);
        _walker.Map = 108;

        var w = _world.Wait(0.25).Snapshot() with { Map = World };
        brain.Tick(w);

        Assert.True(way.Expects(102, w.Time));
        Assert.True(way.Expects(108, w.Time));
        Assert.False(way.Expects(107, w.Time));
        Assert.False(way.Expects(108, w.Time + TimeSpan.FromMinutes(1)));
    }

    [Fact]
    public void Unknown_map_of_host_walks_as_before()
    {
        _brain.Tick(_world.Wait(0.25).Snapshot() with { Map = null });

        Assert.Equal(["drive (-200,0; 250,0; h 330,0) — волку"], Drives);
    }
}
