using System;
using System.Linq;
using Notes.Core.Navigation;
using Notes.Core.World;
using Xunit;

namespace Notes.Tests.Navigation;

public class AirPathFinderTests
{
    // Воздух из функций: высота земли и «тело в точке» (без раздувания — шар перса учтён в самой функции)
    private sealed class Space(Func<float, float, float?> ground, Func<float, float, float, bool>? blocked = null) : IAirSpace
    {
        public float? Ground(float x, float y) => ground(x, y);
        public bool Blocked(float x, float h, float y, float radius) => blocked?.Invoke(x, h, y) ?? false;
    }

    private static Position P(float x, float y, float h) => new(x, h, y);

    // Гора-конус: вершина 100 м в (100; 0), подножие радиусом 60 м
    private static float? Cone(float x, float y)
        => Math.Max(0, 100 - (float)Math.Sqrt((x - 100) * (x - 100) + y * y) * 100 / 60);

    // Хребет поперёк пути: высота 80 м при |x − 100| < 15, по y — от −40 до 40 (дальше равнина)
    private static float? Ridge(float x, float y) => Math.Abs(x - 100) < 15 && Math.Abs(y) < 40 ? 80 : 0;

    private static void AssertFlyable(AirPathFinder finder, AirPathResult path)
    {
        Assert.True(path.Found, path.Problem);
        for (var i = 1; i < path.Points.Count; i++)
            Assert.True(finder.SegmentFree(path.Points[i - 1], path.Points[i], i == 1, i == path.Points.Count - 1),
                $"отрезок {path.Points[i - 1]} → {path.Points[i]} задевает землю или тело");
    }

    [Fact]
    public void FliesStraightOverFlatGround()
    {
        var finder = new AirPathFinder(new Space((_, _) => 0));
        var path = finder.Find(P(0, 0, 20), P(200, 30, 25));
        Assert.Equal(2, path.Points.Count);
        Assert.Equal(0, path.Explored);
    }

    [Fact]
    public void TakesOffFromGroundAndLandsAtResourceOnGround()
    {
        // Перс стоит на земле, ресурс лежит на земле, между ними — ровно: прямая у самой земли допустима только у концов
        var finder = new AirPathFinder(new Space((_, _) => 0));
        var path = finder.Find(P(0, 0, 0), P(200, 0, 0));
        AssertFlyable(finder, path);
        Assert.True(path.Points.Count > 2, "весь путь в полуметре над землёй — запас не соблюдён");
        Assert.All(path.Points.Skip(1).Take(path.Points.Count - 2), p => Assert.True(p.Height >= 3));
    }

    [Fact]
    public void GoesAroundNarrowHillInsteadOfClimbingIt()
    {
        var finder = new AirPathFinder(new Space(Cone));
        var path = finder.Find(P(0, 0, 10), P(200, 0, 10));
        AssertFlyable(finder, path);
        Assert.True(path.Climb < 30, $"полез на гору: набор {path.Climb:0} м");
        Assert.True(path.Points.Any(p => Math.Abs(p.Y) > 40), "не обошёл сбоку");
    }

    [Fact]
    public void ClimbsOverWideRidgeWhenGoingAroundIsLonger()
    {
        // Хребет 80 м, но в обход по y надо уйти на 40+ м в сторону — при дешёвом подъёме поверху выгоднее
        var finder = new AirPathFinder(new Space(Ridge), new AirPathOptions { ClimbCost = 1 });
        var path = finder.Find(P(0, 0, 70), P(200, 0, 70));
        AssertFlyable(finder, path);
        Assert.True(path.Points.Max(p => p.Height) >= 83, "не поднялся над хребтом");
    }

    [Fact]
    public void ExpensiveClimbMakesBotGoAroundRidge()
    {
        var finder = new AirPathFinder(new Space(Ridge), new AirPathOptions { ClimbCost = 6 });
        var path = finder.Find(P(0, 0, 10), P(200, 0, 10));
        AssertFlyable(finder, path);
        Assert.True(path.Points.Max(p => p.Height) < 40, "полез поверху, хотя подъём дорогой");
    }

