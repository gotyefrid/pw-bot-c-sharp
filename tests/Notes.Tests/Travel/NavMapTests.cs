using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Notes.Core.GameFiles;
using Notes.Core.Travel;
using Notes.Core.World;
using Xunit;

namespace Notes.Tests.Travel;

/// <summary>
/// Место из тел для сетки вокруг перса: рельеф, вода и тела — одни и те же у строителя (<see cref="FakeMap"/>) и Местности; куски
/// строятся только в прямоугольнике, остальные части квадратов — «нет в складе». Переходы — заданные руками, в части их начала.
/// Оси точек: x — восток, y — север, h — высота.
/// </summary>
internal sealed class NavWorld : IDisposable
{
    private static readonly NavSettings Settings = new() { PartSize = 64 };

    // Части, которых «ещё нет в складе» (строитель не дошёл)
    private readonly ConcurrentDictionary<(int Quad, int Part), bool> _hidden = new();

    public NavWorld((float MinX, float MinY, float MaxX, float MaxY) area, Func<float, float, float> ground, SceneWater? water = null,
        NavMapOptions? options = null, IReadOnlyList<NavLink>? links = null, params ConvexBrush[] bodies)
        : this(area, new FakeMap(ground, water is null ? null : new Func<float, float, float?>(water.SurfaceAt), bodies),
            new Land((x, y) => ground(x, y), bodies, water), options, links)
    {
    }

    /// <summary>Место из файлов клиента (или другой карты) и её Местность.</summary>
    public NavWorld((float MinX, float MinY, float MaxX, float MaxY) area, IMapGeometry map, Land land, NavMapOptions? options = null,
        IReadOnlyList<NavLink>? links = null)
    {
        (Map, Land) = (map, land);
        var builder = new NavTileBuilder(Map, Settings);
        var grid = builder.Grid;
        var tiles = grid.TilesIn(Snap(area.MinX, grid.OriginX, false), Snap(area.MinY, grid.OriginY, false),
            Snap(area.MaxX, grid.OriginX, true), Snap(area.MaxY, grid.OriginY, true)).ToList();
        var built = new NavTile[tiles.Count];
        Parallel.For(0, tiles.Count, i => built[i] = builder.BuildTile(tiles[i].X, tiles[i].Y));
        Assert.All(built, t => Assert.Null(t.Error));
        var parts = new ConcurrentDictionary<(int, int), NavPart>();
        foreach (var group in built.GroupBy(t => Where(grid, t)))
            parts[group.Key] = new NavPart(group.Key.Quad, group.Key.Part, group.ToList(),
                (links ?? []).Where(l => Where(grid, l.FromX, l.FromY) == group.Key).ToList());
        Nav = new NavMap(grid, (quad, part) => !_hidden.ContainsKey((quad, part)) && parts.TryGetValue((quad, part), out var p) ? p : null,
            Land, options);
    }

    /// <summary>Часть у точки «ещё не в складе» (<paramref name="hidden"/>) или уже построена.</summary>
    public void Hide(float x, float y, bool hidden = true)
    {
        var key = Where(Nav.Grid, x, y);
        if (hidden)
            _hidden[key] = true;
        else
            _hidden.TryRemove(key, out _);
    }

    public IMapGeometry Map { get; }
    public Land Land { get; }
    public NavMap Nav { get; }

    public void Dispose() => Nav.Dispose();

    /// <summary>Путь от (x1; y1; h1) к (x2; y2; h2), когда всё загружено и препятствия разложены.</summary>
    public NavRoute Path(float x1, float y1, float h1, float x2, float y2, float h2, NavCosts? costs = null)
    {
        var (from, to) = (new Position(x1, h1, y1), new Position(x2, h2, y2));
        Assert.True(Nav.Prepare(from, to).Wait(TimeSpan.FromSeconds(30)), "сетка не загрузилась за 30 с");
        var route = Nav.FindPath(from, to, costs).Result;
        Assert.True(route.HasPath || route.Status is not (NavRouteStatus.Found or NavRouteStatus.Nearest), route.Reason);
        return route;
    }

    public void Settle() => Assert.True(Nav.Settle().Wait(TimeSpan.FromSeconds(30)));

    // Квадрат и часть, где кусок
    private static (int Quad, int Part) Where(NavGrid grid, NavTile tile)
    {
        var (minX, minY, maxX, maxY) = grid.TileBounds(tile.X, tile.Y);
        return Where(grid, (minX + maxX) / 2, (minY + maxY) / 2);
    }

    private static (int Quad, int Part) Where(NavGrid grid, float x, float y)
    {
        var quad = grid.QuadAt(x, y)!.Value;
        return (quad, grid.PartAt(quad, x, y));
    }

    // Граница прямоугольника — на границу кусков (наружу)
    private static float Snap(float v, float origin, bool up)
    {
        var k = (v - origin) / Settings.TileSize;
        return origin + (float)(up ? Math.Ceiling(k) : Math.Floor(k)) * Settings.TileSize;
    }
}

public class NavMapTests
{
    [Fact]
    public void QuadsAroundAreOwnAndNeighboursNearEdges()
    {
        // Карта 4×4 квадрата по 1024 м от (-2048; -2048): точка посреди квадрата — только он, у угла — и три соседних
        var grid = new NavGrid(4096, 4096, new NavSettings());
        Assert.Equal([grid.QuadAt(-1536, -1536)!.Value], grid.QuadsAround(-1536, -1536, 200));
        var corner = grid.QuadsAround(-1100, -1100, 200).ToList();
        Assert.Equal(4, corner.Count);
        Assert.Contains(grid.QuadAt(-900, -900)!.Value, corner);
        // У края карты соседей за краем нет
        Assert.Single(grid.QuadsAround(-2040, -1536, 200));
    }

    // Место вдали от границ квадратов карты 2×2 (квадрат 2: x 0…1024, y 0…1024)
    private static readonly (float, float, float, float) Here = (480, 480, 560, 560);

    private static float Flat(float _, float __) => 0;

    // Расстояние по горизонтали от точки до ломаной пути
    private static float Clearance(NavRoute route, float x, float y)
    {
        var best = float.MaxValue;
        for (var i = 1; i < route.Points.Count; i++)
        {
            var (a, b) = (route.Points[i - 1].At, route.Points[i].At);
            float dx = b.X - a.X, dy = b.Y - a.Y;
            var t = Math.Max(0, Math.Min(1, ((x - a.X) * dx + (y - a.Y) * dy) / Math.Max(1e-6f, dx * dx + dy * dy)));
            float px = a.X + t * dx - x, py = a.Y + t * dy - y;
            best = Math.Min(best, (float)Math.Sqrt(px * px + py * py));
        }
        return best;
    }

