using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Notes.Core.Travel;
using Notes.Core.World;
using Notes.Tests.Fakes;
using Xunit;

namespace Notes.Tests.Travel;

public class LiveNavTests
{
    private readonly FakeWorld _world = new();

    private static DriveState Walking(int next, params Position[] points)
        => new(DriveStatus.Walking, "", points[points.Length - 1], "Банкир", points.Select(p => new NavPoint(p, NavArea.Ground, p.Height)).ToList(), next, 0)
            { Trip = 1 };

    [Fact]
    public void PathGoalAndCaptionComeFromDriver()
    {
        var drive = Walking(1, new Position(0, 0, 0), new Position(10, 0, 0), new Position(10, 0, 10));

        var state = LiveNav.StateOf(new LiveNav.Now(_world.Snapshot(), "иду к банкиру", drive));

        Assert.Equal([10f, 0f, 10f], state.Goal);
        Assert.Equal("Банкир", state.GoalName);
        Assert.Equal(3, state.Path!.Count);
        Assert.Equal([10f, 0f, 0f, (float)NavArea.Ground], state.Path[1]);
        Assert.Equal(1, state.Next);
        Assert.Equal("иду по пути к «Банкир», точка 1 из 2", state.Drive);
        Assert.Equal("иду к банкиру", state.Status);
    }

    [Fact]
    public void StateSaysWhichMapSoPageReloadsSceneOnChange()
    {
        var world = _world.Snapshot();

        Assert.Equal("world", LiveNav.StateOf(new LiveNav.Now(world, null, null)).Map);
        Assert.Equal("a06", LiveNav.StateOf(new LiveNav.Now(world with { Map = new MapInfo(106, "a06", null) }, null, null)).Map);
    }

    [Fact]
    public void FinishedTripShowsOnlyCaption()
    {
        var drive = Walking(2, new Position(0, 0, 0), new Position(10, 0, 0)) with { Status = DriveStatus.Arrived, Reason = "цель занята" };

        var state = LiveNav.StateOf(new LiveNav.Now(_world.Snapshot(), null, drive));

        Assert.Null(state.Path);
        Assert.Null(state.Goal);
        Assert.Equal("дошёл к «Банкир» — цель занята", state.Drive);
    }

    [Fact]
    public void WithoutBotOrTripsNoCaption()
    {
        Assert.Null(LiveNav.StateOf(new LiveNav.Now(_world.Snapshot(), null, null)).Drive);
        Assert.Null(LiveNav.StateOf(new LiveNav.Now(_world.Snapshot(), null, DriveState.Idle)).Drive);
        Assert.Equal("мир не читается (перс не в игре?)", LiveNav.StateOf(new LiveNav.Now(null, null, null)).Status);
    }

    [Fact]
    public void MobsNpcsAndItemsAreSeparated()
    {
        _world.Npcs.Add(new NpcInfo(1, 1, NpcKind.Mob, NpcState.Standing, 0, new Position(5, 0, 0), "Волк", 100) { Aggressive = true, AggroRadius = 10 });
        _world.Npcs.Add(new NpcInfo(2, 2, NpcKind.Mob, NpcState.Dead, 0, new Position(6, 0, 0), "Волк", 0));
        _world.Npcs.Add(new NpcInfo(3, 3, NpcKind.Npc, NpcState.Standing, 0, new Position(7, 0, 0), "Банкир", 100));
        _world.Ground.Add(new GroundItem(1, 10, 100, GroundItemKind.Item, new Position(1, 0, 1), "Меч"));
        _world.TargetWid = 1;

        var state = LiveNav.StateOf(new LiveNav.Now(_world.Snapshot(), null, null));

        var mob = Assert.Single(state.Mobs);
        Assert.True(mob is { Aggressive: true, AggroRadius: 10, Target: true });
        Assert.Equal("Банкир", Assert.Single(state.Npcs).Name);
        Assert.False(Assert.Single(state.Items).Resource);
    }

