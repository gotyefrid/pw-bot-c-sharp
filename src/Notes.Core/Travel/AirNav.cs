using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using Notes.Core.GameFiles;
using Notes.Core.World;

namespace Notes.Core.Travel;

/// <summary>Цены и пределы поиска в воздухе (правила старого поиска в воздухе — <c>код-старого-пути.md</c> 5).</summary>
public sealed record AirCosts
{
    /// <summary>Скорость полёта, м/с: во все стороны одна (замер 30.11).</summary>
    public float FlySpeed { get; init; } = 5.5f;

    /// <summary>Ниже земли + столько метр дороже в <see cref="LowCost"/> раз, кроме <see cref="EndZone"/> у концов, м.</summary>
    public float Clearance { get; init; } = 3f;

    public float LowCost { get; init; } = 3f;

    /// <summary>У начала и цели (по горизонтали) низко — не дороже, м: к ресурсу и от него летим у земли.</summary>
    public float EndZone { get; init; } = 9f;

    /// <summary>Высота перелёта (абсолютная); null — без неё. Перелёт короче двух подъёмов до неё — без неё.</summary>
    public float? Cruise { get; init; }

    /// <summary>Ниже высоты перелёта больше чем на <see cref="CruiseSlack"/> м метр дороже в <see cref="CruiseCost"/> раз.</summary>
    public float CruiseSlack { get; init; } = 2f;

    public float CruiseCost { get; init; } = 2f;

    /// <summary>Шар агра — радиус агра + столько, м.</summary>
    public float AggroMargin { get; init; }

    /// <summary>Метр в шаре агра дороже во столько раз; вход в шар нового моба — ещё <see cref="EnterCost"/> м.</summary>
    public float AggroCost { get; init; } = 20f;

    public float EnterCost { get; init; } = 300f;

    /// <summary>
    /// Полоса у наземного моба (<see cref="NavMob.OnGround"/>): столько по горизонтали от края шара, ниже его верха — метр дороже в
    /// <see cref="NearCost"/> раз: сбоку моб может повернуть к нам, над шаром безопасно (05.12: змея напала сбоку).
    /// </summary>
    public float NearBand { get; init; } = 10f;

    public float NearCost { get; init; } = 3f;

    /// <summary>Свободное место у начала и цели (тело перса в теле модели или ноги у земли) — не дальше, м.</summary>
    public float EndReach { get; init; } = 3f;

    /// <summary>
    /// Цель под телом (под навесом лодки 1.3.6 — 2,2 м до навеса): в <see cref="EndReach"/> места нет — ближайшее свободное не дальше
    /// стольких м, путь до него («ближе нельзя»), м. Начало под телом — так же: из-под него к свободному месту и оттуда путь.
    /// </summary>
    public float NearReach { get; init; } = 8f;

    /// <summary>
    /// Вес оценки остатка: с 1 поиск перебирает всё внутри «эллипсоида» вокруг прямой, а у земли кубы — по метру (км-перелёт с высотой
    /// перелёта — больше 200 тыс. кубов); путь с весом дороже лучшего не больше чем во столько раз. Замер 10.12: 1,2 — км-перелёт 18 тыс.
    /// кубов, 60 мс; 1,5 — 6 тыс., 25 мс, но сбоку от наземного моба вместо «поверху».
    /// </summary>
    public float HeuristicWeight { get; init; } = 1.2f;

    /// <summary>Предел поиска, кубов: дальше — путь к лучшему месту, что нашёл.</summary>
    public int MaxCells { get; init; } = 200_000;
}

/// <summary>
/// Поиск пути в воздухе по воздушным картам квадратов (<see cref="AirMap"/>, строятся при первом вопросе о квадрате, ~0,2–1 с). Прямая
/// свободна и без доплат (агр, полоса, низко, ниже перелёта) — прямая. Иначе A* по свободным кубам карты (соседи — через грани;
/// точка в кубе — ближайшая к прошлой, путь не ходит по центрам больших кубов), потом срез углов прямыми, если не дороже. Начало и
/// цель в теле или у земли — к ближайшему свободному месту (вверх — первым) отрезком, который не задевает тела без раздувания.
/// </summary>
public sealed class AirNav
{
    // Прямая свободна — по точкам через столько, м
    private const float SegmentStep = 0.5f;
    // Цена отрезка — по точкам через столько, м
    private const float CostStep = 1f;
    // Срез угла — если дороже пути по углам не больше чем на столько, м
    private const float CutSlack = 0.5f;
    // Точка входа в куб — на общей грани, вдоль грани — на столько внутри от её края (на ребре она принадлежала бы третьему кубу)
    private const float Inset = 0.01f;
    // Отрезок к свободному месту у начала или цели — от точки выше на столько, м
    private const float LiftClear = 0.3f;
    // Обход шара агра: точка обхода — от центра шара на радиус × эти доли + 1 м. Путь по кубам идёт по граням, а шар внутри большого
    // пустого куба (на высоте кубы до 512 м) этими гранями не обойти: крюк на сотни метров или путь прямо сквозь шар. Две ступени
    // «шире»: заходя к точке круто, отрезок задел бы шар, и тогда берём дальше от него
    private static readonly float[] BypassWidths = [1.15f, 1.4f, 1.8f];

