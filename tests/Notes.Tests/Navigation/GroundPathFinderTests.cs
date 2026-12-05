using System;
using System.Linq;
using Notes.Core.Navigation;
using Notes.Core.World;
using Xunit;

namespace Notes.Tests.Navigation;

public class GroundPathFinderTests
{
    private sealed class Space(Func<float, float, float?> ground, Func<float, float, float, bool>? blocked = null) : IAirSpace
    {
        public float? Ground(float x, float y) => ground(x, y);
        public bool Blocked(float x, float h, float y, float radius) => blocked?.Invoke(x, h, y) ?? false;
    }

    // Ровно, вода (поверхность 1 над землёй 0) — где скажут
    private sealed class WetSpace(Func<float, float, bool> wet) : IAirSpace, IWaterSpace
    {
        public float? Ground(float x, float y) => 0;
        public bool Blocked(float x, float h, float y, float radius) => false;
        public float? WaterSurface(float x, float y) => wet(x, y) ? 1 : null;
    }

    private static Position P(float x, float y, float h = 0) => new(x, h, y);

    private static void AssertWalkable(GroundPathFinder finder, GroundPathResult path)
    {
        Assert.True(path.Found, path.Problem);
        for (var i = 1; i < path.Points.Count; i++)
            Assert.NotNull(finder.Segment(path.Points[i - 1].X, path.Points[i - 1].Y, path.Points[i].X, path.Points[i].Y));
    }

    [Fact]
    public void GoesStraightOnFlatGround()
    {
        var path = new GroundPathFinder(new Space((_, _) => 0)).Find(P(0, 0), P(50, 20));
        Assert.Equal(2, path.Points.Count);
        Assert.Equal(Math.Sqrt(50 * 50 + 20 * 20) / 5.1, path.Seconds, 1);
    }

    // Пруд: дно на 5 м ниже берега, поверхность — вровень с берегом (0); берег под водой — отвесная стенка
    private sealed class PondSpace(Func<float, float, bool> wet) : IAirSpace, IWaterSpace
    {
        public float? Ground(float x, float y) => wet(x, y) ? -5 : 0;
        public bool Blocked(float x, float h, float y, float radius) => false;
        public float? WaterSurface(float x, float y) => wet(x, y) ? 0 : null;
    }

    [Fact]
    public void FootingOnlyOnDryFlatFreeGround()
    {
        // Ровно на высоте 3 (встать можно); вода при x > 10; камень у (0; 10); склон 70° при y < −10
        var wet = new WetSpace((x, _) => x > 10);
        Assert.Equal(0, new GroundPathFinder(wet).Footing(0, 0));
        Assert.Null(new GroundPathFinder(wet).Footing(15, 0));

        var finder = new GroundPathFinder(new Space((_, y) => y < -10 ? 3 + (-10 - y) * 2.75f : 3,
            (x, _, y) => x * x + (y - 10) * (y - 10) < 4));
        Assert.Equal(3, finder.Footing(0, 0));
        Assert.Null(finder.Footing(0, 10));  // в камне (дом, дерево)
        Assert.Null(finder.Footing(0, -20)); // круче предела — не устоять
    }

    [Fact]
    public void GoesStraightThroughPond()
    {
        // Вода для ходьбы — ровное место: пруд поперёк прямой не обходим, идём напрямик
        var finder = new GroundPathFinder(new WetSpace((x, y) => x is > 10 and < 20 && y is > -30 and < 30));
        var path = finder.Find(P(0, 0), P(30, 0));

        AssertWalkable(finder, path);
        Assert.Equal(2, path.Points.Count);
    }

    [Fact]
    public void LeavesDeepPondWithoutJumping()
    {
        // 03.12: перс в пруду у берега, ресурс на суше. По дну берег — стенка 5 м, и путь ждал прыжка; по воде — ровно, выходим шагом
        var finder = new GroundPathFinder(new PondSpace((x, _) => x < 10), new GroundPathOptions { Jumps = true });
        var path = finder.Find(P(7, 0, -5), P(30, 0));

        AssertWalkable(finder, path);
        Assert.Empty(path.Jumps);
        Assert.Equal(2, path.Points.Count);
    }

    [Fact]
    public void NoJumpFromWater()
    {
        var finder = new GroundPathFinder(new PondSpace((x, _) => x < 10), new GroundPathOptions { Jumps = true });

        Assert.Null(finder.Jump(7, 0, 1, 0, JumpKind.Single, 5, out var why));
        Assert.Contains("из воды", why);
    }

    [Fact]
    public void GoesAroundAggroOnGround()
    {
        // Агр 15 м на середине прямой: обход в стороне, ни метра в агре
        var danger = new AirDanger(P(50, 0), 15, "Волк");
        var finder = new GroundPathFinder(new Space((_, _) => 0), new GroundPathOptions { Dangers = [danger] });
        var path = finder.Find(P(0, 0), P(100, 0));
        AssertWalkable(finder, path);
        Assert.True(path.Points.Count > 2);
        for (var i = 1; i < path.Points.Count; i++)
            Assert.Equal(0, finder.DangerLength(path.Points[i - 1].X, path.Points[i - 1].Y, path.Points[i].X, path.Points[i].Y));
    }