    [Fact]
    public void StraightOnFlatAndAroundStone()
    {
        using var open = new NavWorld(Here, Flat);
        var straight = open.Path(500, 520, 0, 540, 520, 0);
        Assert.Equal(NavRouteStatus.Found, straight.Status);
        Assert.Equal(2, straight.Points.Count);
        Assert.InRange(straight.Length, 39.9f, 40.1f);
        Assert.InRange(straight.Seconds, 40 / 5.1f - 0.1f, 40 / 5.1f + 0.1f);

        using var stone = new NavWorld(Here, Flat, bodies: [Bricks.Box(518, 518, -1, 522, 522, 3)]);
        var around = stone.Path(500, 520, 0, 540, 520, 0);
        Assert.Equal(NavRouteStatus.Found, around.Status);
        Assert.True(around.Points.Count > 2);
        // Камень 4×4: путь не ближе радиуса перса к его краю (угол — 2,83 м от центра)
        Assert.True(Clearance(around, 520, 520) > 2.5f, $"{Clearance(around, 520, 520)}");
        Assert.InRange(around.Length, 40, 44);
    }

    [Fact]
    public void RailingWithBevelsBlocksPath()
    {
        // Перила 1 м поперёк пути: скосы друг другу противоречат, но перс через перила не идёт — обход у конца (y 510 или 530)
        using var world = new NavWorld(Here, Flat, bodies: [Bricks.Railing(510, 530, 1)]);
        var route = world.Path(500, 520, 0, 540, 520, 0);
        Assert.Equal(NavRouteStatus.Found, route.Status);
        Assert.True(Clearance(route, 520, 520) > 9.5f, $"{Clearance(route, 520, 520)}");
    }

    [Fact]
    public void SolidPlateHasNoPocketInside()
    {
        // Сплошной помост 2,5 м на 20×20 с пандусом с востока (помост Старейшины, 1.4.6): тело — не только грани, внутри пола нет.
        // Столб на помосте: перс вплотную к нему — над ним помоста в сетке нет (край — в 0,6 м от столба); будь внутри помоста
        // пол земли (2,5 м над ним — проход), старт попал бы туда — «цель недостижима»
        var plate = Bricks.Box(510, 510, -1, 530, 530, 2.5f);
        var ramp = Bricks.Ramp(530, 516, -1, 545, 524, 2.5f, 0);
        var pillar = Bricks.Box(519, 519, 2.5f, 521, 521, 6);
        using var world = new NavWorld(Here, Flat, bodies: [plate, ramp, pillar]);

        var route = world.Path(521.3f, 520, 2.5f, 560, 520, 0);
        Assert.Equal(NavRouteStatus.Found, route.Status);
        Assert.All(route.Points.Where(p => p.At.X < 529), p => Assert.InRange(p.At.Height, 2.45f, 2.55f));
    }

    [Fact]
    public void RampLeadsOntoPlateAndPointsAreOnPlate()
    {
        // Плита 1,4 м x 515…525; пандус — с её восточного края вниз до x = 532
        var plate = Bricks.Box(515, 515, -1, 525, 525, 1.4f);
        var ramp = Bricks.Ramp(525, 517, -1, 532, 523, 1.4f, 0);
        using var world = new NavWorld(Here, Flat, bodies: [plate, ramp]);

        // С запада: обход плиты к пандусу; цель задана «с запасом вниз» — пол цели плита
        var route = world.Path(500, 520, 0, 520, 520, 0.8f);
        Assert.Equal(NavRouteStatus.Found, route.Status);
        Assert.Contains(route.Points, p => p.At.X > 524 && p.At.X < 533 && Math.Abs(p.At.Y - 520) < 3.1f);
        var last = route.Points[route.Points.Count - 1].At;
        Assert.InRange(last.Height, 1.35f, 1.45f);
        Assert.InRange(last.X, 519.9f, 520.1f);
        // Точки на плите — на её высоте по Местности
        Assert.All(route.Points.Where(p => p.At.X is > 515.5f and < 524.5f && p.At.Y is > 515.5f and < 524.5f),
            p => Assert.InRange(p.At.Height, 1.35f, 1.45f));

        // Обратно вниз — тоже по пандусу
        var back = world.Path(520, 520, 1.4f, 500, 520, 0);
        Assert.Equal(NavRouteStatus.Found, back.Status);
        Assert.Contains(back.Points, p => p.At.X > 524 && p.At.X < 533);
    }

    [Fact]
    public void BridgeOverRoad()
    {
        // Мост на 4 м вдоль x 510…540 (ширина 4 м), пандусы с обоих концов; дорога под ним — вдоль y
        var deck = Bricks.Box(510, 518, 3.7f, 540, 522, 4);
        var west = Bricks.Ramp(498, 518, -1, 510, 522, 0, 4);
        var east = Bricks.Ramp(540, 518, -1, 552, 522, 4, 0);
        using var world = new NavWorld(Here, Flat, bodies: [deck, west, east]);

        // Сбоку от моста — к пандусу, по нему наверх; цель на мосту — на его высоте
        var onBridge = world.Path(505, 505, 0, 525, 520, 4);
        Assert.Equal(NavRouteStatus.Found, onBridge.Status);
        Assert.InRange(onBridge.Points[onBridge.Points.Count - 1].At.Height, 3.95f, 4.05f);
        Assert.Contains(onBridge.Points, p => p.At.X is > 494 and < 511 && p.At.Y is > 517 and < 523);

        var under = world.Path(525, 500, 0, 525, 540, 0);
        Assert.Equal(NavRouteStatus.Found, under.Status);
        Assert.All(under.Points, p => Assert.InRange(p.At.Height, -0.05f, 0.05f));
        Assert.InRange(under.Length, 39.9f, 40.5f);
    }

    // Вода: прямоугольник клетками по 2 м, поверхность 0; как в игре, вода шире ямы — у берега мельче 0,1 м (суша)
    private static SceneWater Lake(float minX, float minY, float maxX, float maxY)
    {
        int columns = (int)((maxX - minX) / 2), rows = (int)((maxY - minY) / 2);
        return SceneWater.Of([new SceneWater.Area(1, minX, minY, 2, columns, rows, 0, Enumerable.Repeat((byte)1, columns * rows).ToArray())]);
    }

    // Яма глубиной 2 м в прямоугольнике, вокруг — ровно на 0
    private static Func<float, float, float> Pit(float minX, float minY, float maxX, float maxY)
        => (x, y) => x > minX && x < maxX && y > minY && y < maxY ? -2 : 0;

