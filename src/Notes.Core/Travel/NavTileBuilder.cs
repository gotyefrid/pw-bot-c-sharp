using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DotRecast.Core;
using DotRecast.Core.Numerics;
using DotRecast.Detour;
using DotRecast.Detour.TileCache;
using DotRecast.Detour.TileCache.Io.Compress;
using DotRecast.Recast;
using Notes.Core.GameFiles;

namespace Notes.Core.Travel;

/// <summary>Откуда строитель берёт мир: рельеф, вода, тела (файлы игры — <see cref="MapFiles"/>, в тестах — свои).</summary>
public interface IMapGeometry
{
    /// <summary>Ширина карты (с запада на восток), м; центр карты — (0; 0) мира.</summary>
    float Width { get; }

    /// <summary>Высота карты (с юга на север), м.</summary>
    float Height { get; }

    /// <summary>Шаг узлов рельефа, м (у файлов игры — 2 м); узлы — от угла карты.</summary>
    float GroundStep { get; }

    /// <summary>Высота земли в узле рельефа; null — квадрата нет.</summary>
    float? GroundAt(float x, float y);

    /// <summary>Высота поверхности воды над точкой; null — воды нет.</summary>
    float? WaterSurfaceAt(float x, float y);

    /// <summary>Тела моделей, деревьев и тросы, задевающие прямоугольник мира.</summary>
    IReadOnlyList<ConvexBrush> BodiesIn(float minX, float minY, float maxX, float maxY);
}

/// <summary>
/// Кусок навсетки: сжатые слои TileCache (x, y — номер куска от угла карты). Regions — больше всего областей в слое при сборке
/// куска в TileCache (предел байта — 255, запас нужен под препятствия рантайма). Error — кусок или часть его слоёв не построились (годные слои остаются).
/// </summary>
public sealed record NavTile(int X, int Y, IReadOnlyList<byte[]> Layers, string? Error = null, int Regions = 0);

/// <summary>Часть квадрата: куски и переходы.</summary>
public sealed record NavPart(int Quad, int Part, IReadOnlyList<NavTile> Tiles, IReadOnlyList<NavLink> Links)
{
    /// <summary>Время поиска переходов при постройке — сумма по потокам, с (в склад не пишется).</summary>
    public double LinkSeconds { get; init; }

    public long Bytes => Tiles.Sum(t => t.Layers.Sum(l => (long)l.Length));
    public int LayerCount => Tiles.Sum(t => t.Layers.Count);
    public int MaxLayers => Tiles.Count == 0 ? 0 : Tiles.Max(t => t.Layers.Count);
    public int Errors => Tiles.Count(t => t.Error is not null);
    public int MaxRegions => Tiles.Count == 0 ? 0 : Tiles.Max(t => t.Regions);
}

/// <summary>
/// Строитель кусков навсетки — свой конвейер по образцу RcBuilder / DtTileCacheLayerBuilder (оси Recast: x — восток, y —
/// высота, z — север):
/// треугольники с видом пола на каждый → растеризация → «сплошной вниз» и вода → фильтры Recast → компактный heightfield →
/// эрозия радиусом перса и полоса у стен → слои → сжатые слои TileCache. С местностью <paramref name="land"/> (те же файлы карты) —
/// ещё переходы куска (<see cref="NavLinkFinder"/>, <see cref="NavSlopeLinks"/>), без неё — переходов нет. Переход берём, только если
/// его начало и конец на этой сетке (своего куска или соседнего): иначе Detour его не свяжет, а место в куске он займёт.
/// </summary>
public sealed class NavTileBuilder(IMapGeometry map, NavSettings settings, Land? land = null)
{
    private readonly NavLinkFinder? _links = land is null ? null : new NavLinkFinder(land, settings.FordDepth);
    private readonly NavSlopeLinks? _slopes = land is null ? null : new NavSlopeLinks(land, new NavLinkFinder(land, settings.FordDepth));

    // Перепад высот слоя, шагов, с которого он не влезает в байт высоты слоя TileCache
    private const int MaxLayerDrop = 255;

    // Тело, верх которого ниже рельефа больше чем на столько, — под землёй, м (рельеф внутри клетки неровный; старое правило 0,05)
    private const float UnderGround = 0.05f;

    // Брод: поверхность воды выше рельефа на столько и больше — над дном (не слита с ним), м
    private const float FordFloat = 0.3f;

    // Тело в глубокой воде — выше рельефа клетки больше чем на столько, м (рельеф внутри клетки неровный), иначе это сам рельеф
    private const float BodyAbove = 0.3f;

    // Край брода у глубокой воды: пол на столько шагов высоты ниже на каждую клетку от неё (Recast бракует клетку, у которой соседи
    // по оси расходятся по высоте больше ступеньки 0,6, — 2 шага = 0,2 м с запасом), и сколько клеток: 6 × 0,2 = 1,2 — глубина брода
    private const int FordEntry = 2, FordEntryCells = 6;

    public NavGrid Grid { get; } = new(map.Width, map.Height, settings);

