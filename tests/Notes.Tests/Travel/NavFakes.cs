using System;
using System.Collections.Generic;
using System.Linq;
using DotRecast.Core.Numerics;
using DotRecast.Detour;
using DotRecast.Detour.TileCache;
using DotRecast.Detour.TileCache.Io.Compress;
using Notes.Core.GameFiles;
using Notes.Core.Travel;

namespace Notes.Tests.Travel;

/// <summary>Карта 2×2 квадрата (−1024…1024 м) из функций: рельеф, вода и тела — без файлов игры.</summary>
internal sealed class FakeMap(Func<float, float, float> ground, Func<float, float, float?>? water = null, params ConvexBrush[] bodies)
    : IMapGeometry
{
    public float Width => 2048;
    public float Height => 2048;
    public float GroundStep => 2;
    public float? GroundAt(float x, float y) => ground(x, y);
    public float? WaterSurfaceAt(float x, float y) => water?.Invoke(x, y);

    public IReadOnlyList<ConvexBrush> BodiesIn(float minX, float minY, float maxX, float maxY)
        => bodies.Where(b => b.MaxX > minX && b.MinX < maxX && b.MaxY > minY && b.MinY < maxY).ToList();
}

/// <summary>Тела-кирпичи из плоскостей, как настоящие <see cref="ConvexBrush"/>.</summary>
internal static class Bricks
{
    // Коробка: x minX…maxX, y minY…maxY, высота low…high
    public static ConvexBrush Box(float minX, float minY, float low, float maxX, float maxY, float high, BrushKind kind = BrushKind.Model)
        => new(minX, low, minY, maxX, high, maxY,
        [
            new ConvexBrush.Plane(0, 1, 0, high), new ConvexBrush.Plane(0, -1, 0, -low),
            new ConvexBrush.Plane(1, 0, 0, maxX), new ConvexBrush.Plane(-1, 0, 0, -minX),
            new ConvexBrush.Plane(0, 0, 1, maxY), new ConvexBrush.Plane(0, 0, -1, -minY),
        ]) { Kind = kind };

    // Пандус вдоль x: верх от from (при x = minX) до to (при x = maxX), низ — low
    public static ConvexBrush Ramp(float minX, float minY, float low, float maxX, float maxY, float from, float to)
    {
        var k = (to - from) / (maxX - minX);
        return new ConvexBrush(minX, low, minY, maxX, Math.Max(from, to), maxY,
        [
            new ConvexBrush.Plane(-k, 1, 0, from - k * minX), new ConvexBrush.Plane(0, -1, 0, -low),
            new ConvexBrush.Plane(1, 0, 0, maxX), new ConvexBrush.Plane(-1, 0, 0, -minX),
            new ConvexBrush.Plane(0, 0, 1, maxY), new ConvexBrush.Plane(0, 0, -1, -minY),
        ]);
    }

    // Трос — линия без толщины вдоль x на высоте h над y (пары встречных плоскостей без зазора, как у растяжек шатра)
    public static ConvexBrush Wire(float minX, float maxX, float y, float h)
        => new(minX, h, y, maxX, h, y,
        [
            new ConvexBrush.Plane(0, 1, 0, h), new ConvexBrush.Plane(0, -1, 0, -h),
            new ConvexBrush.Plane(0, 0, 1, y), new ConvexBrush.Plane(0, 0, -1, -y),
            new ConvexBrush.Plane(1, 0, 0, maxX), new ConvexBrush.Plane(-1, 0, 0, -minX),
        ]);
}

/// <summary>
/// Навсетка из построенных кусков — как её соберёт рантайм: сжатые слои в TileCache, куски — в DtNavMesh. Вопросы: какой пол
/// в точке (x — восток, y — север, h — высота), есть ли путь.
/// </summary>
internal sealed class NavProbe
{
    private readonly DtNavMesh _mesh = new();
    private readonly DtNavMeshQuery _query;
    private readonly DtQueryDefaultFilter _filter = new();

    public NavProbe(NavGrid grid, IEnumerable<NavTile> tiles)
    {
        var s = grid.Settings;
        var orig = new RcVec3f(grid.OriginX, 0, grid.OriginY);
        _mesh.Init(new DtNavMeshParams { orig = orig, tileWidth = s.TileSize, tileHeight = s.TileSize, maxTiles = 1 << 14, maxPolys = 1 << 12 }, 6);
        var options = new DtTileCacheParams
        {
            orig = orig,
            cs = s.Cell,
            ch = s.CellHeight,
            width = s.TileCells,
            height = s.TileCells,
            walkableHeight = s.AgentHeight,
            walkableRadius = s.AgentRadius,
            walkableClimb = s.AgentClimb,
            maxSimplificationError = 1.3f,
            maxTiles = 1 << 14,
            maxObstacles = 16,
        };
        var cache = new DtTileCache(options, NavTileBuilder.Storage, _mesh, DtTileCacheCompressorFactory.Shared.Create(0), new WalkFlags());
        foreach (var layer in tiles.SelectMany(t => t.Layers))
            cache.BuildNavMeshTile(cache.AddTile(layer, 0));
        _query = new DtNavMeshQuery(_mesh);
    }

    /// <summary>Вид пола многоугольника прямо под/над точкой (по высоте ±<paramref name="up"/>); null — сетки там нет.</summary>
    public NavArea? AreaAt(float x, float y, float h, float up = 0.5f)
    {
        _query.FindNearestPoly(new RcVec3f(x, h, y), new RcVec3f(0.05f, up, 0.05f), _filter, out var poly, out var at, out var over);
        if (poly == 0 || !over || Math.Abs(at.X - x) > 0.01f || Math.Abs(at.Z - y) > 0.01f)
            return null;
        _mesh.GetTileAndPolyByRef(poly, out _, out var p);
        return (NavArea)p.GetArea();
    }

    /// <summary>Путь по сетке дошёл до цели (коридор кончается в её многоугольнике).</summary>
    public bool PathExists(float x1, float y1, float h1, float x2, float y2, float h2)
    {
        var ext = new RcVec3f(1, 1, 1);
        _query.FindNearestPoly(new RcVec3f(x1, h1, y1), ext, _filter, out var start, out var a, out _);
        _query.FindNearestPoly(new RcVec3f(x2, h2, y2), ext, _filter, out var end, out var b, out _);
        if (start == 0 || end == 0)
            return false;
        var path = new long[4096];
        var status = _query.FindPath(start, end, a, b, _filter, path, out var count, path.Length);
        return status.Succeeded() && count > 0 && path[count - 1] == end;
    }

    // Все многоугольники — «ходить» (фильтр по умолчанию пропускает флаг 1)
    private sealed class WalkFlags : IDtTileCacheMeshProcess
    {
        public void Process(DtNavMeshCreateParams option)
        {
            for (var i = 0; i < option.polyCount; i++)
                option.polyFlags[i] = 1;
        }
    }
}
