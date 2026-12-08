using System;
using System.Collections.Generic;
using System.Diagnostics;
using Notes.Core.World;

namespace Notes.Core.Navigation;

/// <summary>
/// Грубый путь по земле (<see cref="GroundRouteMap"/>): точки по клеткам (первая — откуда, последняя — куда), цена в «ровных» метрах
/// или причина, почему пути нет (и где он оборвался).
/// </summary>
public sealed record GroundRoute(IReadOnlyList<Position> Points, float Cost, string? Problem, int Explored)
{
    public bool Found => Problem is null;

    /// <summary>Длина по горизонтали, м.</summary>
    public float Length
    {
        get
        {
            var length = 0f;
            for (var i = 1; i < Points.Count; i++)
                length += Points[i - 1].HorizontalDistanceTo(Points[i]);
            return length;
        }
    }

    /// <summary>Цена отрезков грубого пути от точки с номером <paramref name="from"/> до конца, в «ровных» метрах.</summary>
    public float CostFrom(int from) => from <= 0 ? Cost : from >= Points.Count - 1 ? 0 : Rests is { } rests ? rests[from] : 0;

    // Цена от каждой точки до конца и узлы карты точек 1…n-2 (заполняет карта: по ним — пересчёт по ходу)
    internal float[]? Rests { get; init; }
    internal int[]? Nodes { get; init; }
}

/// <summary>
/// Грубая карта проходимости по земле для дальних путей (сотни метров и километры): клетки <see cref="Cell"/> м на всё прочитанное
/// место, в клетке — полы, как у сетки точного пути (<see cref="GroundPathFinder"/>: рельеф, вода, верх моделей — мост и дорога под
/// ним разные), между соседними клетками — пробежка по прямой той же проверкой, что у точного пути (склоны, стены, тела, полы
/// моделей), без прыжков, агра и NPC. Пол клетки берётся в её центре, а если там стоять нельзя (ствол, угол стены) — в одной из
/// восьми точек вокруг: так узкий проход и пандус шириной с клетку не пропадают.
/// <para>Поиск — A* с двух сторон (от начала и от цели), с весом расстояния до цели (<see cref="Greed"/>). Клетки и переходы
/// считаются, когда поиск до них дошёл, и запоминаются (память — только под те куски места, где искали), а пересчёт по ходу к той же
/// цели берёт остаток прошлого пути: перс у него — новый поиск не нужен. Готовый грубый путь — цепочка проверенных прямых: по нему
/// можно идти, а точный путь (с прыжками, в обход агра и NPC) считается в коридоре вокруг него.</para>
/// </summary>
public sealed class GroundRouteMap
{
    /// <summary>Сторона клетки, м.</summary>
    public const float Cell = 4f;

    // Полов в клетке не больше стольких (выше — не смотрим)
    private const int Layers = 4;
    private const int PageBits = 5;
    private const int PageSide = 1 << PageBits;
    private const int PageCells = PageSide * PageSide;

    // Цель и начало — к клеткам не дальше стольких клеток от точки
    private const int AnchorRadius = 2;

    private readonly IAirSpace _space;
    private readonly GroundPathFinder _finder;
    private readonly int _i0, _j0, _nx, _ny, _pagesY;
    private readonly Page?[] _pages;
    // Переходы с полов выше нижнего (мост, плита): их мало — словарём
    private readonly Dictionary<long, Edge> _upperEdges = [];
    private int _search;

    /// <param name="space">Место (как у точного пути).</param>
    /// <param name="minX">Прямоугольник карты: всё, где место прочитано.</param>
    /// <param name="options">Тело перса и предел склона — как у точного пути; прыжки, агр и NPC грубая карта не смотрит.</param>
    public GroundRouteMap(IAirSpace space, float minX, float minY, float maxX, float maxY, GroundPathOptions? options = null)
    {
        _space = space;
        var o = options ?? new GroundPathOptions();
        var walk = o with { Jumps = false, Dangers = [], Pillars = [] };
        _finder = new GroundPathFinder(space, walk);
        _i0 = (int)Math.Ceiling(minX / Cell);
        _j0 = (int)Math.Ceiling(minY / Cell);
        _nx = Math.Max(1, (int)Math.Floor(maxX / Cell) - _i0 + 1);
        _ny = Math.Max(1, (int)Math.Floor(maxY / Cell) - _j0 + 1);
        _pagesY = (_ny + PageSide - 1) >> PageBits;
        _pages = new Page?[((_nx + PageSide - 1) >> PageBits) * _pagesY];
        (MinX, MinY, MaxX, MaxY) = (minX, minY, maxX, maxY);
    }

