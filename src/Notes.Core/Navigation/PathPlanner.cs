using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Notes.Core.World;

namespace Notes.Core.Navigation;

/// <summary>Как идём: по земле (бег) или по воздуху (полёт).</summary>
public enum PathMode
{
    Ground,
    Air,
}

/// <summary>
/// Построенный путь: точки поворотов (первая — откуда, последняя — куда), сколько секунд по нему, или причина, почему пути нет.
/// По земле высота точек — земля из рельефа; в воздухе — высота полёта.
/// </summary>
public sealed record PlannedPath(PathMode Mode, IReadOnlyList<Position> Points, float Seconds, string? Problem)
{
    public bool Found => Problem is null;

    /// <summary>Прыжки (по земле): номер точки, откуда прыгать к следующей, → двойной ли.</summary>
    public IReadOnlyDictionary<int, JumpKind> Jumps { get; init; } = GroundPathResult.NoJumps;

    /// <summary>
    /// По земле: точка на воде (её высота — поверхность). Высоту ног у такой точки ведение не сверяет: в воде перс плывёт на любой
    /// глубине, по колено стоит на дне. null — не знаем (в воздухе, пути нет).
    /// </summary>
    public IReadOnlyList<bool>? Wet { get; init; }

    /// <summary>Длина: по земле — по горизонтали, в воздухе — в 3D, м.</summary>
    public float Length => Points.Zip(Points.Skip(1), (a, b) => Mode == PathMode.Ground ? a.HorizontalDistanceTo(b) : a.DistanceTo(b)).Sum();

    /// <summary>
    /// Путь — этап дальнего пути по земле (<see cref="PathPlanner.PlanFar"/>): кончается не у цели, а на грубом пути к ней; секунд от
    /// конца этапа до цели по грубому пути. null — путь до самой цели (или этап по прямой к ней — тогда остаток не знаем).
    /// </summary>
    public float? Rest { get; init; }

    public override string ToString()
        => Found
            ? string.Format(CultureInfo.CurrentCulture, "{0} {1:0} м, {2:0} с, отрезков {3}", Mode == PathMode.Ground ? "по земле" : "по воздуху",
                Length, Seconds, Points.Count - 1) + JumpsText + RestText
            : $"{(Mode == PathMode.Ground ? "по земле" : "по воздуху")} пути нет: {Problem}";

    private string RestText => Rest is { } rest ? string.Format(CultureInfo.CurrentCulture, " (этап; дальше до цели ещё ~{0:0} с)", rest) : "";

    private string JumpsText => Jumps.Count == 0 ? "" : $", прыжков {Jumps.Count}";
}

/// <summary>
/// Наш умный путь — одна точка входа: «построй путь отсюда туда по земле или по воздуху». По земле — <see cref="GroundPathFinder"/>
/// (рельеф: склоны медленнее, круче 55° — стена; камни, дома, стволы), по воздуху — <see cref="AirPathFinder"/> (рельеф, тела целиком,
/// шары агра мобов). Воздух вокруг (рельеф и тела) читает и держит сам: квадрат 200 м с запасом вокруг начала и цели, тот же квадрат —
/// тот же воздух. Первое чтение места — секунды (файлы клиента): звать не из хода мозга, а из фона или Probe. Дальний путь по земле —
/// <see cref="PlanFar"/>: грубая карта места (<see cref="GroundRouteMap"/>) и точный путь в коридоре вокруг грубого; карта и посчитанные
/// пробежки и прыжки сетки держатся, пока держится место, — пересчёт по ходу идёт по ним.
/// Вести по пути — <see cref="PathFollower"/>.
/// </summary>
public sealed class PathPlanner
{
    /// <summary>Скорость полёта, м/с, если перс свою не знает: замер 30.11 (1.3.6) — 5,5 во все стороны.</summary>
    public const float FlySpeed = 5.5f;

    private float _fly = FlySpeed;
    private float? _run;