    [Fact]
    public void PondIsWalkedAroundWhenCloseAndCrossedWhenNot()
    {
        // Пруд 10×10 поперёк прямой: обход вбок короче, чем 10 м вплавь (×1,7)
        using var small = new NavWorld(Here, Pit(515, 515, 525, 525), Lake(510, 510, 530, 530));
        var around = small.Path(500, 520, 0, 540, 520, 0);
        Assert.True(around.Status == NavRouteStatus.Found, around.Reason);
        // Обход — к краю пруда (y 515) и дальше, по броду у берега (вода мельче 1,2 м — идём по дну, как по суше); край он задевает: цены —
        // по серединам рёбер многоугольников, неточно
        Assert.Contains(around.Points, p => Math.Abs(p.At.Y - 520) >= 4.5f);
        Assert.InRange(around.Length, 40, 45);

        // Река поперёк всего места: обхода нет — вплавь, и отрезок в воде помечен
        using var wide = new NavWorld(Here, Pit(514, 300, 526, 700), Lake(510, 300, 530, 700));
        var across = wide.Path(500, 520, 0, 540, 520, 0);
        Assert.True(across.Status == NavRouteStatus.Found, across.Reason);
        Assert.Contains(across.Points, p => p.Area == NavArea.Water);
        Assert.InRange(across.Length, 39.9f, 41);
        // Вплавь медленнее: около 12 м по 3 м/с
        Assert.True(across.Seconds > 28 / 5.1f + 12 / 3f - 0.5f, $"{across.Seconds}");

        // Плавает так же быстро, как бегает (баф): пруд на 40 м поперёк пути (обход заметно длиннее) — прямо, секунды — по его скоростям
        using var long_ = new NavWorld(Here, Pit(515, 500, 525, 540), Lake(510, 500, 530, 540));
        var fast = long_.Path(500, 520, 0, 540, 520, 0, new NavCosts().WithSpeeds(6, 6));
        Assert.True(fast.Status == NavRouteStatus.Found, fast.Reason);
        Assert.Contains(fast.Points, p => p.Area == NavArea.Water);
        Assert.InRange(fast.Seconds, fast.Length / 6 - 0.3f, fast.Length / 6 + 0.3f);
    }

    [Fact]
    public void FordIsCrossedOnFootAtLandPrice()
    {
        // Река поперёк всего места, но в 10 м полосой (y 516…526) дно — 1 м под водой (брод), в остальном — 3 м: обхода нет, а через брод
        // прямая — по дну пешком (не вплавь ×1,7), 40 м бегом
        using var world = new NavWorld(Here, (x, y) => x > 514 && x < 526 ? (y > 516 && y < 526 ? -1 : -3) : 0, Lake(510, 300, 530, 700));
        var route = world.Path(500, 520, 0, 540, 520, 0);

        Assert.True(route.Status == NavRouteStatus.Found, route.Reason);
        Assert.DoesNotContain(route.Points, p => p.Area == NavArea.Water);
        Assert.InRange(route.Length, 39.9f, 41);
        Assert.InRange(route.Seconds, route.Length / 5.1f - 0.5f, route.Length / 5.1f + 0.5f);
    }

    [Fact]
    public void PathKeepsOffWallWhereThereIsRoom()
    {
        // Камень на прямой: обход идёт за полосой у стен (коробка 0,5 + полоса 0,4 м от камня), а не впритирку
        using var world = new NavWorld(Here, Flat, bodies: [Bricks.Box(518, 518, -1, 522, 522, 3)]);
        var kept = world.Path(500, 520, 0, 540, 520, 0);
        Assert.Equal(NavRouteStatus.Found, kept.Status);
        Assert.True(Clearance(kept, 520, 520) > 2 + 0.5f + 0.4f - 0.05f, $"{Clearance(kept, 520, 520)}");
        Assert.DoesNotContain(kept.Points.Take(kept.Points.Count - 1), p => p.Area == NavArea.WallBand);
    }

    [Fact]
    public void NpcIsWalkedAroundAndForgottenWhenGone()
    {
        using var world = new NavWorld(Here, Flat);
        world.Nav.SetNpcs([new NavNpc(7, new Position(520, 0, 520), 0.4f, 1.8f)]);
        world.Settle();
        var around = world.Path(500, 520, 0, 540, 520, 0);
        Assert.Equal(NavRouteStatus.Found, around.Status);
        // Коробка NPC: радиус тела 0,4 + полуширина перса 0,5
        Assert.True(Clearance(around, 520, 520) > 0.85f, $"{Clearance(around, 520, 520)}");

        world.Nav.SetNpcs([]);
        world.Settle();
        Assert.Equal(2, world.Path(500, 520, 0, 540, 520, 0).Points.Count);
    }

    // Модель NPC загрузилась, пока шли: тело выросло с 0,4 до 1,1 м — коробка тоже (оставалась маленькой, и путь шёл сквозь край тела)
    [Fact]
    public void NpcBoxGrowsWhenItsModelLoads()
    {
        using var world = new NavWorld(Here, Flat);
        world.Nav.SetNpcs([new NavNpc(7, new Position(520, 0, 520), 0.4f, 1.7f)]);
        world.Settle();
        Assert.InRange(Clearance(world.Path(500, 520, 0, 540, 520, 0), 520, 520), 0.85f, 1.8f);

        world.Nav.SetNpcs([new NavNpc(7, new Position(520, 0, 520), 1.1f, 3.9f)]);
        world.Settle();
        var around = world.Path(500, 520, 0, 540, 520, 0);
        Assert.Equal(NavRouteStatus.Found, around.Status);
        Assert.True(Clearance(around, 520, 520) > 1.1f + 0.5f, $"{Clearance(around, 520, 520)}");
    }

    [Fact]
    public void RouteCostSeesNpcAndFloor()
    {
        // Мост на 4 м вдоль x 510…540 над дорогой вдоль y
        var deck = Bricks.Box(510, 518, 3.7f, 540, 522, 4);
        var west = Bricks.Ramp(498, 518, -1, 510, 522, 0, 4);
        var east = Bricks.Ramp(540, 518, -1, 552, 522, 4, 0);
        using var world = new NavWorld(Here, Flat, bodies: [deck, west, east]);
        world.Path(525, 490, 0, 525, 550, 0);
        Position P(float x, float y, float h = 0) => new(x, h, y);

        // По дороге под мостом — цена ≈ длине; к точке на мосту с дороги — непроходим (этаж конца)
        Assert.InRange(world.Nav.RouteCost(P(525, 490), [P(525, 550)]).Result ?? -1, 59.5f, 61);
        Assert.Null(world.Nav.RouteCost(P(525, 500), [P(525, 520, 4)]).Result);
        // NPC встал на дорогу — непроходим
        world.Nav.SetNpcs([new NavNpc(1, P(525, 530), 0.4f, 1.8f)]);
        world.Settle();
        Assert.Null(world.Nav.RouteCost(P(525, 490), [P(525, 550)]).Result);
        Assert.NotNull(world.Nav.RouteCost(P(525, 490), [P(530, 530), P(525, 550)]).Result);
    }