    public float MinX { get; }
    public float MinY { get; }
    public float MaxX { get; }
    public float MaxY { get; }

    /// <summary>Место, по которому карта.</summary>
    public IAirSpace Space => _space;

    /// <summary>Точка (x; y) внутри карты.</summary>
    public bool Covers(float x, float y) => x >= MinX && x <= MaxX && y >= MinY && y <= MaxY;

    /// <summary>
    /// Вес расстояния до цели в оценке A*: больше 1 — поиск идёт к цели жаднее и перебирает в разы меньше клеток (путь на 1,2 км по
    /// холмам с весом 1 — 34 тыс. клеток, 1,4 с), а грубый путь выходит на несколько процентов длиннее лучшего и чуть петляет — точный
    /// путь и срез углов это выпрямляют.
    /// </summary>
    public float Greed { get; init; } = 1.5f;

    /// <summary>Сколько клеток уже посчитано (для замеров).</summary>
    public int CellsKnown => _cellsKnown;

    private int _cellsKnown;

    /// <summary>
    /// Грубый путь от <paramref name="from"/> до <paramref name="to"/> (на пол цели, как у точного пути). Не нашёлся — причина: к цели
    /// не подойти, от начала не выйти или где путь оборвался (место, ближе всего к цели, куда дошли).
    /// </summary>
    public GroundRoute Find(Position from, Position to, TimeSpan timeLimit, int maxExplored = 300_000)
    {
        lock (_pages)
        {
            if (Reuse(from, to) is { } again)
                return again;
            var route = Search(from, to, timeLimit, maxExplored);
            (_last, _reuses) = (route.Found ? route : null, 0);
            return route;
        }
    }

    // Прошлый найденный путь (узлы — в Nodes) и сколько раз подряд он уже взят заново
    private GroundRoute? _last;
    private int _reuses;

    /// <summary>
    /// Прошлый путь годится ещё столько пересчётов подряд (раз в полсекунды — 10 с), потом — поиск заново: вдруг открылся путь короче.
    /// </summary>
    private const int MaxReuses = 20;

    // Узел прошлого пути ищем не дальше стольких его точек от начала и не дальше стольких клеток от перса
    private const int ReuseWindow = 60;
    private const float ReuseReach = 2.5f * Cell;

    /// <summary>
    /// Пересчёт по ходу: цель та же, а перс — у прошлого грубого пути (у одного из первых его узлов) — остаток прошлого пути от этого
    /// узла: до узла — прямой с пола перса на пол узла, дальше — те же проверенные переходы (место не меняется, агра и NPC грубая карта
    /// не смотрит). Так пересчёт — микросекунды, а не новый поиск: обход у ворот — это десятки тысяч клеток. null — не годится (цель
    /// сдвинулась, перс ушёл с пути, путь уже брали <see cref="MaxReuses"/> раз).
    /// </summary>
    private GroundRoute? Reuse(Position from, Position to)
    {
        if (_last is not { Nodes: { } nodes, Rests: { } rests } last || ++_reuses > MaxReuses)
            return null;
        var end = last.Points[last.Points.Count - 1];
        if (end.HorizontalDistanceTo(to) > 0.5f || Math.Abs(end.Height - to.Height) > 0.5f)
            return null;
        // Ближайший узел, потом — следующие за ним (не возвращаться назад), до которых дойти по прямой на их пол
        var nearest = -1;
        var near = ReuseReach;
        for (var n = 0; n < nodes.Length && n < ReuseWindow; n++)
        {
            var d = last.Points[n + 1].HorizontalDistanceTo(from);
            if (d < near)
                (near, nearest) = (d, n);
        }
        for (var n = Math.Min(nodes.Length - 1, nearest + 2); n >= nearest && nearest >= 0; n--)
        {
            var point = last.Points[n + 1];
            if (point.HorizontalDistanceTo(from) > ReuseReach || _finder.Segment(from.X, from.Y, from.Height, point.X, point.Y) is not { } run)
                continue;
            var c = nodes[n] / Layers;
            var page = PageOf(c / _ny, c % _ny, out var at);
            if (Landing(page, at, run.Height) != nodes[n] % Layers)
                continue;
            var points = new List<Position>(last.Points.Count - n) { from };
            var left = new float[last.Points.Count - n];
            left[0] = run.Cost + rests[n + 1];
            for (var k = n + 1; k < last.Points.Count; k++)
            {
                points.Add(last.Points[k]);
                left[k - n] = rests[k];
            }
            var tail = new int[nodes.Length - n];
            Array.Copy(nodes, n, tail, 0, tail.Length);
            return new GroundRoute(points, left[0], null, 0) { Rests = left, Nodes = tail };
        }
        return null;
    }

