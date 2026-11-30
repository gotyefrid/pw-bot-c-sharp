using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.World;

namespace Notes.Core.Navigation;

/// <summary>Настройки пути по земле.</summary>
public sealed record GroundPathOptions
{
    /// <summary>
    /// Круче — не пройти, градусы. Замер 30.11 (1.3.6): склон 59° по файлу рельефа перс проходит, на 64–67° встаёт;
    /// 55° — с запасом: внутри клетки рельефа крутизна неровная.
    /// </summary>
    public float MaxSlope { get; init; } = 55f;

    /// <summary>Бег по ровному, м/с (окно перса «Скорость»; замер 5,1). Нужен только для секунд в описании пути.</summary>
    public float RunSpeed { get; init; } = 5.1f;

    /// <summary>Перс — столб такого радиуса от земли до роста: на столько держимся от камней, домов и стволов, м.</summary>
    public float BodyRadius { get; init; } = 0.6f;

    /// <summary>Рост: выше этого над землёй тела не мешают (крона, мост над головой), м.</summary>
    public float BodyHeight { get; init; } = 2.2f;

    /// <summary>Больше клеток не перебирать — пути нет.</summary>
    public int MaxExplored { get; init; } = 400_000;

    /// <summary>Агр мобов, который обходить (пусто — не смотрим на мобов). Шар агра проверяется на высоте груди над землёй.</summary>
    public IReadOnlyList<AirDanger> Dangers { get; init; } = [];

    /// <summary>Во сколько раз метр в агре дороже обычного: насквозь — только если обход совсем далёкий (узкий проход).</summary>
    public float DangerCost { get; init; } = 20f;

    /// <summary>Вход в агр ещё одного моба — как столько метров крюка (см. <see cref="AirPathOptions.EntryCost"/>).</summary>
    public float EntryCost { get; init; } = 300f;
}

/// <summary>Путь по земле: точки поворотов (первая — откуда, последняя — куда) или причина, почему пути нет.</summary>
public sealed record GroundPathResult(IReadOnlyList<Position> Points, string? Problem, int Explored)
{
    public bool Found => Problem is null;

    /// <summary>Сколько секунд бежать (с замедлением на склонах).</summary>
    public float Seconds { get; init; }

    /// <summary>Шаг сетки поиска, м; 0 — прямая.</summary>
    public float Cell { get; init; }

    /// <summary>Длина по земле (по горизонтали), м.</summary>
    public float Length => Points.Zip(Points.Skip(1), (a, b) => a.HorizontalDistanceTo(b)).Sum();
}

/// <summary>
/// Путь по земле по рельефу и телам (камни, дома, стволы — <see cref="IAirSpace"/>): самый быстрый, а не самый короткий. Замер
/// 30.11 (1.3.6): на склоне вверх и вниз скорость одна — по горизонтали 5,1·cos²θ, поэтому шаг длиной d с перепадом dh стоит
/// d·(1 + (dh/d)²) «ровных» метров; круче <see cref="GroundPathOptions.MaxSlope"/> — стена на подъёме и поперёк склона, а вниз
/// по ней можно — перс съезжает. Прямая свободна и не медленнее —
/// прямая; иначе A* по сетке (8 соседей; шаг растёт с расстоянием: на километр — 8 м), каждый шаг проверяется по рельефу через метр
/// (стенка уже клетки не пропадёт). Потом срезаются углы, если срез не медленнее.
/// <para>Воду не знает: озеро для него — ровное дно.</para>
/// </summary>
public sealed class GroundPathFinder(IAirSpace space, GroundPathOptions? options = null)
{
    private const float SampleStep = 1f;

    // Спуск — тангенс 20°: круче вниз стена не мешает (съезжаем)
    private const float DownRise = 0.36f;

    public GroundPathOptions Options { get; } = options ?? new GroundPathOptions();

    private float MaxRise => (float)Math.Tan(Options.MaxSlope * Math.PI / 180);

    public GroundPathResult Find(Position from, Position to)
    {
        var flat = from.HorizontalDistanceTo(to);
        if (Segment(from.X, from.Y, to.X, to.Y) is { } direct)
        {
            // Прямая проходима; сетка нужна, только если обход может быть быстрее (прямо через гору) — ищем и сравниваем
            var straight = Result([from, to], direct, 0, 0);
            if (direct <= flat * 1.05f)
                return straight;
            var around = Search(from, to, flat);
            return around.Found && around.Seconds < straight.Seconds ? around : straight;
        }
        return Search(from, to, flat);
    }