    // Крутой берег озера (1.3.6, −1239; 371): путь из воды на берег — последний метр к вершине у края сетки. Остаток пути от любого
    // места на нём проходим (луч вдоль края выходил клином за сетку — «старый перекрыт» раз в 0,5 с до самого берега)
    [Fact]
    public void RealClient136RestOfRouteUpSteepBankIsPassable()
    {
        var land = LandFloorsTests.RealLand("comeback136", "NOTES_COMEBACK136_DIR", out var files);
        using var world = new NavWorld((-1270, 360, -1230, 390), files, land);
        var route = world.Path(-1260, 382, 216, -1238.8f, 370.2f, 218.02f);
        Assert.True(route.Status == NavRouteStatus.Found, route.Reason);
        var points = route.Points.Select(p => p.At).ToList();
        for (var s = 0; s < points.Count - 1; s++)
            for (var t = 0f; t < 1; t += 0.1f)
            {
                var (a, b) = (points[s], points[s + 1]);
                // Перс — на полу (в воде — на поверхности: водитель ставит его так для сетки)
                float x = a.X + (b.X - a.X) * t, y = a.Y + (b.Y - a.Y) * t, h = a.Height + (b.Height - a.Height) * t;
                var at = new Position(x, land.FloorNear(x, y, h)?.Height ?? h, y);
                Assert.True(world.Nav.RouteCost(at, points.Skip(s + 1).ToList()).Result is not null, $"отрезок {s}, {t:0.0}: {at}");
            }
    }

    [Fact]
    public void GoalAtNpcOnPlateEndsAtItsEdgeOnPlate()
    {
        // Цель — сам NPC на плите (к нему говорить): путь — до края его столба на плите, а не на земле под плитой
        var plate = Bricks.Box(510, 510, -1, 530, 530, 1.4f);
        var ramp = Bricks.Ramp(530, 517, -1, 537, 523, 1.4f, 0);
        using var world = new NavWorld(Here, Flat, bodies: [plate, ramp]);
        world.Nav.SetNpcs([new NavNpc(1, new Position(520, 1.4f, 520), 0.5f, 2)]);
        var route = world.Path(545, 520, 0, 520, 520, 1.4f);
        Assert.Equal(NavRouteStatus.Nearest, route.Status);
        var last = route.Points[route.Points.Count - 1].At;
        Assert.InRange(last.Height, 1.35f, 1.45f);
        Assert.InRange(Math.Sqrt((last.X - 520) * (last.X - 520) + (last.Y - 520) * (last.Y - 520)), 0.95, 1.7);
    }

    [Fact]
    public void AggroIsWalkedAroundWhenThereIsRoom()
    {
        using var world = new NavWorld(Here, Flat);
        world.Nav.SetMobs([new NavMob(3, new Position(520, 0, 520), 6)], 1);
        world.Settle();
        var route = world.Path(500, 520, 0, 540, 520, 0);
        Assert.Equal(NavRouteStatus.Found, route.Status);
        Assert.DoesNotContain(route.Points, p => p.Area == NavArea.Aggro);
        Assert.True(Clearance(route, 520, 520) > 6.5f, $"{Clearance(route, 520, 520)}");
    }

    // Расстояние по горизонтали от точки до центра шара (520; 520)
    private static float FromMob(NavPoint p) => (float)Math.Sqrt((p.At.X - 520) * (p.At.X - 520) + (p.At.Y - 520) * (p.At.Y - 520));

    // Путь стягивается по вершинам многоугольника агра и идёт по его ребру: цена пути не должна скакать на сотни (вход в агр), а
    // остаток по тем же точкам и от места рядом с линией — стоить столько же
    [Fact]
    public void RouteAlongAggroEdgeCostsAboutItsLength()
    {
        using var world = new NavWorld(Here, Flat);
        // Шар: агр 6 + запас 1 = 7 м; путь прямо через него — обходим по краю
        world.Nav.SetMobs([new NavMob(3, new Position(520, 0, 520), 6)], 1);
        world.Settle();
        var route = world.Path(520, 490, 0, 520, 550, 0);
        Assert.Equal(NavRouteStatus.Found, route.Status);
        Assert.InRange(route.Length, 60, 65);
        Assert.True(route.Cost < route.Length * 1.5f, $"цена {route.Cost} при длине {route.Length}");
        Assert.DoesNotContain(route.Points, p => p.Area == NavArea.Aggro);
        Assert.True(Clearance(route, 520, 520) >= 7, $"{Clearance(route, 520, 520)}");
        // Точка пути у шара — на 0,3 м наружу от радиуса, а не на самом ребре
        Assert.Contains(route.Points, p => Math.Abs(FromMob(p) - 7.3f) < 0.01f);

        var points = route.Points.ToList();
        var rest = world.Nav.RouteCost(points[0].At, points).Result;
        Assert.NotNull(rest);
        Assert.InRange(rest.Value, route.Cost * 0.99f, route.Cost * 1.01f);
        // Перс сошёл с линии на 0,2 м — цена остатка не прыгает
        var aside = new Position(points[0].At.X + 0.2f, points[0].At.Height, points[0].At.Y);
        var shifted = world.Nav.RouteCost(aside, points).Result;
        Assert.NotNull(shifted);
        Assert.True(Math.Abs(shifted.Value - route.Cost) < 5, $"цена {route.Cost}, со сдвигом на 0,2 м {shifted}");
    }