    private GroundRoute Search(Position from, Position to, TimeSpan timeLimit, int maxExplored)
    {
        var clock = Stopwatch.StartNew();
        var goalFloor = _finder.GoalFloorOf(to);
        if (!Covers(from.X, from.Y) || !Covers(to.X, to.Y))
            return new GroundRoute([], 0, $"{(Covers(from.X, from.Y) ? "цель" : "начало")} за краем прочитанного места", 0);

        // Цель: узлы рядом, откуда до неё прямая приходит на её пол, и цена этой прямой
        var goals = new Dictionary<int, float>();
        var (ti, tj) = (Index(to.X), Index(to.Y));
        for (var i = ti - AnchorRadius; i <= ti + AnchorRadius; i++)
            for (var j = tj - AnchorRadius; j <= tj + AnchorRadius; j++)
            {
                if (!Inside(i, j))
                    continue;
                var c = Ensure(i, j, out var page, out var at);
                for (var l = 0; l < page.Count[at]; l++)
                {
                    if ((page.Free[at] & (1 << l)) == 0)
                        continue;
                    var (x, y) = Rep(i, j, page.Rep[at]);
                    if (_finder.RunFromFloor(x, y, page.H[at * Layers + l], to.X, to.Y) is { } run && GroundPathFinder.OnFloor(run.Height, goalFloor))
                        goals[c * Layers + l] = run.Cost;
                }
            }
        if (goals.Count == 0)
            return new GroundRoute([], 0, $"к цели не подойти: в {AnchorRadius * Cell:0} м вокруг нет места, откуда по прямой прийти на её пол"
                                          + (goalFloor is { } gf && Math.Abs(gf - to.Height) > 1 ? $" (пол цели {gf:0.0})" : "")
                                          + " — цель в теле модели, за стеной или на круче", 0);

        // Поиск с двух сторон: от начала вперёд и от цели назад (по переходам наоборот), каждый раз — с той стороны, где в очереди
        // меньше клеток. Цель на стене, а подъём на неё далеко: от начала поиск растекается по всей земле под стеной (цель рядом по
        // прямой, а пути нет), а от цели идёт узкой полосой по верху стены к подъёму — и встречает первый там. Обратно так же: перс
        // во дворе, цель в поле
        var search = ++_search;
        var forward = new Heap();
        var backward = new Heap();
        var best = float.MaxValue;
        var meet = -1;
        var explored = 0;
        // Сколько перебрали к первой встрече
        var metAt = 0;
        foreach (var goal in goals)
        {
            Open(Back, goal.Key, goal.Value, -1, search);
            var (x, y) = PointXY(goal.Key);
            backward.Push(goal.Value + Greed * Distance(x, y, from), goal.Key, goal.Value);
        }
        var (si, sj) = (Index(from.X), Index(from.Y));
        for (var i = si - AnchorRadius; i <= si + AnchorRadius; i++)
            for (var j = sj - AnchorRadius; j <= sj + AnchorRadius; j++)
            {
                if (!Inside(i, j))
                    continue;
                var c = Ensure(i, j, out var page, out var at);
                if (page.Count[at] == 0)
                    continue;
                var (x, y) = Rep(i, j, page.Rep[at]);
                // От начала — с пола под персом, и пришли на пол клетки (по мосту — на мост)
                if (_finder.Segment(from.X, from.Y, from.Height, x, y) is not { } run)
                    continue;
                var l = Landing(page, at, run.Height);
                if (l < 0)
                    continue;
                var node = c * Layers + l;
                if (!Open(Fore, node, run.Cost, -1, search))
                    continue;
                forward.Push(run.Cost + Greed * Distance(x, y, to), node, run.Cost);
                Meet(node);
            }
        if (forward.Count == 0)
            return new GroundRoute([], 0, "от начала никуда не выйти (стена или препятствие вплотную)", 0);

        var closest = float.MaxValue;
        var closestNode = -1;
        // Обратный поиск кончился: к цели приходят только из закрытого им места, и от начала туда не дойти
        var goalYard = 0;
        while (forward.Count > 0)
        {
            // Встретились — ещё немного ищем путь короче (четверть перебранного), пока очереди его обещают, и готово: жадные поиски с
            // двух сторон после встречи растекаются вширь, а путь лучше почти не становится. Обратный поиск кончился, а встречи нет —
            // пути нет: он нашёл все места, откуда к цели дойти, и начала среди них нет (иначе встретились бы сразу)
            if (meet >= 0 ? explored >= metAt + metAt / 4 + 64
                            || forward.Peek().F >= best && (backward.Count == 0 || backward.Peek().F >= best)
                : backward.Count == 0)
                break;
            if (++explored >= maxExplored || ((explored & 255) == 0 && clock.Elapsed > timeLimit))
            {
                if (meet >= 0)
                    break;
                var outOfTime = explored < maxExplored;
                return new GroundRoute([], 0, (outOfTime ? $"путь не посчитался за {timeLimit.TotalSeconds:0.#} с" : "пути нет")
                                              + $" (перебрано {explored} клеток по {Cell:0} м)", explored);
            }
            var back = backward.Count > 0 && backward.Count <= forward.Count;
            var (_, k, g) = back ? backward.Pop() : forward.Pop();
            var dir = back ? Back : Fore;
            var kc = k / Layers;
            var (ki, kj) = (kc / _ny, kc % _ny);
            var kp = PageOf(ki, kj, out var ka);
            var slot = ka * Layers + k % Layers;
            if (kp.Stamp[dir][slot] == search * 2 + 1 || g > kp.G[dir][slot])
                continue; // уже закрыт или в куче — старая запись
            kp.Stamp[dir][slot] = search * 2 + 1;
            if (back)
            {
                goalYard++;
                // Назад: соседи, с которых переход приходит в этот узел
                for (var d = 0; d < 8; d++)
                {
                    int ui = ki - Sides[d].Di, uj = kj - Sides[d].Dj;
                    if (ui < 0 || uj < 0 || ui >= _nx || uj >= _ny)
                        continue;
                    var up = PageOf(ui, uj, out var ua);
                    if (up.Rep[ua] == 0)
                        Compute(ui + _i0, uj + _j0, up, ua);
                    for (var l = 0; l < up.Count[ua]; l++)
                    {
                        if ((up.Free[ua] & (1 << l)) == 0)
                            continue;
                        var u = (ui * _ny + uj) * Layers + l;
                        var edge = Step(u, ui, uj, up, ua, d);
                        if (edge.To != k)
                            continue;
                        var total = g + edge.Cost;
                        if (!Open(Back, u, total, k, search))
                            continue;
                        var (ux, uy) = Rep(ui + _i0, uj + _j0, up.Rep[ua]);
                        backward.Push(total + Greed * Distance(ux, uy, from), u, total);
                        Meet(u);
                    }
                }
                continue;
            }

            var (kx, ky) = Rep(ki + _i0, kj + _j0, kp.Rep[ka]);
            var h = Distance(kx, ky, to);
            if (h < closest)
                (closest, closestNode) = (h, k);
            for (var d = 0; d < 8; d++)
            {
                var edge = Step(k, ki, kj, kp, ka, d);
                if (edge.To < 0)
                    continue;
                var total = g + edge.Cost;
                if (!Open(Fore, edge.To, total, k, search))
                    continue;
                var (nx, ny) = PointXY(edge.To);
                forward.Push(total + Greed * Distance(nx, ny, to), edge.To, total);
                Meet(edge.To);
            }
        }

        if (meet < 0)
        {
            var at = closestNode >= 0 ? Point(closestNode) : from;
            var reached = $"от начала ближе всего к цели — {SmartGo.Fmt(at)}, в {at.HorizontalDistanceTo(to):0} м от неё (перебрано {explored} клеток по {Cell:0} м)";
            return new GroundRoute([], 0, backward.Count == 0
                ? $"пути нет: цель в закрытом месте — к ней можно прийти только из ~{goalYard * Cell * Cell:0} м² вокруг; {reached}"
                : $"пути нет: всё закрыто — {reached}", explored);
        }

        // Путь: от узла встречи назад к началу (по родителям прямого поиска) и вперёд к цели (по родителям обратного)
        var nodes = new List<int>();
        for (var k = meet; k >= 0; k = Parent(Fore, k))
            nodes.Add(k);
        nodes.Reverse();
        var forwardCount = nodes.Count;
        for (var k = Parent(Back, meet); k >= 0; k = Parent(Back, k))
            nodes.Add(k);
        var points = new List<Position>(nodes.Count + 2) { from };
        var costs = new float[nodes.Count + 2];
        foreach (var k in nodes)
            points.Add(Point(k));
        points.Add(to);
        // Цена от каждой точки до конца: у части прямого поиска — всё минус цена от начала, у части обратного — его цена до цели
        for (var n = 0; n < nodes.Count; n++)
            costs[n + 1] = n < forwardCount ? best - G(Fore, nodes[n]) : G(Back, nodes[n]);
        costs[0] = best;
        return new GroundRoute(points, best, null, explored) { Rests = costs, Nodes = nodes.ToArray() };

        // Узел n известен обоим поискам — путь через него
        void Meet(int n)
        {
            var page = PageOf(n / Layers / _ny, n / Layers % _ny, out var at);
            var s = at * Layers + n % Layers;
            if (page.Stamp[Fore][s] / 2 != search || page.Stamp[Back][s] / 2 != search)
                return;
            var total = page.G[Fore][s] + page.G[Back][s];
            if (total < best)
            {
                if (meet < 0)
                    metAt = explored;
                (best, meet) = (total, n);
            }
        }
    }

