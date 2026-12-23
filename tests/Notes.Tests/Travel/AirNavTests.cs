using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.GameFiles;
using Notes.Core.Travel;
using Notes.Core.World;
using Xunit;

namespace Notes.Tests.Travel;

public class AirNavTests
{
    // Карта 2×2 квадрата по 1024 м от (−1024; −1024), земля ровная на 200
    private static AirNav Nav(params ConvexBrush[] bodies)
    {
        var grid = new NavGrid(2048, 2048, new NavSettings());
        return new AirNav(grid, q =>
        {
            var (minX, minY, _, _) = grid.QuadBounds(q);
            return AirMap.Build(minX, minY, (_, _) => 200, bodies);
        }, (_, _) => 200, (x, h, y) => bodies.Any(b => b.Contains(x, h, y)));
    }

    private static Position P(float x, float h, float y) => new(x, h, y);

    private static void AssertFree(AirNav nav, NavRoute route)
    {
        Assert.Equal(NavRouteStatus.Found, route.Status);
        for (var i = 1; i + 2 < route.Points.Count; i++)
            Assert.True(nav.SegmentFree(route.Points[i].At, route.Points[i + 1].At), $"отрезок {i} задевает тело: {string.Join(" ", route.Points.Select(p => $"({p.At.X:0.000} {p.At.Y:0.000} {p.At.Height:0.000})"))}");
    }

    [Fact]
    public void OnlyMobsNearTheSegmentChangeItsCost()
    {
        // Цена отрезка считает только мобов рядом с ним (шар агра и полоса у него): далёкие её не меняют, ближний — меняет
        var nav = Nav();
        var line = new[] { P(-100, 220, 0), P(100, 220, 0) };
        var costs = new AirCosts();
        var plain = nav.PathCost(line, [], costs)!.Value;
        var far = Enumerable.Range(0, 30).Select(i => new NavMob(i, P(-90 + i * 6, 220, 40 + i), 8)).ToList();
        Assert.Equal(plain, nav.PathCost(line, far, costs)!.Value);
        // Шар в 8 м от прямой: по прямой — вход в шар (EnterCost) и метры внутри шара дороже
        var near = far.Append(new NavMob(99, P(0, 220, 5), 8)).ToList();
        Assert.True(nav.PathCost(line, near, costs)!.Value > plain + costs.EnterCost, $"{plain} / {nav.PathCost(line, near, costs)}");
        // Наземный моб в стороне от прямой на полосе: метры у шара дороже, входа нет
        var band = new[] { new NavMob(1, P(0, 218, 11), 3) };
        Assert.InRange(nav.PathCost(line, band, costs)!.Value, plain + 1, plain + costs.EnterCost);
    }

    [Fact]
    public void GoalUnderGround_EndsAtNearestPlaceOnGroundAbove()
    {
        // NPC из справочника на 18 м ниже земли (высота неверна): не «цель в теле» раз за разом, а к земле над ним — «ближе нельзя»
        var route = Nav().FindPath(P(0, 220, 0), P(100, 182, 0), [], new AirCosts());
        Assert.Equal(NavRouteStatus.Nearest, route.Status);
        Assert.Contains("под землёй на 18 м", route.Reason);
        var end = route.Points[route.Points.Count - 1].At;
        Assert.InRange(end.HorizontalDistanceTo(P(100, 0, 0)), 0, 3);
        Assert.InRange(end.Height, 200, 203.5f);
    }

    // Озеро 200×200 с поверхностью на 205, земля на 200
    private static AirNav LakeNav()
    {
        var land = new Land((_, _) => 200, [], Bricks.Pool(-100, -100, 200, 205));
        var grid = new NavGrid(2048, 2048, new NavSettings());
        return new AirNav(grid, q =>
        {
            var (minX, minY, _, _) = grid.QuadBounds(q);
            return AirMap.Build(minX, minY, land.AirGroundAt, []);
        }, land.AirGroundAt);
    }

    [Fact]
    public void PathFromJustUnderWaterSurfaceStartsAtIt()
    {
        // Перс сразу после взлёта из воды — на 0,4 м ниже поверхности: путь начинается с подъёма к ней (не «начало в теле»)
        var route = LakeNav().FindPath(P(0, 204.6f, 0), P(130, 210, 0), [], new AirCosts { LowCost = 1 });
        Assert.Equal(NavRouteStatus.Found, route.Status);
        Assert.True(route.Points[1].At.Height >= 205, $"{route.Points[1].At}");
    }