    private readonly NavGrid _grid;
    private readonly Func<int, AirMap> _build;
    private readonly Func<float, float, float?> _ground;
    private readonly Func<float, float, float, bool>? _body;
    private readonly Func<float, float, float, float?>? _footing;
    // Карты квадратов (3–6 МБ каждая) — недавние MaxMaps: давние вытесняются, понадобятся — построятся снова (0,2–1 с)
    private const int MaxMaps = 16;
    private readonly TileCache<AirMap> _maps = new(MaxMaps);

    /// <param name="build">Карта квадрата.</param>
    /// <param name="ground">Высота земли (для доплаты «низко»).</param>
    /// <param name="body">Тело перса в точке (x, высота, y) задевает тело — для отрезков к началу и цели; null — не проверять.</param>
    /// <param name="footing">Где встать в (x, y) на полу у высоты h (<see cref="Land.FootingNear"/>) — место у цели под телом; null —
    /// пол только рельеф.</param>
    public AirNav(NavGrid grid, Func<int, AirMap> build, Func<float, float, float?> ground, Func<float, float, float, bool>? body = null,
        Func<float, float, float, float?>? footing = null)
    {
        (_grid, _ground, _body, _footing) = (grid, ground, body, footing);
        // Построенные карты считаются: пересобранная (вытеснена и нужна снова, тела склада изменились) — путь мог измениться
        _build = quad =>
        {
            Interlocked.Increment(ref _built);
            return build(quad);
        };
    }

    private int _built;

    /// <summary>Сколько карт квадратов построено за всё время: выросло — карта места изменилась.</summary>
    internal int Built => Volatile.Read(ref _built);

    private AirMap Map(int quad) => _maps.GetOrAdd(quad, _build);

    // Цель ниже рельефа на столько — её высота неверна (рельеф пещер не имеет: под ним только толща), м
    private const float UnderGround = 2f;

    // Места застревания (тело, которого нет в карте): шар на срок. Общие на процесс, как запреты сетки на земле: поход, начатый
    // поведением заново, тоже обходит место
    private readonly List<(Position At, float Radius, DateTime Until)> _stuck = [];

    /// <summary>Место застревания — на <paramref name="life"/> шар, для поиска дорогой, как шар агра (проходим: бывает, что проход один).</summary>
    public void AddStuck(Position at, float radius, TimeSpan life)
    {
        lock (_stuck)
            _stuck.Add((at, radius, DateTime.UtcNow + life));
    }

    // Мобы и места застревания — шары для поиска; у места радиус без запаса от агра (поиск прибавляет запас ко всем шарам)
    private IReadOnlyList<NavMob> WithStuck(IReadOnlyList<NavMob> mobs, AirCosts costs)
    {
        lock (_stuck)
        {
            _stuck.RemoveAll(s => s.Until <= DateTime.UtcNow);
            return _stuck.Count == 0 ? mobs : mobs.Concat(_stuck.Select(s => new NavMob(0, s.At, s.Radius - costs.AggroMargin, OnGround: false))).ToList();
        }
    }

    /// <summary>Ноги перса могут быть здесь (тело с запасом свободно); за краем карты — нет.</summary>
    public bool Free(float x, float h, float y) => _grid.QuadAt(x, y) is { } q && Map(q).Free(x, h, y);

    private int _searches;

    /// <summary>Сколько раз искали путь (<see cref="FindPath"/>): для проверки, что водитель не ищет без нужды.</summary>
    internal int Searches => Volatile.Read(ref _searches);

    private int _nearSearches;

    /// <summary>Сколько из них — только участок у мобов (<see cref="FindNear"/>).</summary>
    internal int NearSearches => Volatile.Read(ref _nearSearches);