    // Направления поиска: вперёд от начала и назад от цели
    private const int Fore = 0;
    private const int Back = 1;

    private (float X, float Y) PointXY(int node)
    {
        var c = node / Layers;
        var page = PageOf(c / _ny, c % _ny, out var at);
        return Rep(c / _ny + _i0, c % _ny + _j0, page.Rep[at]);
    }

    // Узел открыт поиском dir с ценой total (лучше прежней в этом поиске) — запомнить родителя; false — не лучше или закрыт
    private bool Open(int dir, int node, float total, int parent, int search)
    {
        var page = PageOf(node / Layers / _ny, node / Layers % _ny, out var at);
        var slot = at * Layers + node % Layers;
        var stamp = page.Stamp[dir][slot];
        if (stamp == search * 2 + 1 || (stamp == search * 2 && page.G[dir][slot] <= total))
            return false;
        page.Stamp[dir][slot] = search * 2;
        page.G[dir][slot] = total;
        page.Parent[dir][slot] = parent;
        return true;
    }

    private float G(int dir, int node)
    {
        var page = PageOf(node / Layers / _ny, node / Layers % _ny, out var at);
        return page.G[dir][at * Layers + node % Layers];
    }

    private int Parent(int dir, int node)
    {
        var page = PageOf(node / Layers / _ny, node / Layers % _ny, out var at);
        return page.Parent[dir][at * Layers + node % Layers];
    }