    [Fact]
    public void PathOverLakeStaysAboveWaterSurface()
    {
        // Озеро 200×200 с поверхностью на 205 (земля на 200), начало и цель на берегу в метре над землёй: путь над озером — не ниже
        // поверхности (в воду в полёте не влететь), а не прямо по высоте берега (доплата «низко» выключена: иначе путь поднимается сам)
        var nav = LakeNav();
        var route = nav.FindPath(P(-130, 201, 0), P(130, 201, 0), [], new AirCosts { LowCost = 1 });
        Assert.Equal(NavRouteStatus.Found, route.Status);
        for (var i = 1; i < route.Points.Count; i++)
        {
            var (a, b) = (route.Points[i - 1].At, route.Points[i].At);
            for (var t = 0f; t <= 1; t += 0.02f)
            {
                var (x, h) = (a.X + (b.X - a.X) * t, a.Height + (b.Height - a.Height) * t);
                if (Math.Abs(x) < 100)
                    Assert.True(h >= 205, $"над озером ниже поверхности: x {x:0.0} высота {h:0.00}");
            }
        }
    }

    // Путь по точкам через 0,2 м (начало и цель — на свободном месте): коробка тела перса — от ног до роста, полуширина как в игре
    // (самый крупный перс) — ни в одно тело не заходит
    private static void AssertBodyClear(NavRoute route, params ConvexBrush[] bodies)
    {
        Assert.Equal(NavRouteStatus.Found, route.Status);
        var points = route.Points.Select(p => p.At).ToList();
        for (var i = 0; i + 1 < points.Count; i++)
        {
            var (a, b) = (points[i], points[i + 1]);
            var steps = Math.Max(1, (int)Math.Ceiling(a.DistanceTo(b) / 0.2f));
            for (var k = 0; k <= steps; k++)
            {
                var t = (float)k / steps;
                float x = a.X + (b.X - a.X) * t, h = a.Height + (b.Height - a.Height) * t, y = a.Y + (b.Y - a.Y) * t;
                // Коробка тела — три куба со стороной 1 м: от ног до роста 2,1
                foreach (var body in bodies)
                    Assert.False(new[] { 0.5f, 1.05f, 1.6f }.Any(up => body.Overlap(x, h + up, y, HostBody.Radius) >= 0),
                        $"тело перса с ногами в ({x:0.00} {y:0.00} h {h:0.00}) задевает тело; путь: {string.Join(" ", points.Select(p => $"({p.X:0.0} {p.Y:0.0} {p.Height:0.00})"))}");
            }
        }
    }

    [Fact]
    public void ArchIsFlownUnderCrossbarWithWholeBody()
    {
        // Арка в стене (Comeback 1.4.6, 22.12): пол проёма 213,07, низ перекладины 221,05, вокруг стена до неба. Путь был на 219,99 —
        // ноги в 1,06 м под перекладиной, верхняя половина перса в неё упиралась. Сквозь проём — ниже, чтобы голова прошла
        var bodies = new[]
        {
            Bricks.Box(-4, -60, 195, 4, -4, 400), Bricks.Box(-4, 4, 195, 4, 60, 400),
            Bricks.Box(-4, -4, 195, 4, 4, 213.07f), Bricks.Box(-4, -4, 221.05f, 4, 4, 400),
        };
        var route = Nav(bodies).FindPath(P(-30, 225, 0), P(30, 218, 0), [], new AirCosts());
        AssertBodyClear(route, bodies);
        Assert.True(route.Length < 70, $"длина {route.Length:0.0}");
    }

    [Theory]
    [InlineData(213.07f, 4.6f)]
    [InlineData(213.3f, 4.6f)]
    [InlineData(213.0f, 5.2f)]
    [InlineData(213.25f, 5.2f)]
    [InlineData(213.5f, 5.2f)]
    [InlineData(213.75f, 5.2f)]
    public void OpeningOverModelHighEnoughForBodyIsFlownThrough(float floor, float height)
    {
        // Сторож от лишнего запаса: проём в стене до неба над верхом модели. Нужно 0,5 + рост 2,1 + 0,5 = 3,1 м и клетка 1 м — от 4,1
        // до 5,1 м смотря по тому, как пол лёг на сетку: 4,6 м при поле, как у арки, — проходится, 5,2 м — при любом
        var bodies = new[]
        {
            Bricks.Box(-4, -60, 195, 4, -4, 400), Bricks.Box(-4, 4, 195, 4, 60, 400),
            Bricks.Box(-4, -4, 195, 4, 4, floor), Bricks.Box(-4, -4, floor + height, 4, 4, 400),
        };
        var route = Nav(bodies).FindPath(P(-30, floor + 2, 0), P(30, floor + 2, 0), [], new AirCosts());
        AssertBodyClear(route, bodies);
        Assert.True(route.Length < 62, $"длина {route.Length:0.0}");
    }

