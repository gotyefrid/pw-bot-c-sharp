using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Notes.Core.GameFiles;
using Notes.Core.World;

namespace Notes.Core.Travel;

/// <summary>
/// Обвязка нового пути для одного подключения (бот и агент на клиенте, Probe): склад сеток, файлы карты, Местность, сетка, путь в
/// воздухе, строитель квадратов — и водители (<see cref="Open"/>).
/// <para>
/// Файлы карты, Местность (тела квадратов), воздушные карты и строитель — одни на процесс по (сервер, папка игры, карта, склад):
/// вкладки с одним клиентом читают квадрат один раз. Сетка (<see cref="NavMap"/>) — своя у подключения: NPC и агр мобов у каждого
/// перса свои; части склада и куски без препятствий у сеток общие (<see cref="NavShared"/>).
/// </para>
/// Нет файлов карты — водитель «только напрямик»: сетка отвечает «нет карты места», Местность пустая (<see cref="Problem"/>).
/// </summary>
public sealed class TravelKit : IDisposable
{
    private sealed record Shared(MapFiles Files, Land Land, AirNav Air, NavBuildService? Builds);

    private static readonly Dictionary<string, Shared> Lands = new(StringComparer.OrdinalIgnoreCase);

    // Нет карты места: путь не ищется, водитель идёт напрямик (у GroundDrive — «начало вне сетки», строка в лог раз за поход)
    private const string NoMapReason = "нет карты места";

    private readonly IDriveMap _map;
    private readonly NavBuildService? _builds;

    private TravelKit(NavStore store, string? problem, MapFiles? files, Land land, NavMap? nav, AirNav? air, NavBuildService? builds,
        NavPrepare? prepare = null)
    {
        (Store, Problem, Files, Land, Nav, Air, _builds, Prepare) = (store, problem, files, land, nav, air, builds, prepare);
        _map = nav ?? (IDriveMap)new NoMap();
    }

    /// <summary>
    /// Открыть для клиента: <paramref name="job"/> — сервер, папка игры, карта, склад, параметры сетки; <paramref name="builder"/> —
    /// Notes.exe, который строит квадраты (null — не строить). Строки чтения карты и постройки — в <paramref name="log"/> (общие на
    /// процесс части пишут тому, кто открыл первым).
    /// </summary>
    public static TravelKit Open(NavBuildJob job, PckFormat pck, string? builder, Action<string> log)
    {
        var store = new NavStore(job.StoreRoot ?? NavStore.DefaultRoot);
        if (SharedFor(job, pck, store, builder, log, out var problem) is not { } shared)
        {
            log($"Новый путь — только напрямик: {problem}");
            return new TravelKit(store, problem, null, new Land((_, _) => null, []), null, null, null);
        }
        var nav = NavMap.Open(store, job.Server, shared.Files, job.Settings, shared.Land, log: log);
        var prepare = shared.Builds is { } builds
            ? new NavPrepare(nav.Grid, PartsBuilt(store, job, shared.Files, nav.Grid), builds.Request, () => builds.Busy, log)
            : null;
        return new TravelKit(store, null, shared.Files, shared.Land, nav, shared.Air, shared.Builds, prepare);
    }

    /// <summary>Сколько частей квадрата в складе (отпечаток файлов игры квадрата — один раз).</summary>
    public static Func<int, int> PartsBuilt(NavStore store, NavBuildJob job, MapFiles files, NavGrid grid)
    {
        var prints = new ConcurrentDictionary<int, string>();
        return quad =>
        {
            var print = prints.GetOrAdd(quad, q => NavStore.Fingerprint(files, grid, q));
            return Enumerable.Range(0, grid.PartCount).Count(p => store.IsBuilt(job.Server, files.Map, quad, p, job.Settings, print));
        };
    }