    /// <summary>Построить часть квадрата: куски — параллельно в <paramref name="threads"/> потоков.</summary>
    public NavPart BuildPart(int quad, int part, int threads)
    {
        var (minX, minY, maxX, maxY) = Grid.PartBounds(quad, part);
        var pad = settings.BorderCells * settings.Cell + 1;
        var bodies = Bodies.Collect(map.BodiesIn(minX - pad, minY - pad, maxX + pad, maxY + pad), settings, land);
        var tiles = Grid.TilesIn(minX, minY, maxX, maxY).ToList();
        var built = new NavTile[tiles.Count];
        var links = new List<NavLink>[tiles.Count];
        var meshes = new List<DtMeshData>?[tiles.Count];
        var ticks = 0L;
        var options = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, threads) };
        Parallel.For(0, tiles.Count, options, i =>
        {
            links[i] = [];
            try
            {
                built[i] = BuildTile(tiles[i].X, tiles[i].Y, bodies, links[i], ref ticks, out meshes[i]);
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                // Один плохой кусок не роняет строителя: остальные строятся (память 32-битного процесса кончилась — пусть падает и освобождает её)
                links[i] = [];
                meshes[i] = null;
                built[i] = new NavTile(tiles[i].X, tiles[i].Y, [], $"кусок: {e.Message}");
            }
        });
        // Сетка всех кусков части готова: концы в соседних кусках — по ней
        var clock = Stopwatch.StartNew();
        var mesh = Mesh(meshes.SelectMany(m => m ?? []));
        var inPart = new HashSet<(int X, int Y)>(tiles);
        Parallel.For(0, tiles.Count, options, i => links[i] = OnMesh(links[i], new DtNavMeshQuery(mesh), inPart));
        ticks += clock.ElapsedTicks;
        return new NavPart(quad, part, built, links.SelectMany(l => l).ToList()) { LinkSeconds = (double)ticks / Stopwatch.Frequency };
    }

    /// <summary>Один кусок (для тестов и проверок): тела — только вокруг него; переходы с началом в нём — в <paramref name="links"/>.</summary>
    public NavTile BuildTile(int tx, int ty, List<NavLink>? links = null)
    {
        var (minX, minY, maxX, maxY) = Grid.TileBounds(tx, ty);
        var pad = settings.BorderCells * settings.Cell + 1;
        var ticks = 0L;
        var found = links is null ? null : new List<NavLink>();
        var tile = BuildTile(tx, ty, Bodies.Collect(map.BodiesIn(minX - pad, minY - pad, maxX + pad, maxY + pad), settings, land), found, ref ticks, out var mesh);
        if (found is not null)
            links!.AddRange(OnMesh(found, new DtNavMeshQuery(Mesh(mesh ?? [])), [(tx, ty)]));
        return tile;
    }

    // mesh — многоугольники слоёв куска, как их соберёт бот (для проверки переходов; null — переходы не нужны); links — без прорежения
    private NavTile BuildTile(int tx, int ty, Bodies bodies, List<NavLink>? links, ref long ticks, out List<DtMeshData>? mesh)
    {
        mesh = links is not null && _links is not null ? [] : null;
        float cs = settings.Cell, ch = settings.CellHeight;
        var border = settings.BorderCells;
        var cells = settings.TileCells;
        var (minX, minY, _, _) = Grid.TileBounds(tx, ty);
        float x0 = minX - border * cs, z0 = minY - border * cs, size = (cells + 2 * border) * cs;

        var tris = new Triangles();
        var ground = new GroundPatch(map, settings, x0, z0, x0 + size, z0 + size, tris);
        bodies.AddTo(tris, x0, z0, x0 + size, z0 + size);
        if (tris.Count == 0)
            return new NavTile(tx, ty, []);

        var ctx = new RcContext();
        var bmin = new RcVec3f(x0, tris.MinHeight - 1, z0);
        var bmax = new RcVec3f(x0 + size, tris.MaxHeight + 1, z0 + size);
        var hf = new RcHeightfield(cells + 2 * border, cells + 2 * border, bmin, bmax, cs, ch, border);
        var climb = settings.WalkableClimbCells;
        RcRasterizations.RasterizeTriangles(ctx, tris.Verts.ToArray(), tris.Areas.ToArray(), tris.Count, hf, climb);
        bodies.RasterizeSolids(hf, climb);
        bodies.RasterizeWires(hf, climb);
        SolidDown(hf, ground);

        var height = settings.WalkableHeightCells;
        RcFilters.FilterLowHangingWalkableObstacles(ctx, climb, hf);
        RcFilters.FilterLedgeSpans(ctx, height, climb, hf);
        RcFilters.FilterWalkableLowHeightSpans(ctx, height, hf);
        var chf = RcCompacts.BuildCompactHeightfield(ctx, height, climb, hf);
        // Ступенька, на которую игра шагом не пускает, — край, как стена; через неё — переходы
        foreach (var step in bodies.Held)
            step.Cut(chf);
        ErodeWithBand(ctx, chf);

        RcHeightfieldLayerSet? set;
        try
        {
            RcLayers.BuildHeightfieldLayers(ctx, chf, border, height, out set);
        }
        catch (Exception e)
        {
            // Слоёв больше, чем влезает в байт номера (255 областей), — кусок без сетки, причина — в отчёт
            return new NavTile(tx, ty, [], $"слои: {e.Message}");
        }

        var layers = new List<byte[]>();
        var errors = new List<string>();
        var regions = 0;
        for (var i = 0; i < (set?.layers?.Length ?? 0); i++)
        {
            // Высота в слое — байт: перепад в 255 шагов и больше завернулся бы, сетка вышла бы кривой
            var drop = set!.layers[i].hmax - set.layers[i].hmin;
            if (drop >= MaxLayerDrop)
            {
                errors.Add($"слой {i}: перепад {drop * ch:0.#} м больше 25,5 м");
                continue;
            }
            var layer = Compress(set.layers[i], tx, ty, layers.Count);
            // Проверка, как соберёт рантайм: области слоя (монотонные, по видам пола) должны влезть в байт; там же — многоугольники для
            // проверки переходов
            var check = DtTileCacheBuilder.DecompressTileCacheLayer(DtTileCacheCompressorFactory.Shared.Create(0), layer, Storage.Order, Storage.Compatibility);
            try
            {
                DtTileCacheBuilder.BuildTileCacheRegions(check, climb);
                if (mesh is not null && MeshData(check) is { } data)
                    mesh.Add(data);
            }
            catch (Exception e)
            {
                // Плохой слой пропускаем, годные остаются
                errors.Add($"слой {i}: области TileCache — {e.Message}");
                continue;
            }
            regions = Math.Max(regions, check.regCount);
            layers.Add(layer);
        }
        if (links is not null && _links is not null && layers.Count > 0)
        {
            var clock = Stopwatch.StartNew();
            var bounds = Grid.TileBounds(tx, ty);
            var own = new DtNavMeshQuery(Mesh(mesh!));
            // Здесь известна только своя сетка: в своём куске Detour не свяжет — не берём; концы у соседей проверит OnMesh
            bool Off(float x, float y, float h) => TileAt(x, y) == (tx, ty) && !Connects(own, (tx, ty), x, y, h);
            links.AddRange([.. _links.Find(chf, bounds, Off), .. _slopes!.Find(bounds, Off), .. bodies.Held.SelectMany(s => _links.Over(s, bounds, Off))]);
            Interlocked.Add(ref ticks, clock.ElapsedTicks);
        }
        return new NavTile(tx, ty, layers, errors.Count > 0 ? string.Join("; ", errors) : null, regions);
    }

    // Переходы, которые Detour свяжет с обеих сторон, прорежённые (предел на кусок — общий с прыжками по склону). Сетка mesh — куски
    // built; конец за ними (сетки соседа ещё нет) — по правилам строителя на рельефе
    private List<NavLink> OnMesh(List<NavLink> found, DtNavMeshQuery mesh, ICollection<(int X, int Y)> built)
    {
        bool Reached(float x, float y, float h) => built.Contains(TileAt(x, y)) ? Connects(mesh, TileAt(x, y), x, y, h) : Meshable(x, y, h);
        return NavLinkFinder.Thin(found.FindAll(l => Reached(l.FromX, l.FromY, l.FromH) && Reached(l.ToX, l.ToY, l.ToH)), land?.Jumps);
    }

    private (int X, int Y) TileAt(float x, float y)
        => ((int)Math.Floor((x - Grid.OriginX) / settings.TileSize), (int)Math.Floor((y - Grid.OriginY) / settings.TileSize));

    /// <summary>
    /// Свяжет ли Detour конец перехода в (x; y; h) — его же правилом: ближайший многоугольник куска точки в допуске по высоте
    /// (<see cref="DtDetour.DT_OFFMESH_CON_CLIMB"/>), по горизонтали — не дальше радиуса перехода, по высоте — не другой этаж
    /// (<see cref="DtDetour.DT_OFFMESH_CON_FLOOR"/>).
    /// </summary>
    private bool Connects(DtNavMeshQuery mesh, (int X, int Y) tile, float x, float y, float h)
    {
        var r = NavLinkFinder.Radius;
        var extents = new RcVec3f(r, Math.Max(NavMap.Climb(settings), DtDetour.DT_OFFMESH_CON_CLIMB), r);
        mesh.FindNearestPoly(new RcVec3f(x, h, y), extents, new InTile(tile), out var poly, out var at, out _);
        return poly != 0 && (at.X - x) * (at.X - x) + (at.Z - y) * (at.Z - y) <= r * r
               && Math.Abs(at.Y - h) <= DtDetour.DT_OFFMESH_CON_FLOOR;
    }

    // Многоугольники слоя — как их соберёт бот (DtTileCache.BuildNavMeshTile, без препятствий); области уже построены. null — пусто
    private DtMeshData? MeshData(DtTileCacheLayer layer)
    {
        var contours = DtTileCacheBuilder.BuildTileCacheContours(new DtTileCacheAlloc(), layer, settings.WalkableClimbCells, NavMap.SimplificationError);
        var polys = DtTileCacheBuilder.BuildTileCachePolyMesh(contours, NavMap.VertsPerPoly);
        if (polys.npolys == 0)
            return null;
        return DtNavMeshBuilder.CreateNavMeshData(new DtNavMeshCreateParams
        {
            verts = polys.verts, vertCount = polys.nverts, polys = polys.polys, polyAreas = polys.areas, polyFlags = polys.flags,
            polyCount = polys.npolys, nvp = NavMap.VertsPerPoly, walkableHeight = settings.AgentHeight, walkableRadius = settings.AgentHalfWidth,
            walkableClimb = NavMap.Climb(settings), tileX = layer.header.tx, tileZ = layer.header.ty, tileLayer = layer.header.tlayer,
            cs = settings.Cell, ch = settings.CellHeight, bmin = layer.header.bmin, bmax = layer.header.bmax,
        });
    }

    // Сетка из слоёв кусков. Слой можно добавить и в следующую сетку: связи многоугольников перепишутся, а поиску ближайшего они не нужны
    private DtNavMesh Mesh(IEnumerable<DtMeshData> layers)
    {
        var list = layers.ToList();
        var mesh = new DtNavMesh();
        mesh.Init(new DtNavMeshParams { orig = new RcVec3f(Grid.OriginX, 0, Grid.OriginY), tileWidth = settings.TileSize, tileHeight = settings.TileSize,
            maxTiles = Math.Max(1, list.Count), maxPolys = 1 << 12 }, NavMap.VertsPerPoly);
        foreach (var data in list)
            mesh.AddTile(data, 0, 0, out _);
        return mesh;
    }

    // Многоугольники только одного куска (все его слои) — как Detour ищет конец перехода
    private sealed class InTile((int X, int Y) tile) : IDtQueryFilter
    {
        public bool PassFilter(long refs, DtMeshTile t, DtPoly poly) => t.data.header.x == tile.X && t.data.header.y == tile.Y;

        public float GetCost(RcVec3f pa, RcVec3f pb, long prevRef, DtMeshTile prevTile, DtPoly prevPoly, long curRef, DtMeshTile curTile,
            DtPoly curPoly, long nextRef, DtMeshTile nextTile, DtPoly nextPoly) => 0;
    }

    /// <summary>
    /// Сетки куска под рукой нет — правило фильтра уступов Recast на рельефе: в квадрате эрозии вокруг точки у клетки соседи по оси
    /// расходятся по высоте не больше чем на ступеньку (иначе клетка — уступ, не пол, и эрозия срежет точку). Точка не на рельефе
    /// (верх модели, вода) — как решил <see cref="NavLinkFinder"/>.
    /// </summary>
    private bool Meshable(float x, float y, float h)
    {
        if (land!.GroundAt(x, y) is not { } g || Math.Abs(g - h) > settings.AgentClimb)
            return true;
        float cs = settings.Cell, reach = settings.RadiusCells * cs, climb = settings.WalkableClimbCells * settings.CellHeight;
        for (var dy = -reach; dy <= reach + 1e-3f; dy += reach / 2)
            for (var dx = -reach; dx <= reach + 1e-3f; dx += reach / 2)
            {
                float px = x + dx, py = y + dy;
                if (land.GroundAt(px - cs, py) is not { } w || land.GroundAt(px + cs, py) is not { } e || land.GroundAt(px, py - cs) is not { } s
                    || land.GroundAt(px, py + cs) is not { } n || Math.Abs(e - w) > climb || Math.Abs(n - s) > climb)
                    return false;
            }
        return true;
    }

    /// <summary>
    /// Рельеф сплошной вниз: всё, что ниже рельефа (тела под землёй, низ пандуса в земле), — не пол. Вода мельче
    /// <see cref="NavSettings.ShallowWater"/> считается сушей. Глубже, но мельче брода (<see cref="NavSettings.FordDepth"/>): пол —
    /// дно и верх тел на нём (поверхность воды клетку не накрывает), как на суше. Глубже брода: пол — только поверхность воды,
    /// ниже (дно, затопленное) — не пол.
    /// <para>
    /// У глубокой воды дно брода и поверхность не связать — они дальше ступеньки друг от друга, и с пологого берега в воду не
    /// войти: у края брода пол приподнят «лесенкой» — на 0,2 м ниже поверхности на ближней к глубокой клетке и на столько же
    /// ниже с каждой следующей (не ниже дна).
    /// </para>
    /// <para>
    /// Тело целиком под глубокой водой мешает плывущему, только если его верх выше ног (<see cref="GroundDrive.SwimBelowMax"/> ниже
    /// поверхности; у самого дна, мельче этого, — выше ступеньки): клетка поверхности над ним — не пол, путь в обход, как у столба.
    /// </para>
    /// </summary>
    private void SolidDown(RcHeightfield hf, GroundPatch ground)
    {
        float cs = hf.cs, ch = hf.ch;
        int w = hf.width, h = hf.height;
        // Глубина воды по клеткам (NaN — воды нет): краю брода нужны соседи. Сухой кусок считать не надо
        var depths = ground.Wet ? new float[w * h] : null;
        if (depths is not null)
            for (var z = 0; z < h; z++)
                for (var x = 0; x < w; x++)
                {
                    float cx = hf.bmin.X + x * cs + cs / 2, cz = hf.bmin.Z + z * cs + cs / 2;
                    depths[x + z * w] = ground.WaterAt(cx, cz) is { } water && ground.At(cx, cz) is { } bottom ? water - bottom : float.NaN;
                }
        // Расстояние до глубокой воды по сторонам света, клеток (0 — сама глубокая; предел — FordEntryCells)
        var near = depths is null ? null : NearDeep(depths, w, h);

        for (var z = 0; z < h; z++)
            for (var x = 0; x < w; x++)
            {
                var column = hf.spans[x + z * w];
                if (column is null)
                    continue;
                float wx = hf.bmin.X + x * cs, wz = hf.bmin.Z + z * cs;
                if (ground.Lowest(wx, wz, cs) is not { } lowest || ground.At(wx + cs / 2, wz + cs / 2) is not { } middle)
                    continue;
                var surface = ground.WaterAt(wx + cs / 2, wz + cs / 2);
                var wet = surface is { } s && s - middle >= settings.ShallowWater;
                var deep = wet && surface!.Value - middle >= settings.FordDepth;
                var ford = wet && !deep;
                RcSpan? before = null;
                // Тело в глубокой воде выше ног плывущего (ниже ног — не мешает) — над ним плыть нельзя
                var legs = deep ? surface!.Value - GroundDrive.SwimBelowMax : 0;
                var legsTop = deep ? (middle >= legs ? middle + settings.AgentClimb : Math.Max(legs, middle + BodyAbove)) : 0;
                var swimBlocked = false;
                for (var span = column; span is not null; span = span.next)
                {
                    var top = hf.bmin.Y + span.smax * ch;
                    var below = deep && top < surface!.Value - settings.ShallowWater;
                    if (top < lowest - UnderGround || below)
                    {
                        span.area = (int)NavArea.Null;
                        swimBlocked |= below && top > legsTop;
                    }
                    else if (span.area == (int)NavArea.Water && !deep)
                    {
                        // Над дном брода поверхность воды — не пол (иначе она накроет дно и пол станет на ней); слитая с дном — пол
                        if (ford && hf.bmin.Y + span.smin * ch > middle + FordFloat)
                        {
                            if (before is null)
                                hf.spans[x + z * w] = span.next;
                            else
                                before.next = span.next;
                            continue;
                        }
                        span.area = (int)NavArea.Ground;
                    }
                    before = span;
                }
                if (swimBlocked)
                    for (var span = column; span is not null; span = span.next)
                        if (span.area == (int)NavArea.Water)
                            span.area = (int)NavArea.Null;
                if (ford && near![x + z * w] <= FordEntryCells && hf.spans[x + z * w] is { area: (int)NavArea.Ground } floor)
                {
                    // Верх клетки воды в Recast — не ниже шага над поверхностью
                    var level = (surface!.Value - hf.bmin.Y) / ch;
                    var raised = Math.Max((int)Math.Ceiling(level), (int)Math.Floor(level) + 1) - FordEntry * near[x + z * w];
                    if (raised > floor.smax && (floor.next is null || floor.next.smin > raised))
                        floor.smax = raised;
                }
            }
    }

    // Манхэттенское расстояние от каждой клетки до глубокой воды (глубина ≥ FordDepth), клеток; без глубокой — большое число
    private int[] NearDeep(float[] depths, int w, int h)
    {
        var near = new int[w * h];
        for (var i = 0; i < near.Length; i++)
            near[i] = depths[i] >= settings.FordDepth ? 0 : int.MaxValue / 2;
        for (var z = 0; z < h; z++)
            for (var x = 0; x < w; x++)
            {
                var i = x + z * w;
                if (x > 0)
                    near[i] = Math.Min(near[i], near[i - 1] + 1);
                if (z > 0)
                    near[i] = Math.Min(near[i], near[i - w] + 1);
            }
        for (var z = h - 1; z >= 0; z--)
            for (var x = w - 1; x >= 0; x--)
            {
                var i = x + z * w;
                if (x < w - 1)
                    near[i] = Math.Min(near[i], near[i + 1] + 1);
                if (z < h - 1)
                    near[i] = Math.Min(near[i], near[i + w] + 1);
            }
        return near;
    }

    /// <summary>
    /// Эрозия коробкой перса — квадратом (<see cref="NavSettings.AgentHalfWidth"/>); клетки суши, которые сняла бы эрозия на коробку +
    /// полосу, — <see cref="NavArea.WallBand"/> (проходимы). Вода полосой не метится: у неё своя цена.
    /// </summary>
    private void ErodeWithBand(RcContext ctx, RcCompactHeightfield chf)
    {
        var full = chf.areas;
        int[]? banded = null;
        if (settings.BandCells > settings.RadiusCells)
        {
            chf.areas = (int[])full.Clone();
            RcAreas.ErodeWalkableArea(ctx, settings.BandCells, chf, square: true);
            banded = chf.areas;
            chf.areas = full;
        }
        if (settings.RadiusCells > 0)
            RcAreas.ErodeWalkableArea(ctx, settings.RadiusCells, chf, square: true);
        if (banded is null)
            return;
        for (var i = 0; i < full.Length; i++)
            if (full[i] == (int)NavArea.Ground && banded[i] == (int)NavArea.Null)
                full[i] = (int)NavArea.WallBand;
    }

    // Сжатый слой — как DtTileCacheLayerBuilder: заголовок с местом куска в сетке и номером слоя, FastLZ
    private static byte[] Compress(RcHeightfieldLayer layer, int tx, int ty, int index)
    {
        var header = new DtTileCacheLayerHeader
        {
            magic = DtTileCacheLayerHeader.DT_TILECACHE_MAGIC,
            version = DtTileCacheLayerHeader.DT_TILECACHE_VERSION,
            tx = tx,
            ty = ty,
            tlayer = index,
            bmin = layer.bmin,
            bmax = layer.bmax,
            width = layer.width,
            height = layer.height,
            minx = layer.minx,
            maxx = layer.maxx,
            miny = layer.miny,
            maxy = layer.maxy,
            hmin = layer.hmin,
            hmax = layer.hmax,
        };
        return DtTileCacheBuilder.CompressTileCacheLayer(header, layer.heights, layer.areas, layer.cons, Storage.Order, Storage.Compatibility,
            DtTileCacheCompressorFactory.Shared.Create(0));
    }

    /// <summary>Как хранятся слои: порядок байт и сжатие — те же нужны при загрузке в TileCache.</summary>
    public static readonly DtTileCacheStorageParams Storage = new(RcByteOrder.LITTLE_ENDIAN, true);

    /// <summary>Треугольники куска в осях Recast (по 9 float) с видом пола на каждый.</summary>
    private sealed class Triangles
    {
        public readonly List<float> Verts = new(4096);
        public readonly List<int> Areas = new(512);
        public float MinHeight = float.MaxValue, MaxHeight = float.MinValue;

        public int Count => Areas.Count;

        public void Add(float ax, float ah, float ay, float bx, float bh, float by, float cx, float chh, float cy, NavArea area)
        {
            Verts.Add(ax);
            Verts.Add(ah);
            Verts.Add(ay);
            Verts.Add(bx);
            Verts.Add(bh);
            Verts.Add(by);
            Verts.Add(cx);
            Verts.Add(chh);
            Verts.Add(cy);
            Areas.Add((int)area);
            MinHeight = Math.Min(MinHeight, Math.Min(ah, Math.Min(bh, chh)));
            MaxHeight = Math.Max(MaxHeight, Math.Max(ah, Math.Max(bh, chh)));
        }
    }

    /// <summary>
    /// Рельеф и вода вокруг куска: узлы рельефа (шаг файла), треугольники рельефа (две на клетку, склон круче предела — не пол)
    /// и поверхность воды над клетками, где вода выше земли хоть в одном углу.
    /// </summary>
    private sealed class GroundPatch
    {
        private readonly float _step, _x0, _y0;
        private readonly int _nx, _ny;
        private readonly float?[] _nodes;
        private readonly float?[] _water;

        /// <summary>В куске есть вода над рельефом.</summary>
        public bool Wet { get; private set; }

        public GroundPatch(IMapGeometry map, NavSettings settings, float minX, float minY, float maxX, float maxY, Triangles tris)
        {
            _step = map.GroundStep;
            float ox = -map.Width / 2, oy = -map.Height / 2;
            int i0 = (int)Math.Floor((minX - ox) / _step), i1 = (int)Math.Ceiling((maxX - ox) / _step);
            int j0 = (int)Math.Floor((minY - oy) / _step), j1 = (int)Math.Ceiling((maxY - oy) / _step);
            (_x0, _y0, _nx, _ny) = (ox + i0 * _step, oy + j0 * _step, i1 - i0 + 1, j1 - j0 + 1);
            _nodes = new float?[_nx * _ny];
            _water = new float?[_nx * _ny];
            for (var j = 0; j < _ny; j++)
                for (var i = 0; i < _nx; i++)
                    _nodes[i + j * _nx] = map.GroundAt(_x0 + i * _step, _y0 + j * _step);

            var flat = (float)Math.Cos(settings.TerrainSlope * Math.PI / 180);
            for (var j = 0; j + 1 < _ny; j++)
                for (var i = 0; i + 1 < _nx; i++)
                {
                    if (Node(i, j) is not { } a || Node(i + 1, j) is not { } b || Node(i, j + 1) is not { } c || Node(i + 1, j + 1) is not { } d)
                        continue;
                    float x = _x0 + i * _step, y = _y0 + j * _step, x1 = x + _step, y1 = y + _step;
                    // a — юго-запад, b — юго-восток, c — северо-запад, d — северо-восток; диагональ сз → юв; в игре замером не сверено
                    AddGround(x, a, y, x1, b, y, x, c, y1);
                    AddGround(x1, b, y, x1, d, y1, x, c, y1);

                    if (map.WaterSurfaceAt(x + _step / 2, y + _step / 2) is { } surface && surface > Math.Min(Math.Min(a, b), Math.Min(c, d)))
                    {
                        _water[i + j * _nx] = surface;
                        Wet = true;
                        tris.Add(x, surface, y, x1, surface, y, x1, surface, y1, NavArea.Water);
                        tris.Add(x, surface, y, x1, surface, y1, x, surface, y1, NavArea.Water);
                    }
                }

            void AddGround(float ax, float ah, float ay, float bx, float bh, float by, float cx, float chh, float cy)
            {
                // Нормаль треугольника: доля вертикали — косинус склона
                float ux = bx - ax, uh = bh - ah, uy = by - ay, vx = cx - ax, vh = chh - ah, vy = cy - ay;
                float nx = uh * vy - uy * vh, nh = uy * vx - ux * vy, ny = ux * vh - uh * vx;
                var length = (float)Math.Sqrt(nx * nx + nh * nh + ny * ny);
                tris.Add(ax, ah, ay, bx, bh, by, cx, chh, cy, length > 0 && Math.Abs(nh) / length >= flat ? NavArea.Ground : NavArea.Null);
            }
        }

        private float? Node(int i, int j) => i < 0 || j < 0 || i >= _nx || j >= _ny ? null : _nodes[i + j * _nx];

        /// <summary>Высота рельефа в точке — по тем же треугольникам, что ушли в Recast.</summary>
        public float? At(float x, float y)
        {
            float fx = (x - _x0) / _step, fy = (y - _y0) / _step;
            int i = Math.Min((int)Math.Floor(fx), _nx - 2), j = Math.Min((int)Math.Floor(fy), _ny - 2);
            if (Node(i, j) is not { } a || Node(i + 1, j) is not { } b || Node(i, j + 1) is not { } c || Node(i + 1, j + 1) is not { } d)
                return null;
            float u = fx - i, v = fy - j;
            return u + v <= 1 ? a + u * (b - a) + v * (c - a) : d + (1 - u) * (c - d) + (1 - v) * (b - d);
        }

        /// <summary>Самая низкая точка рельефа в клетке Recast (по углам).</summary>
        public float? Lowest(float x, float y, float cell)
        {
            if (At(x, y) is not { } a || At(x + cell, y) is not { } b || At(x, y + cell) is not { } c || At(x + cell, y + cell) is not { } d)
                return null;
            return Math.Min(Math.Min(a, b), Math.Min(c, d));
        }

        /// <summary>Поверхность воды над клеткой рельефа, если там вода выше земли.</summary>
        public float? WaterAt(float x, float y)
        {
            int i = (int)Math.Floor((x - _x0) / _step), j = (int)Math.Floor((y - _y0) / _step);
            return i < 0 || j < 0 || i >= _nx || j >= _ny ? null : _water[i + j * _nx];
        }
    }

    /// <summary>
    /// Тела части: грани кирпичей моделей и деревьев треугольниками (вершины — пересечения троек плоскостей) и сами тела сплошь,
    /// тросы — как есть (растеризуются столбцами раздутого тела). Модели идут раньше деревьев: Recast при слиянии столбцов берёт
    /// вид пола нового тела, если верхи далеко, — дерево поверх земли остаётся непроходимым.
    /// </summary>
    private sealed class Bodies
    {
        private readonly List<float> _verts = [];
        private readonly List<NavArea> _areas = [];
        private readonly List<ConvexBrush> _wires = [];
        private readonly List<ConvexBrush> _solids = [];

        /// <summary>Ступеньки, на которые шагом не подняться (без местности — не ищем).</summary>
        public IReadOnlyList<HeldStep> Held { get; private set; } = [];

        public static Bodies Collect(IReadOnlyList<ConvexBrush> brushes, NavSettings settings, Land? land)
        {
            var result = new Bodies { Held = land is null ? [] : HeldStep.Find(brushes, land) };
            var flat = (float)Math.Cos(settings.ModelSlope * Math.PI / 180);
            foreach (var brush in brushes.Where(b => !b.Wire).OrderBy(b => b.Kind == BrushKind.Tree ? 1 : 0))
            {
                result.AddFaces(brush, flat);
                result._solids.Add(brush);
            }
            result._wires.AddRange(brushes.Where(b => b.Wire));
            return result;
        }

        // Грань — вершины тела на её плоскости, по кругу, веером. Верх модели не круче предела — пол; дерево — целиком не пол
        private void AddFaces(ConvexBrush brush, float flat)
        {
            var corners = brush.Corners();
            foreach (var p in brush.Hull)
            {
                var len = Math.Sqrt(p.NX * p.NX + p.NH * p.NH + p.NY * p.NY);
                if (len < 1e-6)
                    continue;
                var on = corners.Where(c => Math.Abs((p.NX * c.X + p.NH * c.H + p.NY * c.Y - p.D) / len) < 0.02).ToList();
                if (on.Count < 3)
                    continue;
                double cx = on.Average(c => c.X), chh = on.Average(c => c.H), cy = on.Average(c => c.Y);
                // Базис на плоскости: u — к первой вершине, v = n × u
                double ux = on[0].X - cx, uh = on[0].H - chh, uy = on[0].Y - cy;
                double nx = p.NX / len, nh = p.NH / len, ny = p.NY / len;
                double vx = nh * uy - ny * uh, vh = ny * ux - nx * uy, vy = nx * uh - nh * ux;
                var ring = on.OrderBy(c => Math.Atan2((c.X - cx) * vx + (c.H - chh) * vh + (c.Y - cy) * vy,
                    (c.X - cx) * ux + (c.H - chh) * uh + (c.Y - cy) * uy)).ToList();
                var area = brush.Kind == BrushKind.Model && nh >= flat ? NavArea.Ground : NavArea.Null;
                for (var k = 1; k + 1 < ring.Count; k++)
                {
                    foreach (var c in new[] { ring[0], ring[k], ring[k + 1] })
                    {
                        _verts.Add((float)c.X);
                        _verts.Add((float)c.H);
                        _verts.Add((float)c.Y);
                    }
                    _areas.Add(area);
                }
            }
        }

        /// <summary>Треугольники, задевающие прямоугольник (по x и y мира).</summary>
        public void AddTo(Triangles tris, float minX, float minY, float maxX, float maxY)
        {
            for (var t = 0; t < _areas.Count; t++)
            {
                var v = t * 9;
                float x0 = _verts[v], x1 = _verts[v + 3], x2 = _verts[v + 6], y0 = _verts[v + 2], y1 = _verts[v + 5], y2 = _verts[v + 8];
                if (Math.Max(x0, Math.Max(x1, x2)) < minX || Math.Min(x0, Math.Min(x1, x2)) > maxX
                    || Math.Max(y0, Math.Max(y1, y2)) < minY || Math.Min(y0, Math.Min(y1, y2)) > maxY)
                    continue;
                tris.Add(x0, _verts[v + 1], y0, x1, _verts[v + 4], y1, x2, _verts[v + 7], y2, _areas[t]);
            }
        }

        /// <summary>
        /// Тела сплошь: столб от низа до верха тела в каждой клетке, где тело над её серединой. Грани дают только оболочку — внутри
        /// сплошного помоста выше роста перса земля оставалась полом (карман у Старейшины, 1.4.6: старт пути с пандуса попадал туда).
        /// Верх столба — не выше грани (вниз до целой клетки): при слиянии вид пола берётся у грани, верх помоста остаётся полом.
        /// </summary>
        public void RasterizeSolids(RcHeightfield hf, int climb)
        {
            var top = (int)Math.Floor((hf.bmax.Y - hf.bmin.Y) / hf.ch);
            float maxX = hf.bmin.X + hf.width * hf.cs, maxZ = hf.bmin.Z + hf.height * hf.cs;
            foreach (var body in _solids)
            {
                if (body.MaxX < hf.bmin.X || body.MinX > maxX || body.MaxY < hf.bmin.Z || body.MinY > maxZ)
                    continue;
                int x0 = Math.Max(0, (int)Math.Floor((body.MinX - hf.bmin.X) / hf.cs));
                int x1 = Math.Min(hf.width - 1, (int)Math.Floor((body.MaxX - hf.bmin.X) / hf.cs));
                int z0 = Math.Max(0, (int)Math.Floor((body.MinY - hf.bmin.Z) / hf.cs));
                int z1 = Math.Min(hf.height - 1, (int)Math.Floor((body.MaxY - hf.bmin.Z) / hf.cs));
                for (var z = z0; z <= z1; z++)
                    for (var x = x0; x <= x1; x++)
                    {
                        if (GrownSpan(body, hf.bmin.X + (x + 0.5f) * hf.cs, hf.bmin.Z + (z + 0.5f) * hf.cs, 0) is not var (low, high))
                            continue;
                        var smin = Math.Max(0, (int)Math.Floor((low - hf.bmin.Y) / hf.ch));
                        var smax = Math.Min(top, (int)Math.Floor((high - hf.bmin.Y) / hf.ch));
                        if (smax > smin)
                            RcRasterizations.AddSpan(hf, x, z, smin, smax, (int)NavArea.Null, climb);
                    }
            }
        }

        /// <summary>
        /// Тросы — столбцами тела, раздутого на <see cref="ConvexBrush.WirePad"/> (каждая плоскость отодвинута наружу, как у
        /// <see cref="ConvexBrush.Contains"/>): перс упирается в 1,15 м от линии; полом трос не бывает.
        /// </summary>
        public void RasterizeWires(RcHeightfield hf, int climb)
        {
            const float pad = ConvexBrush.WirePad;
            var top = (int)Math.Floor((hf.bmax.Y - hf.bmin.Y) / hf.ch);
            foreach (var wire in _wires)
            {
                int x0 = Math.Max(0, (int)Math.Floor((wire.MinX - pad - hf.bmin.X) / hf.cs));
                int x1 = Math.Min(hf.width - 1, (int)Math.Floor((wire.MaxX + pad - hf.bmin.X) / hf.cs));
                int z0 = Math.Max(0, (int)Math.Floor((wire.MinY - pad - hf.bmin.Z) / hf.cs));
                int z1 = Math.Min(hf.height - 1, (int)Math.Floor((wire.MaxY + pad - hf.bmin.Z) / hf.cs));
                for (var z = z0; z <= z1; z++)
                    for (var x = x0; x <= x1; x++)
                    {
                        if (GrownSpan(wire, hf.bmin.X + (x + 0.5f) * hf.cs, hf.bmin.Z + (z + 0.5f) * hf.cs, pad) is not var (low, high))
                            continue;
                        var smin = Math.Max(0, (int)Math.Floor((low - hf.bmin.Y) / hf.ch));
                        var smax = Math.Min(top, (int)Math.Ceiling((high - hf.bmin.Y) / hf.ch));
                        if (smax > smin)
                            RcRasterizations.AddSpan(hf, x, z, smin, smax, (int)NavArea.Null, climb);
                    }
            }
        }

        // Где тело, раздутое на grow, на вертикали над точкой: каждая плоскость ограничивает высоту сверху или снизу
        private static (float Low, float High)? GrownSpan(ConvexBrush brush, float x, float y, float grow)
        {
            if (x < brush.MinX - grow || x > brush.MaxX + grow || y < brush.MinY - grow || y > brush.MaxY + grow)
                return null;
            float low = brush.MinHeight - grow, high = brush.MaxHeight + grow;
            foreach (var p in grow > 0 ? brush.Planes : brush.Hull)
            {
                var rest = p.D + grow * (float)Math.Sqrt(p.NX * p.NX + p.NH * p.NH + p.NY * p.NY) - p.NX * x - p.NY * y;
                if (Math.Abs(p.NH) < 1e-6f)
                {
                    if (rest < 0)
                        return null;
                    continue;
                }
                if (p.NH > 0)
                    high = Math.Min(high, rest / p.NH);
                else
                    low = Math.Max(low, rest / p.NH);
            }
            return low <= high ? (low, high) : null;
        }
    }
}