    [Theory]
    [InlineData(-20, 211.3f)]
    [InlineData(0.4f, 211.5f)]
    public void ThinBranchAtHeadHeightIsNotFlownInto(float fromY, float low)
    {
        // Ветка 0,2 м толщиной поперёк пути на высоте головы — над прямой (fromY −20: через весь путь) или сбоку (торчит до 0,4 м от
        // прямой): центр шара у ног её не задевал, голова — задевает
        var branch = Bricks.Box(-0.1f, fromY, low, 0.1f, 20, low + 0.2f, BrushKind.Tree);
        var route = Nav(branch).FindPath(P(-30, 210, 0), P(30, 210, 0), [], new AirCosts());
        AssertBodyClear(route, branch);
    }

    [Fact]
    public void OpenSkyIsStraight()
    {
        var route = Nav().FindPath(P(-100, 220, -100), P(100, 230, 100), [], new AirCosts());
        Assert.Equal(NavRouteStatus.Found, route.Status);
        Assert.Equal(2, route.Points.Count);
        Assert.Equal(0, route.Iterations);
    }

    [Fact]
    public void GoalUnderCanopyEndsAtNearestPlaceAboveItsFloor()
    {
        // Цель под навесом 6×6 в 1,9 м над землёй (навес на лодке): под ним шару не поместиться, в 3 м места нет — путь до ближайшего
        // места над землёй у края навеса, откуда к цели — по земле; сквозь навес — нет
        var canopy = Bricks.Box(-3, -3, 201.9f, 3, 3, 202.3f);
        var route = Nav(canopy).FindPath(P(-100, 220, 0), P(0, 200, 0), [], new AirCosts());
        Assert.Equal(NavRouteStatus.Nearest, route.Status);
        var end = route.Points[route.Points.Count - 1].At;
        Assert.InRange(end.HorizontalDistanceTo(P(0, 200, 0)), 3.01f, 8);
        Assert.False(canopy.Contains(end.X, 202, end.Y, 0.01f), $"{end}");
        Assert.Contains("ближе", route.Reason);
    }

    [Fact]
    public void StartUnderLowCanopyLeavesItThenFlies()
    {
        // Перс под навесом 6×6 в 2 м над землёй: в 3 м места для тела нет. Путь — из-под навеса вбок (под ним, не сквозь) к ближайшему
        // свободному месту не дальше 8 м и оттуда к цели, а не «начало в теле»
        var canopy = Bricks.Box(-3, -3, 202, 3, 3, 202.4f);
        var nav = Nav(canopy);
        var route = nav.FindPath(P(0, 200, 0), P(100, 210, 0), [], new AirCosts());
        Assert.Equal(NavRouteStatus.Found, route.Status);
        var (from, start) = (route.Points[0].At, route.Points[1].At);
        Assert.InRange(from.HorizontalDistanceTo(start), 3.01f, 8);
        Assert.True(nav.Free(start.X, start.Height, start.Y), $"{start}");
        Assert.True(start.Height < 202, $"сквозь навес: {start}");
    }

    [Fact]
    public void KeepsOnlyRecentQuadMaps()
    {
        // 17 квадратов подряд: в памяти — 16 недавних, первый вытеснен и строится снова; недавний — нет
        var grid = new NavGrid(20480, 2048, new NavSettings());
        var built = new List<int>();
        var nav = new AirNav(grid, q =>
        {
            built.Add(q);
            var (minX, minY, _, _) = grid.QuadBounds(q);
            return AirMap.Build(minX, minY, (_, _) => 200, []);
        }, (_, _) => 200);
        float X(int i) => -10240 + 512 + 1024 * i;
        for (var i = 0; i < 17; i++)
            nav.Free(X(i), 210, -512);
        nav.Free(X(16), 210, -512);
        Assert.Equal(17, built.Count);
        nav.Free(X(0), 210, -512);
        Assert.Equal(18, built.Count);
    }