    [Fact]
    public void AvoidsTallTreeOnTheLine()
    {
        // Ствол-столб радиусом 3 м и высотой 40 м посреди пути на высоте полёта
        var finder = new AirPathFinder(new Space((_, _) => 0, (x, h, y) => (x - 100) * (x - 100) + y * y < 16 && h < 40));
        var path = finder.Find(P(0, 0, 15), P(200, 0, 15));
        AssertFlyable(finder, path);
        Assert.True(path.Points.Count > 2);
    }

    [Fact]
    public void FliesAroundAggroSphereWhenAsked()
    {
        var danger = new AirDanger(P(100, 0, 15), 20);
        var finder = new AirPathFinder(new Space((_, _) => 0), new AirPathOptions { Dangers = [danger] });
        var path = finder.Find(P(0, 0, 15), P(200, 0, 15));
        AssertFlyable(finder, path);
        Assert.True(path.Points.Count > 2, "полетел сквозь агр");
        for (var i = 1; i < path.Points.Count; i++)
            Assert.Equal(0, finder.DangerLength(path.Points[i - 1], path.Points[i]));
    }

    // Моб стоит на ровной земле посреди прямой: шар агра 20 м, верх шара — 20 м над землёй
    private static AirDanger Snake(bool onGround, float y = 0) => new(P(100, y, 0), 20, "Змея", 1, onGround);

    private static string Text(AirPathResult path) => string.Join(" ", path.Points.Select(p => $"({p.X:0};{p.Y:0};h{p.Height:0})"));

    [Fact]
    public void FliesOverGroundMobInsteadOfPassingBeside()
    {
        // Обход сбоку и поверху почти одной длины: у наземного моба сбоку дороже — поверху, выше верха шара
        var finder = new AirPathFinder(new Space((_, _) => 0), new AirPathOptions { Dangers = [Snake(true)] });
        var path = finder.Find(P(0, 0, 5), P(200, 0, 5));
        AssertFlyable(finder, path);
        for (var i = 1; i < path.Points.Count; i++)
            Assert.Equal(0, finder.DangerLength(path.Points[i - 1], path.Points[i]));
        Assert.True(path.Points.Max(p => p.Height) >= 20, $"не поверху: {Text(path)}");
        Assert.All(path.Points, p => Assert.True(Math.Abs(p.Y) < 5, $"ушёл в сторону: {Text(path)}"));
    }

    [Fact]
    public void FlyingMobKeepsOldPath()
    {
        // Летающий моб: полосы нет — путь тот же, что и без неё (здесь — наискосок сбоку, ниже верха шара)
        var options = new AirPathOptions { Dangers = [Snake(false)] };
        var path = new AirPathFinder(new Space((_, _) => 0), options).Find(P(0, 0, 5), P(200, 0, 5));
        var old = new AirPathFinder(new Space((_, _) => 0), options with { NearBand = 0 }).Find(P(0, 0, 5), P(200, 0, 5));
        Assert.True(path.Found, path.Problem);
        Assert.Equal(old.Points, path.Points);
        Assert.True(path.Points.Max(p => p.Height) < 20, $"полетел поверху: {Text(path)}");
    }

    [Fact]
    public void PassesBesideGroundMobWhenCeilingIsLow()
    {
        // Потолок ниже верха шара: поверху не пролететь — сбоку, но путь есть и в агр не заходит
        var finder = new AirPathFinder(new Space((_, _) => 0), new AirPathOptions { Dangers = [Snake(true)], Ceiling = 15 });
        var path = finder.Find(P(0, 0, 5), P(200, 0, 5));
        AssertFlyable(finder, path);
        for (var i = 1; i < path.Points.Count; i++)
            Assert.Equal(0, finder.DangerLength(path.Points[i - 1], path.Points[i]));
        Assert.All(path.Points, p => Assert.True(p.Height <= 15.01f, $"выше потолка: {Text(path)}"));
        Assert.True(path.Points.Any(p => Math.Abs(p.Y) > 10), $"не обошёл сбоку: {Text(path)}");
    }