    // Точка узла: место клетки, где берётся пол, на высоте пола
    private Position Point(int node)
    {
        var c = node / Layers;
        var page = PageOf(c / _ny, c % _ny, out var at);
        var (x, y) = Rep(c / _ny + _i0, c % _ny + _j0, page.Rep[at]);
        return new Position(x, page.H[at * Layers + node % Layers], y);
    }

    private static readonly (int Di, int Dj)[] Sides = [(1, 0), (-1, 0), (0, 1), (0, -1), (1, 1), (1, -1), (-1, 1), (-1, -1)];

    // Переход из узла k (клетка ki, kj от начала карты) в соседа по стороне d, если уже посчитан; null — нет
    private Edge? Known(int k, int ki, int kj, Page kp, int ka, int d)
    {
        if (k % Layers == 0)
        {
            var have = kp.EdgeTo[ka * 8 + d];
            return have == Unknown ? null
                : new Edge(have < 0 ? -1 : (((ki + Sides[d].Di) * _ny) + kj + Sides[d].Dj) * Layers + have, kp.EdgeCost[ka * 8 + d]);
        }
        return _upperEdges.TryGetValue((long)k * 8 + d, out var known) ? known : null;
    }

    // Переход из узла k в соседа по стороне d: посчитан — из памяти, нет — пробежкой (и запомнить)
    private Edge Step(int k, int ki, int kj, Page kp, int ka, int d)
    {
        if (Known(k, ki, kj, kp, ka, d) is { } have)
            return have;
        var edge = Walk(_finder, ki, kj, kp, ka, k % Layers, d);
        Store(k, kp, ka, d, edge);
        return edge;
    }

