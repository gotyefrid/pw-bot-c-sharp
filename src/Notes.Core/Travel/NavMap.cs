using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DotRecast.Core.Numerics;
using DotRecast.Detour;
using DotRecast.Detour.TileCache;
using DotRecast.Detour.TileCache.Io.Compress;
using Notes.Core.World;

namespace Notes.Core.Travel;

/// <summary>Сетка вокруг перса: сколько держать в памяти и как дробить работу.</summary>
public sealed record NavMapOptions
{
    /// <summary>Соседний квадрат подгружается, если точка ближе стольких метров к его краю.</summary>
    public float NeighbourReach { get; init; } = 200;

    /// <summary>Квадратов в памяти не больше (лишние — давно не нужные — выгружаются).</summary>
    public int MaxQuads { get; init; } = 4;

    /// <summary>
    /// Слоёв на кусок в среднем — запас мест под куски (maxTiles DtNavMesh/DtTileCache): в городе до 17 слоёв на кусок, в среднем
    /// по квадрату — меньше 2.
    /// </summary>
    public int LayersPerTile { get; init; } = 4;

    /// <summary>Работа за раз (подгрузка, перестройка кусков после препятствий), мс: между порциями — вопросы спрашивающих.</summary>
    public int SliceMs { get; init; } = 10;

    /// <summary>Непостроенную часть проверять в складе снова не чаще этого (строитель достраивает квадрат).</summary>
    public TimeSpan RecheckMissing { get; init; } = TimeSpan.FromSeconds(10);
}

/// <summary>Что в памяти сетки: для лога и Probe.</summary>
public sealed record NavMapStats(int Quads, int Layers, int Capacity, int Obstacles, int PendingRebuilds, string Loaded);

/// <summary>Многоугольник сетки для картинки: вид пола и вершины (x, h, y подряд).</summary>
public sealed record NavPolygon(NavArea Area, float[] Points);

/// <summary>
/// Переход загруженной сетки и связался ли он: начало и конец нашли многоугольник сетки (допуск по высоте 1,5 м). Не связавшийся
/// поиску не виден.
/// </summary>
public readonly record struct NavLinkState(NavLink Link, bool Start, bool End);

/// <summary>Препятствие для картинки: цилиндр или коробка по осям (Radius — полуширина) от ног, вид пола (Null — запрет, Aggro — агр).</summary>
public sealed record NavObstacleShape(float X, float H, float Y, float Radius, float Height, NavArea Area, bool Box = false);

/// <summary>
/// Сетка вокруг перса в памяти: DtTileCache + DtNavMesh на общей сетке кусков (<see cref="NavGrid"/>). Квадраты подгружаются из
/// склада по частям (сжатые слои → AddTile → BuildNavMeshTile), дальние выгружаются. Препятствия — NPC (запрет), агр мобов (вид
/// пола <see cref="NavArea.Aggro"/>), места застреваний (запрет со сроком). Поиск пути — <see cref="FindPath"/>.
/// <para>
/// Один владелец: DtNavMesh, DtTileCache и DtNavMeshQuery не потокобезопасны — вся работа с ними в своём потоке с очередью;
/// снаружи — асинхронные вопросы. Подгрузка и перестройка — порциями по <see cref="NavMapOptions.SliceMs"/>, между ними —
/// вопросы из очереди.
/// </para>
/// </summary>
public sealed class NavMap : IDriveMap, IDisposable
{
    // NPC без тела модели в снимке: радиус 1 м, рост 2 м; коробка — от ног с запасом вниз
    private const float NpcRadius = 1f, NpcHeight = 2f, NpcBelow = 0.5f;
    // Сдвинулся больше — переставить препятствие, м
    private const float Moved = 1f;
    // Размер изменился больше — тоже: пока модель NPC не загрузилась, тело в памяти меньше настоящего на доли метра, м
    private const float Resized = 0.1f;
    // Агр — по груди перса: пол до метра ниже шара в счёт
    private const float Chest = 1f;
    // Место застревания — от ног −1 до +3 м: мост над головой и дорога под ним не запрещаются
    private const float StuckBelow = 1f, StuckHeight = 4f;
    // Привязка к сетке — по этажу Местности у многоугольника. Начало (ноги перса точны): этаж ±1 м, круги поиска 1, 4, 10 м (перс
    // вне сетки — ближайшая её точка). Цель: этаж не выше её пола на 1 м, ниже — до 3 м; круги 1,5, 5, 15 м
    private const float StartUp = 1f, StartDown = 1f, GoalUp = 1f, GoalDown = 3f;
    private static readonly float[] StartReach = [1, 4, 10];
    private static readonly float[] GoalReach = [1.5f, 5, 15];
    // Сетка без detail-mesh врёт по высоте (замер: до 1,25 м в городе, до ~3 м на склоне у деревни 1.4.6) — многоугольники ищем с запасом
    private const float MeshError = 3f;
    private const int MaxPolys = 8192, MaxStraight = 2048, IterationsPerStep = 256;
    // Узлов поиска держать в запасе не больше (обычный поиск — до 40 тыс. шагов); больше осталось от глубокого — отдать
    private const int KeepNodes = 65536;
    // Проверка остатка пути: стена ближе этого к концу отрезка — не помеха (поворот пути — у края сетки, на самом её ребре), м
    private const float EdgeSlack = 0.3f, RayNudge = 0.1f;
    // Срезанный угол у края сетки: луч упёрся посреди отрезка, а до точки поворота (она на сетке) ближе этого — не помеха, м
    private const float CornerCut = 0.5f;
    // Концы перехода в пути — вершины многоугольника перехода: дальше этого по горизонтали — не он, м
    private const float LinkSnap = 0.25f;

    // Путь без отвесных спусков берём вместо пути с ними, если дешевле больше чем на столько
    private const float DescentGain = 0.5f;

    // Запрет перехода: конец точки пути дальше этого от записи склада — другой переход (Detour прижимает начало к многоугольнику), м
    private const float BanSnap = 1f;
    // Прыжок прямо к цели — к цели не дальше этого по горизонтали, м (уступ владельца 1.3.6: цель в 16,0 м от старта)
    private const float DirectReach = 17f;
    // Недостижимая цель: место на её этаже — не дальше FloorReach по прямой; недосчитанный поиск дошёл до окрестности цели — лучшее
    // по прямой ближе NearFlat по горизонтали, м
    private const float FloorReach = 30f, NearFlat = 5f;
    // Точка пути у края шара агра ближе AggroEdge к нему — отодвигается так, чтобы до центра стало радиус + AggroPad, м. Край
    // многоугольника агра ложится по клеткам (до 2 клеток от шара); отрезок между двумя точками на ребре луч Walk считает агром.
    // Запас — больше допуска луча (EdgeSlack) и погрешности клетки, меньше ширины прохода
    private const float AggroPad = 0.3f;
    private float AggroEdge => _grid.Settings.Cell * 2;

    /// <summary>
    /// Край многоугольника отходит от границы клеток до 0,9 клетки (0,23 м; запас от тел — с этим учётом). Меньше — загрузка квадрата
    /// в разы дольше (замер 09.12, квадрат 35: 1,3 — 0,75 с, 0,9 — 1,15 с, 0,7 — 4,5 с, 0,5 — 17,5 с). Строитель проверяет переходы по
    /// таким же многоугольникам.
    /// </summary>
    internal const float SimplificationError = 0.9f;

    /// <summary>Вершин на многоугольник.</summary>
    internal const int VertsPerPoly = 6;

    /// <summary>Ступенька для DtTileCache: он считает её в клетках как (int)(climb / ch) — 0,6 / 0,1 во float — 5,9999 → 5 вместо 6, как у строителя.</summary>
    internal static float Climb(NavSettings s) => (s.WalkableClimbCells + 0.5f) * s.CellHeight;

    // Слоёв в одном куске не больше (город — до 17)
    private const int MaxLayers = 32;
    // Шагов через задетые вершины на отрезок не больше
    private const int MaxRayHops = 16;
    // Этаж конца отрезка: пол Местности под последним многоугольником луча не дальше этого от высоты точки, м
    private const float FloorGap = 1f;
    // Препятствия (NPC, агр, застревания) перестраивают куски сразу, но не дольше этого: поиск после них должен их видеть, мс
    private const int RebuildMs = 200;

    private readonly NavGrid _grid;
    private readonly Func<int, int, NavPart?> _readPart;
    private readonly Land _land;
    // Дуга прыжка прямо к цели (DirectJump) — та же, что у переходов склада
    private readonly NavLinkFinder _arcs;
    private readonly NavMapOptions _options;
    private readonly Action<string>? _log;
    private readonly int _capacity;

