using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Notes.Core.GameFiles;

namespace Notes.Core.Navigation;

/// <summary>
/// Воздух над картой по файлам клиента: рельеф (<see cref="TerrainHeights"/>), тела моделей сцены и деревьев целиком, вода
/// (<see cref="SceneWater"/>).
/// <para>
/// Полы (<see cref="IFloorSpace"/>): рельеф или вода, если их не накрывает тело модели, и верх каждого отрезка тел моделей над
/// точкой не ниже рельефа (тело ниже рельефа — под землёй, начало пандуса в земле). Тела, которые касаются по высоте, — одно
/// целое (стена на плите: под стеной пола нет). Деревья полом не бывают и потолка над полом не дают: крона.
/// </para>
/// </summary>
public sealed class AirSpace : IAirSpace, IWaterSpace, IFloorSpace
{
    private const float BucketSize = 16f;
    private readonly Func<float, float, float?> _ground;
    private readonly SceneWater _water;
    private readonly Dictionary<(int, int), List<ConvexBrush>> _buckets = [];
    // Только модели — для полов
    private readonly Dictionary<(int, int), List<ConvexBrush>> _models = [];

    // Тела ближе по высоте — одно тело (стопка), м
    private const float MergeGap = 0.01f;
    // Тело, которое начинается ниже этого над рельефом (или водой), накрывает его: пол — верх тела, м
    private const float CoverGap = 0.05f;

    // Кеш полов — по точкам сетки 0,25 м (точек на метр): одни и те же точки спрашивают путь и опора по кругу тела
    private const int LatticePerMeter = 4;
    // Точка на сетке, если до узла меньше этого (в шагах сетки, 1 мм): у мира около 2000 м точность float — 0,1 мм
    private const float OnLattice = 0.004f;
    // Кеш — квадрат 256 × 256 узлов (64 × 64 м), положенный на карту плиткой: узел ложится в ячейку по остатку от своего номера и
    // вытесняет того, кто там был (на 64 м дальше). В любом квадрате 64 м вытеснений нет, а память не растёт сверх ~4 МБ (на 32 бита:
    // ссылка 4 байта, столб с одним полом — около 56)
    private const int CacheSide = 256;
    private CachedColumn?[]? _columns;

    private static readonly Floor[] NoFloors = [];
    [ThreadStatic] private static List<Solid>? _solids;

    public AirSpace(Func<float, float, float?> ground, IEnumerable<ConvexBrush> brushes, SceneWater? water = null)
    {
        _ground = ground;
        _water = water ?? SceneWater.None;
        Brushes = brushes.ToList();
        foreach (var brush in Brushes)
            for (var bx = Bucket(brush.MinX); bx <= Bucket(brush.MaxX); bx++)
                for (var by = Bucket(brush.MinY); by <= Bucket(brush.MaxY); by++)
                {
                    Add(_buckets, (bx, by), brush);
                    if (brush.Kind == BrushKind.Model)
                        Add(_models, (bx, by), brush);
                }
    }