    private void Store(int k, Page kp, int ka, int d, Edge edge)
    {
        if (k % Layers == 0)
        {
            kp.EdgeTo[ka * 8 + d] = edge.To < 0 ? (sbyte)-1 : (sbyte)(edge.To % Layers);
            kp.EdgeCost[ka * 8 + d] = edge.Cost;
        }
        else
        {
            _upperEdges[(long)k * 8 + d] = edge;
        }
    }

    private const sbyte Unknown = -2;

    // Пробежка с пола l клетки k в соседнюю клетку по стороне d: узел, куда пришли (-1 — не пройти), и цена
    private Edge Walk(GroundPathFinder finder, int ki, int kj, Page kp, int ka, int l, int d)
    {
        int ni = ki + Sides[d].Di, nj = kj + Sides[d].Dj;
        if (ni < 0 || nj < 0 || ni >= _nx || nj >= _ny)
            return new Edge(-1, 0);
        var nc = ni * _ny + nj;
        var np = PageOf(ni, nj, out var na);
        if (np.Rep[na] == 0)
            Compute(finder, ni + _i0, nj + _j0, np, na);
        if (np.Free[na] == 0)
            return new Edge(-1, 0);
        var (ax, ay) = Rep(ki + _i0, kj + _j0, kp.Rep[ka]);
        var (bx, by) = Rep(ni + _i0, nj + _j0, np.Rep[na]);
        if (finder.RunFromFloor(ax, ay, kp.H[ka * Layers + l], bx, by) is not { } run)
            return new Edge(-1, 0);
        var to = Landing(np, na, run.Height);
        return to < 0 ? new Edge(-1, 0) : new Edge(nc * Layers + to, run.Cost);
    }

    // Пол клетки, на который пришли с ногами на высоте h, если он свободен: у рельефа — он сам; -1 — не на свободный пол
    private static int Landing(Page page, int at, float h)
    {
        int l;
        if (page.Terrain[at])
        {
            l = 0;
        }
        else
        {
            l = -1;
            for (var m = page.Count[at] - 1; m >= 0; m--)
                if (page.H[at * Layers + m] <= h + FloorRules.StepHeight)
                {
                    l = m;
                    break;
                }
        }
        return l >= 0 && (page.Free[at] & (1 << l)) != 0 ? l : -1;
    }

    private readonly record struct Edge(int To, float Cost);

    // Места клетки, где искать пол: центр, потом восемь точек на трети клетки от него
    private static readonly (float Dx, float Dy)[] Spots =
    [
        (0, 0), (1, 0), (-1, 0), (0, 1), (0, -1), (1, 1), (1, -1), (-1, 1), (-1, -1),
    ];

    private const float SpotShift = Cell / 3;

    // Место клетки (i; j — номера по миру) по номеру места (1…9; 10 и 0 — центр)
    private static (float X, float Y) Rep(int i, int j, byte spot)
    {
        var (dx, dy) = spot is >= 1 and <= 9 ? Spots[spot - 1] : (0, 0);
        return (i * Cell + dx * SpotShift, j * Cell + dy * SpotShift);
    }

    private int Index(float v) => (int)Math.Round(v / Cell);

    private bool Inside(int i, int j) => i >= _i0 && j >= _j0 && i < _i0 + _nx && j < _j0 + _ny;

    private static float Distance(float x, float y, Position p) => (float)Math.Sqrt((x - p.X) * (x - p.X) + (y - p.Y) * (y - p.Y));