    // Только у владельца
    private readonly DtNavMesh _mesh = new();
    private readonly DtTileCache _cache;
    private readonly NavQuery _query;
    private readonly Dictionary<int, QuadSlot> _quads = new();
    private readonly Dictionary<long, Obstacle> _npcs = new();
    private readonly Dictionary<long, Obstacle> _mobs = new();
    private readonly List<(Obstacle Obstacle, DateTime Until)> _stuck = new();
    // Запрещённые переходы (BanLink): записи склада (не вершины сетки — Detour прижимает начало перехода к многоугольнику, и после
    // каждой перестройки куска оно уходит) и до какого времени; читает фильтр поиска — в том же потоке-владельце
    private readonly List<(NavLink Link, DateTime Until)> _banned = new();
    private readonly List<TaskCompletionSource<bool>> _settleWaiters = new();
    // Переходы загруженных частей по кускам их начала: подаются в кусок при каждой его (пере)стройке (WalkFlags). Списки — куски массива
    // самой части (AddLinks), общие у сеток процесса: не менять
    private readonly Dictionary<(int X, int Y), IReadOnlyList<NavLink>> _links = new();
    private readonly long[] _rayPath = new long[MaxPolys];
    // Коридор и прямой путь поиска: поиск идёт только в потоке-владельце и один за раз — массивы (до 114 КБ) переиспользуются
    private readonly long[] _corridor = new long[MaxPolys];
    private readonly DtStraightPath[] _straight = new DtStraightPath[MaxStraight];
    private long _clock;
    private int _version;
    private int _layers;
    private bool _rebuilding;
    private bool _overflowReported;

    // Снаружи: очередь владельцу и состояние частей для Place
    private readonly BlockingCollection<Action> _jobs = new();
    private readonly ConcurrentDictionary<(int Quad, int Part), NavPlace> _places = new();
    // Готовность частей в складе для водителя (что строить заранее): готовая — навсегда, нет — проверить снова через RecheckMissing
    private readonly Func<int, int, bool> _built;
    private readonly ConcurrentDictionary<(int Quad, int Part), (bool Built, DateTime At)> _stored = new();
    private readonly Thread _owner;

    /// <param name="built">Готова ли часть (квадрат, часть) в складе — без чтения слоёв; null — по <paramref name="readPart"/>.</param>
    public NavMap(NavGrid grid, Func<int, int, NavPart?> readPart, Land land, NavMapOptions? options = null, Action<string>? log = null,
        Func<int, int, bool>? built = null)
    {
        _grid = grid;
        _readPart = readPart;
        _built = built ?? ((quad, part) => readPart(quad, part) is not null);
        _land = land;
        _arcs = new NavLinkFinder(land);
        _options = options ?? new NavMapOptions();
        _log = log;
        var s = grid.Settings;
        var tilesPerQuad = (int)Math.Round(NavGrid.QuadSize / s.TileSize);
        _capacity = DtUtils.NextPow2(_options.MaxQuads * tilesPerQuad * tilesPerQuad * _options.LayersPerTile);
        var orig = new RcVec3f(grid.OriginX, 0, grid.OriginY);
        _mesh.Init(new DtNavMeshParams { orig = orig, tileWidth = s.TileSize, tileHeight = s.TileSize, maxTiles = _capacity, maxPolys = 1 << 12 }, VertsPerPoly);
        var cacheParams = new DtTileCacheParams
        {
            orig = orig,
            cs = s.Cell,
            ch = s.CellHeight,
            width = s.TileCells,
            height = s.TileCells,
            walkableHeight = s.AgentHeight,
            walkableRadius = s.AgentHalfWidth,
            walkableClimb = Climb(s),
            maxSimplificationError = SimplificationError,
            maxTiles = _capacity,
            // Город: ~90 NPC, мобы, места застреваний — с запасом (DtTileCache хранит препятствия списком, номер — 16 бит)
            maxObstacles = 1024,
        };
        _cache = new DtTileCache(cacheParams, NavTileBuilder.Storage, _mesh, DtTileCacheCompressorFactory.Shared.Create(0), new WalkFlags(_links))
        {
            Share = (tile, build) =>
            {
                _links.TryGetValue((tile.header.tx, tile.header.ty), out var links);
                return NavShared.Mesh(tile.data, s, links ?? [], build);
            },
        };
        _query = new NavQuery(_mesh);
        _owner = new Thread(Loop) { IsBackground = true, Name = "Навсетка" };
        _owner.Start();
    }

    /// <summary>Сетка по складу: части квадрата — из <see cref="NavStore"/> с отпечатком файлов игры этого квадрата.</summary>
    public static NavMap Open(NavStore store, string server, MapFiles files, NavSettings settings, Land land, NavMapOptions? options = null,
        Action<string>? log = null)
    {
        var grid = new NavGrid(files.Width, files.Height, settings);
        var prints = new ConcurrentDictionary<int, string>();
        string Print(int quad) => prints.GetOrAdd(quad, q => NavStore.Fingerprint(files, grid, q));
        return new NavMap(grid, (quad, part) => NavShared.Part($"{store.PartPath(server, files.Map, quad, part)}|{settings.ToJson()}|{Print(quad)}",
                () => store.ReadPart(server, files.Map, quad, part, settings, Print(quad))), land, options, log,
            (quad, part) => store.IsBuilt(server, files.Map, quad, part, settings, Print(quad)));
    }

    public NavGrid Grid => _grid;

    /// <summary>
    /// Версия сетки (<see cref="IDriveMap.Version"/>): растёт, когда загрузился или выгрузился кусок, перестроился после препятствия,
    /// поставилось или убралось препятствие, запрещён переход. Пишет поток-владелец, читает кто угодно.
    /// </summary>
    public int Version => Volatile.Read(ref _version);

    /// <summary>Мест под слои кусков в памяти.</summary>
    public int Capacity => _capacity;

    /// <summary>
    /// Сетка у точки: нет в складе / грузится / готово. Заодно просит владельца держать это место (и соседние квадраты, если близко)
    /// в памяти. Ещё не спрошенное место — «грузится».
    /// </summary>
    public NavPlace Place(float x, float y)
    {
        if (_grid.QuadAt(x, y) is not { } quad)
            return NavPlace.OffMap;
        Post(() => Ensure([(x, y)]));
        return PlaceKnown(quad, x, y);
    }

    /// <summary>Квадрат у точки и готова ли там часть в складе (без загрузки в память); null — за краем карты.</summary>
    public (int Quad, bool Built)? Stored(float x, float y)
    {
        if (_grid.QuadAt(x, y) is not { } quad)
            return null;
        var key = (quad, _grid.PartAt(quad, x, y));
        var now = DateTime.UtcNow;
        if (!_stored.TryGetValue(key, out var known) || (!known.Built && now - known.At > _options.RecheckMissing))
            _stored[key] = known = (_built(key.quad, key.Item2), now);
        return (quad, known.Built);
    }

    /// <summary>Подгрузить место у точки заранее (квадрат и близкие соседи), не ждать.</summary>
    public void Want(Position at) => Post(() => Ensure([(at.X, at.Y)]));

    /// <summary>Подгрузить место у точек (квадраты и близкие соседи); ответ — когда всё загружено или известно, что не построено.</summary>
    public Task Prepare(params Position[] points)
    {
        var where = points.Select(p => (p.X, p.Y)).ToArray();
        return Call(() => Ensure(where)).ContinueWith(_ => Settle()).Unwrap();
    }