    private static Shared? SharedFor(NavBuildJob job, PckFormat pck, NavStore store, string? builder, Action<string> log, out string? problem)
    {
        var key = $"{job.Server}|{Path.GetFullPath(job.GameDirectory)}|{job.Map}|{store.Root}";
        lock (Lands)
        {
            problem = null;
            if (Lands.TryGetValue(key, out var have))
                return have;
            if (MapFiles.OpenShared(job.GameDirectory, job.Map, pck, out problem, log) is not { } files)
                return null;
            var stored = store.BodiesFor(job.Server, files);
            var land = new Land(files, stored);
            // Воздушные карты квадратов — на лету (0,2–1 с), тела — из склада, нет там — из файлов игры
            var air = new AirNav(new NavGrid(files.Width, files.Height, job.Settings), quad =>
            {
                var (minX, minY, maxX, maxY) = files.QuadBounds(quad);
                var built = Stopwatch.StartNew();
                var map = AirMap.Build(minX, minY, land.AirGroundAt, stored(quad) ?? AirMap.BodiesAround(files, minX, minY, maxX, maxY));
                log($"Воздушная карта квадрата {quad}: {built.ElapsedMilliseconds} мс");
                return map;
            }, land.AirGroundAt, (x, h, y) => land.Blocked(x, y, h), land.FootingNear);
            var builds = builder is null ? null : new NavBuildService(builder, job, log);
            return Lands[key] = new Shared(files, land, air, builds);
        }
    }

    /// <summary>Склад сеток.</summary>
    public NavStore Store { get; }

    /// <summary>Почему только напрямик (файлов карты нет); null — путь по сетке есть.</summary>
    public string? Problem { get; }

    /// <summary>Файлы карты; null — нет (только напрямик).</summary>
    public MapFiles? Files { get; }

    /// <summary>Местность (суша, вода, этаж); без файлов карты — пустая.</summary>
    public Land Land { get; }

    /// <summary>Сетка этого подключения; null — нет файлов карты.</summary>
    public NavMap? Nav { get; }

    /// <summary>Путь в воздухе; null — нет файлов карты.</summary>
    public AirNav? Air { get; }

    /// <summary>Очередь квадратов заранее; null — нет файлов карты или строителя.</summary>
    public NavPrepare? Prepare { get; }

    /// <summary>
    /// Водитель на транспорт того, кто открыл (бот, агент, Probe): команды — <paramref name="control"/>, перс — <paramref name="host"/>
    /// (раз в 0,1 с), вокруг — <paramref name="world"/> (раз в 0,5 с). Агр, поставленный прежним водителем на эту сетку, снимается.
    /// </summary>
    public Driver Open(IDriveControl control, Func<DriveHost?> host, Func<DriveWorld?> world)
    {
        _map.SetMobs([], 0);
        var builds = _builds;
        return new Driver(_map, Land, control, host, world, builds is null ? null : (quad, at) => builds.Request(quad, at.X, at.Y), Air);
    }

    public void Dispose() => Nav?.Dispose();

    // Сетки нет: путь не ищется — водитель идёт напрямик
    private sealed class NoMap : IDriveMap
    {
        public Task<NavRoute> FindPath(Position from, Position to, NavCosts? costs = null)
            => Task.FromResult(NavRoute.Fail(NavRouteStatus.StartOff, NoMapReason));

        public Task<float?> RouteCost(Position from, IReadOnlyList<NavPoint> points, NavCosts? costs = null) => Task.FromResult<float?>(null);

        public Task AddStuck(Position at, float radius, TimeSpan life) => Task.CompletedTask;

        public Task BanLink(Position from, Position to, TimeSpan life) => Task.CompletedTask;

        public void SetNpcs(IEnumerable<NavNpc> npcs)
        {
        }

        public void SetMobs(IEnumerable<NavMob> mobs, float margin)
        {
        }

        public (int Quad, bool Built)? Stored(float x, float y) => null;

        public void Want(Position at)
        {
        }

        public int Version => 0;
    }
}