    // Клетка (номера по миру): посчитана; номер клетки в карте, её страница и место на странице
    private int Ensure(int i, int j, out Page page, out int at)
    {
        page = PageOf(i - _i0, j - _j0, out at);
        if (page.Rep[at] == 0)
            Compute(i, j, page, at);
        return (i - _i0) * _ny + j - _j0;
    }

    private Page PageOf(int i, int j, out int at)
    {
        at = ((i & (PageSide - 1)) << PageBits) | (j & (PageSide - 1));
        var p = (i >> PageBits) * _pagesY + (j >> PageBits);
        return _pages[p] ??= new Page();
    }

    // Полы клетки: в первом месте (центр, потом вокруг), где хоть на одном полу можно стоять
    private void Compute(int i, int j, Page page, int at) => Compute(_finder, i, j, page, at);

    private void Compute(GroundPathFinder finder, int i, int j, Page page, int at)
    {
        _cellsKnown++;
        var heights = new float[Layers];
        for (var s = 0; s < Spots.Length; s++)
        {
            float x = i * Cell + Spots[s].Dx * SpotShift, y = j * Cell + Spots[s].Dy * SpotShift;
            var count = Levels(finder, x, y, heights, out var terrain);
            byte free = 0;
            for (var l = 0; l < count; l++)
                if (!finder.BlockedAt(x, y, heights[l]))
                    free |= (byte)(1 << l);
            if (free == 0 && s < Spots.Length - 1)
                continue;
            page.Rep[at] = (byte)(s + 1);
            page.Count[at] = (byte)count;
            page.Free[at] = free;
            page.Terrain[at] = terrain;
            for (var l = 0; l < count; l++)
                page.H[at * Layers + l] = heights[l];
            return;
        }
    }

    // Полы в точке снизу вверх, на которых можно стоять (как у сетки точного пути); terrain — моделей нет, один пол — рельеф (вода)
    private int Levels(GroundPathFinder finder, float x, float y, float[] heights, out bool terrain)
    {
        terrain = false;
        if (_space is IFloorSpace floors && floors.ModelsNear(x, y, 0, float.MinValue, float.MaxValue))
        {
            var column = floors.Floors(x, y);
            var models = false;
            foreach (var floor in column)
                models |= floor.Kind == FloorKind.Model;
            if (models)
            {
                var count = 0;
                foreach (var floor in column)
                    if (floor.Standable && count < Layers)
                        heights[count++] = floor.Height;
                return count;
            }
        }
        terrain = true;
        if (finder.GroundAt(x, y) is not { } g)
            return 0;
        heights[0] = g;
        return 1;
    }

    private sealed class Page
    {
        // Место клетки, где взят пол (1…9; 0 — не считали), полы, какие свободны (биты), один ли пол — рельеф
        public readonly byte[] Rep = new byte[PageCells];
        public readonly byte[] Count = new byte[PageCells];
        public readonly byte[] Free = new byte[PageCells];
        public readonly bool[] Terrain = new bool[PageCells];
        public readonly float[] H = new float[PageCells * Layers];
        // Переходы с нижнего пола: на какой пол соседа (-1 — не пройти, -2 — не считали) и цена
        public readonly sbyte[] EdgeTo = NewEdges();
        public readonly float[] EdgeCost = new float[PageCells * 8];
        // Поиск вперёд и назад (Fore, Back): цена от начала (до цели), откуда пришли (куда идти), метка поиска (чётная — открыт,
        // нечётная — закрыт)
        public readonly float[][] G = [new float[PageCells * Layers], new float[PageCells * Layers]];
        public readonly int[][] Parent = [new int[PageCells * Layers], new int[PageCells * Layers]];
        public readonly int[][] Stamp = [new int[PageCells * Layers], new int[PageCells * Layers]];

        private static sbyte[] NewEdges()
        {
            var edges = new sbyte[PageCells * 8];
            for (var i = 0; i < edges.Length; i++)
                edges[i] = Unknown;
            return edges;
        }
    }

    /// <summary>
    /// Двоичная куча (оценка, узел, цена от начала) для A*: старые записи узла не удаляются, а пропускаются при выборке (так быстрее,
    /// чем искать и убирать).
    /// </summary>
    internal sealed class Heap
    {
        private (float F, int Node, float G)[] _items = new (float, int, float)[1024];

