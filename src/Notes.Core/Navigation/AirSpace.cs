using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.GameFiles;

namespace Notes.Core.Navigation;

/// <summary>
/// Воздух над картой по файлам клиента: рельеф (<see cref="TerrainHeights"/>), тела моделей сцены и деревьев целиком, вода
/// (<see cref="SceneWater"/>).
/// </summary>
public sealed class AirSpace : IAirSpace, IWaterSpace
{
    private const float BucketSize = 16f;
    private readonly Func<float, float, float?> _ground;
    private readonly SceneWater _water;
    private readonly Dictionary<(int, int), List<ConvexBrush>> _buckets = [];

    public AirSpace(Func<float, float, float?> ground, IEnumerable<ConvexBrush> brushes, SceneWater? water = null)
    {
        _ground = ground;
        _water = water ?? SceneWater.None;
        Brushes = brushes.ToList();
        foreach (var brush in Brushes)
            for (var bx = Bucket(brush.MinX); bx <= Bucket(brush.MaxX); bx++)
                for (var by = Bucket(brush.MinY); by <= Bucket(brush.MaxY); by++)
                {
                    if (!_buckets.TryGetValue((bx, by), out var list))
                        _buckets[(bx, by)] = list = [];
                    list.Add(brush);
                }
    }

    public IReadOnlyList<ConvexBrush> Brushes { get; }

    public float? Ground(float x, float y) => _ground(x, y);

    public float? WaterSurface(float x, float y) => _water.SurfaceAt(x, y);

    /// <summary>Глубина воды в точке, м; 0 — суша.</summary>
    public float WaterDepth(float x, float y) => _ground(x, y) is { } g ? _water.Depth(x, y, g) : 0;

    public bool Blocked(float x, float h, float y, float radius)
    {
        // Шар может задеть тело из соседней корзины — смотрим корзины, которые задевает квадрат вокруг шара
        for (var bx = Bucket(x - radius); bx <= Bucket(x + radius); bx++)
            for (var by = Bucket(y - radius); by <= Bucket(y + radius); by++)
                if (_buckets.TryGetValue((bx, by), out var list))
                    foreach (var brush in list)
                        if (brush.Contains(x, h, y, radius))
                            return true;
        return false;
    }

    private static int Bucket(float v) => (int)Math.Floor(v / BucketSize);
}

/// <summary>
/// Воздух карты для полётного пути: рельеф и тела (модели сцены, деревья целиком) по квадратам 1024 м, прочитанные квадраты
/// держатся в памяти. Чтение квадрата — секунды (большой архив моделей), поэтому <see cref="Space"/> читает их в этом потоке:
/// звать не из мозга бота, а из фона или проверки.
/// </summary>
public sealed class AirMap
{
    private readonly string _gameDirectory;
    private readonly string _map;
    private readonly PckFormat _format;
    private readonly Action<string>? _report;
    // Тела — недавние квадраты 1 км (боты одного клиента делят карту — на четверых в разных местах с запасом): остальные забываем
    private readonly TileCache<IReadOnlyList<ConvexBrush>> _tiles = new(16);

    // Карта одна на все копии бота с этим клиентом (те же файлы): квадрат, прочитанный одним, есть у всех
    private static readonly Dictionary<string, AirMap> Shared = new(StringComparer.OrdinalIgnoreCase);

    private AirMap(string gameDirectory, string map, PckFormat format, TerrainHeights terrain, Action<string>? report)
    {
        _gameDirectory = gameDirectory;
        _map = map;
        _format = format;
        Terrain = terrain;
        _report = report;
    }

    public TerrainHeights Terrain { get; }

    /// <summary>Вода карты: читается один раз, при первом <see cref="Space"/> (весь мир — пара мегабайт).</summary>
    public SceneWater Water
    {
        get
        {
            lock (_waterLock)
            {
                if (_water is null)
                {
                    _water = SceneWater.Load(_gameDirectory, _map, out var problem);
                    _report?.Invoke(problem ?? $"Вода: областей {_water.Areas.Count}");
                }
                return _water;
            }
        }
    }

    private readonly object _waterLock = new();
    private SceneWater? _water;

    public static AirMap? Open(string gameDirectory, string map, PckFormat format, out string? problem, Action<string>? report = null)
        => TerrainHeights.Load(gameDirectory, map, out problem) is { } terrain ? new AirMap(gameDirectory, map, format, terrain, report) : null;

    /// <summary>
    /// Как <see cref="Open"/>, но одна карта на процесс для этой папки игры и карты: копии бота с одним клиентом не читают и не
    /// держат одно и то же по разу каждая. Лог чтения квадратов — в лог того, кто открыл первым.
    /// </summary>
    public static AirMap? OpenShared(string gameDirectory, string map, PckFormat format, out string? problem, Action<string>? report = null)
    {
        var key = $"{System.IO.Path.GetFullPath(gameDirectory)}|{map}|{format}";
        lock (Shared)
        {
            problem = null;
            if (Shared.TryGetValue(key, out var have))
                return have;
            var opened = Open(gameDirectory, map, format, out problem, report);
            if (opened is not null)
                Shared[key] = opened;
            return opened;
        }
    }

    /// <summary>Воздух в прямоугольнике (с телами только из него).</summary>
    public AirSpace Space(float minX, float minY, float maxX, float maxY)
    {
        var tiles = Terrain.TilesIn(minX, minY, maxX, maxY).ToList();
        foreach (var tile in tiles)
            Terrain.Tile(tile);
        var brushes = tiles.SelectMany(Brushes)
            .Where(b => b.MaxX > minX && b.MinX < maxX && b.MaxY > minY && b.MinY < maxY)
            .ToList();
        return new AirSpace(Terrain.GroundAt, brushes, Water.Within(minX, minY, maxX, maxY));
    }

    private IReadOnlyList<ConvexBrush> Brushes(int tile)
        => _tiles.GetOrAdd(tile, t =>
        {
            var rows = Terrain.TileRows;
            var columns = Terrain.TileColumns;
            var models = SceneObstacles.LoadFromGameDirectory(_gameDirectory, _map, [t], _format, out var modelsProblem);
            var (minX, minY, maxX, maxY) = TerrainHeights.TileBounds(t, rows, columns);
            var trees = SceneTrees.LoadFromGameDirectory(_gameDirectory, _map, minX, minY, maxX, maxY, _format, out var treesProblem, wholeTree: true);
            _report?.Invoke($"Воздух: квадрат {t} — тел моделей {models.Brushes.Count}, деревьев {trees.TreeCount}; в памяти квадратов "
                            + $"{_tiles.Count + 1}/{_tiles.Capacity}, у бота {GC.GetTotalMemory(false) / (1024 * 1024)} МБ"
                            + (modelsProblem is null ? "" : $"; модели: {modelsProblem}")
                            + (treesProblem is null ? "" : $"; деревья: {treesProblem}"));
            return models.Brushes.Concat(trees.Brushes).ToList();
        });
}