    /// <summary>Путь от <paramref name="from"/> к <paramref name="to"/>; мобы — шары агра.</summary>
    public NavRoute FindPath(Position from, Position to, IReadOnlyList<NavMob> mobs, AirCosts costs)
    {
        Interlocked.Increment(ref _searches);
        var clock = Stopwatch.StartNew();
        costs = Effective(from, to, costs);
        var search = new Search(this, from, to, WithStuck(mobs, costs), costs);
        // Под низким навесом места для тела рядом нет — выйти из-под него к свободному месту не дальше NearReach (отрезок — тело без
        // запаса, под навесом, не сквозь) и оттуда лететь, а не идти пешком весь путь
        if ((Snap(from, costs.EndReach) ?? Snap(from, costs.NearReach)) is not { } start)
            return Done(NavRoute.Fail(NavRouteStatus.StartOff, $"начало в теле: свободного места ближе {costs.NearReach:0} м нет"));
        var status = NavRouteStatus.Found;
        var reason = "";
        if (Snap(to, costs.EndReach) is not { } goal)
        {
            if (Snap(to, costs.NearReach, over: true) is { } near)
                (goal, status, reason) = (near, NavRouteStatus.Nearest, $"цель под телом — ближе {near.DistanceTo(to):0.0} м не подлететь");
            // Цель ниже рельефа — высота неверна (NPC из справочника на 18 м под землёй у деревни на горе: полёт отказывал раз в 10 с
            // без конца) — к земле над ней, «ближе нельзя»: там цель видно, и поведение дальше ведёт к ней самой
            else if (_ground(to.X, to.Y) is { } ground && to.Height < ground - UnderGround && Snap(to with { Height = ground }, costs.EndReach) is { } above)
                (goal, status, reason) = (above, NavRouteStatus.Nearest, $"цель под землёй на {ground - to.Height:0} м — к земле над ней");
            else
                return Done(NavRoute.Fail(NavRouteStatus.GoalOff, $"цель в теле: свободного места ближе {costs.NearReach:0} м нет"));
        }

        var points = new List<Position> { from };
        if (start != from)
            points.Add(start);
        // Высоту перелёта набирать строго вверх: подъём по пути может врезаться в дом или гору
        if (costs.Cruise is { } up && start.Height < up - costs.CruiseSlack)
        {
            var top = new Position(start.X, up, start.Y);
            if (SegmentFree(start, top))
            {
                points.Add(top);
                start = top;
            }
        }

        int cells = 0;
        List<Position> middle;
        if (SegmentFree(start, goal) && search.Cost(start, goal) <= start.DistanceTo(goal) + CutSlack)
            middle = [start, goal];
        else
        {
            (middle, cells, var full) = search.Run(start, goal);
            if (!full)
            {
                status = NavRouteStatus.TooLong;
                reason = $"поиск не уложился в {costs.MaxCells} кубов — путь до ближайшего места";
            }
            middle = Smooth(middle, search);
        }
        points.AddRange(middle.GetRange(1, middle.Count - 1));
        if (goal != to && status == NavRouteStatus.Found)
            points.Add(to);
        return Done(Route(status, reason, points, search, costs) with { Iterations = cells });

        NavRoute Done(NavRoute route) => route with { SearchTime = clock.Elapsed };
    }

    /// <summary>
    /// Путь заново, когда изменились только мобы: ищется участок от <paramref name="at"/> до места, где путь <paramref name="route"/>
    /// выходит из круга с мобами, дальше — прежний путь. Мобы видны только рядом с персом, а путь бывает на километры: искать его
    /// весь ради шага моба — секунды процессора. null — участок не годится (цель в круге, не нашёлся, высота перелёта ещё не
    /// набрана): искать весь путь. Old — цена остатка прежнего пути с мобами сейчас.
    /// </summary>
    /// <param name="next">Точка пути, к которой перс летит.</param>
    /// <param name="before">Мобы прошлого поиска: ушедший моб оставил обход, который больше не нужен.</param>
    public (NavRoute Route, float? Old)? FindNear(Position at, NavRoute route, int next, IReadOnlyList<NavMob> mobs, IReadOnlyList<NavMob> before,
        AirCosts costs)
    {
        var rest = route.Points.Skip(next).ToList();
        var end = rest[rest.Count - 1].At;
        var reach = mobs.Concat(before).Select(m => at.HorizontalDistanceTo(m.At) + m.AggroRadius).DefaultIfEmpty(0).Max()
                    + costs.AggroMargin + costs.NearBand + costs.EndZone;
        // Последний выход пути из круга: дальше него мобы цену не меняют
        if (Exit(at, rest, reach) is not var (index, join) || Effective(at, join, costs) != Effective(at, end, costs))
            return null;
        var near = FindPath(at, join, mobs, costs);
        List<Position> head = [at, .. rest.Take(index).Select(p => p.At), join], tail = [join, .. rest.Skip(index).Select(p => p.At)];
        if (near.Status != NavRouteStatus.Found || PathCost(head, mobs, costs) is not { } old || PathCost(tail, mobs, costs) is not { } far)
            return null;
        var length = near.Length;
        for (var i = 1; i < tail.Count; i++)
            length += tail[i - 1].DistanceTo(tail[i]);
        Interlocked.Increment(ref _nearSearches);
        return (new NavRoute(route.Status, route.Reason, [.. near.Points, .. rest.Skip(index)])
        {
            Length = length,
            Seconds = length / costs.FlySpeed,
            Cost = near.Cost + far,
            SearchTime = near.SearchTime,
            Iterations = near.Iterations,
        }, old + far);
    }