        public int Count { get; private set; }

        public void Clear() => Count = 0;

        public void Push(float f, int node, float g)
        {
            if (Count == _items.Length)
                Array.Resize(ref _items, _items.Length * 2);
            var i = Count++;
            while (i > 0)
            {
                var parent = (i - 1) >> 1;
                if (!Before(f, node, _items[parent]))
                    break;
                _items[i] = _items[parent];
                i = parent;
            }
            _items[i] = (f, node, g);
        }

        // Раньше в очереди: меньше оценка, при равной — меньше номер узла (тот же порядок, что у SortedSet<(F, K)>)
        private static bool Before(float f, int node, (float F, int Node, float G) other) => f < other.F || (f == other.F && node < other.Node);

        public (float F, int Node, float G) Peek() => _items[0];

        public (float F, int Node, float G) Pop()
        {
            var top = _items[0];
            var last = _items[--Count];
            var i = 0;
            while (true)
            {
                var child = 2 * i + 1;
                if (child >= Count)
                    break;
                if (child + 1 < Count && Before(_items[child + 1].F, _items[child + 1].Node, _items[child]))
                    child++;
                if (!Before(_items[child].F, _items[child].Node, last))
                    break;
                _items[i] = _items[child];
                i = child;
            }
            if (Count > 0)
                _items[i] = last;
            return top;
        }
    }
}

/// <summary>
/// Память сетки точного пути в этом месте: пробежки между соседними клетками и прыжки (шаг сетки, клетка по миру, пол и сторона; прыжок
/// к цели — и направление) → куда пришли. Они зависят только от места (рельеф, тела, полы), поэтому пересчёт пути раз в полсекунды берёт
/// их отсюда, а не считает заново. Рядом с NPC и агром не запоминаются (NPC ходят, агр — в цене). Больше <see cref="Limit"/> — забывается
/// всё (память процесса 32-битная).
/// </summary>
internal sealed class GroundGridCache
{
    private const int Limit = 400_000;
    // Словари — при первом вопросе: путь по прямой (без сетки) память не трогает
    private Dictionary<(long Place, long Direction), Landing[]>? _jumps;
    private Dictionary<long, Step>? _steps;
    private readonly object _lock = new();

    /// <summary>
    /// Ключ места: шаг сетки (кратный четверти метра), клетка по миру (номер — по шагу) и пол со стороной — одним числом (словарь по
    /// числу быстрее, чем по кортежу: пробежки спрашивают на каждом шаге поиска).
    /// </summary>
    public static long Key(float step, int i, int j, int levelSide)
        => ((long)(int)Math.Round(step * 4) << 56) | ((long)(i & 0xFFFFF) << 36) | ((long)(j & 0xFFFFF) << 16) | (uint)(levelSide & 0xFFFF);

    /// <summary>Куда сел прыжок: клетка по миру и пол; <see cref="None"/> — не сел.</summary>
    public readonly record struct Landing(int I, int J, int Level, float Seconds, float Climb)
    {
        public static readonly Landing None = new(0, 0, -1, 0, 0);
    }

    /// <summary>Пробежка в соседнюю клетку: на какой пол пришли (-1 — не пройти; упёрлись ли в стену), цена и высота ног в конце.</summary>
    public readonly record struct Step(int Level, bool Wall, float Cost, float Height);

    public bool TryGet((long, long) key, out Landing[] landings)
    {
        lock (_lock)
        {
            landings = null!;
            return _jumps is { } jumps && jumps.TryGetValue(key, out landings!);
        }
    }

    public void Add((long, long) key, Landing[] landings)
    {
        lock (_lock)
        {
            var jumps = _jumps ??= [];
            if (jumps.Count >= Limit)
                jumps.Clear();
            jumps[key] = landings;
        }
    }

    public bool TryGet(long key, out Step step)
    {
        lock (_lock)
        {
            step = default;
            return _steps is { } steps && steps.TryGetValue(key, out step);
        }
    }

    public void Add(long key, Step step)
    {
        lock (_lock)
        {
            var steps = _steps ??= [];
            if (steps.Count >= Limit)
                steps.Clear();
            steps[key] = step;
        }
    }
}
