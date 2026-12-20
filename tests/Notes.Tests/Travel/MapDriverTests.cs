using System.Collections.Generic;
using Notes.Core.Travel;
using Notes.Core.World;
using Notes.Tests.Fakes;
using Xunit;

namespace Notes.Tests.Travel;

/// <summary>Водитель на все карты (<see cref="MapDriver"/>): поход — водителю карты перса, перешёл на другую — прежний отпущен.</summary>
public sealed class MapDriverTests
{
    private readonly FakeWorld _world = new();
    private readonly FakeActions _actions = new();
    private readonly Dictionary<string, FakeDriver> _drivers = [];
    private string _map = "world";
    private readonly MapDriver _driver;

    public MapDriverTests()
        => _driver = new MapDriver(() => _map, map => _drivers[map] = new FakeDriver(_actions, _world));

    [Fact]
    public void Trip_goes_to_driver_of_host_map()
    {
        var trip = _driver.Go(new Position(1, 2, 3));

        Assert.Equal(["world"], _drivers.Keys);
        Assert.Equal((trip, DriveStatus.Walking), (_driver.State.Trip, _driver.State.Status));
        _drivers["world"].Finish(DriveStatus.Arrived);
        Assert.Equal((trip, DriveStatus.Arrived), (_driver.State.Trip, _driver.State.Status));
    }

    [Fact]
    public void Map_change_releases_old_trip_and_next_goes_to_new_map()
    {
        var first = _driver.Go(new Position(1, 2, 3));
        _map = "a06";

        // Поход мира кончен без команд «стоять»: координаты уже чужие
        Assert.Equal((first, DriveStatus.Stopped), (_driver.State.Trip, _driver.State.Status));
        Assert.Contains("drive отпущен", _actions.Calls);
        Assert.DoesNotContain(_actions.Calls, c => c.EndsWith("стоять"));

        var second = _driver.Go(new Position(4, 5, 6));
        Assert.NotEqual(first, second);
        Assert.Equal((second, DriveStatus.Walking), (_driver.State.Trip, _driver.State.Status));
        Assert.Equal(DriveStatus.Walking, _drivers["a06"].State.Status);
    }

    [Fact]
    public void Same_map_driver_is_opened_once()
    {
        _driver.Go(new Position(1, 2, 3));
        _map = "a06";
        _driver.Go(new Position(4, 5, 6));
        _map = "world";
        var back = _driver.Go(new Position(7, 8, 9));

        Assert.Equal(2, _drivers.Count);
        Assert.Equal(back, _driver.State.Trip);
    }
}