    // Между скалой и шаром щель уже запаса: сдвиг вывел бы точку из сетки — точка остаётся, путь проходим
    [Fact]
    public void AggroEdgePointIsNotPaddedOutOfMesh()
    {
        using var world = new NavWorld(Here, Flat, bodies:
            [Bricks.Box(528, 470, -1, 600, 570, 10), Bricks.Box(300, 470, -1, 513, 570, 10)]);
        world.Nav.SetMobs([new NavMob(3, new Position(520, 0, 520), 6)], 1);
        world.Settle();
        var route = world.Path(520, 490, 0, 520, 550, 0);
        Assert.Equal(NavRouteStatus.Found, route.Status);
        // Проход один — сквозь агр; его точки внутри шара остаются там
        Assert.Contains(route.Points, p => p.Area == NavArea.Aggro);
        Assert.Contains(route.Points, p => FromMob(p) < 7);
        var points = route.Points.ToList();
        var cost = world.Nav.RouteCost(points[0].At, points).Result;
        Assert.NotNull(cost);
        Assert.InRange(cost.Value, route.Cost * 0.99f, route.Cost * 1.01f);
    }

    [Fact]
    public void SearchRightAfterSetMobsSeesNewAggro()
    {
        // Фоновая перестройка — по куску за порцию: поиск, спрошенный сразу после SetMobs, всё равно видит новый цилиндр
        using var world = new NavWorld(Here, Flat, options: new NavMapOptions { SliceMs = 1 });
        world.Path(500, 520, 0, 540, 520, 0);
        world.Nav.SetMobs([new NavMob(3, new Position(512, 0, 512), 8)], 1);
        var route = world.Nav.FindPath(new Position(495, 0, 512), new Position(530, 0, 512)).Result;
        Assert.Equal(NavRouteStatus.Found, route.Status);
        Assert.True(Clearance(route, 512, 512) > 8.5f, $"{Clearance(route, 512, 512)}");
    }

    [Fact]
    public void UnavoidableAggroIsCrossed()
    {
        // Проход 8 м между скалами (скалы шире всего места), моб посреди прохода
        using var world = new NavWorld((460, 490, 580, 550), Flat, bodies:
        [
            Bricks.Box(300, 524, -1, 700, 600, 10), Bricks.Box(300, 400, -1, 700, 516, 10),
        ]);
        world.Nav.SetMobs([new NavMob(3, new Position(520, 0, 520), 8)], 0);
        world.Settle();
        var route = world.Path(470, 520, 0, 570, 520, 0);
        Assert.Equal(NavRouteStatus.Found, route.Status);
        Assert.Contains(route.Points, p => p.Area == NavArea.Aggro);
        Assert.InRange(route.Length, 99.9f, 101);
    }

    [Fact]
    public void RepeatedSearchesWithDifferentLengthsDoNotLeakIntoEachOther()
    {
        // Коридор и прямой путь — одни массивы на все поиски: короткий путь после длинного не тянет его хвост, длинный снова — тот же
        using var world = new NavWorld(Here, Flat, bodies: [Bricks.Box(518, 500, -1, 522, 540, 3), Bricks.Box(530, 495, -1, 534, 525, 3)]);
        var long1 = world.Path(500, 520, 0, 545, 520, 0);
        var shortRoute = world.Path(500, 520, 0, 510, 520, 0);
        var long2 = world.Path(500, 520, 0, 545, 520, 0);
        Assert.True(long1.Points.Count > 3, $"{long1.Points.Count}");
        Assert.Equal(2, shortRoute.Points.Count);
        Assert.Equal(long1.Points.Select(p => p.At), long2.Points.Select(p => p.At));
        Assert.Equal(long1.Length, long2.Length);
    }

    [Fact]
    public void UnreachableGoalGivesNearestPlace()
    {
        // Плита 1,4 м без пандуса: на неё шагом не попасть — путь до ближайшего места внизу
        using var world = new NavWorld(Here, Flat, bodies: [Bricks.Box(515, 515, -1, 525, 525, 1.4f)]);
        var route = world.Path(500, 520, 0, 520, 520, 1.4f);
        Assert.Equal(NavRouteStatus.Nearest, route.Status);
        Assert.True(route.HasPath);
        // Конец — внизу, у края плиты
        var last = route.Points[route.Points.Count - 1].At;
        Assert.InRange(last.Height, -0.05f, 0.05f);
        Assert.InRange(Math.Max(Math.Abs(last.X - 520), Math.Abs(last.Y - 520)), 5, 7.5f);
    }

    [Fact]
    public void NearestPlaceIsOnGoalFloorNotUnderIt()
    {
        // Настил 3 м на сваях (под ним ходят) с пандусом с запада, на нём закрытый павильон 6 × 6 м: цель внутри. Ближайшее по прямой с
        // высотой — земля под павильоном (3 м), но она под полом цели — место у стены павильона на настиле (≈ 4 м)
        using var world = new NavWorld(Here, Flat, bodies:
        [
            Bricks.Box(505, 505, 2.7f, 535, 535, 3), Bricks.Ramp(493, 515, -1, 505, 525, 0, 3),
            Bricks.Box(516, 516, 3, 524, 517, 6), Bricks.Box(516, 523, 3, 524, 524, 6),
            Bricks.Box(516, 517, 3, 517, 523, 6), Bricks.Box(523, 517, 3, 524, 523, 6),
        ]);
        foreach (var (x, h) in new[] { (485f, 0f), (510f, 3f) })
        {
            var route = world.Path(x, 520, h, 520, 520, 3);
            Assert.Equal(NavRouteStatus.Nearest, route.Status);
            var last = route.Points[route.Points.Count - 1].At;
            Assert.InRange(last.Height, 2.95f, 3.05f);
            Assert.InRange(Math.Sqrt((last.X - 520) * (last.X - 520) + (last.Y - 520) * (last.Y - 520)), 3.5, 6);
        }
    }

    [Fact]
    public void GoalHighAboveWithNoPlaceOnItsFloorEndsAtFoot()
    {
        // Камень 2,5 м без пандуса и без переходов: на его этаже места нет — запасное место, ближайшее по прямой с высотой: у подножия
        using var world = new NavWorld(Here, Flat, bodies: [Bricks.Box(517, 517, -1, 523, 523, 2.5f)]);
        var route = world.Path(500, 520, 0, 520, 520, 2.5f);
        Assert.Equal(NavRouteStatus.Nearest, route.Status);
        var last = route.Points[route.Points.Count - 1].At;
        Assert.InRange(last.Height, -0.05f, 0.05f);
        Assert.InRange(Math.Max(Math.Abs(last.X - 520), Math.Abs(last.Y - 520)), 3, 5);
    }

    // Переход руками: вид, откуда → куда (x, y, h), радиус 0,5
    private static NavLink Link(NavLinkKind kind, float x1, float y1, float h1, float x2, float y2, float h2)
        => new(kind, x1, h1, y1, x2, h2, y2, 0.5f);

    private static readonly NavCosts WithJumps = new() { Jumps = true };

    private static int IndexOf(NavRoute route, NavArea area) => route.Points.ToList().FindIndex(p => p.Area == area);