    [Fact]
    public void EntersOnlyUnavoidableAggro()
    {
        // Цель в агре моба A (не избежать), на прямой — моб B: в агр B не входим, драка одна
        var a = new AirDanger(P(100, 0), 10, "A", 1);
        var b = new AirDanger(P(50, 0), 15, "B", 2);
        var finder = new GroundPathFinder(new Space((_, _) => 0), new GroundPathOptions { Dangers = [a, b] });
        var path = finder.Find(P(0, 0), P(100, 0));
        AssertWalkable(finder, path);
        var entries = 0;
        for (var i = 1; i < path.Points.Count; i++)
            entries += AirDanger.Entered([a, b], path.Points[i - 1], path.Points[i], 1, (_, _) => 1);
        Assert.Equal(1, entries);
    }

    [Fact]
    public void CountsEntriesPerMobNotPerBall()
    {
        // Идущий моб — цепочка шаров одного WID: сквозь всю цепочку — одна драка; два разных моба — две
        var chain = new[] { new AirDanger(P(50, 0), 10, "A", 1), new AirDanger(P(50, 8), 10, "A", 1) };
        Assert.Equal(1, AirDanger.Entered(chain, P(50, -30), P(50, 40)));
        var two = new[] { new AirDanger(P(30, 0), 5, "A", 1), new AirDanger(P(60, 0), 5, "B", 2) };
        Assert.Equal(2, AirDanger.Entered(two, P(0, 0), P(100, 0)));
    }

    [Fact]
    public void WithoutDangersIgnoresMobs()
    {
        var path = new GroundPathFinder(new Space((_, _) => 0)).Find(P(0, 0), P(100, 0));
        Assert.Equal(2, path.Points.Count);
    }

    [Fact]
    public void PlannerPricesOldGroundPathWhenMobComes()
    {
        // Моб встал на старый путь: остаток годится, но с ценой агра — намного дороже обхода, ведение возьмёт обход
        var planner = new PathPlanner((_, _, _, _) => new Space((_, _) => 0));
        var clean = planner.StillGood(P(0, 0), [P(100, 0)], PathMode.Ground);
        var through = planner.StillGood(P(0, 0), [P(100, 0)], PathMode.Ground, [new AirDanger(P(50, 0), 15)]);
        var around = planner.Plan(P(0, 0), P(100, 0), PathMode.Ground, [new AirDanger(P(50, 0), 15)]);

        Assert.Equal(100 / 5.1, clean!.Value, 1);
        Assert.True(around.Points.Count > 2);
        Assert.True(through > around.Seconds * 2, $"через агр {through:0} с, в обход {around.Seconds:0} с");
    }

    [Fact]
    public void SlopeSlowsRunAsCosSquared()
    {
        // Подъём 45° на 30 м: по замеру 2,55 м/с по горизонтали — вдвое медленнее ровного
        var path = new GroundPathFinder(new Space((x, _) => x)).Find(P(0, 0), P(30, 0, 30));
        Assert.Equal(2, path.Points.Count);
        Assert.Equal(30 * 2 / 5.1, path.Seconds, 1);
    }

    [Fact]
    public void GoesAroundCliffInsteadOfThroughIt()
    {
        // Плато 8,25 м: в середине (|y| < 25) край — стенка 70°, по бокам (|y| > 35) — пологий заход, между — плавный переход
        static float? Ground(float x, float y)
        {
            var cliff = Math.Max(0, Math.Min(x - 20, 3)) * 2.75f;
            var gentle = Math.Max(0, Math.Min((x - 20) * 0.3f, 8.25f));
            var t = Math.Max(0, Math.Min((Math.Abs(y) - 25) / 10, 1));
            return cliff + (gentle - cliff) * t;
        }

        var finder = new GroundPathFinder(new Space(Ground));
        Assert.Null(finder.Segment(0, 0, 60, 0));
        var path = finder.Find(P(0, 0), P(60, 0, 8.25f));
        AssertWalkable(finder, path);
        Assert.Contains(path.Points, p => Math.Abs(p.Y) > 25);
    }

    [Fact]
    public void DoesNotWalkDiagonallyAcrossSteepFace()
    {
        // Поверхность 67° вдоль x; путь наискосок (под 60° к склону) даёт подъём вдоль пути меньше предела, но игра не пускает
        var finder = new GroundPathFinder(new Space((x, _) => x * 2.36f));
        Assert.Null(finder.Segment(0, 0, 2, 4));
    }

