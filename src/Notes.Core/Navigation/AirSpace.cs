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
    // Корзины тел — сплошным массивом по прямоугольнику тел: путь спрашивает их на каждом шаге, массив быстрее словаря
    private readonly BucketGrid<List<ConvexBrush>> _buckets;
    // Только модели — для полов
    private readonly BucketGrid<ModelBucket> _models;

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
        int x0 = int.MaxValue, y0 = int.MaxValue, x1 = int.MinValue, y1 = int.MinValue;
        foreach (var brush in Brushes)
        {
            var pad = Pad(brush);
            x0 = Math.Min(x0, Bucket(brush.MinX - pad));
            y0 = Math.Min(y0, Bucket(brush.MinY - pad));
            x1 = Math.Max(x1, Bucket(brush.MaxX + pad));
            y1 = Math.Max(y1, Bucket(brush.MaxY + pad));
        }
        if (Brushes.Count == 0)
            (x0, y0, x1, y1) = (0, 0, -1, -1);
        _buckets = new BucketGrid<List<ConvexBrush>>(x0, y0, x1, y1);
        _models = new BucketGrid<ModelBucket>(x0, y0, x1, y1);
        // Трос раздут (ConvexBrush.WirePad) — в корзинах, которые задевает раздутый; полом не бывает
        foreach (var brush in Brushes)
        {
            var pad = Pad(brush);
            for (var bx = Bucket(brush.MinX - pad); bx <= Bucket(brush.MaxX + pad); bx++)
                for (var by = Bucket(brush.MinY - pad); by <= Bucket(brush.MaxY + pad); by++)
                {
                    _buckets.GetOrAdd(bx, by).Add(brush);
                    if (brush.Kind == BrushKind.Model && !brush.Wire)
                        _models.GetOrAdd(bx, by).Brushes.Add(brush);
                }
        }
    }

    private static float Pad(ConvexBrush brush) => brush.Wire ? ConvexBrush.WirePad : 0;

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
                if (_buckets[bx, by] is { } list)
                    foreach (var brush in list)
                        if (brush.Contains(x, h, y, radius))
                            return true;
        return false;
    }

    /// <summary>
    /// Задевает ли тело хоть один из трёх шаров радиуса <paramref name="radius"/> над (x, y) на высотах h1, h2, h3 — то же, что три
    /// <see cref="Blocked(float, float, float, float)"/>, но за один перебор корзин (путь по земле проверяет так столб перса на
    /// каждом шаге).
    /// </summary>
    public bool Blocked(float x, float y, float radius, float h1, float h2, float h3)
    {
        for (var bx = Bucket(x - radius); bx <= Bucket(x + radius); bx++)
            for (var by = Bucket(y - radius); by <= Bucket(y + radius); by++)
                if (_buckets[bx, by] is { } list)
                    foreach (var brush in list)
                    {
                        // Коробка по горизонтали — как в Contains (те же вычисления): мимо неё — мимо всех трёх шаров
                        var grow = radius + Pad(brush);
                        if (!(x < brush.MinX - grow || x > brush.MaxX + grow || y < brush.MinY - grow || y > brush.MaxY + grow)
                            && (brush.Contains(x, h1, y, radius) || brush.Contains(x, h2, y, radius) || brush.Contains(x, h3, y, radius)))
                            return true;
                    }
        return false;
    }

    /// <summary>Полы столба снизу вверх. На узле сетки 0,25 м — из кеша (потокобезопасно), в остальных точках — заново.</summary>
    public IReadOnlyList<Floor> Floors(float x, float y)
    {
        float qx = x * LatticePerMeter, qy = y * LatticePerMeter;
        int i = (int)Math.Round(qx), j = (int)Math.Round(qy);
        if (!(Math.Abs(qx - i) < OnLattice && Math.Abs(qy - j) < OnLattice))
            return Column(x, y);
        // В кеше крутизны рельефа нет (опоре она не нужна, а считать её — втрое дороже столба): здесь — досчитать
        var floors = Cached(i, j);
        for (var k = 0; k < floors.Length; k++)
            if (floors[k].Kind == FloorKind.Ground && FloorSpace.Base(this, x, y) is { } ground)
            {
                var copy = (Floor[])floors.Clone();
                copy[k] = copy[k] with { Slope = ground.Slope };
                return copy;
            }
        return floors;
    }

    public Floor? Support(float x, float y, float h)
    {
        Floor? best = null;
        // Под центром — все полы: рельеф и вода держат перса только здесь (верх моделей — по кругу). Крутизна рельефа опоре не
        // нужна — без неё столб втрое дешевле (путь спрашивает опору на каждой четверти метра)
        float qx = x * LatticePerMeter, qy = y * LatticePerMeter;
        int ci = (int)Math.Round(qx), cj = (int)Math.Round(qy);
        if (Math.Abs(qx - ci) < OnLattice && Math.Abs(qy - cj) < OnLattice)
            foreach (var floor in Cached(ci, cj))
                Consider(floor, h, ref best);
        else
            ConsiderColumn(x, y, h, ref best);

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

    public bool ModelsNear(float x, float y, float radius, float low, float high)
    {
        for (var bx = Bucket(x - radius); bx <= Bucket(x + radius); bx++)
            for (var by = Bucket(y - radius); by <= Bucket(y + radius); by++)
            {
                if (_models[bx, by] is not { } models)
                    continue;
                var list = models.Brushes;
                var tops = models.TopLows();
                for (var i = 0; i < list.Count; i++)
                {
                    var brush = list[i];
                    if (brush.MaxX >= x - radius && brush.MinX <= x + radius && brush.MaxY >= y - radius && brush.MinY <= y + radius
                        && brush.MaxHeight >= low && tops[i] <= high)
                        return true;
                }
            }
        return false;
    }

    // Верх тела — по сетке 5 × 5 точек его коробки (с краями): у выпуклого тела верх ниже всего на краю, у пандуса — у его начала
    private static float TopLow(ConvexBrush brush)
    {
        const int n = 4;
        var low = float.MaxValue;
        for (var i = 0; i <= n; i++)
            for (var j = 0; j <= n; j++)
                if (brush.VerticalSpan(brush.MinX + (brush.MaxX - brush.MinX) * i / n, brush.MinY + (brush.MaxY - brush.MinY) * j / n) is { } span)
                    low = Math.Min(low, span.High);
        return low == float.MaxValue ? brush.MinHeight : low;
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
        var floors = Column((float)i / LatticePerMeter, (float)j / LatticePerMeter, false);
        Volatile.Write(ref columns[slot], new CachedColumn(i, j, floors));
        return floors;
    }

    private Floor[] Column(float x, float y, bool slope = true)
    {
        var solids = Solids(x, y);
        var baseFloor = FloorSpace.Base(this, x, y, slope);
        // Сначала — в рабочий массив потока, в ответ — массив ровно по числу полов (столбы спрашивают тысячами: без лишних списков)
        var floors = _column is { } have && have.Length > solids.Count ? have : _column = new Floor[solids.Count + 8];
        var count = 0;
        if (baseFloor is { } b)
        {
            var covered = false;
            foreach (var s in solids)
                covered |= s.Low < b.Height + CoverGap && s.High >= b.Height;
            if (!covered)
                floors[count++] = b with { Clearance = ClearanceAbove(solids, b.Height) };
        }

        // Отрезки отсортированы и не касаются друг друга: их верхи — по возрастанию, все выше рельефа, если он сам не накрыт
        foreach (var s in solids)
            if (baseFloor is not { } under || s.High >= under.Height)
                floors[count++] = new Floor(s.High, FloorKind.Model, s.Slope, ClearanceAbove(solids, s.High));
        if (count == 0)
            return NoFloors;
        var result = new Floor[count];
        Array.Copy(floors, result, count);
        return result;
    }

    [ThreadStatic] private static Floor[]? _column;

    // Полы столба (как Column без крутизны) — сразу в выбор опоры, без списка: опору спрашивают на каждой четверти метра пути
    private void ConsiderColumn(float x, float y, float h, ref Floor? best)
    {
        var solids = Solids(x, y);
        var baseFloor = FloorSpace.Base(this, x, y, false);
        if (baseFloor is { } b)
        {
            var covered = false;
            foreach (var s in solids)
                covered |= s.Low < b.Height + CoverGap && s.High >= b.Height;
            if (!covered)
                Consider(b with { Clearance = ClearanceAbove(solids, b.Height) }, h, ref best);
        }
        foreach (var s in solids)
            if (baseFloor is not { } under || s.High >= under.Height)
                Consider(new Floor(s.High, FloorKind.Model, s.Slope, ClearanceAbove(solids, s.High)), h, ref best);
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
        if (_models[Bucket(x), Bucket(y)] is not { } models)
            return solids;
        var list = models.Brushes;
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

    // Тела моделей корзины и самое низкое место верха каждого (в том же порядке): считается при первом вопросе, полёту не нужно
    private sealed class ModelBucket
    {
        public readonly List<ConvexBrush> Brushes = [];
        private float[]? _topLows;

        // Из разных потоков: посчитать дважды не страшно, массив готов целиком до записи
        public float[] TopLows()
        {
            if (Volatile.Read(ref _topLows) is { } have)
                return have;
            var tops = new float[Brushes.Count];
            for (var i = 0; i < tops.Length; i++)
                tops[i] = TopLow(Brushes[i]);
            Volatile.Write(ref _topLows, tops);
            return tops;
        }
    }

    // Корзины в прямоугольнике номеров x0…x1, y0…y1 (вне его — пусто); заполняется в конструкторе, потом только читается
    private sealed class BucketGrid<T> where T : class, new()
    {
        private readonly int _x0, _y0, _width, _height;
        private readonly T?[] _cells;

        public BucketGrid(int x0, int y0, int x1, int y1)
        {
            (_x0, _y0) = (x0, y0);
            _width = Math.Max(0, x1 - x0 + 1);
            _height = Math.Max(0, y1 - y0 + 1);
            _cells = new T?[_width * _height];
        }

        public T? this[int bx, int by]
        {
            get
            {
                int i = bx - _x0, j = by - _y0;
                return (uint)i < (uint)_width && (uint)j < (uint)_height ? _cells[i * _height + j] : null;
            }
        }

        public T GetOrAdd(int bx, int by) => _cells[(bx - _x0) * _height + by - _y0] ??= new T();
    }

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
            var modelFiles = models.FromGameList
                ? $"моделей по списку игры {models.ModelCount}, лишних файлов пропущено {models.SkippedModels}"
                : $"моделей {models.ModelCount} (все файлы папки)";
            _report?.Invoke($"Воздух: квадрат {t} — {modelFiles}, тел моделей {models.Brushes.Count}, деревьев {trees.TreeCount}; в памяти квадратов "
                            + $"{_tiles.Count + 1}/{_tiles.Capacity}, у бота {GC.GetTotalMemory(false) / (1024 * 1024)} МБ"
                            + (modelsProblem is null ? "" : $"; модели: {modelsProblem}")
                            + (treesProblem is null ? "" : $"; деревья: {treesProblem}"));
            return models.Brushes.Concat(trees.Brushes).ToList();
        });
}