    [Fact]
    public void PlateWithoutRampIsJumpedOntoAndDescendedFrom()
    {
        // Плита 1,4 м без пандуса x 515…525: прыжок на неё с запада (начало — в соседнем куске), спуск с неё на восток
        using var world = new NavWorld(Here, Flat,
            links: [Link(NavLinkKind.Jump, 511, 520, 0, 517, 520, 1.4f), Link(NavLinkKind.Descent, 523.5f, 520, 1.4f, 528, 520, 0)],
            bodies: [Bricks.Box(515, 515, -1, 525, 525, 1.4f)]);

        // Прыжки выключены (по умолчанию): на плиту — только до ближайшего места
        Assert.Equal(NavRouteStatus.Nearest, world.Path(500, 520, 0, 520, 520, 1.4f).Status);

        // С плиты — спуском: начало на плите, следующая точка — место приземления
        var down = world.Path(520, 520, 1.4f, 540, 520, 0);
        Assert.Equal(NavRouteStatus.Found, down.Status);
        var d = IndexOf(down, NavArea.Descent);
        Assert.True(d >= 0, string.Join("; ", down.Points));
        Assert.InRange(down.Points[d].At.Height, 1.35f, 1.45f);
        Assert.InRange(down.Points[d + 1].At.X, 527.5f, 528.5f);
        Assert.InRange(down.Points[d + 1].At.Height, -0.05f, 0.05f);
        // Спуски выключены — как раньше: вниз пути нет
        Assert.Equal(NavRouteStatus.Nearest, world.Path(520, 520, 1.4f, 540, 520, 0, new NavCosts { Descents = false }).Status);

        // Прыжки включены: на плиту — прыжком; время — по дуге (дольше бега по той же длине)
        var up = world.Path(500, 520, 0, 520, 520, 1.4f, WithJumps);
        Assert.Equal(NavRouteStatus.Found, up.Status);
        var j = IndexOf(up, NavArea.Jump);
        Assert.True(j >= 0, string.Join("; ", up.Points));
        Assert.InRange(up.Points[j].At.X, 510.5f, 511.5f);
        Assert.InRange(up.Points[j + 1].At.X, 516.5f, 517.5f);
        Assert.InRange(up.Points[j + 1].At.Height, 1.35f, 1.45f);
        Assert.True(up.Seconds > up.Length / NavCosts.RunSpeed + 0.5f, $"{up.Seconds} с на {up.Length} м");

        // Остаток пути через переход — проходим, цена — как у поиска; прыжки выключены — непроходим
        var rest = up.Points.Skip(1).ToList();
        Assert.InRange(world.Nav.RouteCost(up.Points[0].At, rest, WithJumps).Result ?? -1, up.Cost - 0.5f, up.Cost + 0.5f);
        Assert.Null(world.Nav.RouteCost(up.Points[0].At, rest).Result);

        // NPC в кусках начала и конца прыжка — куски перестроены, переход жив
        world.Nav.SetNpcs([new NavNpc(1, new Position(500, 0, 530), 0.4f, 1.8f), new NavNpc(2, new Position(517, 1.4f, 524), 0.4f, 1.8f)]);
        world.Settle();
        Assert.True(IndexOf(world.Path(500, 520, 0, 520, 520, 1.4f, WithJumps), NavArea.Jump) >= 0);
    }

    [Fact]
    public void DescentJumpIsChosenForGoalAheadAndVerticalForGoalAtFoot()
    {
        // Плита 3 м, x 500…525 (цель дальше 17 м — «прыжок прямо к цели» не берётся): с её края — и отвесный спуск (на 3,5 м от края), и
        // спуск прыжком (на 12 м, как дуга с высоты 3 м)
        using var world = new NavWorld(Here, Flat,
            links: [Link(NavLinkKind.Descent, 523.5f, 520, 3, 527, 520, 0), Link(NavLinkKind.DescentJump, 521, 520, 3, 533, 520, 0)],
            bodies: [Bricks.Box(500, 515, -1, 525, 525, 3)]);

        // Цель в 20 м за краем: быстрее прыжком (ход вперёд не гасится)
        var ahead = world.Path(505, 520, 3, 545, 520, 0, WithJumps);
        Assert.Equal(NavRouteStatus.Found, ahead.Status);
        var j = IndexOf(ahead, NavArea.DescentJump);
        Assert.True(j >= 0, string.Join("; ", ahead.Points));
        Assert.InRange(ahead.Points[j + 1].At.X, 532.5f, 533.5f);
        Assert.InRange(ahead.Points[j + 1].At.Height, -0.05f, 0.05f);
        Assert.DoesNotContain(ahead.Points, p => p.Area == NavArea.Descent);

        // «Прыгать» выключено — спуск прыжком недоступен, идёт отвесным
        var noJumps = world.Path(505, 520, 3, 545, 520, 0);
        Assert.Equal(NavRouteStatus.Found, noJumps.Status);
        Assert.True(IndexOf(noJumps, NavArea.Descent) >= 0, string.Join("; ", noJumps.Points));
        Assert.DoesNotContain(noJumps.Points, p => p.Area == NavArea.DescentJump);

        // Цель у подножия: отвесный и с «Прыгать» (прыжок пролетел бы дальше цели)
        var foot = world.Path(505, 520, 3, 528.5f, 520, 0, WithJumps);
        Assert.Equal(NavRouteStatus.Found, foot.Status);
        Assert.True(IndexOf(foot, NavArea.Descent) >= 0, string.Join("; ", foot.Points));
        Assert.DoesNotContain(foot.Points, p => p.Area == NavArea.DescentJump);
    }

    [Fact]
    public void BannedLinkIsNotUsedUntilBanExpires()
    {
        // Спуск с плиты: после запрета этого перехода (промах водителя) путь вниз не идёт через него, цена остатка — «непроходим»;
        // срок вышел — переход снова годен. Запрет в сетке, а не в походе: тот же вопрос от нового похода получает тот же ответ
        using var world = new NavWorld(Here, Flat, links: [Link(NavLinkKind.Descent, 523.5f, 520, 1.4f, 528, 520, 0)],
            bodies: [Bricks.Box(515, 515, -1, 525, 525, 1.4f)]);
        var down = world.Path(520, 520, 1.4f, 540, 520, 0);
        Assert.Equal(NavRouteStatus.Found, down.Status);
        var d = IndexOf(down, NavArea.Descent);
        Assert.True(d >= 0, string.Join("; ", down.Points));

        world.Nav.BanLink(down.Points[d].At, down.Points[d + 1].At, TimeSpan.FromSeconds(1.5)).Wait();
        Assert.Equal(NavRouteStatus.Nearest, world.Path(520, 520, 1.4f, 540, 520, 0).Status);
        Assert.Null(world.Nav.RouteCost(down.Points[0].At, down.Points.Skip(1).ToList()).Result);

        System.Threading.Thread.Sleep(1700);
        Assert.Equal(NavRouteStatus.Found, world.Path(520, 520, 1.4f, 540, 520, 0).Status);
    }