    private GroundPathResult Search(Position from, Position to, float flat)
    {
        var grid = new Grid(this, from, to, flat);
        if (grid.Cells > 20_000_000)
            return new GroundPathResult([], $"слишком далеко: {flat:0} м", 0);
        if (grid.Anchor(from, true) is not { } start)
            return new GroundPathResult([], "от начала никуда не выйти (стена или препятствие вплотную)", 0) { Cell = grid.Step };
        if (grid.Anchor(to, false) is not { } goal)
            return new GroundPathResult([], "к цели не подойти (стена или препятствие вокруг)", 0) { Cell = grid.Step };

        var (cells, explored) = grid.Search(start, goal, Options.MaxExplored);
        if (cells is null)
            return new GroundPathResult([], explored >= Options.MaxExplored ? $"пути нет: перебрано {explored} клеток" : "пути нет: всё закрыто", explored)
                { Cell = grid.Step };

        var raw = new List<(float X, float Y)> { (from.X, from.Y) };
        raw.AddRange(cells.Select(grid.Center));
        raw.Add((to.X, to.Y));
        var smooth = Smooth(raw);
        var cost = 0f;
        for (var i = 1; i < smooth.Count; i++)
            cost += Segment(smooth[i - 1].X, smooth[i - 1].Y, smooth[i].X, smooth[i].Y) ?? 0;
        var points = smooth.Select((p, i) => i == 0 ? from : i == smooth.Count - 1 ? to : OnGround(p.X, p.Y, from.Height)).ToList();
        return Result(points, cost, explored, grid.Step);
    }

    private GroundPathResult Result(List<Position> points, float cost, int explored, float cell)
        => new(points, null, explored) { Seconds = cost / Options.RunSpeed, Cell = cell };

    private Position OnGround(float x, float y, float fallback) => new(x, space.Ground(x, y) ?? fallback, y);

    private float? GroundAt(float x, float y) => space.Ground(x, y);

    // Крутизна поверхности (тангенс угла): перепад по x и по y на полметра в обе стороны
    private float Steepness(float x, float y)
    {
        const float h = 0.5f;
        if (space.Ground(x - h, y) is not { } w || space.Ground(x + h, y) is not { } e
            || space.Ground(x, y - h) is not { } s || space.Ground(x, y + h) is not { } n)
            return 0;
        float gx = (e - w) / (2 * h), gy = (n - s) / (2 * h);
        return (float)Math.Sqrt(gx * gx + gy * gy);
    }

    /// <summary>
    /// Цена пробежки по прямой в «ровных» метрах (длина × замедление на склонах); null — не пройти: круче предела или тело на пути.
    /// </summary>
    public float? Segment(float ax, float ay, float bx, float by)
    {
        var length = (float)Math.Sqrt((bx - ax) * (bx - ax) + (by - ay) * (by - ay));
        var steps = Math.Max(1, (int)Math.Ceiling(length / SampleStep));
        var d = length / steps;
        var maxRise = MaxRise;
        var cost = 0f;
        // Начало тела не проверяет: перс бывает прижат к камню — мешает только то, что дальше
        var prev = space.Ground(ax, ay);
        // Чей агр вокруг: вход в агр нового моба — штраф EntryCost
        var inside = Options.Dangers.Count > 0 ? Groups(ax, ay, prev) : NoGroups;
        for (var i = 1; i <= steps; i++)
        {
            var t = (float)i / steps;
            var x = ax + (bx - ax) * t;
            var y = ay + (by - ay) * t;
            var g = space.Ground(x, y);
            if (prev is { } p0 && g is { } g1)
            {
                // Стена — по крутизне самой поверхности, а не подъёму вдоль пути: наискосок по склону 67° игра не пустила
                // (30.11, 1.3.6: вдоль пути было 50°), хотя прямо вверх по 59° шла. Скорость — по подъёму вдоль пути.
                // Вниз (заметно, круче 20°) — можно и по стене: с неё перс съезжает (30.11 спустилась напрямик по 67°), это быстро
                var rise = Math.Abs(g1 - p0) / d;
                var down = p0 - g1 > d * DownRise;
                var steep = rise > maxRise || Steepness(x - (bx - ax) * 0.5f / steps, y - (by - ay) * 0.5f / steps) > maxRise;
                if (steep && !down)
                    return null;
                cost += steep ? d : d * (1 + rise * rise);
            }
            else
            {
                cost += d;
            }
            if (InDanger(x, y, g))
                cost += (Options.DangerCost - 1) * d;
            if (Options.Dangers.Count > 0)
            {
                var now = Groups(x, y, g);
                foreach (var m in now)
                    if (!inside.Contains(m))
                        cost += Options.EntryCost;
                inside = now;
            }
            // Конец (цель у камня, ресурс у стены) — без проверки тел: туда подходит сама игра
            if (i < steps && Blocked(x, y, g))
                return null;
            prev = g;
        }
        return cost;
    }