    [Fact]
    public void GoesDownCliffStraightButNotUp()
    {
        // Стенка 70° высотой 8,25 м поперёк всего поля: вниз — напрямик (съезжаем), вверх — никак
        var finder = new GroundPathFinder(new Space((x, _) => Math.Max(0, Math.Min(23 - x, 3)) * 2.75f));
        var down = finder.Find(P(10, 0, 8.25f), P(40, 0));
        Assert.True(down.Found, down.Problem);
        Assert.Equal(2, down.Points.Count);
        Assert.False(finder.Find(P(40, 0), P(10, 0, 8.25f)).Found);
    }

    [Fact]
    public void PrefersFlatDetourWhenClimbIsSlower()
    {
        // Холм 50° высотой 25 м посреди пути, обход по ровному рядом: через холм 2·21 м × (1 + 1,42) ≈ 100 «ровных» м против
        // обхода ~70 м — бот должен обойти
        var finder = new GroundPathFinder(new Space((x, y) => Math.Abs(y) < 15 ? Math.Max(0, 25 - Math.Abs(x - 50) * 1.19f) : 0));
        var path = finder.Find(P(0, 0), P(100, 0));
        AssertWalkable(finder, path);
        Assert.True(path.Points.Max(p => p.Height) < 5, "полез на холм, хотя обход быстрее");
    }

    [Fact]
    public void AvoidsRockOnTheWay()
    {
        var finder = new GroundPathFinder(new Space((_, _) => 0, (x, _, y) => (x - 20) * (x - 20) + y * y < 9));
        var path = finder.Find(P(0, 0), P(40, 0));
        AssertWalkable(finder, path);
        Assert.True(path.Points.Count > 2);
    }

    // Камень поперёк всего пути (не обойти): высота 1,5 м, x от 50 до 52
    private static bool Stone(float x, float h, float y) => x > 49.4f && x < 52.6f && h < 1.5f;

    [Fact]
    public void JumpsOverStoneWithSingleJump()
    {
        var finder = new GroundPathFinder(new Space((_, _) => 0, Stone), new GroundPathOptions { Jumps = true });
        var path = finder.Find(P(30, 0), P(80, 0));
        Assert.True(path.Found, path.Problem);
        Assert.Single(path.Jumps);
        Assert.Equal(JumpKind.Single, path.Jumps.Values.Single());
    }

    [Fact]
    public void JumpsOnHighLedgeWithDoubleJump()
    {
        // Уступ 8 м: одинарный (+5 м) не достаёт
        var finder = new GroundPathFinder(new Space((x, _) => x >= 50 ? 8 : 0), new GroundPathOptions { Jumps = true });
        var path = finder.Find(P(30, 0), P(70, 0, 8));
        Assert.True(path.Found, path.Problem);
        Assert.Single(path.Jumps);
        Assert.Equal(JumpKind.Double, path.Jumps.Values.Single());
    }

    [Fact]
    public void JumpsOnLowLedgeWithSingleJump()
    {
        var finder = new GroundPathFinder(new Space((x, _) => x >= 50 ? 3 : 0), new GroundPathOptions { Jumps = true });
        var path = finder.Find(P(30, 0), P(70, 0, 3));
        Assert.True(path.Found, path.Problem);
        Assert.Single(path.Jumps);
        Assert.Equal(JumpKind.Single, path.Jumps.Values.Single());
    }

    [Fact]
    public void WithoutJumpsWallIsWall()
    {
        var finder = new GroundPathFinder(new Space((x, _) => x >= 50 ? 8 : 0));
        Assert.False(finder.Find(P(30, 0), P(70, 0, 8)).Found);
    }

    [Fact]
    public void LedgeTooHighForAnyJump()
    {
        var finder = new GroundPathFinder(new Space((x, _) => x >= 50 ? 12 : 0), new GroundPathOptions { Jumps = true });
        Assert.False(finder.Find(P(30, 0), P(70, 0, 12)).Found);
    }

    [Fact]
    public void GivesUpSearchOutOfTimeButKeepsStraight()
    {
        // 03.12: перс и ресурс в агре волка между ними — вся сетка дорогая, поиск шёл 74 с, бот стоял под ударами.
        // Не уложился в предел — прямая (она проходима) как есть
        var danger = new AirDanger(P(5, 0), 13, "Волк");
        var finder = new GroundPathFinder(new Space((_, _) => 0), new GroundPathOptions { Dangers = [danger], TimeLimit = TimeSpan.Zero });
        var path = finder.Find(P(0, 0), P(16, 0));

        Assert.True(path.Found, path.Problem);
        Assert.Equal(2, path.Points.Count);
    }

    [Fact]
    public void SaysOutOfTimeWhenNoStraight()
    {
        // Стена поперёк прямой с проходом сбоку: без поиска пути нет, предел вышел — так и говорим
        var finder = new GroundPathFinder(new Space((x, y) => x is > 9 and < 11 && y < 40 ? 50 : 0), new GroundPathOptions { TimeLimit = TimeSpan.Zero });
        var path = finder.Find(P(0, 0), P(20, 0));

        Assert.False(path.Found);
        Assert.Contains("не посчитался", path.Problem);
    }
}