    [Fact]
    public void RouteStartingAtLinkHasKindOnFirstPoint()
    {
        // Водитель читает переход так: вид перехода — у точки начала, следующая — место приземления. Перс стоит у самого начала
        // прыжка — это первая точка пути; вид только у неё, у приземления — вид пола плиты. Цель дальше 16 м: без прыжка прямо к ней
        using var world = new NavWorld(Here, Flat, links: [Link(NavLinkKind.Jump, 511, 520, 0, 517, 520, 1.4f)],
            bodies: [Bricks.Box(515, 515, -1, 535, 525, 1.4f)]);
        var at = world.Path(511, 520, 0, 530, 520, 1.4f, WithJumps);
        Assert.Equal(NavRouteStatus.Found, at.Status);
        Assert.True(at.Points[0].Area == NavArea.Jump, string.Join("; ", at.Points));
        Assert.InRange(at.Points[1].At.X, 516.5f, 517.5f);
        Assert.InRange(at.Points[1].At.Height, 1.35f, 1.45f);
        Assert.Single(at.Points, p => NavLink.KindOf(p.Area) is not null);
        // Остаток пути водителя от этого места (все точки пути, первая — начало прыжка) — проходим
        Assert.NotNull(world.Nav.RouteCost(new Position(511, 0, 520), at.Points, WithJumps).Result);

        // В метре до начала: первая точка — перс, вторая — начало прыжка
        var before = world.Path(510, 520, 0, 530, 520, 1.4f, WithJumps);
        Assert.Equal(NavRouteStatus.Found, before.Status);
        Assert.Null(NavLink.KindOf(before.Points[0].Area));
        Assert.Equal(NavArea.Jump, before.Points[1].Area);
        Assert.InRange(before.Points[1].At.X, 510.5f, 511.5f);
        Assert.InRange(before.Points[2].At.X, 516.5f, 517.5f);
        Assert.Single(before.Points, p => NavLink.KindOf(p.Area) is not null);
    }

    [Fact]
    public void RampNearbyIsTakenAndFarRampIsJumped()
    {
        // Длинная плита 1,4 м x 515…525, y 480…560; пандус — с её восточного края у северного конца; прыжок на неё — с запада у y = 500
        using var world = new NavWorld((480, 470, 560, 580), Flat, links: [Link(NavLinkKind.Jump, 511, 500, 0, 517, 500, 1.4f)],
            bodies: [Bricks.Box(515, 480, -1, 525, 560, 1.4f), Bricks.Ramp(525, 552, -1, 532, 558, 1.4f, 0)]);

        // У северного конца пандус ближе прыжка (цель дальше 16 м: без прыжка прямо к ней)
        var near = world.Path(500, 552, 0, 520, 552, 1.4f, WithJumps);
        Assert.Equal(NavRouteStatus.Found, near.Status);
        Assert.True(IndexOf(near, NavArea.Jump) < 0, string.Join("; ", near.Points));
        Assert.Contains(near.Points, p => p.At.X > 524);

        // В 50 м от пандуса — прыжок
        var far = world.Path(500, 500, 0, 520, 500, 1.4f, WithJumps);
        Assert.Equal(NavRouteStatus.Found, far.Status);
        Assert.True(IndexOf(far, NavArea.Jump) >= 0, string.Join("; ", far.Points));
        Assert.InRange(far.Length, 20, 30);
    }

    [Fact]
    public void LinkToPartLoadedLaterIsConnected()
    {
        // Прыжок с земли (часть x 448…512) на плиту (часть x 512…576): часть плиты появляется в складе позже
        var options = new NavMapOptions { RecheckMissing = TimeSpan.Zero };
        using var world = new NavWorld(Here, Flat, options: options, links: [Link(NavLinkKind.Jump, 511, 520, 0, 517, 520, 1.4f)],
            bodies: [Bricks.Box(515, 515, -1, 525, 525, 1.4f)]);
        world.Hide(520, 520);
        Assert.Equal(NavRouteStatus.Found, world.Path(500, 520, 0, 505, 520, 0, WithJumps).Status);
        var alone = Assert.Single(world.Nav.Links(500, 500, 540, 540).Result);
        Assert.True(alone.Start);
        Assert.False(alone.End);

        world.Hide(520, 520, false);
        var up = world.Path(500, 520, 0, 520, 520, 1.4f, WithJumps);
        Assert.Equal(NavRouteStatus.Found, up.Status);
        Assert.True(IndexOf(up, NavArea.Jump) >= 0, string.Join("; ", up.Points));
        var linked = Assert.Single(world.Nav.Links(500, 500, 540, 540).Result);
        Assert.True(linked.Start && linked.End);
    }

    [Fact]
    public void ManyLinksIntoNeighbourTileAllLoadAndConnect()
    {
        // 60 переходов у края куска (стык x = 512) с концом в соседнем куске: ссылка на конец — из куска начала, Detour места под неё
        // не держал — пул ссылок куска кончался, кусок не загружался (город 1.3.6)
        var links = Enumerable.Range(0, 60).Select(i => Link(NavLinkKind.Descent, 511, 484.5f + i, 0, 513.5f, 484.5f + i, 0)).ToList();
        using var world = new NavWorld(Here, Flat, links: links);
        Assert.Equal(NavRouteStatus.Found, world.Path(500, 520, 0, 540, 520, 0).Status);
        var states = world.Nav.Links(500, 480, 512, 560).Result;
        Assert.Equal(60, states.Count);
        Assert.All(states, s => Assert.True(s.Start && s.End, $"{s}"));
    }