    private static readonly HashSet<long> NoGroups = [];

    // Чей агр (WID; без него — номер шара) у груди перса в этой точке
    private HashSet<long> Groups(float x, float y, float? ground)
    {
        HashSet<long>? result = null;
        var h = (ground ?? 0) + 1f;
        for (var i = 0; i < Options.Dangers.Count; i++)
        {
            var d = Options.Dangers[i];
            var inside = ground is null ? (x - d.Center.X) * (x - d.Center.X) + (y - d.Center.Y) * (y - d.Center.Y) < d.Radius * d.Radius
                : d.Inside(x, h, y);
            if (inside)
                (result ??= []).Add(d.Mob != 0 ? d.Mob : -1 - i);
        }
        return result ?? NoGroups;
    }

    // Грудь перса (1 м над землёй) в шаре агра
    private bool InDanger(float x, float y, float? ground)
    {
        if (Options.Dangers.Count == 0)
            return false;
        var h = (ground ?? 0) + 1f;
        foreach (var danger in Options.Dangers)
            if (ground is null ? (x - danger.Center.X) * (x - danger.Center.X) + (y - danger.Center.Y) * (y - danger.Center.Y) < danger.Radius * danger.Radius
                : danger.Inside(x, h, y))
                return true;
        return false;
    }

    /// <summary>Сколько метров прямой (по горизонтали) идёт через агр.</summary>
    public float DangerLength(float ax, float ay, float bx, float by)
    {
        if (Options.Dangers.Count == 0)
            return 0;
        var length = (float)Math.Sqrt((bx - ax) * (bx - ax) + (by - ay) * (by - ay));
        var steps = Math.Max(1, (int)Math.Ceiling(length / SampleStep));
        var inside = 0;
        for (var i = 0; i < steps; i++)
        {
            var t = (i + 0.5f) / steps;
            float x = ax + (bx - ax) * t, y = ay + (by - ay) * t;
            if (InDanger(x, y, space.Ground(x, y)))
                inside++;
        }
        return length * inside / steps;
    }

    private bool Blocked(float x, float y, float? ground)
    {
        if (ground is not { } g)
            return false;
        var r = Options.BodyRadius;
        // Столб от колен до роста — тремя шарами
        return space.Blocked(x, g + 0.5f + r, y, r) || space.Blocked(x, g + Options.BodyHeight / 2 + 0.3f, y, r)
               || space.Blocked(x, g + Options.BodyHeight - r, y, r);
    }

    // Самые дальние видимые точки, если срез не медленнее срезаемого куска
    private List<(float X, float Y)> Smooth(List<(float X, float Y)> raw)
    {
        var result = new List<(float X, float Y)> { raw[0] };
        var i = 0;
        while (i < raw.Count - 1)
        {
            var next = i + 1;
            for (var j = raw.Count - 1; j > i + 1; j--)
            {
                if (Segment(raw[i].X, raw[i].Y, raw[j].X, raw[j].Y) is not { } cut)
                    continue;
                var along = 0f;
                var ok = true;
                for (var k = i; k < j && ok; k++)
                {
                    if (Segment(raw[k].X, raw[k].Y, raw[k + 1].X, raw[k + 1].Y) is { } c)
                        along += c;
                    else
                        ok = false;
                }
                if (!ok || cut <= along + 0.5f)
                {
                    next = j;
                    break;
                }
            }
            result.Add(raw[next]);
            i = next;
        }
        return result;
    }

    private sealed class Grid
    {
        private readonly GroundPathFinder _finder;
        private readonly float _minX, _minY;
        private readonly int _nx, _ny;
        private readonly sbyte[] _free;