    // Где путь (от at через points) последний раз выходит из круга радиуса reach вокруг at (по горизонтали): место и номер точки за
    // ним; null — конец пути в круге
    private static (int Index, Position At)? Exit(Position at, IReadOnlyList<NavPoint> points, float reach)
    {
        if (at.HorizontalDistanceTo(points[points.Count - 1].At) <= reach)
            return null;
        for (var i = points.Count - 1; i >= 0; i--)
        {
            var (a, b) = (i == 0 ? at : points[i - 1].At, points[i].At);
            // Отрезок и окружность: дальний корень — выход (конец b — всегда снаружи)
            float dx = b.X - a.X, dy = b.Y - a.Y, fx = a.X - at.X, fy = a.Y - at.Y;
            float len2 = dx * dx + dy * dy, half = fx * dx + fy * dy, d = half * half - len2 * (fx * fx + fy * fy - reach * reach);
            if (len2 < 1e-6f || d < 0)
                continue;
            var t = (-half + (float)Math.Sqrt(d)) / len2;
            if (t is <= 0 or >= 1)
                continue;
            return (i, new Position(a.X + dx * t, a.Height + (b.Height - a.Height) * t, a.Y + dy * t));
        }
        return null;
    }

    // Перелёт короче подъёма до высоты перелёта и спуска с неё к цели — без неё; выше потолка — на потолке
    internal static AirCosts Effective(Position from, Position to, AirCosts costs)
    {
        if (costs.Cruise is not { } cruise)
            return costs;
        cruise = Math.Min(cruise, AirMap.Ceiling - 1);
        return from.HorizontalDistanceTo(to) < (cruise - from.Height) + (cruise - to.Height) ? costs with { Cruise = null } : costs with { Cruise = cruise };
    }

    /// <summary>
    /// Цена пути по точкам (от перса через повороты к цели), как сейчас (мобы ходят); null — отрезок между поворотами задевает тело
    /// (первый — от перса и последний — к цели не проверяются: их концы бывают у земли и тел).
    /// </summary>
    public float? PathCost(IReadOnlyList<Position> points, IReadOnlyList<NavMob> mobs, AirCosts costs)
    {
        if (points.Count < 2)
            return 0;
        var (from, to) = (points[0], points[points.Count - 1]);
        var search = new Search(this, from, to, WithStuck(mobs, costs), Effective(from, to, costs));
        var cost = 0f;
        for (var i = 0; i + 1 < points.Count; i++)
        {
            if (i > 0 && i + 2 < points.Count && !SegmentFree(points[i], points[i + 1]))
                return null;
            cost += search.Cost(points[i], points[i + 1]);
        }
        return cost;
    }

    private static NavRoute Route(NavRouteStatus status, string reason, List<Position> points, Search search, AirCosts costs)
    {
        float length = 0, cost = 0;
        var result = new List<NavPoint>(points.Count);
        for (var i = 0; i < points.Count; i++)
        {
            var area = NavArea.Ground;
            if (i + 1 < points.Count)
            {
                var (a, b) = (points[i], points[i + 1]);
                length += a.DistanceTo(b);
                cost += search.Cost(a, b);
                if (search.InAggro(new Position((a.X + b.X) / 2, (a.Height + b.Height) / 2, (a.Y + b.Y) / 2)))
                    area = NavArea.Aggro;
            }
            result.Add(new NavPoint(points[i], area, points[i].Height));
        }
        return new NavRoute(status, reason, result) { Length = length, Seconds = length / costs.FlySpeed, Cost = cost };
    }

    // Срез углов: от точки — к самой дальней следующей, до которой прямая свободна и не дороже пути по углам. Дальше — прямая задевает
    // шар агра: к самой дальней точке через точку обхода шара (Bypass), если так дешевле пути по углам. Здесь, а не в переборе кубов:
    // перебор ходит по граням, обход шара внутри куба в нём не выразить, а готовый путь уже знает, где лежат углы и сколько они стоят
    private List<Position> Smooth(List<Position> path, Search search)
    {
        if (path.Count < 2)
            return path;
        var along = new float[path.Count];
        for (var i = 1; i < path.Count; i++)
            along[i] = along[i - 1] + search.Cost(path[i - 1], path[i]);
        var result = new List<Position> { path[0] };
        var from = 0;
        while (from < path.Count - 1)
        {
            var to = from + 1;
            while (to + 1 < path.Count && SegmentFree(path[from], path[to + 1])
                   && search.Cost(path[from], path[to + 1]) <= along[to + 1] - along[from] + CutSlack)
                to++;
            for (var far = path.Count - 1; far >= to; far--)
                if (Bypass(path[from], path[far], along[far] - along[from], search) is { } around)
                {
                    result.Add(around);
                    to = far;
                    break;
                }
            result.Add(path[to]);
            from = to;
        }
        return result;
    }