    [Fact]
    public void LinkEndOnBridgeHoldsToBridgeNotRoad()
    {
        // Мост на 4 м вдоль x 510…540 над дорогой; прыжок с дороги южнее моста на мост. Высота конца — на 1,2 м ниже моста (сетка без
        // detail-mesh врёт до 1,25 м): с допуском 1,5 м конец находит мост, а дорога под ним (2,8 м ниже) — вне допуска
        var deck = Bricks.Box(510, 518, 3.7f, 540, 522, 4);
        var west = Bricks.Ramp(498, 518, -1, 510, 522, 0, 4);
        var east = Bricks.Ramp(540, 518, -1, 552, 522, 4, 0);
        using var world = new NavWorld(Here, Flat, links: [Link(NavLinkKind.Jump, 525, 513, 0, 525, 520, 2.8f)], bodies: [deck, west, east]);

        var up = world.Path(525, 505, 0, 525, 520, 4, WithJumps);
        Assert.Equal(NavRouteStatus.Found, up.Status);
        var j = IndexOf(up, NavArea.Jump);
        Assert.True(j >= 0, string.Join("; ", up.Points));
        Assert.InRange(up.Points[j + 1].At.Height, 3.95f, 4.05f);
        Assert.NotNull(world.Nav.RouteCost(up.Points[0].At, up.Points.Skip(1).ToList(), WithJumps).Result);
        var link = Assert.Single(world.Nav.Links(500, 500, 540, 540).Result);
        Assert.True(link.Start && link.End);
    }

    [Fact]
    public void GoalWithin16MetresIsJumpedToDirectly()
    {
        // Плита 1,4 м без пандуса и без переходов в складе: цель на ней в 8 м — прыжок прямо к ней, путь из двух точек
        using var world = new NavWorld(Here, Flat, bodies: [Bricks.Box(515, 515, -1, 525, 525, 1.4f)]);
        var near = world.Path(510, 520, 0, 518, 520, 1.4f, WithJumps);
        Assert.Equal(NavRouteStatus.Found, near.Status);
        Assert.Equal(2, near.Points.Count);
        Assert.Equal(NavArea.Jump, near.Points[0].Area);
        Assert.InRange(near.Points[1].At.X, 517.9f, 518.1f);
        Assert.InRange(near.Points[1].At.Height, 1.35f, 1.45f);
        Assert.True(near.Seconds > 1.5f, $"{near.Seconds} с");
        // Прыжки выключены — до ближайшего места
        Assert.Equal(NavRouteStatus.Nearest, world.Path(510, 520, 0, 518, 520, 1.4f).Status);
        // Дальше 16 м — прыжка прямо к цели нет: без переходов склада — до ближайшего места
        Assert.Equal(NavRouteStatus.Nearest, world.Path(500, 520, 0, 518, 520, 1.4f, WithJumps).Status);
    }

    [Fact]
    public void GoalFartherThan16MetresUsesStoredLinksOnly()
    {
        // Цель в 18 м на плите: прыжок прямо к ней не пробуется — путь через переход склада (с места в 11 м от неё)
        using var world = new NavWorld(Here, Flat, links: [Link(NavLinkKind.Jump, 511, 520, 0, 517, 520, 1.4f)],
            bodies: [Bricks.Box(515, 515, -1, 525, 525, 1.4f)]);
        var far = world.Path(500, 520, 0, 518, 520, 1.4f, WithJumps);
        Assert.Equal(NavRouteStatus.Found, far.Status);
        Assert.Null(NavLink.KindOf(far.Points[0].Area));
        var j = IndexOf(far, NavArea.Jump);
        Assert.True(j > 0, string.Join("; ", far.Points));
        Assert.InRange(far.Points[j].At.X, 510.5f, 511.5f);
    }

    [Fact]
    public void ClosedPavilionAnswersNearestInTime()
    {
        // Павильон без входа (стены 4 м вокруг x, y 512…528), рядом плита с прыжком на неё: цель внутри — «до ближайшего места»
        // в пределе времени, а не перебор до предела
        using var world = new NavWorld(Here, Flat, links: [Link(NavLinkKind.Jump, 531, 540, 0, 537, 540, 1.4f)], bodies:
        [
            Bricks.Box(512, 512, -1, 528, 513, 4), Bricks.Box(512, 527, -1, 528, 528, 4),
            Bricks.Box(512, 513, -1, 513, 527, 4), Bricks.Box(527, 513, -1, 528, 527, 4),
            Bricks.Box(535, 535, -1, 545, 545, 1.4f),
        ]);
        var route = world.Path(500, 520, 0, 520, 520, 0, WithJumps);
        Assert.Equal(NavRouteStatus.Nearest, route.Status);
        Assert.True(route.SearchTime < WithJumps.MaxTime, $"{route.SearchTime.TotalMilliseconds} мс");
    }

    [Fact]
    public void SearchLimitAnswersTooLong()
    {
        using var world = new NavWorld(Here, Flat, bodies: [Bricks.Box(518, 518, -1, 522, 522, 3)]);
        var route = world.Path(500, 520, 0, 540, 520, 0, new NavCosts { MaxTime = TimeSpan.Zero });
        Assert.Equal(NavRouteStatus.TooLong, route.Status);
    }

    [Fact]
    public void PathCrossesQuadSeam()
    {
        // Граница квадратов 1 и 2 — x = 0; камень на самой границе
        using var world = new NavWorld((-40, 480, 40, 560), Flat, bodies: [Bricks.Box(-2, 518, -1, 2, 522, 3)]);
        var route = world.Path(-20, 520, 0, 20, 520, 0);
        Assert.Equal(NavRouteStatus.Found, route.Status);
        Assert.True(Clearance(route, 0, 520) > 2.5f);
        Assert.Equal(2, world.Nav.Stats().Result.Quads);
    }

    [Fact]
    public void QuadIsUnloadedAndLoadedAgainWithObstacles()
    {
        // Держим один квадрат: путь во втором выгружает первый; NPC первого — снова на месте после подгрузки
        var options = new NavMapOptions { MaxQuads = 1, NeighbourReach = 0 };
        using var world = new NavWorld((480, 480, 560, 560), Flat, options: options);
        world.Nav.SetNpcs([new NavNpc(1, new Position(520, 0, 520), 0, 0)]);
        var first = world.Path(500, 520, 0, 540, 520, 0);
        Assert.True(Clearance(first, 520, 520) > 1.45f);

        Assert.Equal(NavRouteStatus.NoMesh, world.Path(-500, 520, 0, -460, 520, 0).Status);
        var stats = world.Nav.Stats().Result;
        Assert.Equal(1, stats.Quads);
        Assert.Equal(0, stats.Layers);

        var again = world.Path(500, 520, 0, 540, 520, 0);
        Assert.Equal(NavRouteStatus.Found, again.Status);
        Assert.True(Clearance(again, 520, 520) > 1.45f, $"{Clearance(again, 520, 520)}");
        Assert.Equal(NavPlace.Ready, world.Nav.Place(520, 500));
        Assert.Equal(NavPlace.NotBuilt, world.Nav.Place(900, 900));
    }
}