        public Grid(GroundPathFinder finder, Position from, Position to, float flat)
        {
            _finder = finder;
            Step = Math.Max(1f, Math.Min(8f, flat / 120));
            var margin = Math.Max(60, Math.Min(400, flat * 0.5f));
            _minX = Math.Min(from.X, to.X) - margin;
            _minY = Math.Min(from.Y, to.Y) - margin;
            _nx = (int)Math.Ceiling((Math.Max(from.X, to.X) + margin - _minX) / Step) + 1;
            _ny = (int)Math.Ceiling((Math.Max(from.Y, to.Y) + margin - _minY) / Step) + 1;
            Cells = (long)_nx * _ny;
            _free = Cells <= 20_000_000 ? new sbyte[Cells] : [];
        }

        public float Step { get; }
        public long Cells { get; }

        public (float X, float Y) Center(int k) => (_minX + k / _ny * Step, _minY + k % _ny * Step);

        private bool Free(int k)
        {
            if (_free[k] != 0)
                return _free[k] > 0;
            var (x, y) = Center(k);
            var ok = !_finder.Blocked(x, y, _finder.GroundAt(x, y));
            _free[k] = (sbyte)(ok ? 1 : -1);
            return ok;
        }

        /// <summary>Ближайшая свободная клетка, до которой от точки дойти по прямой.</summary>
        public int? Anchor(Position p, bool isStart)
        {
            var ci = (int)Math.Round((p.X - _minX) / Step);
            var cj = (int)Math.Round((p.Y - _minY) / Step);
            int? best = null;
            var bestCost = float.MaxValue;
            for (var r = 0; r <= 3 && best is null; r++)
                for (var i = ci - r; i <= ci + r; i++)
                    for (var j = cj - r; j <= cj + r; j++)
                    {
                        if (i < 0 || j < 0 || i >= _nx || j >= _ny)
                            continue;
                        var k = i * _ny + j;
                        if (!Free(k))
                            continue;
                        var (x, y) = Center(k);
                        // От начала — от точки к клетке, к цели — от клетки к точке: вниз по стене можно, вверх нет
                        if ((isStart ? _finder.Segment(p.X, p.Y, x, y) : _finder.Segment(x, y, p.X, p.Y)) is { } c && c < bestCost)
                        {
                            best = k;
                            bestCost = c;
                        }
                    }
            return best;
        }

        public (List<int>? Path, int Explored) Search(int start, int goal, int maxExplored)
        {
            var target = Center(goal);
            var g = new Dictionary<int, float> { [start] = 0 };
            var parent = new Dictionary<int, int>();
            var closed = new HashSet<int>();
            var open = new SortedSet<(float F, int K)>();
            open.Add((H(Center(start)), start));
            var explored = 0;
            while (open.Count > 0)
            {
                var (_, k) = open.Min;
                open.Remove(open.Min);
                if (!closed.Add(k))
                    continue;
                if (k == goal)
                {
                    var path = new List<int> { k };
                    while (parent.TryGetValue(k, out var p))
                        path.Add(k = p);
                    path.Reverse();
                    return (path, explored);
                }
                if (++explored >= maxExplored)
                    return (null, explored);

                int i = k / _ny, j = k % _ny;
                var here = Center(k);
                for (var di = -1; di <= 1; di++)
                    for (var dj = -1; dj <= 1; dj++)
                    {
                        if (di == 0 && dj == 0)
                            continue;
                        int ni = i + di, nj = j + dj;
                        if (ni < 0 || nj < 0 || ni >= _nx || nj >= _ny)
                            continue;
                        var n = ni * _ny + nj;
                        if (closed.Contains(n) || !Free(n))
                            continue;
                        if (di != 0 && dj != 0 && (!Free(i * _ny + nj) || !Free(ni * _ny + j)))
                            continue;
                        var there = Center(n);
                        if (_finder.Segment(here.X, here.Y, there.X, there.Y) is not { } cost)
                            continue;
                        var total = g[k] + cost;
                        if (g.TryGetValue(n, out var old))
                        {
                            if (old <= total)
                                continue;
                            open.Remove((old + H(there), n));
                        }
                        g[n] = total;
                        parent[n] = k;
                        open.Add((total + H(there), n));
                    }
            }
            return (null, explored);

            float H((float X, float Y) p) => (float)Math.Sqrt((p.X - target.X) * (p.X - target.X) + (p.Y - target.Y) * (p.Y - target.Y));
        }
    }
}