    [Fact]
    public void WaterAboveFeetByMapFiles()
    {
        var map = new FakeMap((_, _) => -3, (x, _) => x < 50 ? 0 : null);
        _world.Position = new Position(0, -1, 0);

        Assert.Equal("в воде на 1.0 м", LiveNav.StateOf(new LiveNav.Now(_world.Snapshot(), null, null), map).Water?.Replace(',', '.'));
        _world.Position = new Position(60, -1, 0);
        Assert.Null(LiveNav.StateOf(new LiveNav.Now(_world.Snapshot(), null, null), map).Water);
    }

    [Fact]
    public void SceneHasGroundGridAndBodies()
    {
        var map = new FakeMap((x, _) => x / 10, null, Bricks.Box(0, 0, 0, 2, 2, 3), Bricks.Box(900, 900, 0, 902, 902, 3));

        var scene = JObject.Parse(LiveNav.SceneJson(map, 0, 0));

        Assert.Equal(-300, (float)scene["minX"]!);
        Assert.Equal(300, (float)scene["maxY"]!);
        Assert.Equal((int)scene["nx"]! * (int)scene["ny"]!, scene["ground"]!.Count());
        Assert.All(scene["water"]!, w => Assert.Equal(JTokenType.Null, w.Type));
        // Дальнее тело — за краем места
        Assert.Single(scene["bodies"]!);
    }

    [Fact]
    public void MeshHasPolygonsObstaclesAndReadyParts()
    {
        var grid = new NavGrid(2048, 2048, new NavSettings());
        // Готовы части левее x = −512
        (int, bool)? Stored(float x, float y) => grid.QuadAt(x, y) is { } q ? (q, x < -512) : null;

        var mesh = JObject.Parse(LiveNav.MeshJson(grid, Stored, -512, 512,
            [new NavPolygon(NavArea.Water, [0, 1, 0, 2, 1, 0, 2, 1, 2])],
            [new NavObstacleShape(1, 0, 2, 3, 4, NavArea.Aggro)]));

        Assert.Equal([2f, 0, 1, 0, 2, 1, 0, 2, 1, 2], mesh["polys"]![0]!.Select(v => (float)v));
        Assert.Equal([1f, 0, 2, 3, 4, 4, 0], mesh["obstacles"]![0]!.Select(v => (float)v));
        var parts = mesh["parts"]!.Select(p => p.Select(v => (float)v).ToArray()).ToList();
        Assert.Equal(16, parts.Count);
        Assert.Equal(8, parts.Count(p => p[4] == 1));
        Assert.Contains(parts, p => p.SequenceEqual([-1024f, 256, -768, 512, 1]));
        Assert.Equal($"квадрат {grid.QuadAt(-512, 512)}: сетка готова 8 из 16 частей", (string)mesh["info"]!);
    }