    [Fact]
    public void OutOfAggroInSameEmptyCubeIsTwoPoints()
    {
        // Перс в шаре агра, цель в 5 м вне его (тот же пустой куб): путь из двух точек, а не из одной
        var route = Nav().FindPath(P(30, 210, 0), P(24, 210, 0), [new NavMob(7, P(40, 200, 0), 8)], new AirCosts { AggroMargin = 5 });
        Assert.Equal(NavRouteStatus.Found, route.Status);
        Assert.Equal(2, route.Points.Count);
    }

    [Fact]
    public void WallIsPassedAroundOrOver()
    {
        // Стена 2 м толщиной, 60 м шириной, до 240 — между началом и целью на высоте 210
        var nav = Nav(Bricks.Box(-1, -30, 195, 1, 30, 240));
        var route = nav.FindPath(P(-40, 210, 0), P(40, 210, 0), [], new AirCosts());
        AssertFree(nav, route);
        Assert.True(route.Length > 81 && route.Length < 130, $"длина {route.Length:0.0}");
        // Быстрота поиска — по числу кубов (~7 тыс., одному ~0,2 с), а не по часам: под нагрузкой параллельных тестов время скачет
        Assert.True(route.Iterations < 20_000, $"кубов {route.Iterations}");
    }

    [Fact]
    public void GapBetweenCrownsIsUsed()
    {
        // Две кроны 202…230 с просветом 6 м (центру перса остаётся 3 м): сквозь просвет, а не над кронами
        var nav = Nav(Bricks.Box(-10, -60, 202, 10, -3, 230, BrushKind.Tree), Bricks.Box(-10, 3, 202, 10, 60, 230, BrushKind.Tree));
        var route = nav.FindPath(P(-30, 210, 0), P(30, 210, 0), [], new AirCosts());
        AssertFree(nav, route);
        Assert.True(route.Points.Max(p => p.At.Height) < 215, $"выше {route.Points.Max(p => p.At.Height):0.0}");
        Assert.True(route.Length < 65, $"длина {route.Length:0.0}");
    }

    [Fact]
    public void AggroSphereIsAvoided()
    {
        var nav = Nav();
        var mob = new NavMob(1, P(0, 200, 0), 20, OnGround: false);
        var route = nav.FindPath(P(-60, 210, 0), P(60, 210, 0), [mob], new AirCosts());
        Assert.Equal(NavRouteStatus.Found, route.Status);
        Assert.DoesNotContain(route.Points, p => p.Area == NavArea.Aggro);
        Assert.True(route.Length < 160, $"длина {route.Length:0.0}");
    }

    // Цель в 1,8 км за стеной; путь найден, когда мобов ещё не было
    private static (AirNav Nav, Position From, NavRoute Route) LongWay()
    {
        var nav = Nav(Bricks.Box(399, -60, 195, 401, 60, 300));
        var from = P(-900, 230, 0);
        var route = nav.FindPath(from, P(900, 230, 0), [], new AirCosts());
        Assert.Equal(NavRouteStatus.Found, route.Status);
        return (nav, from, route);
    }

    [Fact]
    public void NearSearchAvoidsMobAndCostsLikeFullOne()
    {
        var (nav, from, route) = LongWay();
        // Моб встал прямо на пути в 60 м от перса
        var ahead = route.Points[1].At;
        var k = 60 / from.DistanceTo(ahead);
        var mob = new NavMob(1, P(from.X + (ahead.X - from.X) * k, from.Height + (ahead.Height - from.Height) * k, from.Y + (ahead.Y - from.Y) * k), 15, OnGround: false);
        var near = nav.FindNear(from, route, 1, [mob], [], new AirCosts());
        Assert.NotNull(near);
        var (found, old) = near.Value;
        var full = nav.FindPath(from, P(900, 230, 0), [mob], new AirCosts());
        Assert.Equal(NavRouteStatus.Found, found.Status);
        Assert.True(Closest(found, mob) > 15, $"задел агр: {Closest(found, mob)}");
        Assert.InRange(found.Cost, full.Cost * 0.9f, full.Cost * 1.05f);
        Assert.True(old > found.Cost, "старый путь сквозь агр — дороже");
        Assert.Equal(route.Points[route.Points.Count - 1].At, found.Points[found.Points.Count - 1].At);
        AssertFree(nav, found);
    }

