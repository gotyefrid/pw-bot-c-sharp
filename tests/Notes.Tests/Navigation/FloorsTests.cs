using System;
using System.Linq;
using System.Threading.Tasks;
using Notes.Core.GameFiles;
using Notes.Core.Navigation;
using Notes.Core.Profiles;
using Xunit;

namespace Notes.Tests.Navigation;

public class FloorsTests
{
    // Кирпич-коробка: x minX…maxX, y minY…maxY, высота low…high
    private static ConvexBrush Box(float minX, float minY, float low, float maxX, float maxY, float high, BrushKind kind = BrushKind.Model)
        => new(minX, low, minY, maxX, high, maxY,
        [
            new ConvexBrush.Plane(0, 1, 0, high), new ConvexBrush.Plane(0, -1, 0, -low),
            new ConvexBrush.Plane(1, 0, 0, maxX), new ConvexBrush.Plane(-1, 0, 0, -minX),
            new ConvexBrush.Plane(0, 0, 1, maxY), new ConvexBrush.Plane(0, 0, -1, -minY),
        ]) { Kind = kind };

    // Пандус вдоль x: верх от from (при x = minX) до to (при x = maxX), низ — low
    private static ConvexBrush Ramp(float minX, float minY, float low, float maxX, float maxY, float from, float to)
    {
        var k = (to - from) / (maxX - minX);
        return new ConvexBrush(minX, low, minY, maxX, to, maxY,
        [
            new ConvexBrush.Plane(-k, 1, 0, from - k * minX), new ConvexBrush.Plane(0, -1, 0, -low),
            new ConvexBrush.Plane(1, 0, 0, maxX), new ConvexBrush.Plane(-1, 0, 0, -minX),
            new ConvexBrush.Plane(0, 0, 1, maxY), new ConvexBrush.Plane(0, 0, -1, -minY),
        ]);
    }

    private static AirSpace Space(float ground, params ConvexBrush[] brushes) => new((_, _) => ground, brushes);

    private static float Slope(float degrees) => (float)Math.Tan(degrees * Math.PI / 180);

    private sealed class FlatSpace : IAirSpace
    {
        public float? Ground(float x, float y) => 3;
        public bool Blocked(float x, float h, float y, float radius) => x is > 0 and < 1;
    }

    [Fact]
    public void PlateOnGroundIsOneFloorOnTop()
    {
        var space = Space(0, Box(0, 0, -0.5f, 10, 10, 1.6f));

        var floor = Assert.Single(space.Floors(5, 5));
        Assert.Equal(new Floor(1.6f, FloorKind.Model, 0, float.PositiveInfinity), floor);
        Assert.True(floor.Standable);
        Assert.Equal(FloorKind.Ground, Assert.Single(space.Floors(20, 5)).Kind);
    }

    [Fact]
    public void RampFloorHasSlopeOfItsTop()
    {
        // 28°, как пандус к площадке 1,4 м в Городе Драконов
        var space = Space(0, Ramp(0, 0, -1, 4, 2, 0, 4 * Slope(28)));

        var floor = Assert.Single(space.Floors(2, 1));
        Assert.Equal(FloorKind.Model, floor.Kind);
        Assert.Equal(2 * Slope(28), floor.Height, 3);
        Assert.Equal(28, floor.Slope, 1);
        Assert.True(floor.Standable);
    }

    [Fact]
    public void BridgeOverRoadGivesTwoFloors()
    {
        var space = Space(0, Box(0, 0, 3, 10, 4, 3.5f));

        var floors = space.Floors(5, 2);
        Assert.Equal(new[] { 0f, 3.5f }, floors.Select(f => f.Height));
        Assert.Equal(3, floors[0].Clearance, 3);
        Assert.All(floors, f => Assert.True(f.Standable));
    }

    [Fact]
    public void BodyBelowGroundIsNoFloor()
    {
        var floor = Assert.Single(Space(1, Box(0, 0, -2, 10, 10, 0.5f)).Floors(5, 5));
        Assert.Equal(new Floor(1, FloorKind.Ground, 0, float.PositiveInfinity), floor);
    }

    [Fact]
    public void RampStartingBelowGroundIsGroundUntilItRises()
    {
        // Начало пандуса в земле (как 219,05 при рельефе 219,61): ниже рельефа — пол рельеф, выше — верх пандуса
        var space = Space(1, Ramp(0, 0, 0, 4, 2, 0, 2));

        Assert.Equal(new[] { (1f, FloorKind.Ground) }, space.Floors(1, 1).Select(f => (f.Height, f.Kind)));
        Assert.Equal(new[] { (1.5f, FloorKind.Model) }, space.Floors(3, 1).Select(f => (f.Height, f.Kind)));
    }