    /// <summary>Скорость полёта перса сейчас, м/с (<see cref="UseSpeeds"/>), иначе <see cref="FlySpeed"/>.</summary>
    public float Fly => _fly;

    /// <summary>Скорость бега перса сейчас, м/с (<see cref="UseSpeeds"/>), иначе — из <see cref="Ground"/>.</summary>
    public float Run => _run ?? Ground.RunSpeed;

    /// <summary>
    /// Скорости перса (из памяти: вещи, бафы, полётник) — по ним время путей и выбор «через гору или в обход». null — прежние.
    /// </summary>
    public void UseSpeeds(float? run, float? fly)
    {
        _run = run;
        _fly = fly ?? FlySpeed;
    }

    private const float SpaceGrid = 200f;

    /// <summary>Коридор точного пути вокруг грубого (<see cref="PlanFar"/>), м в каждую сторону.</summary>
    public const float CorridorWidth = 12f;

    /// <summary>
    /// Место для грубого пути — с таким запасом вокруг начала и цели, м (не меньше): обход бывает далеко — подъём на стену у ворот
    /// в сотнях метров от них.
    /// </summary>
    public const float RouteMargin = 400f;

    /// <summary>Сколько искать грубый путь: первый поиск по новому месту — до секунды на километр, дальше — по памяти карты (мс).</summary>
    public static readonly TimeSpan RouteTime = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Точный путь в коридоре — на столько метров грубого пути вперёд (с прыжками это сотни мс на сотню метров, а пересчёт — раз в
    /// полсекунды); дальше до конца этапа — грубый путь со срезанными углами.
    /// </summary>
    public const float CorridorLength = 80f;

    /// <summary>Сколько искать точный путь в коридоре: не нашёлся — идём по грубому со срезанными углами.</summary>
    public static readonly TimeSpan CorridorTime = TimeSpan.FromSeconds(1);

    // Грубые карты прочитанных мест: у каждого места своя (то же место — та же карта, всё посчитанное в ней остаётся)
    private readonly List<(IAirSpace Space, GroundRouteMap Map)> _routeMaps = [];

    // Память сетки точного пути прочитанных мест (пробежки и прыжки, GroundGridCache): своя у каждого места
    private readonly List<(IAirSpace Space, GroundGridCache Cache)> _gridCaches = [];

    private readonly Func<float, float, float, float, IAirSpace> _spaceFor;
    private readonly object _lock = new();
    // Прочитанные места, последнее — первым: два — чтобы место до следующей точки, прочитанное заранее, не вытесняло то, где стоим
    private readonly List<((int, int, int, int) Key, IAirSpace Space)> _spaces = [];
    private const int KeepSpaces = 2;

    /// <param name="spaceFor">Воздух в прямоугольнике (minX, minY, maxX, maxY): у бота — <see cref="AirMap.Space"/>, в тестах — свой.</param>
    public PathPlanner(Func<float, float, float, float, IAirSpace> spaceFor) => _spaceFor = spaceFor;

    public PathPlanner(AirMap map) : this(map.Space)
    {
    }

    public GroundPathOptions Ground { get; init; } = new();
    public AirPathOptions Air { get; init; } = new();

    /// <summary>Ведение по путям этого планировщика считает путь в фоне (<see cref="PathFollower.Background"/>): у бота — да, в проверках без игры — нет.</summary>
    public bool Background { get; init; }

    /// <summary>Путь отсюда туда. <paramref name="dangers"/> — агр мобов, обходить (по земле и в воздухе); null — на мобов не смотрим.</summary>
    /// <param name="cruise">Высота перелёта (в воздухе), см. <see cref="AirPathOptions.Cruise"/>; null — не держим.</param>
    /// <param name="noJumps">По земле без прыжков (прыжок здесь не вышел).</param>
    /// <param name="npcs">NPC, которых обходить по земле (<see cref="GroundPillar.FromNpcs"/>); в воздухе не мешают. null — не смотрим.</param>
    public PlannedPath Plan(Position from, Position to, PathMode mode, IReadOnlyList<AirDanger>? dangers = null, float? cruise = null,
        bool noJumps = false, IReadOnlyList<GroundPillar>? npcs = null)
    {
        var (_, space) = Around(Key(from, to));
        if (mode == PathMode.Ground)
        {
            // Пробежки и прыжки сетки — из памяти места: пересчёт раз в полсекунды не считает их с тех же клеток заново
            var groundOptions = WithDangers(dangers, npcs) with { GridCache = GridCache(space) };
            var finder = new GroundPathFinder(space, noJumps ? groundOptions with { Jumps = false } : groundOptions);
            var path = finder.Find(from, to);
            return new PlannedPath(mode, path.Points, path.Seconds, path.Problem)
            {
                Jumps = path.Jumps,
                Wet = path.Found ? path.Points.Select(p => finder.FloorOf(p) is { Kind: FloorKind.Water }).ToList() : null,
            };
        }

        var options = dangers is { Count: > 0 } ? Air with { Dangers = dangers } : Air;
        var air = new AirPathFinder(space, cruise is null ? options : options with { Cruise = cruise }).Find(from, to);
        return new PlannedPath(mode, air.Points, air.Found ? air.Length / Fly : 0, air.Problem);
    }

    /// <summary>
    /// Остаток старого пути (от <paramref name="here"/> через <paramref name="rest"/>) ещё годится: каждый отрезок проходим (по земле —
    /// не круче предела и без тел, в воздухе — свободен). Сколько секунд по нему; null — не годится. Агр <paramref name="dangers"/>: в воздухе
    /// задел — не годится; по земле — в цене, как у нового пути (вход в агр — <see cref="GroundPathOptions.EntryCost"/>, метры в нём
    /// дороже): моб встал на старый путь — новый, в обход, выйдет намного быстрее; обойти нельзя — у нового та же цена, и старый остаётся.
    /// </summary>
    /// <param name="jumps">Прыжки остатка: номер точки в <paramref name="rest"/>, к которой прыгать (с прошлой или с <paramref name="here"/>), → двойной ли.</param>
    /// <param name="npcs">NPC по земле, как у <see cref="Plan"/>: NPC встал на остаток — не годится.</param>
    public float? StillGood(Position here, IReadOnlyList<Position> rest, PathMode mode, IReadOnlyList<AirDanger>? dangers = null,
        IReadOnlyDictionary<int, JumpKind>? jumps = null, IReadOnlyList<GroundPillar>? npcs = null)
    {
        if (rest.Count == 0)
            return null;
        var space = SpaceAround(here, rest[rest.Count - 1]);
        var seconds = 0f;
        var from = here;
        if (mode == PathMode.Ground)
        {
            var ground = new GroundPathFinder(space, WithDangers(dangers, npcs));
            for (var i = 0; i < rest.Count; i++)
            {
                var to = rest[i];
                // Отрезок — с пола под своим началом (перс или точка пути на плите — с плиты, на мосту — по мосту) и на этаж своего
                // конца (точка на мосту, а прямая пришла под него — не годится). Прыжок на модель и с неё — с пола на пол; по рельефу —
                // как его нашла сетка (см. GroundPathFinder.PathStep)
                var step = ground.PathStep(from, to, jumps is not null && jumps.TryGetValue(i, out var twice) ? twice : null, 3f,
                    i == rest.Count - 1);
                // Агр — не «не годится», а цена (05.12: путь в неизбежном агре «не годился» на каждом пересчёте, и новый, почти такой
                // же, брался каждые 0,5 с — перс дёргался между двумя)
                if (step is not { } cost)
                    return null;
                seconds += cost / Run;
                from = to;
            }
            return seconds;
        }

        var air = new AirPathFinder(space, dangers is { Count: > 0 } ? Air with { Dangers = dangers } : Air);
        for (var i = 0; i < rest.Count; i++)
        {
            var to = rest[i];
            if (!air.SegmentFree(from, to, i == 0, i == rest.Count - 1) || air.DangerLength(from, to) > 0)
                return null;
            seconds += from.DistanceTo(to) / Fly;
            from = to;
        }
        return seconds;
    }

    /// <summary>
    /// Можно ли встать в (x; y) по земле (<see cref="GroundPathFinder.Footing"/>): высота земли; null — нельзя (вода, круче предела,
    /// камень, дом, дерево). Место между <paramref name="a"/> и <paramref name="b"/> — уже прочитанное (<see cref="Ready"/>).
    /// </summary>
    public float? Footing(Position a, Position b, float x, float y) => new GroundPathFinder(SpaceAround(a, b), Ground).Footing(x, y);

    /// <summary>
    /// <see cref="Footing(Position, Position, float, float)"/> на полу около высоты <paramref name="h"/> (<see cref="GroundPathFinder.Footing(float, float, float)"/>):
    /// на плите — на плите, под мостом — под ним.
    /// </summary>
    public float? Footing(Position a, Position b, float x, float y, float h) => new GroundPathFinder(SpaceAround(a, b), Ground).Footing(x, y, h);

    /// <summary>
    /// Пол точки <paramref name="at"/> (<see cref="GroundPathFinder.FloorOf"/>): на плите — плита, под мостом — дорога, в воде — её
    /// поверхность. Место между <paramref name="a"/> и <paramref name="b"/> — уже прочитанное (<see cref="Ready"/>).
    /// </summary>
    public Floor? FloorOf(Position a, Position b, Position at) => new GroundPathFinder(SpaceAround(a, b), Ground).FloorOf(at);

    /// <summary>
    /// Пол в столбе над (x; y), ближайший к высоте <paramref name="h"/> (где можно стоять): у цели — пол её этажа (на плите — плита,
    /// под мостом — дорога). Где моделей нет — рельеф (в воде — её поверхность). null — пола не знаем. Место — как у
    /// <see cref="Footing(Position, Position, float, float)"/>.
    /// </summary>
    public Floor? FloorNear(Position a, Position b, float x, float y, float h)
    {
        Floor? best = null;
        foreach (var floor in SpaceAround(a, b).FloorsAt(x, y))
            if (floor.Standable && (best is not { } have || Math.Abs(floor.Height - h) < Math.Abs(have.Height - h)))
                best = floor;
        return best;
    }

    /// <summary>
    /// <see cref="Footing(Position, Position, float, float)"/> на полу, ближайшем к высоте <paramref name="h"/> (<see cref="FloorNear"/>):
    /// встать у цели на её этаже. Где моделей нет — то же, что без высоты.
    /// </summary>
    public float? FootingNear(Position a, Position b, float x, float y, float h)
        => FloorNear(a, b, x, y, h) is { } floor ? Footing(a, b, x, y, floor.Height) : null;

    // Настройки пути по земле: скорость бега перса, агр и NPC — если есть
    private GroundPathOptions WithDangers(IReadOnlyList<AirDanger>? dangers, IReadOnlyList<GroundPillar>? npcs)
    {
        var ground = _run is { } run ? Ground with { RunSpeed = run } : Ground;
        if (npcs is { Count: > 0 })
            ground = ground with { Pillars = npcs };
        return dangers is { Count: > 0 } ? ground with { Dangers = dangers } : ground;
    }

    /// <summary>
    /// Место вокруг двух точек уже прочитано — путь посчитается быстро. Нет — начинает читать в фоне и отвечает false: звать из хода
    /// мозга перед <see cref="StillGood"/> и <see cref="Plan"/>, чтобы ход не ждал секунды чтения файлов.
    /// </summary>
    public bool Ready(Position a, Position b) => Ready(Key(a, b));

    /// <summary>
    /// <see cref="Ready"/> для дальнего пути по земле (<see cref="PlanFar"/>): место с запасом <see cref="RouteMargin"/>. Дальний путь
    /// на километр — десяток квадратов по 1 км, первое чтение — до минуты: пока читается, ведение идёт этапами по прямой.
    /// </summary>
    public bool ReadyFar(Position a, Position b) => Ready(Key(a, b, true));

    private bool Ready((int, int, int, int) key)
    {
        lock (_lock)
        {
            if (Covering(key) is not null)
                return true;
            if (_loading is { IsCompleted: false })
                return false;
            _loading = System.Threading.Tasks.Task.Run(() => Around(key));
            return false;
        }
    }

    private System.Threading.Tasks.Task? _loading;

    /// <summary>
    /// <see cref="Ready"/> для пути к <paramref name="goal"/>: дальняя цель считается по этапам (<see cref="PathFollower.Horizon"/>),
    /// поэтому — место только до первого этапа, а не всё до цели (место для грубого пути до цели ведение дочитает в фоне, идя этапом
    /// по прямой, — <see cref="ReadyFar"/>).
    /// </summary>
    public bool ReadyToward(Position here, Position goal)
    {
        var flat = here.HorizontalDistanceTo(goal);
        if (flat <= PathFollower.Horizon)
            return Ready(here, goal);
        var k = PathFollower.Horizon / flat;
        return Ready(here, new Position(here.X + (goal.X - here.X) * k, here.Height, here.Y + (goal.Y - here.Y) * k));
    }

    // Прочитанное место, целиком покрывающее нужное; null — нет (под замком)
    private IAirSpace? Covering((int, int, int, int) key) => CoveringEntry(key)?.Space;

    private ((int, int, int, int) Key, IAirSpace Space)? CoveringEntry((int, int, int, int) key)
    {
        foreach (var entry in _spaces)
        {
            var have = entry.Key;
            if (have.Item1 <= key.Item1 && have.Item2 <= key.Item2 && have.Item3 >= key.Item3 && have.Item4 >= key.Item4)
                return entry;
        }
        return null;
    }

    /// <summary>Начать читать (в фоне) место вокруг точки — с запасом на первый этап пути в любую сторону.</summary>
    public void Preload(Position here)
    {
        var r = PathFollower.Horizon;
        Ready(new Position(here.X - r, here.Height, here.Y - r), new Position(here.X + r, here.Height, here.Y + r));
    }

    private static (int, int, int, int) Key(Position a, Position b, bool far = false)
    {
        var margin = (far ? Math.Max(RouteMargin, Math.Min(800f, a.HorizontalDistanceTo(b) * 0.5f)) : Math.Max(80f, Math.Min(420f, a.DistanceTo(b) * 0.5f))) + 20;
        return ((int)Math.Floor((Math.Min(a.X, b.X) - margin) / SpaceGrid), (int)Math.Floor((Math.Min(a.Y, b.Y) - margin) / SpaceGrid),
            (int)Math.Ceiling((Math.Max(a.X, b.X) + margin) / SpaceGrid), (int)Math.Ceiling((Math.Max(a.Y, b.Y) + margin) / SpaceGrid));
    }

    /// <summary>Мельче этого (м) — суша: у кромки рельеф и вода из файлов расходятся на сантиметры.</summary>
    public const float WetDepth = 0.1f;

    /// <summary>
    /// Глубина воды в точке по файлам клиента (поверхность − земля), м: 0 — суша (или мельче <see cref="WetDepth"/>); null — место
    /// ещё не прочитано (начинает читать в фоне, как <see cref="Ready"/>) или воды здесь не знаем. Память игры мелкую воду не
    /// показывает: по колено перс «на земле», а наземного пета сервер уже не даёт.
    /// <para>С высотой ног <paramref name="h"/> — под персом с ней: стоит (или сядет сверху) на модели — дно её верх, мост над водой —
    /// суша (мост 1.3.6 у (1794,5; 1090): настил 218,54, вода 216,00 — по рельефу «в воде» на 12 м). Без высоты — по рельефу.</para>
    /// </summary>
    public float? WaterDepth(float x, float y, float? h = null)
    {
        var at = new Position(x, 0, y);
        if (!Ready(at, at) || SpaceAround(at, at) is not IWaterSpace water)
            return null;
        var space = SpaceAround(at, at);
        if (space.Ground(x, y) is not { } ground)
            return null;
        if (water.WaterSurface(x, y) is not { } surface)
            return 0;
        // Опора — пол под ногами (с полёта — куда сядем): верх модели — дно; вода и рельеф — как без высоты
        var bottom = h is { } feet && space.SupportAt(x, y, feet) is { Kind: FloorKind.Model } floor ? Math.Max(ground, floor.Height) : ground;
        var depth = surface - bottom;
        return depth >= WetDepth ? depth : 0;
    }

    /// <summary>
    /// Есть ли вода ближе <paramref name="radius"/> м от точки (под ней или вокруг: кольца через метр, 16 направлений); null — место
    /// ещё не прочитано. С высотой ног <paramref name="h"/> — вода под персом на этой высоте (<see cref="WaterDepth"/>): с моста вода под
    /// ним не в счёт.
    /// </summary>
    public bool? WaterWithin(float x, float y, float radius, float? h = null)
    {
        if (WaterDepth(x, y, h) is not { } here)
            return null;
        if (here > 0)
            return true;
        for (var r = 1f; r <= radius; r += 1f)
            for (var i = 0; i < 16; i++)
            {
                var a = 2 * Math.PI * i / 16;
                if (WaterDepth(x + r * (float)Math.Cos(a), y + r * (float)Math.Sin(a), h) > 0)
                    return true;
            }
        return false;
    }

    /// <summary>Воздух вокруг двух точек (для показа: земля и тела).</summary>
    public IAirSpace SpaceAround(Position a, Position b) => Around(Key(a, b)).Space;

    // Прочитанное место, покрывающее квадрат key (прочитать, если нет), и его квадрат
    private ((int, int, int, int) Key, IAirSpace Space) Around((int, int, int, int) key)
    {
        lock (_lock)
            if (CoveringEntry(key) is { } have)
                return have;
        var space = _spaceFor(key.Item1 * SpaceGrid, key.Item2 * SpaceGrid, key.Item3 * SpaceGrid, key.Item4 * SpaceGrid);
        lock (_lock)
        {
            _spaces.Insert(0, (key, space));
            if (_spaces.Count > KeepSpaces)
                _spaces.RemoveAt(_spaces.Count - 1);
            // Карты забытых мест — тоже
            _routeMaps.RemoveAll(m => !_spaces.Exists(e => ReferenceEquals(e.Space, m.Space)));
            _gridCaches.RemoveAll(m => !_spaces.Exists(e => ReferenceEquals(e.Space, m.Space)));
        }
        return (key, space);
    }

    /// <summary>
    /// Грубый путь по земле (<see cref="GroundRouteMap"/>) — для дальних целей и обходов: место читается с запасом
    /// <see cref="RouteMargin"/>, карта места запоминается, и пересчёт по ходу идёт по уже посчитанному. Первое чтение места —
    /// секунды: звать из фона.
    /// </summary>
    public GroundRoute Route(Position from, Position to)
    {
        var (key, space) = Around(Key(from, to, true));
        return RouteMap(key, space).Find(from, to, RouteTime);
    }

    private GroundGridCache GridCache(IAirSpace space)
    {
        lock (_lock)
        {
            foreach (var (have, cache) in _gridCaches)
                if (ReferenceEquals(have, space))
                    return cache;
            var made = new GroundGridCache();
            _gridCaches.Add((space, made));
            return made;
        }
    }

    private GroundRouteMap RouteMap((int, int, int, int) key, IAirSpace space)
    {
        lock (_lock)
        {
            foreach (var (have, map) in _routeMaps)
                if (ReferenceEquals(have, space))
                    return map;
            var made = new GroundRouteMap(space, key.Item1 * SpaceGrid, key.Item2 * SpaceGrid, key.Item3 * SpaceGrid, key.Item4 * SpaceGrid, Ground);
            _routeMaps.Add((space, made));
            return made;
        }
    }

    /// <summary>
    /// Дальний путь по земле (или обход, которого точный поиск в своём прямоугольнике не нашёл): грубый путь до цели
    /// (<see cref="Route"/>), и по нему этап — до точки в <paramref name="stage"/> м по грубому пути (остаток меньше четверти этапа —
    /// до самой цели). Этап — точный путь (с прыжками, в обход агра и NPC) в коридоре <see cref="CorridorWidth"/> м вокруг грубого;
    /// не нашёлся за <see cref="CorridorTime"/> — грубый путь со срезанными углами. Секунды от конца этапа до цели —
    /// <see cref="PlannedPath.Rest"/>. Грубого пути нет — причина (где он оборвался).
    /// </summary>
    public PlannedPath PlanFar(Position from, Position to, IReadOnlyList<AirDanger>? dangers = null, bool noJumps = false,
        IReadOnlyList<GroundPillar>? npcs = null, float stage = PathFollower.Horizon)
    {
        var (key, space) = Around(Key(from, to, true));
        var map = RouteMap(key, space);
        var route = map.Find(from, to, RouteTime);
        if (!route.Found)
            return new PlannedPath(PathMode.Ground, [], 0, route.Problem);

        var points = route.Points;
        var last = points.Count - 1;
        var along = 0f;
        for (var i = 1; i < points.Count - 1; i++)
        {
            along += points[i - 1].HorizontalDistanceTo(points[i]);
            if (along >= stage && route.Length - along > stage / 4)
            {
                last = i;
                break;
            }
        }
        // Точный путь — на первые CorridorLength м этапа (дальше до пересчёта всё равно не дойдём): точка грубого пути там
        var near = last;
        along = 0f;
        for (var i = 1; i < last; i++)
        {
            along += points[i - 1].HorizontalDistanceTo(points[i]);
            if (along >= CorridorLength)
            {
                near = i;
                break;
            }
        }
        var options = WithDangers(dangers, npcs);
        if (noJumps)
            options = options with { Jumps = false };
        // Коридор — с запасом за конец точного куска: путь к нему может зайти чуть дальше
        var line = new List<Position>();
        for (var i = 0; i <= Math.Min(points.Count - 1, near + 2); i++)
            line.Add(points[i]);
        var finder = new GroundPathFinder(space, options with { Corridor = new GroundCorridor(line, CorridorWidth), TimeLimit = CorridorTime, GridCache = GridCache(space) });
        var path = finder.Find(from, points[near]);
        if (!path.Found)
            path = finder.Along(points, 0, near);
        // Дальше до конца этапа — грубый путь со срезанными углами
        if (path.Found && near < last && finder.Along(points, near, last) is { Found: true } tail)
            path = path with { Points = [.. path.Points, .. tail.Points.Skip(1)], Seconds = path.Seconds + tail.Seconds };
        else if (near < last)
            last = near;
        if (!path.Found)
            return new PlannedPath(PathMode.Ground, [], 0, path.Problem);
        return new PlannedPath(PathMode.Ground, path.Points, path.Seconds, null)
        {
            Jumps = path.Jumps,
            Wet = path.Points.Select(p => finder.FloorOf(p) is { Kind: FloorKind.Water }).ToList(),
            Rest = last < points.Count - 1 ? route.CostFrom(last) / Run : null,
        };
    }
}