    [Fact]
    public void NearSearchDropsDetourOfMobThatLeft()
    {
        var (nav, from, route) = LongWay();
        var side = P(from.X + 30, 230, 60);
        var detour = new NavRoute(route.Status, route.Reason, [route.Points[0], new NavPoint(side, NavArea.Ground, side.Height), .. route.Points.Skip(1)]);
        var near = nav.FindNear(from, detour, 1, [], [new NavMob(1, P(from.X + 60, 230, 0), 15, OnGround: false)], new AirCosts());
        Assert.NotNull(near);
        Assert.True(near.Value.Route.Cost < near.Value.Old - 5, $"{near.Value.Route.Cost} против {near.Value.Old}");
    }

    [Fact]
    public void NearSearchIsRefusedWhenGoalIsAmongMobs()
    {
        var (nav, _, route) = LongWay();
        var at = P(880, 230, 0);
        var last = route.Points.Count - 1;
        Assert.Null(nav.FindNear(at, route, last, [new NavMob(1, P(870, 230, 30), 15, OnGround: false)], [], new AirCosts()));
    }

    [Fact]
    public void GoalInAggroIsReachedQuickly()
    {
        // Цель в шаре агра — войти в него придётся: путь без перебора всего вокруг
        var nav = Nav();
        var mob = new NavMob(1, P(60, 200, 0), 12, OnGround: false);
        var route = nav.FindPath(P(-60, 210, 0), P(55, 200, 0), [mob], new AirCosts());
        Assert.Equal(NavRouteStatus.Found, route.Status);
        Assert.True(route.Iterations < 20_000, $"кубов {route.Iterations}");
    }

    [Fact]
    public void GroundMobIsPassedOverNotAtSide()
    {
        // Наземный моб: сбоку, в полосе 10 м ниже верха шара, метр втрое дороже — путь над шаром
        var nav = Nav();
        var mob = new NavMob(1, P(0, 200, 0), 15);
        var route = nav.FindPath(P(-60, 210, 0), P(60, 210, 0), [mob], new AirCosts());
        Assert.Equal(NavRouteStatus.Found, route.Status);
        Assert.DoesNotContain(route.Points, p => p.Area == NavArea.Aggro);
        Assert.True(route.Points.Max(p => p.At.Height) >= 215, $"выше {route.Points.Max(p => p.At.Height):0.0}");
    }

    // Ближе всего путь к центру шара, м (по отрезкам)
    private static float Closest(NavRoute route, NavMob mob)
    {
        var best = float.MaxValue;
        for (var i = 1; i < route.Points.Count; i++)
        {
            var (a, b) = (route.Points[i - 1].At, route.Points[i].At);
            for (var t = 0f; t <= 1f; t += 0.01f)
                best = Math.Min(best, mob.At.DistanceTo(new Position(a.X + (b.X - a.X) * t, a.Height + (b.Height - a.Height) * t, a.Y + (b.Y - a.Y) * t)));
        }
        return best;
    }

    // Шар на прямой a→b: путь не входит в него и длиннее прямой не больше чем на обход шара (два радиуса и запас)
    private static void AssertBypass(Position a, Position b, NavMob mob, float margin)
    {
        var route = Nav().FindPath(a, b, [mob], new AirCosts { AggroMargin = margin });
        Assert.Equal(NavRouteStatus.Found, route.Status);
        var radius = mob.AggroRadius + margin;
        var pts = string.Join(" ", route.Points.Select(p => $"({p.At.X:0} {p.At.Height:0} {p.At.Y:0})"));
        Assert.True(Closest(route, mob) >= radius - 0.01f, $"путь входит в шар: {Closest(route, mob):0.0} < {radius:0.0}: {pts}");
        Assert.True(route.Length <= a.DistanceTo(b) + 2 * radius + 10, $"длина {route.Length:0.0} при прямой {a.DistanceTo(b):0.0}: {pts}");
        Assert.DoesNotContain(route.Points, p => p.Area == NavArea.Aggro);
    }

    [Fact]
    public void FlyingMobInBigEmptyCubeIsPassedShortly()
    {
        // Высоко над землёй кубы карты по сотне метров; шар посреди такого куба: путь по граням давал крюк на 70–100 м вместо обхода шара
        AssertBypass(P(-200, 450, 0), P(200, 450, 0), new NavMob(1, P(0, 450, 0), 17, OnGround: false), 0);
    }

