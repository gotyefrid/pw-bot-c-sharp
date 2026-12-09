using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.GameFiles;

namespace Notes.Core.Travel;

/// <summary>
/// Сетка кусков навсетки на всю карту: начало — юго-западный угол карты (центр карты — (0; 0) мира), кусок
/// <see cref="NavSettings.TileSize"/>. Куски считаются от угла: x — на восток, y — на север (ось z Recast). Квадраты карты
/// (1024 м, номера с 1 с северо-запада, как у файлов игры) делятся на части <see cref="NavSettings.PartSize"/>; номер части — с 0,
/// строки с севера, как у квадратов.
/// </summary>
public sealed class NavGrid(float mapWidth, float mapHeight, NavSettings settings)
{
    /// <summary>Сторона квадрата карты, м (файлы рельефа и моделей — по квадратам).</summary>
    public const float QuadSize = SceneObstacles.TileSize;

    public float MapWidth { get; } = mapWidth;
    public float MapHeight { get; } = mapHeight;
    public NavSettings Settings { get; } = settings;

    /// <summary>Угол карты — начало сетки по x (запад).</summary>
    public float OriginX => -MapWidth / 2;

    /// <summary>Угол карты — начало сетки по y мира (юг) = z Recast.</summary>
    public float OriginY => -MapHeight / 2;

    public int QuadColumns => (int)Math.Round(MapWidth / QuadSize);
    public int QuadRows => (int)Math.Round(MapHeight / QuadSize);
    public int PartsPerSide => (int)Math.Round(QuadSize / Settings.PartSize);
    public int PartCount => PartsPerSide * PartsPerSide;

    public (float MinX, float MinY, float MaxX, float MaxY) QuadBounds(int quad) => TerrainHeights.TileBounds(quad, QuadRows, QuadColumns);

    /// <summary>Квадрат точки мира; null — за краем карты.</summary>
    public int? QuadAt(float x, float y)
    {
        var column = (int)Math.Floor((x - OriginX) / QuadSize);
        var row = QuadRows - 1 - (int)Math.Floor((y - OriginY) / QuadSize);
        return column < 0 || row < 0 || column >= QuadColumns || row >= QuadRows ? null : row * QuadColumns + column + 1;
    }

    /// <summary>
    /// Квадраты места у точки: свой и соседние, если точка ближе <paramref name="reach"/> м к их краю (так сетка подгружает соседей,
    /// так же их строить заранее). Без повторов.
    /// </summary>
    public IEnumerable<int> QuadsAround(float x, float y, float reach)
        => new[] { -reach, 0, reach }.SelectMany(dx => new[] { -reach, 0, reach }.Select(dy => QuadAt(x + dx, y + dy)))
            .OfType<int>().Distinct();

    public (float MinX, float MinY, float MaxX, float MaxY) PartBounds(int quad, int part)
    {
        var (minX, _, _, maxY) = QuadBounds(quad);
        var size = Settings.PartSize;
        float x = minX + part % PartsPerSide * size, top = maxY - part / PartsPerSide * size;
        return (x, top - size, x + size, top);
    }

    /// <summary>Часть квадрата, в которой точка мира (точка — в квадрате).</summary>
    public int PartAt(int quad, float x, float y)
    {
        var (minX, _, _, maxY) = QuadBounds(quad);
        var last = PartsPerSide - 1;
        int column = (int)Math.Floor((x - minX) / Settings.PartSize), row = (int)Math.Floor((maxY - y) / Settings.PartSize);
        return Math.Min(last, Math.Max(0, row)) * PartsPerSide + Math.Min(last, Math.Max(0, column));
    }

    /// <summary>Части квадрата: ближние к точке — первыми (без точки — по порядку).</summary>
    public IReadOnlyList<int> PartsByDistance(int quad, float? nearX, float? nearY)
    {
        var parts = Enumerable.Range(0, PartCount);
        if (nearX is not { } px || nearY is not { } py)
            return parts.ToList();
        return parts.OrderBy(p =>
        {
            var (minX, minY, maxX, maxY) = PartBounds(quad, p);
            // Расстояние от точки до части (внутри — 0), при равенстве — до её середины
            double dx = Math.Max(0, Math.Max(minX - px, px - maxX)), dy = Math.Max(0, Math.Max(minY - py, py - maxY));
            double cx = (minX + maxX) / 2 - px, cy = (minY + maxY) / 2 - py;
            return (dx * dx + dy * dy) * 1e6 + cx * cx + cy * cy;
        }).ToList();
    }

    /// <summary>Куски, целиком лежащие в прямоугольнике (части и квадраты делятся на куски нацело).</summary>
    public IEnumerable<(int X, int Y)> TilesIn(float minX, float minY, float maxX, float maxY)
    {
        var size = Settings.TileSize;
        int x0 = (int)Math.Round((minX - OriginX) / size), x1 = (int)Math.Round((maxX - OriginX) / size);
        int y0 = (int)Math.Round((minY - OriginY) / size), y1 = (int)Math.Round((maxY - OriginY) / size);
        for (var y = y0; y < y1; y++)
            for (var x = x0; x < x1; x++)
                yield return (x, y);
    }

    public (float MinX, float MinY, float MaxX, float MaxY) TileBounds(int tx, int ty)
    {
        var size = Settings.TileSize;
        float x = OriginX + tx * size, y = OriginY + ty * size;
        return (x, y, x + size, y + size);
    }
}