    [Fact]
    public void PathWithJumpShowsKindArcAndLinksInJson()
    {
        // Плита 1,4 м без пандуса: прыжок на неё с запада; второй переход — конец в воздухе на 4 м, не связался
        using var world = new NavWorld((480, 480, 560, 560), (_, _) => 0,
            links: [new NavLink(NavLinkKind.Jump, 511, 0, 520, 517, 1.4f, 520, 0.5f), new NavLink(NavLinkKind.Jump, 505, 0, 530, 505, 4, 534, 0.5f)],
            bodies: [Bricks.Box(515, 515, -1, 525, 525, 1.4f)]);
        var route = world.Path(500, 520, 0, 520, 520, 1.4f, new NavCosts { Jumps = true });
        var j = route.Points.ToList().FindIndex(p => p.Area == NavArea.Jump);
        Assert.True(j >= 0, string.Join("; ", route.Points));
        var drive = new DriveState(DriveStatus.Walking, "", route.Points[route.Points.Count - 1].At, "Плита", route.Points, j, 0) { Trip = 1 };

        var state = JObject.Parse(JsonConvert.SerializeObject(LiveNav.StateOf(new LiveNav.Now(_world.Snapshot(), null, drive))));

        Assert.Equal((int)NavArea.Jump, (int)state["path"]![j]![3]!);
        Assert.Equal(JTokenType.Null, state["link"]!.Type);
        // Дуга — от начала прыжка до места приземления, вершина выше плиты
        var arc = Assert.Single(state["arcs"]!).Select(v => (float)v).ToArray();
        Assert.Equal(j, (int)arc[0]);
        var (from, to) = (route.Points[j].At, route.Points[j + 1].At);
        Assert.Equal([from.X, from.Height, from.Y], arc.Skip(1).Take(3), new Close());
        Assert.Equal([to.X, to.Height, to.Y], arc.Skip(arc.Length - 3), new Close());
        Assert.True(arc.Where((_, k) => k % 3 == 2).Max() > 4, string.Join(", ", arc));

        // На переходе — его вид
        state = JObject.Parse(JsonConvert.SerializeObject(LiveNav.StateOf(new LiveNav.Now(_world.Snapshot(), null,
            drive with { Status = DriveStatus.Link, Reason = "прыжок" }))));
        Assert.Equal("прыжок", (string)state["link"]!);

        // Сетка: оба перехода, связался ли каждый
        var (polygons, obstacles) = world.Nav.Picture(480, 480, 560, 560).Result;
        var mesh = JObject.Parse(LiveNav.MeshJson(world.Nav.Grid, world.Nav.Stored, 520, 520, polygons, obstacles,
            world.Nav.Links(480, 480, 560, 560).Result));
        var links = mesh["links"]!.Select(l => l.Select(v => (float)v).ToArray()).ToList();
        Assert.Equal(2, links.Count);
        Assert.Contains(links, l => l[0] == (int)NavArea.Jump && l[1] == 1 && l[2] == 1);
        Assert.Contains(links, l => l[0] == (int)NavArea.Jump && l[1] == 1 && l[2] == 0);
    }

    [Fact]
    public void DescentIsRunThenFallAndPageCarriesArcs()
    {
        var (top, down) = (new Position(10, 5, 0), new Position(14, 0, 0));
        Assert.Equal([10f, 5, 0, 14, 5, 0, 14, 0, 0], NavScene.Arc(NavLinkKind.Descent, top, down));

        var route = new NavRoute(NavRouteStatus.Found, "", [new NavPoint(top, NavArea.Descent, 5), new NavPoint(down, NavArea.Ground, 0)]);
        var page = NavScene.Page(new FakeMap((_, _) => 0), 0, -10, 20, 10, [], [], route, top, down, "спуск",
            [new NavLinkState(new NavLink(NavLinkKind.Descent, 10, 5, 0, 14, 0, 0, 0.5f), true, false)]);
        Assert.Contains("\"arcs\":[[0,10,5,0,14,5,0,14,0,0]]", page);
        Assert.Contains("\"links\":[[5,1,0,10,5,0,14,5,0,14,0,0]]", page);
    }

    // Координаты JSON округлены до сотых
    private sealed class Close : IEqualityComparer<float>
    {
        public bool Equals(float a, float b) => Math.Abs(a - b) <= 0.01f;

        public int GetHashCode(float v) => 0;
    }

    [Fact]
    public void ServerAnswersPageStateSceneAndMesh()
    {
        var map = new FakeMap((_, _) => 0);
        var grid = new NavGrid(map.Width, map.Height, new NavSettings());
        using var nav = new NavMap(grid, (_, _) => null, new Land((_, _) => 0, []));
        var drive = Walking(1, new Position(0, 0, 0), new Position(10, 0, 0));
        using var live = new LiveNav(map, nav, () => new LiveNav.Now(_world.Snapshot(), "бот", drive));
        using var web = new WebClient { Encoding = Encoding.UTF8 };

        Assert.Contains("Как видит бот", web.DownloadString(live.Url));
        Assert.Equal(1, (int)JObject.Parse(web.DownloadString(live.Url + "state"))["next"]!);
        Assert.NotNull(JObject.Parse(web.DownloadString(live.Url + "scene?x=0&y=0"))["ground"]);
        Assert.Contains("сетка готова 0 из 16", (string)JObject.Parse(web.DownloadString(live.Url + "mesh?x=10&y=10"))["info"]!);
        Assert.Throws<WebException>(() => web.DownloadString(live.Url + "mesh"));
    }
}
