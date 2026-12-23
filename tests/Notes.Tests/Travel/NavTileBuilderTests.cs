using System;
using System.Collections.Generic;
using System.Linq;
using DotRecast.Detour.TileCache;
using DotRecast.Detour.TileCache.Io.Compress;
using Notes.Core.GameFiles;
using Notes.Tests.GameFiles;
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
    public void LinkUnderSlopeIsNotTiedToItsTop()
    {
        // Наклонная плита (верх 14,3 м у x = 32 … 0,3 м у x = 60, там под ней яма) над площадью в соседнем куске: коробка её многоугольника достаёт до земли,
        // но конец перехода под ней — на земле, а не на плите в 14 м выше
        const float k = 0.5f;
        var slab = new ConvexBrush(32, -0.2f, 4, 60, 14.3f, 28,
        [
            new ConvexBrush.Plane(k, 1, 0, 14.3f + k * 32), new ConvexBrush.Plane(-k, -1, 0, -(13.8f + k * 32)),
            new ConvexBrush.Plane(1, 0, 0, 60), new ConvexBrush.Plane(-1, 0, 0, -32),
            new ConvexBrush.Plane(0, 0, 1, 28), new ConvexBrush.Plane(0, 0, -1, -4),
        ]);
        var builder = new NavTileBuilder(new FakeMap((x, _) => x > 56 ? -3 : 0, null, slab), Settings);
        var mesh = new NavProbe(builder.Grid, [builder.BuildTile(32, 32), builder.BuildTile(33, 32)],
            [new NavLink(NavLinkKind.Descent, 28, 0, 16, 34, 0, 16, NavLinkFinder.Radius)]);

        Assert.Equal(NavArea.Ground, mesh.AreaAt(40, 16, 10.3f));
        Assert.True(mesh.PathExists(28, 16, 0, 36, 16, 0));
        Assert.False(mesh.PathExists(28, 16, 0, 40, 16, 10.3f));
    }

    [Fact]
    public void FloorUnderDeckNeedsClearanceOfTallestHost()
    {
        // Рост — у самого высокого перса (2,1 м): под настилом с просветом 2,0 сетки нет, с 2,2 — есть
        Assert.Equal(21, Settings.WalkableHeightCells);
        var tight = Mesh(new FakeMap((_, _) => 0, null, Bricks.Box(4, 4, 2.0f, 28, 28, 2.3f)));
        Assert.Null(tight.AreaAt(16, 16, 0));
        Assert.Equal(NavArea.Ground, tight.AreaAt(16, 16, 2.3f));

        var roomy = Mesh(new FakeMap((_, _) => 0, null, Bricks.Box(4, 4, 2.2f, 28, 28, 2.5f)));
        Assert.Equal(NavArea.Ground, roomy.AreaAt(16, 16, 0));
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
    public void PillarFromBottomAboveWaterIsAvoided()
    {
        // Столб 2×2 от дна (−3) до +2 над поверхностью: сетка его видит — на нём пола воды нет, путь по воде идёт в обход
        var pillar = Bricks.Box(15, 15, -3, 17, 17, 2);
        var mesh = Mesh(new FakeMap((_, _) => -3, (_, _) => 0, pillar));

        Assert.Equal(NavArea.Water, mesh.AreaAt(8, 16, 0));
        Assert.Null(mesh.AreaAt(16, 16, 0));
        Assert.True(mesh.PathExists(8, 16, 0, 24, 16, 0));
    }

    [Fact]
    public void FordIsWalkedOnItsBottomAndDeepWaterOnSurface()
    {
        // Вода на 0; к югу от y = 16 дно −1 (брод), к северу — −3 (глубоко)
        var mesh = Mesh(new FakeMap((_, y) => y < 16 ? -1 : -3, (_, _) => 0));

        // Брод: пол — дно, вид — суша; поверхность воды над ним не пол
        Assert.Equal(NavArea.Ground, mesh.AreaAt(16, 2, -1, 0.15f));
        Assert.NotEqual(NavArea.Water, mesh.AreaAt(16, 2, 0, 0.15f));
        // Глубоко — как раньше: пол на поверхности, вид «вода», дна нет
        Assert.Equal(NavArea.Water, mesh.AreaAt(16, 26, 0));
        Assert.Null(mesh.AreaAt(16, 26, -3));
    }

    [Fact]
    public void BodyOnFordBottomIsAvoided()
    {
        // Камень 2×2 на дне брода глубиной 1 м, верх на 0,2 м под водой: на суше такой же камень (выше ступеньки) — преграда
        var rock = Bricks.Box(15, 15, -1, 17, 17, -0.2f);
        var mesh = Mesh(new FakeMap((_, _) => -1, (_, _) => 0, rock));

        Assert.Equal(NavArea.Ground, mesh.AreaAt(8, 16, -1, 0.15f));
        Assert.Null(mesh.AreaAt(16, 16, -1, 0.15f));
        Assert.Null(mesh.AreaAt(16, 16, 0));
        Assert.True(mesh.PathExists(8, 16, -1, 24, 16, -1));
    }

    [Fact]
    public void GentleBankIntoDeepWaterStaysConnected()
    {
        // Берег отлогий (дно уходит на 0,1 м на метр): брод у берега и глубокая вода дальше связаны — в озеро можно войти шагом
        var mesh = Mesh(new FakeMap((x, _) => x < 8 ? 0 : -0.1f * (x - 8), (x, _) => x < 8 ? null : 0));

        Assert.Equal(NavArea.Ground, mesh.AreaAt(4, 16, 0));
        Assert.Equal(NavArea.Water, mesh.AreaAt(28, 16, 0));
        Assert.True(mesh.PathExists(4, 16, 0, 28, 16, 0));
        Assert.True(mesh.PathExists(28, 16, 0, 4, 16, 0));
    }

    [Fact]
    public void BodyUnderDeepWaterBlocksSwimmerOnlyIfHigherThanHisLegs()
    {
        // Глубина 3 м. Перс плывёт ногами на 1,4…1,75 м ниже поверхности: кирпич 2×2 высотой 2 м (верх на 1 м под водой) ему мешает —
        // пола над ним нет, путь в обход; низкий кирпич (0,5 м, верх на 2,5 м под водой) — нет, пол над ним есть и путь прямо
        var tall = Mesh(new FakeMap((_, _) => -3, (_, _) => 0, Bricks.Box(15, 15, -3, 17, 17, -1)));
        Assert.Equal(NavArea.Water, tall.AreaAt(8, 16, 0));
        Assert.Null(tall.AreaAt(16, 16, 0));
        Assert.True(tall.PathExists(8, 16, 0, 24, 16, 0));

        var low = Mesh(new FakeMap((_, _) => -3, (_, _) => 0, Bricks.Box(15, 15, -3, 17, 17, -2.5f)));
        Assert.Equal(NavArea.Water, low.AreaAt(16, 16, 0));

        // Дно на 1,5 м: перс ещё идёт по нему, камень в ступеньку (0,5 м) не мешает, в метр — мешает
        var step = Mesh(new FakeMap((_, _) => -1.5f, (_, _) => 0, Bricks.Box(15, 15, -1.5f, 17, 17, -1)));
        Assert.Equal(NavArea.Water, step.AreaAt(16, 16, 0));
        var high = Mesh(new FakeMap((_, _) => -1.5f, (_, _) => 0, Bricks.Box(15, 15, -1.5f, 17, 17, -0.5f)));
        Assert.Null(high.AreaAt(16, 16, 0));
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

    // Карта из настоящего TerrainHeights (блок 64 м, шаг 2 м): только блок x 0…64, y 0…64; воды и тел нет
    private sealed class TerrainMap(TerrainHeights terrain) : IMapGeometry
    {
        public float Width => 2048;
        public float Height => 2048;
        public float GroundStep => terrain.Cell;
        public float? GroundAt(float x, float y) => terrain.GroundAt(x, y);
        public float? WaterSurfaceAt(float x, float y) => null;
        public IReadOnlyList<ConvexBrush> BodiesIn(float minX, float minY, float maxX, float maxY) => [];
    }

    [Fact]
    public void SaddleFloorFollowsTerrainDiagonal()
    {
        // Клетка x 10…12, y 10…12: северо-запад (10; 12) и юго-восток (12; 10) выше на 0,5 м, остальное — ровно 0
        const int grid = 32, n = grid + 1;
        var heights = new float[n * n];
        heights[26 * n + 5] = 0.5f; // строка с севера: y = 64 − 2·i
        heights[27 * n + 6] = 0.5f;
        var terrain = new TerrainHeights(2048, 2048, 64, grid, quad => quad == 2 ? TerrainHeightsTests.Tile(15, 16, heights) : null);
        var builder = new NavTileBuilder(new TerrainMap(terrain), Settings);
        var tile = builder.BuildTile(32, 32);
        Assert.Null(tile.Error);

        var expected = terrain.GroundAt(11, 11)!.Value;
        Assert.Equal(0.5f, expected, 3);
        var layer = DtTileCacheBuilder.DecompressTileCacheLayer(DtTileCacheCompressorFactory.Shared.Create(0), tile.Layers.Single(), NavTileBuilder.Storage.Order,
            NavTileBuilder.Storage.Compatibility);
        var at = (int)((11 - layer.header.bmin.X) / Settings.Cell) + (int)((11 - layer.header.bmin.Z) / Settings.Cell) * layer.header.width;
        var floor = layer.header.bmin.Y + layer.heights[at] * Settings.CellHeight;
        Assert.InRange(floor, expected - Settings.CellHeight, expected + Settings.CellHeight);
    }

    private static DtTileCacheLayer Decompress(byte[] layer)
        => DtTileCacheBuilder.DecompressTileCacheLayer(DtTileCacheCompressorFactory.Shared.Create(0), layer, NavTileBuilder.Storage.Order,
            NavTileBuilder.Storage.Compatibility);

    [Fact]
    public void LongSteepSlopeIsCutIntoLayersThatStitch()
    {
        // Плоскость 45° вдоль x: на куске 32 м перепад 32 м — выше байта высоты слоя (25,5 м), слой режется по высоте на несколько
        var steep = new NavTileBuilder(new FakeMap((x, _) => x - 16, null), Settings).BuildTile(32, 32);
        Assert.Null(steep.Error);
        Assert.True(steep.Layers.Count > 1, $"слоёв {steep.Layers.Count}");
        Assert.All(steep.Layers, l => Assert.True(Decompress(l).header.hmax - Decompress(l).header.hmin < 255));

        // Швы между слоями проходимы: от низа склона до верха путь по сетке есть
        var builder = new NavTileBuilder(new FakeMap((x, _) => x - 16, null), Settings);
        var mesh = new NavProbe(builder.Grid, [steep]);
        Assert.True(mesh.PathExists(2, 16, -14, 30, 16, 14));
        Assert.True(mesh.PathExists(30, 16, 14, 2, 16, -14));

        // 30° вдоль оси: перепад 18,5 м — слой один, ничего не режется
        var gentle = new NavTileBuilder(new FakeMap((x, _) => 0.577f * (x - 16), null), Settings).BuildTile(32, 32);
        Assert.Null(gentle.Error);
        Assert.Single(gentle.Layers);
    }

    [Fact]
    public void PathFindsWayUpSlopeLongerThanLayerDrop()
    {
        // Склон 45° на несколько кусков: 60 м по x — 60 м подъёма, кусок режется на слои, путь — почти по прямой вдоль склона
        using var world = new NavWorld((490, 500, 550, 540), (x, _) => x - 520);
        var up = world.Path(494, 520, -26, 546, 520, 26);
        Assert.Equal(NavRouteStatus.Found, up.Status);
        Assert.InRange(up.Length, 52 * 1.414f - 1, 52 * 1.414f * 1.1f);
        var down = world.Path(546, 520, 26, 494, 520, -26);
        Assert.Equal(NavRouteStatus.Found, down.Status);
    }

    [Fact]
    public void SlabHighAboveSteepSlopeKeepsItsLayer()
    {
        // Склон 45° и высоко над ним — плита с верхом на 30 м: ошибок нет, у плиты свой слой
        var slab = Bricks.Box(8, 8, 29, 20, 20, 30);
        var tile = new NavTileBuilder(new FakeMap((x, _) => x - 16, null, slab), Settings).BuildTile(32, 32);

        Assert.Null(tile.Error);
        Assert.Contains(tile.Layers, l => Decompress(l).header.bmax.Y is > 29 and < 31);
        Assert.All(tile.Layers, l => Assert.True(Decompress(l).header.hmax - Decompress(l).header.hmin < 255));
    }

    // Хеш слоёв куска: нарезка по высоте не должна менять куски, где перепад слоя не дошёл до предела
    private static string LayersHash(NavTile tile)
    {
        using var sha = System.Security.Cryptography.SHA256.Create();
        foreach (var layer in tile.Layers)
            sha.TransformBlock(layer, 0, layer.Length, null, 0);
        sha.TransformFinalBlock([], 0, 0);
        return string.Concat(sha.Hash!.Take(8).Select(b => b.ToString("x2")));
    }

    [Fact]
    public void OrdinaryTilesAreBuiltAsBeforeLayerCutting()
    {
        var plate = Bricks.Box(8, 8, -1, 18, 18, 1.4f);
        var ramp = Bricks.Ramp(18, 10, -1, 24, 16, 1.4f, 0);
        var deck = Bricks.Box(4, 4, 2.2f, 28, 28, 2.5f);
        var cases = new (string Name, FakeMap Map, string Hash)[]
        {
            ("плоская", new FakeMap((_, _) => 0), "7d2e65a845f0b207"),
            ("холм", new FakeMap((x, y) => 4 * (float)(Math.Sin(x / 5) * Math.Cos(y / 7))), "bf259c9327f5e186"),
            ("склон 30°", new FakeMap((x, _) => 0.577f * (x - 16)), "1476fea721630b02"),
            ("плита с пандусом", new FakeMap((_, _) => 0, null, plate, ramp), "0a3ff7cd8a1697b2"),
            ("настил над землёй", new FakeMap((x, _) => 0.05f * x, null, deck), "cab7a1abe4b43cda"),
        };
        var wrong = new List<string>();
        foreach (var (name, map, hash) in cases)
        {
            var tile = new NavTileBuilder(map, Settings).BuildTile(32, 32);
            if (tile.Error is not null || LayersHash(tile) != hash)
                wrong.Add($"{name}: {LayersHash(tile)} {tile.Error}");
        }
        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }

    // Рельеф, который бросает исключение в одном месте (середина куска (32; 32): x 12…20, y 12…20)
    private sealed class BrokenMap(FakeMap inner) : IMapGeometry
    {
        public float Width => inner.Width;
        public float Height => inner.Height;
        public float GroundStep => inner.GroundStep;

        public float? GroundAt(float x, float y)
            => x is >= 12 and <= 20 && y is >= 12 and <= 20 ? throw new InvalidOperationException("плохая точка") : inner.GroundAt(x, y);

        public float? WaterSurfaceAt(float x, float y) => inner.WaterSurfaceAt(x, y);
        public IReadOnlyList<ConvexBrush> BodiesIn(float minX, float minY, float maxX, float maxY) => inner.BodiesIn(minX, minY, maxX, maxY);
    }

    [Fact]
    public void ExceptionInOneTileDoesNotFailPart()
    {
        // Квадрат 2, часть 12 — x 0…256, y 0…256, кусков 64; в одном из них рельеф бросает исключение
        var builder = new NavTileBuilder(new BrokenMap(new FakeMap((_, _) => 0)), Settings);
        var part = builder.BuildPart(2, 12, 2);

        var bad = Assert.Single(part.Tiles, t => t.Error is not null);
        Assert.Equal((32, 32), (bad.X, bad.Y));
        Assert.StartsWith("кусок:", bad.Error);
        Assert.Empty(bad.Layers);
        Assert.Equal(1, part.Errors);
        Assert.Equal(63, part.Tiles.Count(t => t.Layers.Count > 0));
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