    // Точка обхода шара агра, который задевает прямая a→b: над шаром (центр + радиус с запасом по высоте; не выше потолка полёта и
    // свободная по карте) или сбоку на высоте центра — самая дешёвая, у которой оба отрезка свободны и вместе дешевле, чем путь по
    // углам <paramref name="old"/> (на CutSlack). null — прямая шар не задевает или обойти дешевле нечем
    private Position? Bypass(Position a, Position b, float old, Search search)
    {
        if (search.Hit(a, b) is not var (mob, radius))
            return null;
        float dx = b.X - a.X, dy = b.Y - a.Y;
        var flat = (float)Math.Sqrt(dx * dx + dy * dy);
        float px = flat < 1e-3f ? 0 : -dy / flat, py = flat < 1e-3f ? 1 : dx / flat;
        Position? best = null;
        var bestCost = old - CutSlack;
        foreach (var width in BypassWidths)
        {
            var d = radius * width + 1;
            foreach (var p in new[]
            {
                new Position(mob.X, mob.Height + d, mob.Y),
                new Position(mob.X + px * d, mob.Height, mob.Y + py * d),
                new Position(mob.X - px * d, mob.Height, mob.Y - py * d),
            })
            {
                if (p.Height >= AirMap.Ceiling - 1 || Least(a.DistanceTo(p) + p.DistanceTo(b)) >= bestCost || !Free(p.X, p.Height, p.Y))
                    continue;
                // Сначала свободны ли прямые: занятая обрывается у первого же тела или склона, а цена — это весь отрезок по метрам
                if (!SegmentFree(a, p) || !SegmentFree(p, b))
                    continue;
                var cost = search.Cost(a, p);
                cost += search.Cost(p, b, bestCost - cost);
                if (cost < bestCost)
                    (best, bestCost) = (p, cost);
            }
        }
        return best;
    }

    // Дешевле своей длины отрезок не бывает (доплаты — только множители от 1): уже хуже найденного — цену по метрам не считать.
    // Доля — на округление: цена складывается из тысяч кусков
    private static float Least(float length) => length * 0.999f;

    /// <summary>Прямая a→b свободна для ног перса (по точкам через 0,5 м).</summary>
    public bool SegmentFree(Position a, Position b)
    {
        var steps = Math.Max(1, (int)Math.Ceiling(a.DistanceTo(b) / SegmentStep));
        for (var i = 0; i <= steps; i++)
        {
            var t = (float)i / steps;
            if (!Free(a.X + (b.X - a.X) * t, a.Height + (b.Height - a.Height) * t, a.Y + (b.Y - a.Y) * t))
                return false;
        }
        return true;
    }

    // Свободное место у точки: сама, иначе ближайшее в reach (вверх — дешевле в 4 раза), к которому отрезок не задевает тела. Отрезок —
    // от точки выше на LiftClear: ноги цели бывают на сантиметры в полу (цель на палубе — в её теле). over — только над полом высоты
    // точки, к цели — по этому полу и отвесно вверх (сесть туда же, на палубу, а не в воду у борта, и дойти под навес)
    private Position? Snap(Position p, float reach, bool over = false)
    {
        if (Free(p.X, p.Height, p.Y))
            return p;
        var from = p with { Height = p.Height + LiftClear };
        var r = (int)Math.Ceiling(reach);
        var offsets = new List<(int X, int Z, int Y, float Score)>();
        for (var dz = 0; dz <= r; dz++)
            for (var dx = -r; dx <= r; dx++)
                for (var dy = -r; dy <= r; dy++)
                    if (dx * dx + dy * dy + dz * dz <= reach * reach + 0.01f)
                        offsets.Add((dx, dz, dy, dx * dx + dy * dy + dz * dz / 4f));
        offsets.Sort((a, b) => a.Score.CompareTo(b.Score));
        foreach (var o in offsets)
        {
            var c = new Position(p.X + o.X, p.Height + o.Z, p.Y + o.Y);
            if (!Free(c.X, c.Height, c.Y))
                continue;
            if (over ? Floor(c, p.Height) && Clear(from, c with { Height = from.Height }) && Clear(c with { Height = from.Height }, c) : Clear(from, c))
                return c;
        }
        return null;
    }

    // Под точкой встать на полу высоты h (не ниже и не выше LiftClear): палуба, а не вода у борта
    private bool Floor(Position c, float h)
        => (_footing is null ? _ground(c.X, c.Y) : _footing(c.X, c.Y, h)) is { } f && Math.Abs(f - h) <= LiftClear;

    // Отрезок к началу или цели не задевает тела без раздувания (по точкам через 0,25 м)
    private bool Clear(Position a, Position b)
    {
        if (_body is null)
            return true;
        var steps = Math.Max(1, (int)Math.Ceiling(a.DistanceTo(b) / 0.25f));
        for (var i = 1; i <= steps; i++)
        {
            var t = (float)i / steps;
            if (_body(a.X + (b.X - a.X) * t, a.Height + (b.Height - a.Height) * t, a.Y + (b.Y - a.Y) * t))
                return false;
        }
        return true;
    }

    // Куб: квадрат и куб его карты
    private readonly record struct Node(int Quad, AirMap.Box Box);