    [Fact]
    public void GroundMobFarFromLineKeepsStraightPath()
    {
        // Моб в 60 м от прямой: до края его шара 40 м, полоса (10 м) прямую не задевает — летим прямо
        var finder = new AirPathFinder(new Space((_, _) => 0), new AirPathOptions { Dangers = [Snake(true, 60)] });
        var path = finder.Find(P(0, 0, 5), P(200, 0, 5));
        Assert.Equal(2, path.Points.Count);
        Assert.Equal(0, path.Explored);
    }

    [Fact]
    public void FromMobsMarksGroundMobs()
    {
        NpcInfo Mob(uint wid, Habitat? habitat) => new(0, wid, NpcKind.Mob, NpcState.Standing, 0, P(wid * 50, 0, 0), "Моб", 0)
            { Aggressive = true, AggroRadius = 10, Habitat = habitat };
        var dangers = AirDanger.FromMobs([Mob(1, Habitat.Ground), Mob(2, Habitat.Ground | Habitat.Water), Mob(3, null),
            Mob(4, Habitat.Air), Mob(5, Habitat.Ground | Habitat.Air), Mob(6, Habitat.Water)], 5);
        Assert.Equal([true, true, true, false, false, false], dangers.Select(d => d.OnGround));
    }

    [Fact]
    public void IgnoresAggroWhenNotAsked()
    {
        var finder = new AirPathFinder(new Space((_, _) => 0));
        var path = finder.Find(P(0, 0, 15), P(200, 0, 15));
        Assert.Equal(2, path.Points.Count);
    }

    [Fact]
    public void ReportsNoPathWhenGoalIsInsideMountain()
    {
        var finder = new AirPathFinder(new Space((x, _) => x > 150 ? 500 : 0), new AirPathOptions { Ceiling = 200 });
        var path = finder.Find(P(0, 0, 15), P(200, 0, 15));
        Assert.False(path.Found);
    }

    [Fact]
    public void HoldsCruiseHeightAndDescendsToGoal()
    {
        // С земли на землю за 400 м, высота перелёта 40: посередине пути — на ней, а не у самой земли
        var finder = new AirPathFinder(new Space((_, _) => 0), new AirPathOptions { Cruise = 40 });
        var path = finder.Find(P(0, 0, 0), P(400, 0, 0));
        AssertFlyable(finder, path);
        Assert.True(path.Points.Max(p => p.Height) >= 37, $"не поднялся: выше всего {path.Points.Max(p => p.Height):0} м");
        Assert.True(path.Climb < 60, $"лишний набор: {path.Climb:0} м");
    }

    [Fact]
    public void ShortTripIgnoresCruiseHeight()
    {
        // 50 м по горизонтали, а подниматься на 40 — не окупается: прямо
        var finder = new AirPathFinder(new Space((_, _) => 0), new AirPathOptions { Cruise = 40 });
        var path = finder.Find(P(0, 0, 10), P(50, 0, 10));
        Assert.Equal(2, path.Points.Count);
    }

    [Fact]
    public void CruiseAboveCeilingFliesAtCeiling()
    {
        var finder = new AirPathFinder(new Space((_, _) => 0), new AirPathOptions { Cruise = 900, Ceiling = 60 });
        var path = finder.Find(P(0, 0, 10), P(400, 0, 10));
        AssertFlyable(finder, path);
        Assert.All(path.Points, p => Assert.True(p.Height <= 60.01f, $"выше потолка: {p.Height:0} м"));
        Assert.True(path.Points.Max(p => p.Height) >= 55, "не поднялся до потолка");
    }

    [Fact]
    public void DefaultCeilingIsGameCeiling() => Assert.Equal(AirPathOptions.MapCeiling, new AirPathOptions().Ceiling);
}