    [Fact]
    public void StackOfBodiesIsOneSolid()
    {
        // Стена на плите (между ними щель 5 мм — всё равно одно целое): под стеной пола нет, только её верх
        var space = Space(0, Box(0, 0, 0, 10, 10, 1), Box(4, 0, 1.005f, 6, 10, 5));

        Assert.Equal(new[] { 5f }, space.Floors(5, 5).Select(f => f.Height));
        Assert.Equal(new[] { 1f }, space.Floors(2, 5).Select(f => f.Height));
    }

    [Fact]
    public void LowCeilingIsNoPlaceToStand()
    {
        // Стол: под ним 1 м — не встать, на нём — можно; навес в 1,5 м над плитой — на плите под ним не встать
        var space = Space(0, Box(0, 0, 1, 2, 2, 1.1f), Box(10, 0, 0, 14, 4, 0.5f), Box(10, 0, 2, 14, 4, 2.2f));

        var table = space.Floors(1, 1);
        Assert.Equal(new[] { 0f, 1.1f }, table.Select(f => f.Height));
        Assert.False(table[0].Standable);
        Assert.True(table[1].Standable);

        var plate = space.Floors(12, 2);
        Assert.Equal(1.5f, plate[0].Clearance, 3);
        Assert.False(plate[0].Standable);
        Assert.True(plate[1].Standable);
    }

    [Fact]
    public void SteepTopIsNoPlaceToStand()
    {
        // Скос 70° (ребро тела): пол в списке есть, но стоять на нём нельзя
        var floor = Assert.Single(Space(0, Ramp(0, 0, -1, 2, 2, 0, 2 * Slope(70))).Floors(1, 1));
        Assert.Equal(70, floor.Slope, 1);
        Assert.False(floor.Standable);
    }

    [Fact]
    public void TreeIsNeverFloorButStillBlocks()
    {
        var space = Space(0, Box(0, 0, 0, 2, 2, 5, BrushKind.Tree), Box(0, 0, 1, 2, 2, 1.5f, BrushKind.Tree));

        Assert.Equal(new Floor(0, FloorKind.Ground, 0, float.PositiveInfinity), Assert.Single(space.Floors(1, 1)));
        Assert.True(space.Blocked(1, 1, 1, 0.1f));
    }

    [Fact]
    public void WaterSurfaceIsFloorAndBridgeAboveIt()
    {
        // Мост над водой, как у (1794,5; 1090): вода 216, дно 204, настил 218,04…218,54
        var water = SceneWater.Of([new SceneWater.Area(1, -50, -50, 100, 1, 1, 216, [1])]);
        var space = new AirSpace((_, _) => 204, [Box(0, 0, 218.04f, 10, 4, 218.54f)], water);

        Assert.Equal(new Floor(216, FloorKind.Water, 0, float.PositiveInfinity), Assert.Single(space.Floors(20, 2)));
        var under = space.Floors(5, 2);
        Assert.Equal(new[] { (216f, FloorKind.Water), (218.54f, FloorKind.Model) }, under.Select(f => (f.Height, f.Kind)));
        Assert.Equal(2.04f, under[0].Clearance, 3);

        // Опора с моста — мост; из-под воды рядом с мостом — поверхность (всплывает), под низким мостом — нет
        Assert.Equal(218.54f, space.Support(5, 2, 218.54f)?.Height);
        Assert.Equal(FloorKind.Water, space.Support(20, 2, 210)?.Kind);
        Assert.Null(space.Support(5, 2, 210));
    }

    [Fact]
    public void GroundSlopeFromNeighbourHeights()
    {
        var space = new AirSpace((x, _) => x * Slope(30), []);
        var floor = Assert.Single(space.Floors(5, 5));
        Assert.Equal(30, floor.Slope, 1);
        Assert.True(floor.Standable);
    }

    [Fact]
    public void SupportHoldsOnStepsWithGaps()
    {
        // Ступени шириной 0,5 м с зазорами 0,5 м: центр над зазором — перс всё равно на ступени, а не на земле
        var space = Space(0, Box(0, 0, 0, 0.5f, 4, 1), Box(1, 0, 0, 1.5f, 4, 1), Box(2, 0, 0, 2.5f, 4, 1.3f));

        Assert.Equal(new[] { 0f }, space.Floors(0.75f, 2).Select(f => f.Height));
        Assert.Equal(1f, space.Support(0.75f, 2, 1)?.Height);
        // Над следующим зазором — уже выше на 0,3 (в пределах шага)
        Assert.Equal(1.3f, space.Support(1.75f, 2, 1)?.Height);
    }