    private static long Key(Node n)
    {
        var level = 0;
        while (1 << level < n.Box.Size)
            level++;
        return ((long)n.Quad << 34) | ((long)level << 30) | ((long)n.Box.X << 20) | ((long)n.Box.Z << 10) | (uint)n.Box.Y;
    }

    private Node? Locate(Position p)
    {
        if (_grid.QuadAt(p.X, p.Y) is not { } q)
            return null;
        var map = Map(q);
        int ix = (int)Math.Floor(p.X - map.MinX), iz = (int)Math.Floor(p.Height - AirMap.Low), iy = (int)Math.Floor(p.Y - map.MinY);
        if (iz < 0 || iz >= AirMap.Side)
            return null;
        var (state, _, box) = map.Find(Math.Min(ix, AirMap.Side - 1), iz, Math.Min(iy, AirMap.Side - 1), 1);
        return state == AirMap.Cell.Free ? new Node(q, box) : null;
    }

    // Свободные соседи через шесть граней (в том числе в соседнем квадрате): куб, ось грани и где грань (координата мира)
    private void Neighbors(Node n, List<(Node Node, int Axis, float Plane)> into, List<AirMap.Box> boxes)
    {
        var map = Map(n.Quad);
        var b = n.Box;
        for (var axis = 0; axis < 3; axis++)
            foreach (var high in new[] { false, true })
            {
                int px = b.X, pz = b.Z, py = b.Y;
                var step = high ? b.Size : -1;
                switch (axis)
                {
                    case 0: px += step; break;
                    case 1: pz += step; break;
                    default: py += step; break;
                }
                if (pz < 0 || pz >= AirMap.Side)
                    continue;
                var edge = high ? b.Size : 0;
                var plane = axis switch { 0 => map.MinX + b.X + edge, 1 => AirMap.Low + b.Z + edge, _ => map.MinY + b.Y + edge };
                float wx = map.MinX + px + 0.5f, wy = map.MinY + py + 0.5f;
                if (_grid.QuadAt(wx, wy) is not { } q)
                    continue;
                var other = q == n.Quad ? map : Map(q);
                var (state, node, box) = other.Find((int)Math.Floor(wx - other.MinX), pz, (int)Math.Floor(wy - other.MinY), b.Size);
                if (state == AirMap.Cell.Free)
                    into.Add((new Node(q, box), axis, plane));
                else if (state is AirMap.Cell.Mixed or AirMap.Cell.Bits)
                {
                    boxes.Clear();
                    other.Collect(node, box, axis, !high, boxes);
                    foreach (var c in boxes)
                        into.Add((new Node(q, c), axis, plane));
                }
            }
    }

    // Точка входа в куб из p: на общей грани (ось axis, координата plane), ближайшая к p. Отрезок от p до неё — внутри прошлого куба
    private Position Enter(Position p, Node n, int axis, float plane)
    {
        var map = Map(n.Quad);
        var b = n.Box;
        float x0 = map.MinX + b.X, z0 = AirMap.Low + b.Z, y0 = map.MinY + b.Y, s = b.Size;
        return new Position(axis == 0 ? plane : Clamp(p.X, x0, s), axis == 1 ? plane : Clamp(p.Height, z0, s), axis == 2 ? plane : Clamp(p.Y, y0, s));

        static float Clamp(float v, float min, float size) => Math.Max(min + Inset, Math.Min(min + size - Inset, v));
    }

    // Запись куба в переборе: цена пути до него, точка входа, откуда пришли (ключ), куб
    private readonly record struct Rec(float G, Position At, long Parent, Node Node);

    private sealed class Search(AirNav nav, Position from, Position to, IReadOnlyList<NavMob> all, AirCosts costs)
    {
        // Шар, в котором цель, не дороже: войти в него всё равно придётся (решает поведение), а с доплатой поиск перебирал бы всё вокруг
        // до предела кубов (10.12: цель в 10 м от скорпиона)
        private readonly List<NavMob> mobs = all.Where(m => Distance(to, m.At) > m.AggroRadius + costs.AggroMargin).ToList();

        /// <summary>
        /// Цена отрезка, м: длина × доплаты по точкам через 1 м + вход в шар нового моба. Уже не меньше <paramref name="limit"/> —
        /// дальше не считать (ответ — не меньше него).
        /// </summary>
        public float Cost(Position a, Position b, float limit = float.MaxValue)
        {
            var length = a.DistanceTo(b);
            if (length < 1e-4f)
                return 0;
            var near = Near(a, b);
            var steps = Math.Max(1, (int)Math.Ceiling(length / CostStep));
            var piece = length / steps;
            var cost = 0f;
            for (var i = 0; i < steps; i++)
            {
                var t = (i + 0.5f) / steps;
                cost += piece * Factor(a.X + (b.X - a.X) * t, a.Height + (b.Height - a.Height) * t, a.Y + (b.Y - a.Y) * t, near);
                if (cost >= limit)
                    return cost;
            }
            // Вход в шар моба, снаружи которого был в начале отрезка
            foreach (var m in near)
            {
                var r = m.AggroRadius + costs.AggroMargin;
                if (Distance(a, m.At) > r && SegmentDistance(a, b, m.At) <= r)
                    cost += costs.EnterCost;
            }
            return cost;
        }