    [Fact]
    public void FlyingMobWithMarginIsPassedShortly()
    {
        AssertBypass(P(-200, 650, 0), P(200, 650, 6), new NavMob(1, P(30, 650, 3), 15, OnGround: false), 3);
    }

    [Fact]
    public void FlyingMobInSameCubeAsStartAndGoalIsNotCrossed()
    {
        // Начало и цель в одном пустом кубе — путь был из двух точек прямо сквозь шар (платил агр) — теперь обход
        AssertBypass(P(-60, 450, 0), P(60, 450, 0), new NavMob(1, P(0, 450, 0), 17, OnGround: false), 0);
    }

    [Fact]
    public void MobNearCeilingIsPassedAtSide()
    {
        // Над шаром потолок полёта (710): точка обхода — сбоку на высоте шара
        AssertBypass(P(-60, 700, 0), P(60, 700, 0), new NavMob(1, P(0, 700, 0), 17, OnGround: false), 0);
    }

    [Fact]
    public void GroundMobUnderLowFlightIsPassedOver()
    {
        // Наземный моб под низким перелётом (верх шара 217, перелёт 215): над шаром, не сквозь и не крюком
        AssertBypass(P(-200, 215, 0), P(200, 215, 0), new NavMob(1, P(0, 200, 0), 17), 0);
    }

    [Fact]
    public void CruiseIsClimbedStraightUp()
    {
        var nav = Nav();
        var route = nav.FindPath(P(-300, 200, 0), P(300, 200, 0), [], new AirCosts { Cruise = 260 });
        Assert.Equal(NavRouteStatus.Found, route.Status);
        // Первая точка на высоте перелёта — над началом
        var up = route.Points.First(p => p.At.Height > 259).At;
        Assert.Equal(-300, up.X, 0.01f);
        // Дальше держит высоту, к цели снижается
        Assert.True(route.Points.Count(p => p.At.Height > 255) >= 2);
        Assert.Equal(200, route.Points[route.Points.Count - 1].At.Height, 0.01f);
    }

    [Fact]
    public void CruiseIsSkippedWhenGoalIsFarBelow()
    {
        // С плато (480) под обрыв (200), высота перелёта 520: подъём 40 + спуск 320 длиннее перелёта 250 — без неё, по прямой
        var route = Nav().FindPath(P(-300, 480, 0), P(-50, 205, 0), [], new AirCosts { Cruise = 520 });
        Assert.Equal(NavRouteStatus.Found, route.Status);
        Assert.Equal(2, route.Points.Count);
    }

    [Fact]
    public void DeepGoalIsDescendedToInCone()
    {
        // Цель на 300 м ниже высоты перелёта: спуск к ней — наискось в конусе над ней, а не отвесно у самой цели (перебор до предела)
        // Плато — тело до 478, обрыв у x = −260; кубы у стены обрыва мелкие. Ноги над телом — от 0,5 м (не 1,5, как у шара вокруг
        // ног): у плато свободен слой ниже, перебор вырос с 88 до 129 тыс. кубов (на настоящих путях Comeback 1.4.6 — не вырос)
        var route = Nav(Bricks.Box(-1000, -200, 195, -260, 200, 478)).FindPath(P(-700, 480, 0), P(-150, 205, 0), [],
            new AirCosts { Cruise = 520 });
        Assert.Equal(NavRouteStatus.Found, route.Status);
        Assert.True(route.Iterations < 150_000, $"кубов {route.Iterations}");
    }

    [Fact]
    public void StartOnGroundAndGoalAtRockAreReached()
    {
        // Ресурс вплотную к камню: свободное место у цели — рядом, последний отрезок не задевает камень
        var nav = Nav(Bricks.Box(49, -3, 195, 55, 3, 206));
        var route = nav.FindPath(P(-50, 200, 0), P(48.5f, 200, 0), [], new AirCosts());
        Assert.Equal(NavRouteStatus.Found, route.Status);
        Assert.Equal(48.5f, route.Points[route.Points.Count - 1].At.X, 0.01f);
    }

    [Fact]
    public void WallAcrossQuadBorderIsSearchedInBoth()
    {
        // Граница квадратов — x = 0: стена у самой границы, обход — по обоим квадратам
        var nav = Nav(Bricks.Box(1, -30, 195, 3, 30, 240));
        var route = nav.FindPath(P(-20, 210, 0), P(25, 210, 0), [], new AirCosts());
        AssertFree(nav, route);
    }
}