    /// <summary>Всё спрошенное загружено, препятствия разложены по кускам, Местность прочитана.</summary>
    public Task Settle() => Call(() =>
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _settleWaiters.Add(tcs);
        return tcs.Task;
    }).Unwrap();

    /// <summary>
    /// NPC из снимка — запрет: коробка по осям, полуширина — радиус тела модели (без тела — 1 м) + полуширина коробки перса и запас, рост — модели (без тела — 2 м),
    /// от ног с запасом вниз.
    /// Пропавшие убираются, сдвинувшиеся больше чем на 1 м и сменившие размер (загрузилась модель) — переставляются. Куски перестраиваются тут же (как <see cref="AddStuck"/>).
    /// </summary>
    public void SetNpcs(IEnumerable<NavNpc> npcs)
    {
        var list = npcs.ToList();
        Post(() =>
        {
            Sync(_npcs, list.Select(n => (n.Id, new Shape(n.Feet.X, n.Feet.Height - NpcBelow, n.Feet.Y,
                (n.Radius > 0 ? n.Radius : NpcRadius) + _grid.Settings.AgentHalfWidth + _grid.Settings.Clearance, (n.Height > 0 ? n.Height : NpcHeight) + NpcBelow,
                NavArea.Null, Box: true))));
            Rebuild();
        });
    }

    /// <summary>
    /// Агр мобов, нападающих сами, — вид пола <see cref="NavArea.Aggro"/> (дорого, но проходимо): цилиндр радиуса агр + запас,
    /// по высоте — пол, где грудь перса (1 м над полом) в шаре. Пропавшие убираются, сдвинувшиеся — переставляются. Куски перестраиваются
    /// тут же (как <see cref="AddStuck"/>): поиск, спрошенный после, видит новые полы.
    /// </summary>
    public void SetMobs(IEnumerable<NavMob> mobs, float margin)
    {
        var list = mobs.Where(m => m.AggroRadius > 0).ToList();
        Post(() =>
        {
            Sync(_mobs, list.Select(m =>
            {
                var r = m.AggroRadius + margin;
                return (m.Id, new Shape(m.At.X, m.At.Height - r - Chest, m.At.Y, r, 2 * r + Chest, NavArea.Aggro));
            }));
            Rebuild();
        });
    }

    /// <summary>
    /// Место застревания — запрет на <paramref name="life"/> (сетка одна на процесс: столб от одного поведения не должен вечно мешать
    /// другому): круг радиуса <paramref name="radius"/> + полуширина коробки перса, от ног −1 до +3 м.
    /// </summary>
    /// <remarks>Куски перестраиваются тут же (до 0,2 с): поиск пути, спрошенный после, обходит место.</remarks>
    public Task AddStuck(Position at, float radius, TimeSpan life)
        => Call(() =>
        {
            var shape = new Shape(at.X, at.Height - StuckBelow, at.Y, radius + _grid.Settings.AgentHalfWidth, StuckHeight, NavArea.Null);
            _stuck.Add((Add(shape), DateTime.UtcNow + life));
            Rebuild();
        });

    /// <summary>Найти путь по земле (только расчёт). Высота цели — с запасом вниз: пол цели — <see cref="Land.GoalFloor"/>.</summary>
    public Task<NavRoute> FindPath(Position from, Position to, NavCosts? costs = null)
        => Call(() =>
        {
            Ensure([(from.X, from.Y), (to.X, to.Y)]);
            var filter = Filter(costs);
            var route = Search(from, to, filter);
            // Поиск Detour хранит у многоугольника одно место входа: два перехода в один многоугольник (отвесный спуск у подножия и
            // спуск прыжком дальше) он сравнивает только по цене самого перехода — прыжок вперёд ему не виден. Путь с отвесным спуском
            // при разрешённых прыжках сверяем с путём без отвесных (цены обоих — по лучам, как есть)
            if (route.Status == NavRouteStatus.Found && filter.Costs.Jumps && filter.Costs.Descents && route.Points.Any(p => p.Area == NavArea.Descent)
                && Search(from, to, Filter(filter.Costs with { Descents = false })) is { Status: NavRouteStatus.Found } other && other.Cost < route.Cost - DescentGain)
                return other;
            return route;
        });

    /// <summary>
    /// Цена пути от <paramref name="from"/> через точки по сетке, как она сейчас (с препятствиями), — в «ровных метрах» фильтра
    /// <see cref="NavCosts"/>; null — непроходим: отрезок упирается в стену, NPC, место застревания или кончается не на этаже своей
    /// точки (дорога под мостом к точке на мосту). Дёшево (лучи по многоугольникам): водитель сверяет остаток старого пути с новым и
    /// смотрит, видна ли следующая точка напрямую. Последний отрезок может кончаться вне сетки не дальше
    /// <see cref="NavCosts.GoalSnap"/> (цель у стены).
    /// </summary>
    public Task<float?> RouteCost(Position from, IReadOnlyList<Position> points, NavCosts? costs = null)
        => RouteCost(from, points.Select(p => new NavPoint(p, NavArea.Ground, p.Height)).ToList(), costs);

    /// <summary>
    /// Цена остатка пути водителя (<see cref="IDriveMap.RouteCost"/>): отрезок после точки с видом перехода (5…9) — ценой перехода
    /// сетки с этими концами (такого нет, не связан или вид выключен в ценах — null). Отрезок от <paramref name="from"/> до первой
    /// точки — всегда по сетке: перс в воздухе посреди перехода не на сетке.
    /// </summary>
    public Task<float?> RouteCost(Position from, IReadOnlyList<NavPoint> points, NavCosts? costs = null)
        => Call(() => Walk([new NavPoint(from, NavArea.Ground, from.Height), .. points], Filter(costs)));

    /// <summary>
    /// Переход с этими концами (как в точках пути) — запрет на <paramref name="life"/>: водитель промахнулся на нём (сел не там, упёрся).
    /// Поиск и цена остатка пути его не пускают; сетка одна на процесс — новый поход к той же цели не получает те же попытки.
    /// </summary>
    public Task BanLink(Position from, Position to, TimeSpan life)
        => Call(() =>
        {
            var now = DateTime.UtcNow;
            _banned.RemoveAll(b => b.Until <= now);
            // Концы точек пути — вершины сетки, они сдвинуты от записи склада не больше радиуса перехода и привязки: ближайший по обоим
            var link = _links.Values.SelectMany(l => l)
                .Select(l => (Link: l, Gap: Flat(from, new Position(l.FromX, l.FromH, l.FromY)) + Flat(to, new Position(l.ToX, l.ToH, l.ToY))))
                .Where(x => x.Gap <= 2 * BanSnap).OrderBy(x => x.Gap).Select(x => (NavLink?)x.Link).FirstOrDefault();
            if (link is { } found)
            {
                _banned.Add((found, now + life));
                _version++;
            }
        });

    // Переход многоугольника — запись склада в списке куска по номеру (userId), как её подавал WalkFlags
    private bool IsBanned(DtMeshTile tile, DtPoly poly)
    {
        if (_banned.Count == 0)
            return false;
        var data = tile.data;
        foreach (var con in data.offMeshCons)
            if (data.polys[con.poly] == poly)
            {
                var now = DateTime.UtcNow;
                return _links.TryGetValue((data.header.x, data.header.y), out var list) && con.userId < list.Count
                       && _banned.Any(b => b.Until > now && b.Link == list[con.userId]);
            }
        return false;
    }

    // Цены — с дугой прыжка карты этой сетки
    private NavFilter Filter(NavCosts? costs) => new((costs ?? new NavCosts()) with { Arc = _land.Jumps }, IsBanned);

    /// <summary>
    /// Переходы загруженных частей с началом в прямоугольнике и связались ли они — для Probe (не связавшиеся: начало или конец без
    /// многоугольника) и картинки.
    /// </summary>
    public Task<List<NavLinkState>> Links(float minX, float minY, float maxX, float maxY)
        => Call(() =>
        {
            bool Inside(NavLink l) => l.FromX >= minX && l.FromX <= maxX && l.FromY >= minY && l.FromY <= maxY;
            var result = new List<NavLinkState>();
            var tiles = new DtMeshTile[MaxLayers];
            foreach (var pair in _links)
            {
                var list = pair.Value;
                if (!list.Any(Inside))
                    continue;
                // Переход подан во все слои куска: связан, если связался хоть в одном
                var states = new (bool Start, bool End)[list.Count];
                var n = _mesh.GetTilesAt(pair.Key.X, pair.Key.Y, tiles, tiles.Length);
                for (var t = 0; t < n; t++)
                    foreach (var con in tiles[t].data.offMeshCons)
                    {
                        var poly = tiles[t].data.polys[con.poly];
                        var k = con.userId;
                        if (k < list.Count)
                            states[k] = (states[k].Start || poly.firstLink != DtDetour.DT_NULL_LINK, states[k].End || Landing(tiles[t], poly) != 0);
                    }
                for (var k = 0; k < list.Count; k++)
                    if (Inside(list[k]))
                        result.Add(new NavLinkState(list[k], states[k].Start, states[k].End));
            }
            return result;
        });

    /// <summary>Многоугольники сетки и препятствия в прямоугольнике — для картинки.</summary>
    public Task<(List<NavPolygon> Polygons, List<NavObstacleShape> Obstacles)> Picture(float minX, float minY, float maxX, float maxY)
        => Call(() =>
        {
            var polygons = new List<NavPolygon>();
            for (var i = 0; i < _mesh.GetMaxTiles(); i++)
            {
                var data = _mesh.GetTile(i)?.data;
                if (data?.header is not { } h || h.bmax.X < minX || h.bmin.X > maxX || h.bmax.Z < minY || h.bmin.Z > maxY)
                    continue;
                for (var p = 0; p < h.polyCount; p++)
                {
                    var poly = data.polys[p];
                    if (poly.GetPolyType() != DtPolyTypes.DT_POLYTYPE_GROUND)
                        continue;
                    var points = new float[poly.vertCount * 3];
                    for (var k = 0; k < poly.vertCount; k++)
                    {
                        var v = poly.verts[k] * 3;
                        (points[k * 3], points[k * 3 + 1], points[k * 3 + 2]) = (data.verts[v], data.verts[v + 1], data.verts[v + 2]);
                    }
                    polygons.Add(new NavPolygon((NavArea)poly.GetArea(), points));
                }
            }
            var obstacles = _npcs.Values.Concat(_mobs.Values).Concat(_stuck.Select(s => s.Obstacle))
                .Select(o => o.Shape)
                .Where(s => s.X + s.Radius >= minX && s.X - s.Radius <= maxX && s.Y + s.Radius >= minY && s.Y - s.Radius <= maxY)
                .Select(s => new NavObstacleShape(s.X, s.Low, s.Y, s.Radius, s.Height, s.Area, s.Box))
                .ToList();
            return (polygons, obstacles);
        });

    public Task<NavMapStats> Stats() => Call(() => new NavMapStats(_quads.Count, _layers, _capacity,
        _npcs.Count + _mobs.Count + _stuck.Count, _rebuilding ? 1 : 0,
        string.Join(", ", _quads.Values.OrderBy(q => q.Quad).Select(q => $"{q.Quad}: {q.Parts.Count(p => p.State == NavPlace.Ready)}/{q.Parts.Length}"))));

    public void Dispose()
    {
        _jobs.CompleteAdding();
        _owner.Join(TimeSpan.FromSeconds(5));
    }

    // ── Поток-владелец ──

    private void Post(Action job)
    {
        if (!_jobs.IsAddingCompleted)
            _jobs.Add(job);
    }

    private Task<T> Call<T>(Func<T> job)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        Post(() =>
        {
            try
            {
                tcs.SetResult(job());
            }
            catch (Exception e)
            {
                tcs.SetException(e);
            }
        });
        return tcs.Task;
    }

    private Task Call(Action job) => Call(() =>
    {
        job();
        return true;
    });

    private void Loop()
    {
        while (!_jobs.IsCompleted)
        {
            try
            {
                // Вопрос из очереди, потом порция фоновой работы: спрашивающий ждёт не дольше порции
                var wait = HasWork() ? 0 : _stuck.Count > 0 || _settleWaiters.Count > 0 ? 100 : Timeout.Infinite;
                if (_jobs.TryTake(out var job, wait))
                    job();
                if (HasWork())
                    Slice();
                Expire();
                if (_settleWaiters.Count > 0 && !HasWork() && LandReady())
                {
                    foreach (var waiter in _settleWaiters)
                        waiter.TrySetResult(true);
                    _settleWaiters.Clear();
                }
            }
            catch (Exception e) when (e is not ThreadAbortException)
            {
                // Поток-владелец не должен умереть от одной ошибки: без него сетка встанет целиком
                _log?.Invoke($"Навсетка: ошибка — {e.Message}");
            }
        }
    }

    private bool HasWork() => _rebuilding || _quads.Values.Any(q => q.Parts.Any(p => p.State == NavPlace.Loading));

    // Местность нужна только там, где есть сетка: квадрат без неё читать незачем (тела города — секунды)
    private bool LandReady() => _quads.Values.All(q => !q.LandAsked || LandReady(q.Quad));

    // Местность квадрата прочитана; прямоугольник — внутри квадрата на метр: на самом краю он задел бы и соседей
    private bool LandReady(int quad)
    {
        var (minX, minY, maxX, maxY) = _grid.QuadBounds(quad);
        return _land.Ready(minX + 1, minY + 1, maxX - 1, maxY - 1);
    }

    // Порция фоновой работы: подгрузка ближних частей, потом перестройка кусков после препятствий
    private void Slice()
    {
        var clock = Stopwatch.StartNew();
        while (clock.ElapsedMilliseconds < _options.SliceMs)
        {
            var next = _quads.Values.OrderByDescending(q => q.Used)
                .SelectMany(q => q.Order.Select(p => (Slot: q, Part: q.Parts[p])))
                .FirstOrDefault(x => x.Part.State == NavPlace.Loading);
            if (next.Slot is not null)
            {
                LoadSome(next.Slot, next.Part, clock);
                continue;
            }
            if (!_rebuilding)
                return;
            try
            {
                _rebuilding = !_cache.Update();
                _version++;
            }
            catch (Exception e)
            {
                // Кусок не перестроился (областей больше байта и т. п.) — остаётся прежним
                _log?.Invoke($"Навсетка: кусок не перестроился после препятствий — {e.Message}");
            }
        }
    }

    // Часть: прочитать из склада, потом слои — пока есть время порции
    private void LoadSome(QuadSlot slot, PartSlot part, Stopwatch clock)
    {
        if (part.Data is null)
        {
            try
            {
                part.Source = part.Data = _readPart(slot.Quad, part.Part);
            }
            catch (Exception e)
            {
                _log?.Invoke($"Навсетка: часть {part.Part} квадрата {slot.Quad} не прочиталась — {e.Message}");
            }
            if (part.Data is null)
            {
                Finish(slot, part, NavPlace.NotBuilt);
                return;
            }
            // Переходы — до кусков части: каждый кусок получит свои при (пере)стройке
            part.LinkTiles.AddRange(AddLinks(_links, _grid, part.Data.Links));
        }
        var tiles = part.Data.Tiles;
        while (part.Tile < tiles.Count && clock.ElapsedMilliseconds < _options.SliceMs)
        {
            var tile = tiles[part.Tile];
            if (part.Layer >= tile.Layers.Count)
            {
                (part.Tile, part.Layer) = (part.Tile + 1, 0);
                continue;
            }
            var layer = tile.Layers[part.Layer++];
            if (_layers >= _capacity)
            {
                if (!_overflowReported)
                    _log?.Invoke($"⚠ Навсетка: мест под слои кусков не хватило ({_capacity}) — часть сетки не загружена");
                _overflowReported = true;
                continue;
            }
            try
            {
                var tileRef = _cache.AddTile(layer, 0);
                if (tileRef == 0)
                    continue;
                part.Refs.Add(tileRef);
                _layers++;
                _version++;
                _cache.BuildNavMeshTile(tileRef);
            }
            catch (Exception e)
            {
                _log?.Invoke($"Навсетка: кусок {tile.X}×{tile.Y} квадрата {slot.Quad} не загрузился — {e.Message}");
            }
        }
        if (part.Tile >= tiles.Count)
            Finish(slot, part, NavPlace.Ready);
    }

    private void Finish(QuadSlot slot, PartSlot part, NavPlace state)
    {
        part.State = state;
        part.Data = null;
        part.Checked = DateTime.UtcNow;
        _places[(slot.Quad, part.Part)] = state;
        if (state == NavPlace.Ready && !slot.LandAsked)
        {
            slot.LandAsked = true;
            var (minX, minY, maxX, maxY) = _grid.QuadBounds(slot.Quad);
            _land.Prepare(minX + 1, minY + 1, maxX - 1, maxY - 1);
        }
        if (slot.Clock is { } clock && slot.Parts.All(p => p.State != NavPlace.Loading))
        {
            slot.Clock = null;
            int ready = slot.Parts.Count(p => p.State == NavPlace.Ready), missing = slot.Parts.Length - ready;
            // Проверка непостроенных частей заново ничего не нашла — не повторять ту же строку
            if (ready == slot.Reported)
                return;
            slot.Reported = ready;
            _log?.Invoke($"Навсетка: квадрат {slot.Quad} — загружено частей {ready}" + (missing > 0 ? $", нет в складе {missing}" : "")
                         + $", слоёв {slot.Parts.Sum(p => p.Refs.Count)}, {clock.ElapsedMilliseconds} мс");
        }
    }

    // Держать квадраты точек и соседние, к которым точки ближе NeighbourReach; лишние давно не нужные — выгрузить
    private void Ensure(IReadOnlyList<(float X, float Y)> points)
    {
        var tick = ++_clock;
        var needed = new HashSet<int>();
        foreach (var (x, y) in points)
            foreach (var quad in _grid.QuadsAround(x, y, _options.NeighbourReach))
                if (needed.Add(quad))
                    Want(quad, x, y, tick);
        foreach (var quad in needed)
            _quads[quad].Used = tick;
        while (_quads.Count > Math.Max(_options.MaxQuads, needed.Count))
            Unload(_quads.Values.Where(q => !needed.Contains(q.Quad)).OrderBy(q => q.Used).First());
    }

    private void Want(int quad, float x, float y, long tick)
    {
        if (!_quads.TryGetValue(quad, out var slot))
        {
            slot = new QuadSlot(quad, _grid.PartCount) { Used = tick, Clock = Stopwatch.StartNew() };
            _quads[quad] = slot;
        }
        // Части — ближние к точке первыми; непостроенную — проверить снова, если давно
        if (_grid.QuadAt(x, y) == quad)
            slot.Order = _grid.PartsByDistance(quad, x, y).ToArray();
        var now = DateTime.UtcNow;
        foreach (var part in slot.Parts)
            if (part.State == NavPlace.NotBuilt && now - part.Checked > _options.RecheckMissing)
            {
                part.State = NavPlace.Loading;
                slot.Clock ??= Stopwatch.StartNew();
            }
        foreach (var part in slot.Parts)
            if (part.State == NavPlace.Loading)
                _places[(quad, part.Part)] = NavPlace.Loading;
    }

    private void Unload(QuadSlot slot)
    {
        _version++;
        foreach (var part in slot.Parts)
        {
            foreach (var tileRef in part.Refs)
            {
                if (_cache.GetTileByRef(tileRef)?.header is { } h)
                    _mesh.RemoveTile(_mesh.GetTileRefAt(h.tx, h.ty, h.tlayer));
                _cache.RemoveTile(tileRef);
                _layers--;
            }
            foreach (var tile in part.LinkTiles)
                _links.Remove(tile);
            _places.TryRemove((slot.Quad, part.Part), out _);
        }
        _quads.Remove(slot.Quad);
        _overflowReported = false;
        _log?.Invoke($"Навсетка: квадрат {slot.Quad} выгружен");
    }

    // Место готово, если часть загружена и Местность у неё прочитана
    private NavPlace PlaceKnown(int quad, float x, float y)
    {
        if (!_places.TryGetValue((quad, _grid.PartAt(quad, x, y)), out var place))
            return NavPlace.Loading;
        return place != NavPlace.Ready || LandReady(quad) ? place : NavPlace.Loading;
    }

    // ── Препятствия ──

    // Radius — радиус цилиндра или полуширина коробки по осям (Box): у коробки вид пола всегда Null — так её размечает TileCache
    private readonly record struct Shape(float X, float Low, float Y, float Radius, float Height, NavArea Area, bool Box = false);

    private sealed record Obstacle(long Ref, Shape Shape);

    private Obstacle Add(Shape s)
    {
        (_rebuilding, _version) = (true, _version + 1);
        var id = s.Box
            ? _cache.AddBoxObstacle(new RcVec3f(s.X - s.Radius, s.Low, s.Y - s.Radius), new RcVec3f(s.X + s.Radius, s.Low + s.Height, s.Y + s.Radius))
            : _cache.AddObstacle(new RcVec3f(s.X, s.Low, s.Y), s.Radius, s.Height, (byte)s.Area);
        return new Obstacle(id, s);
    }

    private void Remove(Obstacle o)
    {
        (_rebuilding, _version) = (true, _version + 1);
        _cache.RemoveObstacle(o.Ref);
    }

    private void Sync(Dictionary<long, Obstacle> have, IEnumerable<(long Id, Shape Shape)> wanted)
    {
        var seen = new HashSet<long>();
        foreach (var (id, shape) in wanted)
        {
            if (!seen.Add(id))
                continue;
            if (have.TryGetValue(id, out var old))
            {
                var s = old.Shape;
                float dx = s.X - shape.X, dy = s.Y - shape.Y, dh = s.Low - shape.Low;
                if (dx * dx + dy * dy + dh * dh < Moved * Moved
                    && Math.Abs(s.Radius - shape.Radius) < Resized && Math.Abs(s.Height - shape.Height) < Resized)
                    continue;
                Remove(old);
            }
            have[id] = Add(shape);
        }
        foreach (var id in have.Keys.Where(id => !seen.Contains(id)).ToList())
        {
            Remove(have[id]);
            have.Remove(id);
        }
    }

    // Перестроить куски после препятствий сейчас, не дольше RebuildMs (остаток — порциями в Slice)
    private void Rebuild()
    {
        var clock = Stopwatch.StartNew();
        while (_rebuilding && clock.ElapsedMilliseconds < RebuildMs)
        {
            _rebuilding = !_cache.Update();
            _version++;
        }
    }

    private void Expire()
    {
        var now = DateTime.UtcNow;
        for (var i = _stuck.Count - 1; i >= 0; i--)
            if (_stuck[i].Until <= now)
            {
                Remove(_stuck[i].Obstacle);
                _stuck.RemoveAt(i);
            }
    }

    // ── Поиск ──

    private NavRoute Search(Position from, Position to, NavFilter filter)
    {
        try
        {
            return SearchNodes(from, to, filter);
        }
        finally
        {
            // Глубокий поиск оставил большой запас узлов (~105 байт на шаг: 163 тыс. шагов — 17 МБ) — отдать сразу (после него
            // поисков по земле может долго не быть: дальше летим), процесс 32-битный
            if (_query.Nodes > KeepNodes)
                _query.Trim(KeepNodes);
        }
    }

    private NavRoute SearchNodes(Position from, Position to, NavFilter filter)
    {
        var clock = Stopwatch.StartNew();
        if (Problem(from, "начала", NavRouteStatus.StartOff) is { } startProblem)
            return startProblem;
        if (Problem(to, "цели", NavRouteStatus.GoalOff) is { } goalProblem)
            return goalProblem;

        var goalHeight = _land.GoalFloor(to.X, to.Y, to.Height)?.Height ?? to.Height;
        var goal = new Position(to.X, goalHeight, to.Y);
        if (Anchor(from, StartUp, StartDown, StartReach, filter) is not var (startRef, startPos))
            return NavRoute.Fail(NavRouteStatus.StartOff, $"начало вне сетки: пола сетки ближе {StartReach[StartReach.Length - 1]:0} м нет");
        if (Anchor(goal, GoalUp, GoalDown, GoalReach, filter) is not var (endRef, endPos))
            return NavRoute.Fail(NavRouteStatus.GoalOff, $"цель вне сетки: пола сетки ближе {GoalReach[GoalReach.Length - 1]:0} м нет");
        // Цель на самом NPC (к нему говорить) — не напрямик в него, а до ближайшего места у его коробки
        var snapped = Flat(goal, endPos) <= filter.Costs.GoalSnap && !InNpc(goal);

        var corridor = _corridor;
        var status = _query.InitSlicedFindPath(startRef, endRef, startPos, endPos, filter, 0);
        var iterations = 0;
        while (status.InProgress() && iterations < filter.Costs.MaxIterations && clock.Elapsed < filter.Costs.MaxTime)
        {
            status = _query.UpdateSlicedFindPath(IterationsPerStep, out var done);
            iterations += done;
        }
        var unfinished = status.InProgress();
        // Цель не достигнута: лучшее место — своё, не под целью и не над ней (Detour берёт ближайшее по прямой с высотой)
        var near = default(RcVec3f);
        if (!status.Failed() && !_query.Reached)
        {
            // Перебрал всё, а куски вокруг ещё грузятся: ближайшее место может быть в них — ответ потом
            if (!unfinished && _quads.Values.FirstOrDefault(q => q.Parts.Any(x => x.State == NavPlace.Loading)) is { } loading)
                return NavRoute.Fail(NavRouteStatus.Loading, $"цель не достигнута, а сетка грузится: квадрат {loading.Quad}", loading.Quad)
                    with { SearchTime = clock.Elapsed, Iterations = iterations };
            if (Near(goal, unfinished) is not var (best, at))
                return NavRoute.Fail(NavRouteStatus.GoalOff, "цель недостижима: рядом места нет")
                    with { SearchTime = clock.Elapsed, Iterations = iterations };
            (_query.Best, near) = (best, at);
        }
        var final = _query.FinalizeSlicedFindPath(corridor, out var count, corridor.Length);
        if (status.Failed() || final.Failed() || count == 0)
            return NavRoute.Fail(NavRouteStatus.StartOff, "поиск не начался: начало или цель пропали из сетки") with { SearchTime = clock.Elapsed };

        var reached = corridor[count - 1] == endRef;
        var end = reached ? endPos : near;
        var straight = _straight;
        _query.FindStraightPath(startPos, end, corridor, count, straight, out var corners, straight.Length,
            DtStraightPathOptions.DT_STRAIGHTPATH_AREA_CROSSINGS);

        var points = new List<NavPoint>();
        // Перс вне сетки (прижат к камню, в столбе NPC) — первый отрезок напрямик к ближайшей точке сетки
        if (Flat(from, startPos) > 0.05f)
            points.Add(new NavPoint(from, AreaOf(startRef), from.Height));
        var cursor = 0;
        for (var i = 0; i < corners; i++)
        {
            var p = straight[i].pos;
            // Начало перехода — угол с флагом, следующий — его конец; вид — у многоугольника перехода, коридор дальше — после него
            var linkRef = (straight[i].flags & DtStraightPathFlags.DT_STRAIGHTPATH_OFFMESH_CONNECTION) != 0 ? straight[i].refs
                // Перс у самого начала перехода: Detour пропускает портал у начала пути — угол без флага, переход — следом в коридоре
                : i == 0 && count > 1 && LinkStart(corridor[1]) is { } s && RcVec3f.Distance(s, p) < 0.05f ? corridor[1] : 0;
            var link = linkRef != 0;
            if (link)
                cursor = Math.Max(cursor, Array.IndexOf(corridor, linkRef, cursor, count - cursor) + 1);
            var area = link ? AreaOf(linkRef)
                : i + 1 < corners ? AreaBetween(p, straight[i + 1].pos, corridor, count, ref cursor) : AreaOf(corridor[count - 1]);
            var floor = FloorAt(p.X, p.Z, p.Y) ?? p.Y;
            var point = new NavPoint(new Position(p.X, floor, p.Z), area, p.Y);
            // Смена вида пола у самого поворота — одна точка, вид пола — отрезка после неё
            if (points.Count > 0 && Flat(points[points.Count - 1].At, point.At) < 0.05f && Math.Abs(points[points.Count - 1].At.Height - floor) < 0.05f)
                points[points.Count - 1] = points[points.Count - 1] with { Area = area };
            else
                points.Add(point);
        }
        // Цель у края сетки (ресурс у стены) — последний отрезок напрямик
        if (reached && snapped && !unfinished && Flat(goal, endPos) > 0.05f)
            points.Add(new NavPoint(goal, points.Count > 0 ? points[points.Count - 1].Area : NavArea.Ground, goal.Height));

        // Цена — так же, как остаток старого пути у водителя (сравнимы); луч не прошёл (край сетки на углу) — по длине и видам пола
        var cost = points.Count > 1 ? Walk(points, filter) ?? Price(points, filter.Costs) : 0;
        // Точки у края агра — чуть наружу: путь по самому ребру луч считает агром (цена скачет на сотни), а рядом с ним — нет
        if (PadAggro(points, filter) is { } padded && Walk(padded, filter) is { } paddedCost && paddedCost < cost)
            (points, cost) = (padded, paddedCost);
        var (length, seconds) = Measure(points, filter.Costs);
        var result = unfinished
            ? new NavRoute(NavRouteStatus.TooLong, $"не посчитался за {iterations} шагов, {clock.ElapsedMilliseconds} мс — точки до лучшего места", points)
            : !reached
                ? new NavRoute(NavRouteStatus.Nearest, $"цель недостижима — путь до ближайшего места, {Flat(goal, points[points.Count - 1].At):0.0} м от цели", points)
                : !snapped
                    ? new NavRoute(NavRouteStatus.Nearest, $"цель вне сетки — путь до ближайшего места, {Flat(goal, endPos):0.0} м от цели", points)
                    : new NavRoute(NavRouteStatus.Found, "", points);
        // Прыжок прямо к цели дешевле пути сетки (или та цели не достигла) — он
        if (DirectJump(from, goal, endRef, result.Status == NavRouteStatus.Found ? cost : float.MaxValue, filter) is { } leap)
            result = leap;
        else
            result = result with { Length = length, Seconds = seconds, Cost = cost };
        return result with { SearchTime = clock.Elapsed, Iterations = iterations };
    }

    // Точки пути, отодвинутые от агра: поворот (не первая, не последняя, не конец перехода) в пределах AggroEdge от края шара, на
    // высоте шара — по горизонтали от его центра до радиус + AggroPad, если там сетка не агра. null — мобов нет или ничего не сдвинулось
    private List<NavPoint>? PadAggro(List<NavPoint> points, NavFilter filter)
    {
        if (_mobs.Count == 0)
            return null;
        List<NavPoint>? padded = null;
        for (var i = 1; i < points.Count - 1; i++)
        {
            var point = points[i];
            if (NavLink.KindOf(point.Area) is not null || NavLink.KindOf(points[i - 1].Area) is not null)
                continue;
            Shape? edge = null;
            var gap = AggroEdge;
            foreach (var o in _mobs.Values)
            {
                var s = o.Shape;
                var d = Math.Abs(Flat(point.At, new Position(s.X, 0, s.Y)) - s.Radius);
                if (d < gap && point.At.Height >= s.Low && point.At.Height <= s.Low + s.Height)
                    (edge, gap) = (s, d);
            }
            if (edge is not { } shape)
                continue;
            float dx = point.At.X - shape.X, dy = point.At.Y - shape.Y;
            var k = (shape.Radius + AggroPad) / Math.Max(1e-6f, (float)Math.Sqrt(dx * dx + dy * dy));
            float x = shape.X + dx * k, y = shape.Y + dy * k;
            var nudged = new RcVec3f(x, point.MeshHeight, y);
            _query.FindNearestPoly(nudged, new RcVec3f(2 * RayNudge, FloorGap, 2 * RayNudge), filter, out var poly, out var at, out _);
            float ex = at.X - x, ez = at.Z - y;
            if (poly == 0 || ex * ex + ez * ez > RayNudge * RayNudge / 4 || AreaOf(poly) is NavArea.Aggro or NavArea.Null)
                continue;
            padded ??= new List<NavPoint>(points);
            var floor = FloorAt(x, y, point.MeshHeight) ?? point.MeshHeight;
            padded[i] = point with { At = new Position(x, floor, y) };
        }
        return padded;
    }

    // Место у недостижимой цели из перебранных поиском (не переходы) — ближайшая к цели точка многоугольника на этаже цели (по высоте
    // от её пола не дальше роста перса; точка под целью — тогда вход в многоугольник), не дальше FloorReach. Ниже или выше — не
    // «рядом»: земля под закрытым павильоном на настиле на 3 м ниже его пола. Недосчитанный поиск, ещё не дошедший до окрестности
    // цели (лучшее по прямой с высотой дальше NearFlat по горизонтали), — лучшее по прямой: шаг вперёд, этаж там не важен. На этаже
    // цели места нет — тоже лучшее по прямой (ресурс на камне: подножия хватает дальности). null — перебранных мест нет
    private (DtNode Node, RcVec3f At)? Near(Position goal, bool unfinished)
    {
        var target = new RcVec3f(goal.X, goal.Height, goal.Y);
        bool OnFloor(RcVec3f at) => Math.Abs((FloorAt(at.X, at.Z, at.Y) ?? at.Y) - goal.Height) <= HostBody.Height;
        (DtNode Node, RcVec3f At)? raw = null, best = null;
        float rawDistance = float.MaxValue, bestDistance = FloorReach;
        // Многоугольник не шире куска: его точка ближе входа в него не больше чем на диагональ куска
        var slack = _grid.Settings.TileSize * 1.5f;
        foreach (var (node, distance) in _query.Visited().Select(n => (n, RcVec3f.Distance(n.pos, target))).OrderBy(p => p.Item2))
        {
            if (distance - slack >= Math.Max(rawDistance, bestDistance))
                break;
            // Посреди перехода не встать: место — где он садится
            if (NavLink.KindOf(AreaOf(node.id)) is not null)
                continue;
            _query.ClosestPointOnPoly(node.id, target, out var closest, out _);
            var d = RcVec3f.Distance(closest, target);
            if (d < rawDistance)
                (raw, rawDistance) = ((node, closest), d);
            foreach (var at in new[] { closest, node.pos })
                if (RcVec3f.Distance(at, target) is var dAt && dAt < bestDistance && OnFloor(at))
                {
                    (best, bestDistance) = ((node, at), dAt);
                    break;
                }
        }
        return unfinished && raw is { } r && Flat(goal, r.At) > NearFlat ? raw : best ?? raw;
    }

    // Прыжок от перса прямо к цели («прыжок — отрезок напрямик к цели»): переходы склада — в 8 сторон от края, и путь к цели на
    // уступе иначе идёт вдоль стены к месту прыжка. Цель ближе DirectReach по горизонтали (по высоте — любая: дуга садится
    // на склон раньше цели, дальше бегом) — дуга к ней (вперёд — до неё, дальше отвесно; «с места» и «с разбега» — на один пол),
    // одинарный, не вышел — двойной. Сел над целью на её этаж — путь [перс, цель]; сел раньше — ещё отрезок по сетке до цели.
    // Дешевле limit — он, иначе null
    private NavRoute? DirectJump(Position from, Position goal, long goalRef, float limit, NavFilter filter)
    {
        var costs = filter.Costs;
        var flat = Flat(from, goal);
        // Дешевле бега по прямой с надбавкой прыжок не бывает
        if (!costs.Allows(NavLinkKind.Jump) || flat < LinkSnap || flat > DirectReach || flat + JumpArc.LinkExtra * costs.Run >= limit
            || _land.Footing(from.X, from.Y, from.Height) is not { } hs || Math.Abs(hs - from.Height) > HostBody.StepHeight)
            return null;
        float dx = (goal.X - from.X) / flat, dy = (goal.Y - from.Y) / flat;
        foreach (var kind in new[] { NavLinkKind.Jump, NavLinkKind.Jump2 })
        {
            if (_arcs.Arc(from.X, from.Y, hs, dx, dy, kind, NavLinkFinder.Liftoff, out _, flat) is not { } stand
                || _arcs.Arc(from.X, from.Y, hs, dx, dy, kind, 0, out _, flat) is not { } run || Math.Abs(run.H - stand.H) > HostBody.StepHeight)
                continue;
            var (start, landing) = (new Position(from.X, hs, from.Y), new Position(stand.X, stand.H, stand.Y));
            var cost = costs.Link(kind, stand.Model ? NavLinkFlags.OntoModel : NavLinkFlags.None, landing.X - start.X, landing.Height - start.Height,
                landing.Y - start.Y);
            var area = AreaOf(goalRef);
            var points = new List<NavPoint> { new(start, NavLink.AreaOf(kind), hs) };
            if (Flat(landing, goal) > LinkSnap)
            {
                var rest = new List<NavPoint> { new(landing, area, landing.Height), new(goal, area, goal.Height) };
                if (Walk(rest, filter) is not { } walk)
                    continue;
                cost += walk;
                points.Add(rest[0]);
            }
            else if (Math.Abs(landing.Height - goal.Height) > FloorGap)
                continue;
            if (cost >= limit)
                continue;
            points.Add(new NavPoint(goal, area, goal.Height));
            var (length, seconds) = Measure(points, costs);
            return new NavRoute(NavRouteStatus.Found, "", points) { Length = length, Seconds = seconds, Cost = cost };
        }
        return null;
    }

    // Лучи по отрезкам от первой точки: каждый — от многоугольника, где кончился предыдущий (этаж не теряется); отрезок после точки
    // с видом перехода — переход сетки с этими концами, дальше — от многоугольника, куда он садится. Цена — фильтра. null — непроходим
    private float? Walk(IReadOnlyList<NavPoint> points, NavFilter filter)
    {
        if (Anchor(points[0].At, StartUp, StartDown, StartReach, filter) is not var (startRef, start))
            return null;
        long prevRef = 0;
        float cost = 0;
        for (var i = 1; i < points.Count; i++)
        {
            var end = points[i].At;
            if (NavLink.KindOf(points[i - 1].Area) is { } kind)
            {
                if (LinkAt(points[i - 1].At, end, kind, filter) is not var (linkRef, landRef, a, b, flags))
                    return null;
                cost += filter.Costs.Link(kind, flags, b.X - a.X, b.Y - a.Y, b.Z - a.Z);
                (prevRef, startRef, start) = (linkRef, landRef, b);
                continue;
            }
            var target = new RcVec3f(end.X, end.Height, end.Y);
            if (Flat(end, start) < 0.05f)
                continue;
            var slack = i == points.Count - 1 ? filter.Costs.GoalSnap : EdgeSlack;
            // Поворот пути — вершина у края сетки: луч из неё упирается в соседний по углу многоугольник сразу (t = 0), а посреди
            // отрезка — задевает такую же вершину. Тогда шаг чуть вперёд по отрезку: там сетка — луч дальше, нет — стена
            var from0 = start;
            for (var hops = 0; ; hops++)
            {
                if (hops > MaxRayHops)
                    return null;
                if (Step(from0, target, filter) is var (stepRef, stepAt))
                    (startRef, start) = (stepRef, stepAt);
                // Начало отрезка — точка поворота: шаг не нашёлся (у края сетки) — луч из неё как есть; посреди — стена, кроме
                // срезанного угла: до точки ближе CornerCut, а сама она на сетке (вершина у края: луч вдоль края выходит за него
                // клином между многоугольниками — у крутого берега на 1 м отрезка) — остаток напрямик
                else if (hops > 0)
                {
                    var rest = Flat(end, from0);
                    if (rest > CornerCut || Step(target, target, filter) is not var (endRef, _))
                        return null;
                    (cost, startRef, prevRef) = (cost + rest, endRef, 0);
                    break;
                }
                var hit = new DtRaycastHit { path = _rayPath, maxPath = _rayPath.Length };
                var status = _query.Raycast(startRef, start, target, filter, DtRaycastOptions.DT_RAYCAST_USE_COSTS, ref hit, prevRef);
                if (status.Failed() || hit.pathCount == 0)
                    return null;
                cost += hit.pathCost;
                (prevRef, startRef) = (hit.pathCount > 1 ? hit.path[hit.pathCount - 2] : prevRef, hit.path[hit.pathCount - 1]);
                if (hit.t > 1)
                    break;
                var left = (1 - hit.t) * Flat(end, start);
                if (left <= slack)
                {
                    cost += left;
                    break;
                }
                from0 = RcVec3f.Lerp(start, target, hit.t);
            }
            _query.ClosestPointOnPoly(startRef, target, out var at, out _);
            var floor = FloorAt(at.X, at.Z, at.Y) ?? at.Y;
            if (Math.Abs(floor - end.Height) > FloorGap)
                return null;
            start = at;
        }
        return cost;
    }

    // Переход сетки этого вида от a к b (вершины многоугольника перехода у точек, пол концов — у их высот): ссылка, многоугольник,
    // куда садится, концы в сетке, признаки; null — нет такого, не связан или фильтр не пускает этот вид
    private (long Ref, long Land, RcVec3f From, RcVec3f To, NavLinkFlags Flags)? LinkAt(Position a, Position b, NavLinkKind kind, NavFilter filter)
    {
        _mesh.CalcTileLoc(new RcVec3f(a.X, a.Height, a.Y), out var tx, out var ty);
        var tiles = new DtMeshTile[MaxLayers];
        var n = _mesh.GetTilesAt(tx, ty, tiles, tiles.Length);
        for (var t = 0; t < n; t++)
        {
            var data = tiles[t].data;
            foreach (var con in data.offMeshCons)
            {
                var poly = data.polys[con.poly];
                if (NavLink.KindOf((NavArea)poly.GetArea()) != kind || poly.firstLink == DtDetour.DT_NULL_LINK)
                    continue;
                var (from, to) = (Vertex(data, poly.verts[0]), Vertex(data, poly.verts[1]));
                if (Flat(a, from) > LinkSnap || Flat(b, to) > LinkSnap || Math.Abs(con.pos[0].Y - a.Height) > DtDetour.DT_OFFMESH_CON_CLIMB
                    || Math.Abs(con.pos[1].Y - b.Height) > DtDetour.DT_OFFMESH_CON_CLIMB || Landing(tiles[t], poly) is not (> 0 and var land))
                    continue;
                var linkRef = _mesh.GetPolyRefBase(tiles[t]) | (long)con.poly;
                return filter.PassFilter(linkRef, tiles[t], poly) ? (linkRef, land, from, to, (NavLinkFlags)poly.flags) : null;
            }
        }
        return null;
    }

    // Многоугольник, куда садится переход (связь с ребра 1 — конца); 0 — конец не связался
    private static long Landing(DtMeshTile tile, DtPoly poly)
    {
        for (var k = poly.firstLink; k != DtDetour.DT_NULL_LINK; k = tile.links[k].next)
            if (tile.links[k].edge == 1)
                return tile.links[k].refs;
        return 0;
    }

    private static RcVec3f Vertex(DtMeshData data, int v) => new(data.verts[v * 3], data.verts[v * 3 + 1], data.verts[v * 3 + 2]);

    // Начало луча: на RayNudge вперёд от точки к цели (не дальше середины), в многоугольнике под ним того же слоя (или на его
    // ребре); null — там сетки нет (стена, NPC)
    private (long Ref, RcVec3f At)? Step(RcVec3f from, RcVec3f to, NavFilter filter)
    {
        float dx = to.X - from.X, dz = to.Z - from.Z;
        var length = (float)Math.Sqrt(dx * dx + dz * dz);
        var k = Math.Min(RayNudge, length / 2) / Math.Max(length, 1e-6f);
        var nudged = new RcVec3f(from.X + dx * k, from.Y, from.Z + dz * k);
        _query.FindNearestPoly(nudged, new RcVec3f(2 * RayNudge, FloorGap, 2 * RayNudge), filter, out var poly, out var at, out _);
        // На ребре или внутри (шаг вдоль края сетки); дальше — за стеной
        float ex = at.X - nudged.X, ez = at.Z - nudged.Z;
        return poly != 0 && ex * ex + ez * ez <= RayNudge * RayNudge / 4 ? (poly, at) : null;
    }

    // Цена по точкам без сетки: длина со склоном × вид пола отрезка, переход — его цена (без признаков: их знает только сетка)
    private static float Price(List<NavPoint> points, NavCosts costs)
    {
        float cost = 0;
        for (var i = 1; i < points.Count; i++)
        {
            var (a, b) = (points[i - 1].At, points[i].At);
            float dx = b.X - a.X, dh = b.Height - a.Height, dy = b.Y - a.Y;
            cost += NavLink.KindOf(points[i - 1].Area) is { } kind
                ? costs.Link(kind, NavLinkFlags.None, dx, dh, dy)
                : costs.Slope(dx, dh, dy) * costs.Factor(points[i - 1].Area);
        }
        return cost;
    }

    // Нет сетки, грузится или за краем — ответ; готово — null
    private NavRoute? Problem(Position p, string what, NavRouteStatus off)
    {
        if (_grid.QuadAt(p.X, p.Y) is not { } quad)
            return NavRoute.Fail(off, $"у {what} — край карты");
        switch (PlaceKnown(quad, p.X, p.Y))
        {
            case NavPlace.NotBuilt:
                var slot = _quads[quad];
                var ready = slot.Parts.Count(x => x.State == NavPlace.Ready);
                return NavRoute.Fail(NavRouteStatus.NoMesh,
                    $"у {what} нет сетки: квадрат {quad} не построен (готово частей {ready} из {slot.Parts.Length})", quad) with { Built = (float)ready / slot.Parts.Length };
            case NavPlace.Loading:
                return NavRoute.Fail(NavRouteStatus.Loading, $"у {what} сетка грузится: квадрат {quad}", quad);
            default:
                return null;
        }
    }

    // Этаж Местности под точкой сетки (высоту сетки на холмах доверять нельзя). В броде (вода мельче NavSettings.FordDepth) пол сетки —
    // дно, а не поверхность воды, на которой Местность держит пол воды
    private float? FloorAt(float x, float y, float h)
        => _land.FloorNear(x, y, h) is not { } floor ? null
            : floor.Kind == FloorKind.Water && _land.GroundAt(x, y) is { } ground && floor.Height - ground < _grid.Settings.FordDepth ? ground
            : floor.Height;

    // Многоугольник у точки: ближайший (по горизонтали и по этажу) из тех, чей этаж — пол Местности, ближайший к высоте сетки, —
    // от высоты точки не ниже down и не выше up. Этаж решает Местность, а не сетка: без detail-mesh сетка на холмах врёт на метры.
    // Ищется в квадратах reach м вокруг, первый же круг с кандидатом — ответ.
    private (long Ref, RcVec3f Pos)? Anchor(Position p, float up, float down, float[] reaches, IDtQueryFilter filter)
    {
        var target = new RcVec3f(p.X, p.Height, p.Y);
        var polys = new long[256];
        foreach (var reach in reaches)
        {
            var collect = new DtCollectPolysQuery(polys, polys.Length);
            _query.QueryPolygons(new RcVec3f(p.X, p.Height + (up - down) / 2, p.Y),
                new RcVec3f(reach, (up + down) / 2 + MeshError, reach), filter, ref collect);
            (long Ref, RcVec3f Pos)? best = null;
            var bestScore = float.MaxValue;
            for (var i = 0; i < collect.NumCollected(); i++)
            {
                _query.ClosestPointOnPoly(polys[i], target, out var at, out _);
                var floor = FloorAt(at.X, at.Z, at.Y) ?? at.Y;
                if (floor > p.Height + up || floor < p.Height - down)
                    continue;
                float dx = at.X - p.X, dy = at.Z - p.Y, dh = floor - p.Height;
                var score = dx * dx + dy * dy + dh * dh;
                if (score < bestScore)
                    (best, bestScore) = ((polys[i], at), score);
            }
            if (best is not null)
                return best;
        }
        return null;
    }

    // Вид пола отрезка: многоугольник коридора, где середина отрезка (смены вида пола — точки прямого пути, внутри отрезка он один).
    // Отметка прямого пути у поворота («многоугольник, куда входим») бывает соседним по углу, а не тем, по которому дальше идём.
    private NavArea AreaBetween(RcVec3f a, RcVec3f b, long[] corridor, int count, ref int cursor)
    {
        var middle = RcVec3f.Lerp(a, b, 0.5f);
        var verts = new float[DtDetour.DT_VERTS_PER_POLYGON * 3];
        for (var k = cursor; k < count; k++)
        {
            _mesh.GetTileAndPolyByRefUnsafe(corridor[k], out var tile, out var poly);
            for (var v = 0; v < poly.vertCount; v++)
                Array.Copy(tile.data.verts, poly.verts[v] * 3, verts, v * 3, 3);
            if (DtUtils.PointInPolygon(middle, verts, poly.vertCount))
            {
                cursor = k;
                return (NavArea)poly.GetArea();
            }
        }
        return AreaOf(corridor[Math.Min(cursor, count - 1)]);
    }

    // Начало перехода (вершина в сетке); не переход — null
    private RcVec3f? LinkStart(long poly)
    {
        _mesh.GetTileAndPolyByRefUnsafe(poly, out var tile, out var p);
        return p.GetPolyType() == DtPolyTypes.DT_POLYTYPE_OFFMESH_CONNECTION ? Vertex(tile.data, p.verts[0]) : null;
    }

    private NavArea AreaOf(long poly)
    {
        _mesh.GetTileAndPolyByRefUnsafe(poly, out _, out var p);
        return (NavArea)p.GetArea();
    }

    private bool InNpc(Position p) => _npcs.Values.Any(o => o.Shape is var s && Math.Abs(p.X - s.X) < s.Radius && Math.Abs(p.Y - s.Y) < s.Radius
        && p.Height >= s.Low && p.Height <= s.Low + s.Height);

    private static float Flat(Position a, RcVec3f b) => (float)Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Z) * (a.Y - b.Z));

    private static float Flat(Position a, Position b) => a.HorizontalDistanceTo(b);

    // Длина в 3D и секунды: бег или вплавь по виду пола отрезка, склон ×(1 + (dh/d)²); переход — по дуге прыжка или бег и падение
    private static (float Length, float Seconds) Measure(List<NavPoint> points, NavCosts costs)
    {
        float length = 0, seconds = 0;
        for (var i = 1; i < points.Count; i++)
        {
            var (a, b) = (points[i - 1].At, points[i].At);
            float dx = b.X - a.X, dh = b.Height - a.Height, dy = b.Y - a.Y;
            length += (float)Math.Sqrt(dx * dx + dh * dh + dy * dy);
            seconds += NavLink.KindOf(points[i - 1].Area) is { } kind
                ? costs.Arc.Time(kind, (float)Math.Sqrt(dx * dx + dy * dy), dh, costs.Run)
                : costs.Slope(dx, dh, dy) / (points[i - 1].Area == NavArea.Water ? costs.Swim : costs.Run);
        }
        return (length, seconds);
    }

    // ── Состояние квадратов ──

    private sealed class QuadSlot(int quad, int parts)
    {
        public readonly int Quad = quad;
        public readonly PartSlot[] Parts = Enumerable.Range(0, parts).Select(p => new PartSlot(p)).ToArray();
        public int[] Order = Enumerable.Range(0, parts).ToArray();
        public long Used;
        // Пока грузится — время с начала, для лога; сколько частей было готово в прошлой строке лога
        public Stopwatch? Clock;
        public int Reported = -1;
        // Местность квадрата попросили прочитать (есть готовая часть)
        public bool LandAsked;
    }

    private sealed class PartSlot(int part)
    {
        public readonly int Part = part;
        public NavPlace State = NavPlace.Loading;
        public DateTime Checked;
        public NavPart? Data;
        // Часть склада, пока загружена: по ней другие сетки процесса берут те же слои и готовые куски (NavShared)
        public NavPart? Source;
        public int Tile, Layer;
        public readonly List<long> Refs = new();
        // Куски, куда разложены переходы части
        public readonly List<(int X, int Y)> LinkTiles = new();
    }

    /// <summary>
    /// Разложить переходы по кускам сетки, где их начало (там их хранит Detour); куда попали. В складе переходы куска идут подряд — список
    /// куска не копия, а отрезок массива части (переходов сотни тысяч); вразнобой — склеиваются.
    /// </summary>
    internal static HashSet<(int X, int Y)> AddLinks(Dictionary<(int X, int Y), IReadOnlyList<NavLink>> to, NavGrid grid, IReadOnlyList<NavLink> links)
    {
        (int, int) TileOf(NavLink l) => ((int)Math.Floor((l.FromX - grid.OriginX) / grid.Settings.TileSize),
            (int)Math.Floor((l.FromY - grid.OriginY) / grid.Settings.TileSize));
        var all = links as NavLink[] ?? links.ToArray();
        var tiles = new HashSet<(int, int)>();
        for (int start = 0, end; start < all.Length; start = end)
        {
            var tile = TileOf(all[start]);
            for (end = start + 1; end < all.Length && TileOf(all[end]) == tile;)
                end++;
            var run = new ArraySegment<NavLink>(all, start, end - start);
            to[tile] = to.TryGetValue(tile, out var have) ? [.. have, .. run] : run;
            tiles.Add(tile);
        }
        return tiles;
    }

    /// <summary>
    /// Все многоугольники — «ходить»: что пропускать — решает фильтр по виду пола. Переходы куска — в каждый его слой (односторонние;
    /// вид пола — вид перехода, флаги — признаки, номер — место в списке куска): Detour оставит их в слое, где нашлось начало.
    /// </summary>
    internal sealed class WalkFlags(Dictionary<(int X, int Y), IReadOnlyList<NavLink>> links) : IDtTileCacheMeshProcess
    {
        public void Process(DtNavMeshCreateParams option)
        {
            for (var i = 0; i < option.polyCount; i++)
                option.polyFlags[i] = 1;
            if (!links.TryGetValue((option.tileX, option.tileZ), out var list) || list.Count == 0)
                return;
            var n = list.Count;
            (option.offMeshConCount, option.offMeshConVerts, option.offMeshConRad) = (n, new float[n * 6], new float[n]);
            (option.offMeshConFlags, option.offMeshConAreas, option.offMeshConDir, option.offMeshConUserID) = (new int[n], new int[n], new int[n], new int[n]);
            for (var i = 0; i < n; i++)
            {
                var l = list[i];
                Array.Copy(new[] { l.FromX, l.FromH, l.FromY, l.ToX, l.ToH, l.ToY }, 0, option.offMeshConVerts, i * 6, 6);
                (option.offMeshConRad[i], option.offMeshConFlags[i], option.offMeshConAreas[i]) = (l.Radius, (int)l.Flags, (int)NavLink.AreaOf(l.Kind));
                option.offMeshConUserID[i] = i;
            }
        }
    }

    // Поиск Detour с доступом к перебранным узлам: лучшее место недостижимой цели выбирает NavMap
    private sealed class NavQuery(DtNavMesh mesh) : DtNavMeshQuery(mesh)
    {
        public bool Reached => m_query.startRef == m_query.endRef || m_query.lastBestNode?.id == m_query.endRef;

        public DtNode Best { set => m_query.lastBestNode = value; }

        /// <summary>Узлов в запасе у поиска (самый большой поиск с прошлого <see cref="Trim"/>).</summary>
        public int Nodes => m_nodePool.Capacity;

        /// <summary>Отдать память большого (глубокого) поиска: в запасе — не больше keep узлов.</summary>
        public void Trim(int keep) => m_nodePool.Trim(keep);

        public IEnumerable<DtNode> Visited()
            => m_nodePool.AsEnumerable().Where(n => (n.flags & (DtNodeFlags.DT_NODE_OPEN | DtNodeFlags.DT_NODE_CLOSED)) != 0);
    }
}
