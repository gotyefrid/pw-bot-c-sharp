using System;
using System.Diagnostics;
using System.Linq;
using Notes.Core.Navigation;
using Notes.Core.World;
using Xunit;
using static Notes.Tests.Navigation.Bricks;

namespace Notes.Tests.Navigation;

// Дальний путь по земле: грубая карта (клетки 4 м) на сотни метров, точный путь — в коридоре вокруг грубого
public class GroundRouteTests
{
    private static Position P(float x, float y, float h = 0) => new(x, h, y);

    // Городская стена 20 м (x 0…6, y −600…600), подняться на неё — только пандусом в ~500 м от начала (y 480…488, с запада)
    private static AirSpace WallWithFarRamp() => Space(0, Box(0, -600, -1, 6, 600, 20), Ramp(-60, 480, -1, 0, 488, 0, 20));

    [Fact]
    public void GoalOnWallAboveIsReachedByFarRamp()
    {
        // Перс внизу у стены, цель — на её верху прямо над ним: точный поиск (прямоугольник ±60 м) пути не видит, грубый — через
        // пандус в 500 м и по верху стены назад
        var planner = new PathPlanner((_, _, _, _) => WallWithFarRamp());
        var goal = P(3, 0, 20);
        var follower = new PathFollower(planner, goal, PathMode.Ground);

        var path = follower.PlanFrom(P(-3, 0));

        Assert.True(path.Found, path.ToString());
        Assert.NotNull(path.Rest);
        // Этап — к пандусу (на север, по земле), а остаток до цели — ещё сотни метров
        Assert.True(path.Points[path.Points.Count - 1].Y > 150, path.ToString());
        Assert.True(path.Rest > 100, path.ToString());

        var route = planner.Route(P(-3, 0), goal);
        Assert.True(route.Found, route.Problem);
        Assert.InRange(route.Length, 1000, 1150);
        Assert.Contains(route.Points, p => p.Y > 470 && p.Height > 5);
    }

    [Fact]
    public void FollowerWalksFarRampToWallTop()
    {
        // Ведение доходит до верха стены: по земле к пандусу, вверх и по стене назад (~1 км; ход 0,1 с — 2 м: пересчётов вдвое меньше)
        var planner = new PathPlanner((_, _, _, _) => WallWithFarRamp());
        var goal = P(3, 0, 20);
        var follower = new PathFollower(planner, goal, PathMode.Ground);
        var here = P(-3, 0);
        Position? target = null;
        var clock = new DateTime(2026, 12, 8, 12, 0, 0, DateTimeKind.Utc);
        var arrived = false;
        for (var i = 0; i < 1500 && !arrived; i++)
        {
            var step = follower.Tick(clock.AddSeconds(i * 0.1), here);
            Assert.NotEqual(FollowState.Failed, step.State);
            arrived = step.State == FollowState.Arrived;
            if (step.State == FollowState.Go)
                target = step.Point;
            if (target is { } t && here.HorizontalDistanceTo(t) > 0)
            {
                var d = here.HorizontalDistanceTo(t);
                var move = Math.Min(d, 2f);
                here = new Position(here.X + (t.X - here.X) * move / d, t.Height, here.Y + (t.Y - here.Y) * move / d);
            }
        }
        Assert.True(arrived, $"не дошёл: {SmartGo.Fmt(here)}");
        Assert.Equal(20, here.Height, 1);
    }

    [Fact]
    public void ClosedWallTopSaysWherePathBreaks()
    {
        // Без пандуса на стену не подняться: грубый путь говорит, что цель в закрытом месте (верх стены) и где ближе всего к ней дошли
        var map = new GroundRouteMap(Space(0, Box(0, -600, -1, 6, 600, 20)), -100, -100, 100, 100);

        var route = map.Find(P(-3, 0), P(3, 0, 20), TimeSpan.FromSeconds(5));

        Assert.False(route.Found);
        Assert.Contains("цель в закрытом месте", route.Problem);
        Assert.Contains("ближе всего к цели — (", route.Problem);

        // Наоборот: перс на стене, цель внизу — со стены можно спрыгнуть (вниз по отвесу перс съезжает), путь есть
        Assert.True(map.Find(P(3, 0, 20), P(-3, 0), TimeSpan.FromSeconds(5)).Found);
    }

    [Fact]
    public void GoalInsideBodyCannotBeApproached()
    {
        // Цель внутри камня 10 × 10 × 10 м: к ней не подойти — так и говорим, а не перебираем всю карту
        var map = new GroundRouteMap(Space(0, Box(-5, -5, -1, 5, 5, 10)), -100, -100, 100, 100);

        var route = map.Find(P(-30, 0), P(0, 0, 2), TimeSpan.FromSeconds(5));

        Assert.False(route.Found);
        Assert.StartsWith("к цели не подойти", route.Problem);
        Assert.Equal(0, route.Explored);
    }

    [Fact]
    public void SecondSearchGoesByRememberedMap()
    {
        // Пересчёт по ходу: клетки и переходы уже посчитаны — новых клеток не считает, путь тот же
        var map = new GroundRouteMap(WallWithFarRamp(), -200, -200, 200, 600);
        var first = map.Find(P(-3, 0), P(3, 0, 20), TimeSpan.FromSeconds(10));
        var known = map.CellsKnown;
        var clock = Stopwatch.StartNew();

        var second = map.Find(P(-3, 0), P(3, 0, 20), TimeSpan.FromSeconds(10));

        Assert.True(first.Found, first.Problem);
        Assert.Equal(first.Length, second.Length, 1);
        Assert.Equal(known, map.CellsKnown);
        Assert.True(clock.ElapsedMilliseconds < first.Explored, $"{clock.ElapsedMilliseconds} мс на {first.Explored} клеток");
    }

    [Fact]
    public void FineSearchStaysInCorridor()
    {
        // Стена поперёк (x 50…52) с одним проходом в стороне (y 37…43): коридор по прямой (ширина 5 м) его не захватывает — пути нет,
        // в коридоре через проход (ломаная через (51; 40)) — есть; без коридора — тоже
        var wall = Space(0, Box(50, -100, -1, 52, 37, 10), Box(50, 43, -1, 52, 100, 10));
        var straight = new GroundCorridor([P(0, 0), P(100, 0)], 5);
        var bent = new GroundCorridor([P(0, 0), P(51, 40), P(100, 0)], 5);

        Assert.False(new GroundPathFinder(wall, new GroundPathOptions { Corridor = straight }).Find(P(0, 0), P(100, 0)).Found);
        var path = new GroundPathFinder(wall, new GroundPathOptions { Corridor = bent }).Find(P(0, 0), P(100, 0));
        Assert.True(path.Found, path.Problem);
        Assert.Contains(path.Points, p => p.Y > 34 && p.X > 45 && p.X < 57);
        Assert.True(new GroundPathFinder(wall).Find(P(0, 0), P(100, 0)).Found);
    }

    [Fact]
    public void NearGoalStaysWithPreciseSearch()
    {
        // Цель рядом и путь к ней есть — как раньше: точный путь прямо к цели, без этапов
        var planner = new PathPlanner((_, _, _, _) => WallWithFarRamp());
        var path = new PathFollower(planner, P(-40, 30), PathMode.Ground).PlanFrom(P(-3, 0));

        Assert.True(path.Found, path.ToString());
        Assert.Null(path.Rest);
        Assert.Equal(2, path.Points.Count);
    }
}