    [Fact]
    public void SupportHoldsAtPlateEdge()
    {
        var space = Space(0, Box(0, 0, 0, 10, 10, 1.4f));

        Assert.Equal(1.4f, space.Support(10.3f, 5, 1.4f)?.Height);
        Assert.Equal(new Floor(0, FloorKind.Ground, 0, float.PositiveInfinity), space.Support(10.6f, 5, 1.4f));
    }

    [Fact]
    public void SupportStepsOnlyOnLowLedge()
    {
        // С земли у края уступа: 0,5 м — уже на нём, 0,7 м — нет (стена)
        Assert.Equal(0.5f, Space(0, Box(10, 0, 0, 20, 10, 0.5f)).Support(9.8f, 5, 0)?.Height);
        Assert.Equal(0f, Space(0, Box(10, 0, 0, 20, 10, 0.7f)).Support(9.8f, 5, 0)?.Height);
        // Ниже ног — любой: со спины уступа — вниз
        Assert.Equal(0.7f, Space(0, Box(10, 0, 0, 20, 10, 0.7f)).Support(15, 5, 3)?.Height);
    }

    [Fact]
    public void SupportNoneInsideWall()
    {
        Assert.Null(Space(0, Box(0, 0, -1, 10, 10, 5)).Support(5, 5, 0));
    }

    [Fact]
    public void SpaceWithoutFloorsHasGroundOnly()
    {
        var space = new FlatSpace();

        Assert.Equal(new Floor(3, FloorKind.Ground, 0, float.PositiveInfinity), Assert.Single(space.FloorsAt(0.5f, 0)));
        Assert.Equal(3f, space.SupportAt(0.5f, 0, 3)?.Height);
        Assert.Null(space.SupportAt(0.5f, 0, 2));
    }

    [Fact]
    public void CachedFloorsSameFromManyThreads()
    {
        // Пандус 0 → 10 на 40 м: верх при x — x / 4; над ним крыша 12…12,5
        var space = Space(0, Ramp(0, 0, -1, 40, 40, 0, 10), Box(0, 0, 12, 40, 40, 12.5f));

        Parallel.For(0, 8, _ =>
        {
            for (var round = 0; round < 3; round++)
                for (var i = 0; i < 160; i++)
                {
                    var got = space.Floors(i * 0.25f, 20);
                    Assert.Equal(2, got.Count);
                    Assert.InRange(got[0].Height, i / 16f - 1e-3f, i / 16f + 1e-3f);
                    Assert.Equal(12.5f, got[1].Height);
                }
        });
    }

    // Город Драконов (1.3.6): площадка 1,4 м, на неё с востока пандус
    [Fact]
    public void RealClient136PlateAndRamp()
    {
        var space = RealSpace("comeback136", "NOTES_COMEBACK136_DIR", 1724, 1103);

        Assert.Equal((221f, FloorKind.Model), Top(space, 1724, 1103));
        Assert.Equal(219.61f, space.Ground(1724, 1103)!.Value, 2);
        var ramp = Assert.Single(space.Floors(1729, 1103), f => f.Standable);
        Assert.Equal(FloorKind.Model, ramp.Kind);
        Assert.InRange(ramp.Slope, 26, 31);
        Assert.InRange(ramp.Height, 219.61f, 221f);
    }

    // Плита главного 06.12 на 1.4.6: верх 221,20 над рельефом 219,61
    [Fact]
    public void RealClient146Plate()
    {
        var space = RealSpace("comeback146", "NOTES_COMEBACK146_DIR", 1698, 997);

        Assert.Equal((221.2f, FloorKind.Model), Top(space, 1698, 997));
    }

    private static (float, FloorKind) Top(AirSpace space, float x, float y)
    {
        var floor = Assert.Single(space.Floors(x, y), f => f.Standable);
        return ((float)Math.Round(floor.Height, 2), floor.Kind);
    }

    private static AirSpace RealSpace(string server, string variable, float x, float y)
    {
        var directory = Environment.GetEnvironmentVariable(variable);
        Assert.SkipUnless(System.IO.Directory.Exists(directory), $"Не задана {variable} — папка element клиента {server}");
        var format = new ProfileCatalog().Load(server).Data.GameFiles.Pck;
        var map = AirMap.Open(directory!, GuidePoints.MainWorld, format, out var problem);
        Assert.True(map is not null, problem);
        return map!.Space(x - 20, y - 20, x + 20, y + 20);
    }
}