        /// <summary>Шар (центр и радиус с запасом), который отрезок a→b задевает, оба конца снаружи; ближайший к a. null — не задевает.</summary>
        public (Position Mob, float Radius)? Hit(Position a, Position b)
        {
            (Position, float)? hit = null;
            var near = float.MaxValue;
            foreach (var m in mobs)
            {
                var r = m.AggroRadius + costs.AggroMargin;
                if (Distance(a, m.At) > r && Distance(b, m.At) > r && SegmentDistance(a, b, m.At) <= r && Distance(a, m.At) < near)
                    (hit, near) = ((m.At, r), Distance(a, m.At));
            }
            return hit;
        }

        public bool InAggro(Position p)
        {
            foreach (var m in mobs)
                if (Distance(p, m.At) <= m.AggroRadius + costs.AggroMargin)
                    return true;
            return false;
        }

        // Мобы, до которых от отрезка по горизонтали не дальше шара и полосы у него: остальные цену отрезка не меняют (а их сотни —
        // каждый метр каждого отрезка перебирал бы всех). Список один на поиск: поиск идёт в одном потоке
        private readonly List<NavMob> _near = [];
        // Прямоугольник, вне которого цену не меняет ни один моб: мобы видны только рядом с персом, а путь — на километры
        private (float MinX, float MinY, float MaxX, float MaxY)? _mobsArea;

        private (float MinX, float MinY, float MaxX, float MaxY) MobsArea()
        {
            var area = (MinX: float.MaxValue, MinY: float.MaxValue, MaxX: float.MinValue, MaxY: float.MinValue);
            foreach (var m in mobs)
            {
                var r = m.AggroRadius + costs.AggroMargin + costs.NearBand + 1;
                area = (Math.Min(area.MinX, m.At.X - r), Math.Min(area.MinY, m.At.Y - r), Math.Max(area.MaxX, m.At.X + r), Math.Max(area.MaxY, m.At.Y + r));
            }
            return area;
        }

        private List<NavMob> Near(Position a, Position b)
        {
            _near.Clear();
            float minX = Math.Min(a.X, b.X), maxX = Math.Max(a.X, b.X), minY = Math.Min(a.Y, b.Y), maxY = Math.Max(a.Y, b.Y);
            var area = _mobsArea ??= MobsArea();
            if (maxX < area.MinX || minX > area.MaxX || maxY < area.MinY || minY > area.MaxY)
                return _near;
            foreach (var m in mobs)
            {
                var r = m.AggroRadius + costs.AggroMargin + costs.NearBand;
                // Сначала дёшево, по координатам: из сотни шаров у отрезка обычно единицы
                if (m.At.X + r >= minX && m.At.X - r <= maxX && m.At.Y + r >= minY && m.At.Y - r <= maxY && FlatSegmentDistance(a, b, m.At) <= r)
                    _near.Add(m);
            }
            return _near;
        }

        private float Factor(float x, float h, float y, List<NavMob> near)
        {
            var f = 1f;
            var nearEnds = Flat(x, y, from) < costs.EndZone || Flat(x, y, to) < costs.EndZone;
            if (!nearEnds && nav._ground(x, y) is { } g && h < g + costs.Clearance)
                f *= costs.LowCost;
            // Спуск к концу ниже высоты перелёта — в конусе 45° над ним не дороже: цель под обрывом на 300 м ниже перелёта иначе только
            // отвесно у самой цели, и поиск перебирал всё у стены обрыва до предела кубов
            if (costs.Cruise is { } cruise && h < cruise - costs.CruiseSlack && !nearEnds
                && Flat(x, y, from) >= cruise - from.Height && Flat(x, y, to) >= cruise - to.Height)
                f *= costs.CruiseCost;
            foreach (var m in near)
            {
                var r = m.AggroRadius + costs.AggroMargin;
                float dx = x - m.At.X, dh = h - m.At.Height, dy = y - m.At.Y;
                var flat = (float)Math.Sqrt(dx * dx + dy * dy);
                if (dx * dx + dh * dh + dy * dy <= r * r)
                    f = Math.Max(f, costs.AggroCost);
                else if (m.OnGround && flat <= r + costs.NearBand && h < m.At.Height + r)
                    f = Math.Max(f, costs.NearCost);
            }
            return f;
        }