    private static void Add(Dictionary<(int, int), List<ConvexBrush>> buckets, (int, int) key, ConvexBrush brush)
    {
        if (!buckets.TryGetValue(key, out var list))
            buckets[key] = list = [];
        list.Add(brush);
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

    /// <summary>Полы столба снизу вверх. На узле сетки 0,25 м — из кеша (потокобезопасно), в остальных точках — заново.</summary>
    public IReadOnlyList<Floor> Floors(float x, float y)
    {
        float qx = x * LatticePerMeter, qy = y * LatticePerMeter;
        int i = (int)Math.Round(qx), j = (int)Math.Round(qy);
        return Math.Abs(qx - i) < OnLattice && Math.Abs(qy - j) < OnLattice ? Cached(i, j) : Column(x, y);
    }

    public Floor? Support(float x, float y, float h)
    {
        Floor? best = null;
        // Под центром — все полы: рельеф и вода держат перса только здесь (верх моделей — по кругу)
        foreach (var floor in Floors(x, y))
            Consider(floor, h, ref best);

        // Верх моделей — по узлам сетки в круге тела
        const float r = FloorRules.FootRadius;
        int i0 = (int)Math.Ceiling((x - r) * LatticePerMeter - OnLattice), i1 = (int)Math.Floor((x + r) * LatticePerMeter + OnLattice);
        int j0 = (int)Math.Ceiling((y - r) * LatticePerMeter - OnLattice), j1 = (int)Math.Floor((y + r) * LatticePerMeter + OnLattice);
        for (var i = i0; i <= i1; i++)
        {
            var dx = (float)i / LatticePerMeter - x;
            for (var j = j0; j <= j1; j++)
            {
                var dy = (float)j / LatticePerMeter - y;
                if (dx * dx + dy * dy > r * r + 1e-4f)
                    continue;
                foreach (var floor in Cached(i, j))
                    if (floor.Kind == FloorKind.Model)
                        Consider(floor, h, ref best);
            }
        }
        return best;
    }

    private static void Consider(Floor floor, float h, ref Floor? best)
    {
        if (floor.Standable && FloorSpace.Reaches(floor, h) && (best is null || floor.Height > best.Value.Height))
            best = floor;
    }

    private Floor[] Cached(int i, int j)
    {
        var columns = Volatile.Read(ref _columns);
        if (columns is null)
        {
            // Кеш — только у тех, кто спрашивает полы (полёту он не нужен)
            Interlocked.CompareExchange(ref _columns, new CachedColumn?[CacheSide * CacheSide], null);
            columns = Volatile.Read(ref _columns)!;
        }

        var slot = (i & (CacheSide - 1)) + (j & (CacheSide - 1)) * CacheSide;
        // Столб в ячейке неизменен, ячейка меняется целиком: читать и писать можно из любых потоков без замка
        var have = Volatile.Read(ref columns[slot]);
        if (have is not null && have.I == i && have.J == j)
            return have.Floors;
        var floors = Column((float)i / LatticePerMeter, (float)j / LatticePerMeter);
        Volatile.Write(ref columns[slot], new CachedColumn(i, j, floors));
        return floors;
    }

    private Floor[] Column(float x, float y)
    {
        var solids = Solids(x, y);
        var baseFloor = FloorSpace.Base(this, x, y);
        var floors = new List<Floor>(solids.Count + 1);
        if (baseFloor is { } b)
        {
            var covered = false;
            foreach (var s in solids)
                covered |= s.Low < b.Height + CoverGap && s.High >= b.Height;
            if (!covered)
                floors.Add(b with { Clearance = ClearanceAbove(solids, b.Height) });
        }

        // Отрезки отсортированы и не касаются друг друга: их верхи — по возрастанию, все выше рельефа, если он сам не накрыт
        foreach (var s in solids)
            if (baseFloor is not { } under || s.High >= under.Height)
                floors.Add(new Floor(s.High, FloorKind.Model, s.Slope, ClearanceAbove(solids, s.High)));
        return floors.Count == 0 ? NoFloors : floors.ToArray();
    }

    private static float ClearanceAbove(List<Solid> solids, float h)
    {
        foreach (var s in solids)
            if (s.Low > h + MergeGap)
                return s.Low - h;
        return float.PositiveInfinity;
    }

    // Отрезки тел моделей на вертикали, снизу вверх; касающиеся слиты в один, крутизна — у верхнего
    private List<Solid> Solids(float x, float y)
    {
        var solids = _solids ??= [];
        solids.Clear();
        if (!_models.TryGetValue((Bucket(x), Bucket(y)), out var list))
            return solids;
        foreach (var brush in list)
        {
            if (brush.VerticalSpan(x, y, out var slope) is not { } span)
                continue;
            var at = solids.Count;
            while (at > 0 && solids[at - 1].Low > span.Low)
                at--;
            solids.Insert(at, new Solid(span.Low, span.High, slope));
        }

        var merged = 0;
        for (var k = 1; k < solids.Count; k++)
        {
            var last = solids[merged];
            var s = solids[k];
            if (s.Low <= last.High + MergeGap)
                solids[merged] = s.High > last.High ? new Solid(last.Low, s.High, s.Slope) : last;
            else
                solids[++merged] = s;
        }
        if (solids.Count > 0)
            solids.RemoveRange(merged + 1, solids.Count - merged - 1);
        return solids;
    }

    private static int Bucket(float v) => (int)Math.Floor(v / BucketSize);

    private readonly record struct Solid(float Low, float High, float Slope);

    private sealed class CachedColumn(int i, int j, Floor[] floors)
    {
        public readonly int I = i;
        public readonly int J = j;
        public readonly Floor[] Floors = floors;
    }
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
