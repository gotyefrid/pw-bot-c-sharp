using System.Linq;
using Notes.Core.GameFiles;
using Notes.Core.Travel;
using Xunit;

namespace Notes.Tests.Travel;

// Кусок (32; 32) — x 0…32, y 0…32 мира; оси точек: x — восток, y — север, h — высота
public class NavTileBuilderTests
{
    private static readonly NavSettings Settings = new();

    private static NavProbe Mesh(IMapGeometry map, params (int X, int Y)[] tiles)
    {
        var builder = new NavTileBuilder(map, Settings);
        var built = (tiles.Length == 0 ? [(32, 32)] : tiles).Select(t => builder.BuildTile(t.X, t.Y)).ToList();
        Assert.All(built, t => Assert.Null(t.Error));
        return new NavProbe(builder.Grid, built);
    }

    [Fact]
    public void PlateWithRampIsReachableFloor()
    {
        var plate = Bricks.Box(8, 8, -1, 18, 18, 1.4f);
        var ramp = Bricks.Ramp(18, 10, -1, 24, 16, 1.4f, 0);
        var mesh = Mesh(new FakeMap((_, _) => 0, null, plate, ramp));

        Assert.Equal(NavArea.Ground, mesh.AreaAt(13, 13, 1.4f));
        Assert.Equal(NavArea.Ground, mesh.AreaAt(28, 4, 0));
        Assert.True(mesh.PathExists(28, 13, 0, 13, 13, 1.4f));

        // Без пандуса на плиту 1,4 м шагом не попасть
        var alone = Mesh(new FakeMap((_, _) => 0, null, plate));
        Assert.Equal(NavArea.Ground, alone.AreaAt(13, 13, 1.4f));
        Assert.False(alone.PathExists(28, 13, 0, 13, 13, 1.4f));
    }

    [Fact]
    public void BodyBelowGroundIsNotFloor()
    {
        // Плоский верх в 3 м под землёй: просвет до рельефа — рост с запасом, без «сплошного вниз» был бы подземный пол
        var mesh = Mesh(new FakeMap((_, _) => 0, null, Bricks.Box(8, 8, -6, 20, 20, -3)));

        Assert.Null(mesh.AreaAt(14, 14, -3));
        Assert.Equal(NavArea.Ground, mesh.AreaAt(14, 14, 0));
    }

    [Fact]
    public void WaterSurfaceIsFloorAndBottomIsNot()
    {
        // Глубоко (дно −3) до x = 40, мелко (−0,05) с x = 64; вода везде на 0
        static float Ground(float x, float _) => x < 40 ? -3 : x >= 64 ? -0.05f : -3 + (x - 40) / 24 * 2.95f;
        var mesh = Mesh(new FakeMap(Ground, (_, _) => 0), (32, 32), (34, 32));

        Assert.Equal(NavArea.Water, mesh.AreaAt(16, 16, 0));
        Assert.Null(mesh.AreaAt(16, 16, -3));
        // Мельче 0,1 м — суша
        Assert.Equal(NavArea.Ground, mesh.AreaAt(80, 16, 0));
    }

    [Fact]
    public void TreeAndWireAreNotPassable()
    {
        var trunk = Bricks.Box(14, 14, 0, 15, 15, 3, BrushKind.Tree);
        var crown = Bricks.Box(11, 11, 3, 18, 18, 6, BrushKind.Tree);
        var wire = Bricks.Wire(2, 30, 26, 1.6f);
        Assert.True(wire.Wire);
        var mesh = Mesh(new FakeMap((_, _) => 0, null, trunk, crown, wire));

        // Крона — не пол, ствол — не пройти, под кроной (просвет 3 м) — можно
        Assert.Null(mesh.AreaAt(14.5f, 14.5f, 6));
        Assert.Null(mesh.AreaAt(14.5f, 14.5f, 0));
        Assert.NotNull(mesh.AreaAt(17.5f, 14.5f, 0));
        // Под тросом в 1,6 м над землёй и рядом с ним не пройти, дальше раздутия, радиуса и полосы — можно
        Assert.Null(mesh.AreaAt(16, 26, 0));
        Assert.Null(mesh.AreaAt(16, 26 + 0.9f + 0.5f, 0));
        Assert.Equal(NavArea.Ground, mesh.AreaAt(16, 26 + 0.9f + 0.6f + 0.4f + 0.6f, 0));
    }

    [Fact]
    public void BandAlongWallIsWallBand()
    {
        var mesh = Mesh(new FakeMap((_, _) => 0, null, Bricks.Box(10, -20, -1, 12, 52, 5)));

        // Клетка, которой касается грань (12…12,25), и 4 клетки запаса (коробка 0,5 + запас 0,25 + клетка тела) — не пол, следующие
        // две клетки — полоса, дальше — земля
        Assert.Null(mesh.AreaAt(13.1f, 16, 0));
        Assert.Contains(NavArea.WallBand, Enumerable.Range(0, 8).Select(i => mesh.AreaAt(13.3f + i * 0.05f, 16, 0)));
        Assert.Equal(NavArea.Ground, mesh.AreaAt(14.5f, 16, 0));
        Assert.Equal(NavArea.Ground, mesh.AreaAt(20, 16, 0));
    }

    [Fact]
    public void NeighbourTilesAreSameGridAndStitch()
    {
        // Стена поперёк границы кусков x = 32: куски строятся отдельно (каждый со своей полосой геометрии) и в части
        var map = new FakeMap((x, y) => 0.02f * x + 0.01f * y, null, Bricks.Box(30, 4, -1, 34, 6, 3));
        var builder = new NavTileBuilder(map, Settings);
        var left = builder.BuildTile(31, 32);
        var right = builder.BuildTile(32, 32);

        // Квадрат 2 — x 0…1024, y 0…1024; часть 12 — нижняя левая (x 0…256, y 0…256), в ней кусок (32; 32)
        var part = builder.BuildPart(2, 12, 2);
        var same = part.Tiles.Single(t => t.X == 32 && t.Y == 32);
        Assert.Equal(right.Layers.Count, same.Layers.Count);
        for (var i = 0; i < same.Layers.Count; i++)
            Assert.Equal(right.Layers[i], same.Layers[i]);

        var mesh = new NavProbe(builder.Grid, [left, right]);
        Assert.True(mesh.PathExists(-16, 16, -0.16f, 16, 16, 0.48f));
        Assert.True(mesh.PathExists(-16, 2, -0.3f, 16, 2, 0.34f));
    }
}