        // A* по кубам: (точки от start до goal, перебрано кубов, дошёл ли до цели)
        public (List<Position> Path, int Cells, bool Full) Run(Position start, Position goal)
        {
            if (nav.Locate(start) is not { } first || nav.Locate(goal) is not { } last)
                return ([start, goal], 0, false);
            var goalKey = Key(last);
            // Начало и цель в одном пустом кубе — прямо (иначе путь из одной точки: «не долететь» в 5 м от цели)
            if (Key(first) == goalKey)
                return ([start, goal], 0, true);
            var recs = new Dictionary<long, Rec>();
            var closed = new HashSet<long>();
            var open = new MinHeap();
            var startKey = Key(first);
            recs[startKey] = new Rec(0, start, 0, first);
            open.Push(costs.HeuristicWeight * Distance(start, goal), startKey);
            var bestKey = startKey;
            var bestLeft = Distance(start, goal);
            var near = new List<(Node Node, int Axis, float Plane)>();
            var boxes = new List<AirMap.Box>();
            var cells = 0;
            var full = false;
            while (open.Count > 0)
            {
                var key = open.Pop();
                if (!closed.Add(key))
                    continue;
                if (key == goalKey)
                {
                    full = true;
                    bestKey = key;
                    break;
                }
                if (++cells > costs.MaxCells)
                    break;
                var rec = recs[key];
                var here = rec.At;
                var left = Distance(here, goal);
                if (left < bestLeft)
                    (bestLeft, bestKey) = (left, key);
                near.Clear();
                nav.Neighbors(rec.Node, near, boxes);
                foreach (var (n, axis, plane) in near)
                {
                    var k = Key(n);
                    if (closed.Contains(k))
                        continue;
                    var p = k == goalKey ? goal : nav.Enter(here, n, axis, plane);
                    var known = recs.TryGetValue(k, out var old);
                    if (known && old.G <= rec.G + Least(Distance(here, p)))
                        continue;
                    var cost = rec.G + Cost(here, p);
                    if (known && old.G <= cost)
                        continue;
                    recs[k] = new Rec(cost, p, key, n);
                    open.Push(cost + costs.HeuristicWeight * Distance(p, goal), k);
                }
            }
            var path = new List<Position>();
            for (var k = bestKey; ; k = recs[k].Parent)
            {
                path.Add(recs[k].At);
                if (k == startKey)
                    break;
            }
            path.Reverse();
            return (path, cells, full);
        }

        private static float Flat(float x, float y, Position p) => (float)Math.Sqrt((x - p.X) * (x - p.X) + (y - p.Y) * (y - p.Y));
    }

    private static float Distance(Position a, Position b) => a.DistanceTo(b);

    // Расстояние от точки до отрезка по горизонтали
    internal static float FlatSegmentDistance(Position a, Position b, Position p)
    {
        float vx = b.X - a.X, vy = b.Y - a.Y, wx = p.X - a.X, wy = p.Y - a.Y;
        var len2 = vx * vx + vy * vy;
        var t = len2 < 1e-6f ? 0 : Math.Max(0, Math.Min(1, (wx * vx + wy * vy) / len2));
        float dx = wx - vx * t, dy = wy - vy * t;
        return (float)Math.Sqrt(dx * dx + dy * dy);
    }

    // Расстояние от точки до отрезка в 3D
    internal static float SegmentDistance(Position a, Position b, Position p)
    {
        float vx = b.X - a.X, vh = b.Height - a.Height, vy = b.Y - a.Y;
        float wx = p.X - a.X, wh = p.Height - a.Height, wy = p.Y - a.Y;
        var len2 = vx * vx + vh * vh + vy * vy;
        var t = len2 < 1e-6f ? 0 : Math.Max(0, Math.Min(1, (wx * vx + wh * vh + wy * vy) / len2));
        float dx = wx - vx * t, dh = wh - vh * t, dy = wy - vy * t;
        return (float)Math.Sqrt(dx * dx + dh * dh + dy * dy);
    }

    // Куча по цене: повторы ключа допустимы (устаревшие пропускает закрытый список)
    private sealed class MinHeap
    {
        private readonly List<(float F, long Key)> _items = [];

        public int Count => _items.Count;

        public void Push(float f, long key)
        {
            _items.Add((f, key));
            var i = _items.Count - 1;
            while (i > 0)
            {
                var up = (i - 1) / 2;
                if (_items[up].F <= _items[i].F)
                    break;
                (_items[up], _items[i]) = (_items[i], _items[up]);
                i = up;
            }
        }

        public long Pop()
        {
            var top = _items[0].Key;
            var last = _items[_items.Count - 1];
            _items.RemoveAt(_items.Count - 1);
            if (_items.Count > 0)
            {
                _items[0] = last;
                var i = 0;
                while (true)
                {
                    int l = 2 * i + 1, r = l + 1, min = i;
                    if (l < _items.Count && _items[l].F < _items[min].F)
                        min = l;
                    if (r < _items.Count && _items[r].F < _items[min].F)
                        min = r;
                    if (min == i)
                        break;
                    (_items[min], _items[i]) = (_items[i], _items[min]);
                    i = min;
                }
            }
            return top;
        }
    }
}
