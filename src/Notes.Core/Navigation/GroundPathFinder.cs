using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.World;

namespace Notes.Core.Navigation;

/// <summary>Настройки пути по земле.</summary>
public sealed record GroundPathOptions
{
    /// <summary>Круче — не пройти, градусы (рельеф; у верха моделей — свой предел в полу). По умолчанию — <see cref="FloorRules.MaxSlope"/>.</summary>
    public float MaxSlope { get; init; } = FloorRules.MaxSlope;

    /// <summary>Бег по ровному, м/с (окно перса «Скорость»; замер 5,1). Нужен только для секунд в описании пути.</summary>
    public float RunSpeed { get; init; } = 5.1f;

    /// <summary>Перс — столб такого радиуса от земли до роста: на столько держимся от камней, домов и стволов, м.</summary>
    public float BodyRadius { get; init; } = 0.6f;

    /// <summary>Рост: выше этого над ногами тела не мешают (крона, мост над головой), м. По умолчанию — <see cref="FloorRules.BodyHeight"/>.</summary>
    public float BodyHeight { get; init; } = FloorRules.BodyHeight;

    /// <summary>Больше клеток не перебирать — пути нет.</summary>
    public int MaxExplored { get; init; } = 400_000;

    /// <summary>
    /// Дольше не искать — пути нет (прямая проходима — идём по ней). Поиск идёт и в ходе мозга: 03.12 ресурс за волком (перс и ресурс
    /// в его агре) — вся сетка дорогая, перебор с прыжками на каждой клетке шёл 74 с, бот стоял, пока волк его бил. Обычный поиск —
    /// до 2 с.
    /// </summary>
    public TimeSpan TimeLimit { get; init; } = TimeSpan.FromSeconds(2.5);

    /// <summary>Агр мобов, который обходить (пусто — не смотрим на мобов). Шар агра проверяется на высоте груди над землёй.</summary>
    public IReadOnlyList<AirDanger> Dangers { get; init; } = [];

    /// <summary>Во сколько раз метр в агре дороже обычного: насквозь — только если обход совсем далёкий (узкий проход).</summary>
    public float DangerCost { get; init; } = 20f;

    /// <summary>Вход в агр ещё одного моба — как столько метров крюка (см. <see cref="AirPathOptions.EntryCost"/>).</summary>
    public float EntryCost { get; init; } = 300f;

    /// <summary>
    /// Можно запрыгивать на уступы, которые не взбежать (<see cref="JumpArc"/>): сервер умеет прыжок и бот видит в памяти, прыгнул ли
    /// перс. false — только бег.
    /// </summary>
    public bool Jumps { get; init; }

    /// <summary>Прыжок дороже своего времени на столько секунд: не долетел, сполз — путь заново.</summary>
    public float JumpPenalty { get; init; } = 0.3f;

    /// <summary>
    /// Прыжок там, где можно и взбежать (крутой склон, не стена и не камень), дороже ещё на столько секунд: на длинной горе иначе
    /// перс скачет как кролик (01.12: 16 прыжков на 240 м). С 0,4 — 7 прыжков, только где выигрыш заметный.
    /// </summary>
    public float SlopeJumpPenalty { get; init; } = 0.4f;

    /// <summary>
    /// Двойной дороже ещё на столько секунд: хватает одинарного — он (второе нажатие — лишний риск, в воздухе перс хуже управляется);
    /// двойной — только куда одинарный не достаёт.
    /// </summary>
    public float DoubleJumpPenalty { get; init; } = 0.5f;
}

/// <summary>Какой прыжок: одинарный, двойной высокий (второй на подъёме) или двойной дальний (второй перед землёй).</summary>
public enum JumpKind
{
    Single,

    /// <summary>Второй — на подъёме первого (скорость вверх <see cref="JumpArc.SecondAt"/>): выше всего, на уступ.</summary>
    Double,

    /// <summary>Второй — уже на спуске, перед землёй (скорость <see cref="JumpArc.LongAt"/>): дольше в воздухе, дальше — вниз по склону.</summary>
    Long,
}

/// <summary>
/// Дуга прыжка по замеру 01.12 (Comeback 1.3.6, Probe go --jump): скорость вверх в начале <see cref="Speed"/>, падает на
/// <see cref="Gravity"/> в секунду; вперёд — бег (<see cref="Forward"/>). Двойной: второй прыжок, когда скорость вверх упала до
/// <see cref="SecondAt"/> (раньше вершины — высота набирается до стены; на вершине у склона второй не берётся), скорость снова
/// <see cref="Speed"/>. Так перс с места взял уступ +11,6 м за 15,8 м (вершина +9,5 м).
/// </summary>
public static class JumpArc
{
    public const float Speed = 10f;
    public const float Gravity = 10f;
    public const float Forward = 5.1f;
    public const float SecondAt = 4f;

    /// <summary>Дальний двойной: второй, когда скорость вниз дошла до 8 м/с (через 1,8 с; на ровном земля через 2 с).</summary>
    public const float LongAt = -8f;

    /// <summary>Скорость вверх, при которой жать второй прыжок; null — одинарный.</summary>
    public static float? SecondSpeed(JumpKind kind) => kind switch
    {
        JumpKind.Double => SecondAt,
        JumpKind.Long => LongAt,
        _ => null,
    };

    /// <summary>Через сколько секунд после первого прыжка жать второй.</summary>
    public const float SecondTime = (Speed - SecondAt) / Gravity;

    /// <summary>Высота над точкой прыжка через <paramref name="t"/> с.</summary>
    public static float Height(float t, JumpKind kind)
    {
        if (SecondSpeed(kind) is not { } at)
            return Speed * t - Gravity * t * t / 2;
        var second = (Speed - at) / Gravity;
        if (t <= second)
            return Speed * t - Gravity * t * t / 2;
        var h0 = Speed * second - Gravity * second * second / 2;
        var u = t - second;
        return h0 + Speed * u - Gravity * u * u / 2;
    }
}

/// <summary>Прыжок в пути: откуда, куда сели, двойной ли, сколько секунд в воздухе.</summary>
public readonly record struct JumpLanding(float X, float Y, float Height, JumpKind Kind, float Seconds);

/// <summary>Пробежка или прыжок по земле: цена в «ровных» метрах и высота ног в конце (на каком полу оказались).</summary>
public readonly record struct GroundRun(float Cost, float Height);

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

    /// <summary>Прыжки: номер точки, откуда прыгать к следующей, → двойной ли. Пусто — только бег.</summary>
    public IReadOnlyDictionary<int, JumpKind> Jumps { get; init; } = NoJumps;

    public static readonly IReadOnlyDictionary<int, JumpKind> NoJumps = new Dictionary<int, JumpKind>();
}

/// <summary>
/// Путь по земле по рельефу и телам (камни, дома, стволы — <see cref="IAirSpace"/>): самый быстрый, а не самый короткий. Замер
/// 30.11 (1.3.6): на склоне вверх и вниз скорость одна — по горизонтали 5,1·cos²θ, поэтому шаг длиной d с перепадом dh стоит
/// d·(1 + (dh/d)²) «ровных» метров; круче <see cref="GroundPathOptions.MaxSlope"/> — стена на подъёме и поперёк склона, а вниз
/// по ней можно — перс съезжает. Прямая свободна и не медленнее —
/// прямая; иначе A* по сетке (8 соседей; шаг растёт с расстоянием: на километр — 8 м), каждый шаг проверяется по рельефу через метр
/// (стенка уже клетки не пропадёт). Потом срезаются углы, если срез не медленнее.
/// <para>Вода (<see cref="IWaterSpace"/>) — ровное место на уровне её поверхности, как суша: по мелкой перс идёт, по глубокой плывёт,
/// на берег выходит сам. Дна под водой не видим — иначе берег из-под воды выглядит уступом, и путь ждёт прыжка (03.12: перс час
/// прыгал на месте по колено в пруду). Из воды не прыгаем: по ровному прыжок не нужен.</para>
/// <para>Модели (<see cref="IFloorSpace"/>) — не только тела, но и пол: прямая идёт по опоре перса (плитка, пандус, плита, мост),
/// прыжок напрямик садится на верх модели. Сетка поиска пока по рельефу: клетка — на рельефе (или плитке над ним), прыжки сетки — с
/// рельефа на рельеф.</para>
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
        if (Segment(from.X, from.Y, from.Height, to.X, to.Y)?.Cost is { } direct)
        {
            // Прямая проходима; сетка нужна, только если обход может быть быстрее (прямо через гору) — ищем и сравниваем
            var straight = Result([from, to], direct, 0, 0);
            if (direct <= flat * 1.05f)
                return straight;
            var around = Search(from, to, flat);
            return around.Found && around.Seconds < straight.Seconds ? around : straight;
        }
        var search = Search(from, to, flat);
        // Напрямик прыжком к цели (уступ перед ней): сели — дальше бегом по прямой; быстрее обхода — он
        if (DirectJump(from, to) is { } leap && (!search.Found || leap.Seconds < search.Seconds))
            return leap;
        return search;
    }

    // Прыжок с места в сторону цели, после приземления — бег по прямой до неё
    private GroundPathResult? DirectJump(Position from, Position to)
    {
        if (!Options.Jumps)
            return null;
        GroundPathResult? best = null;
        foreach (var twice in Twice)
        {
            if (Jump(from.X, from.Y, from.Height, to.X - from.X, to.Y - from.Y, twice, to.HorizontalDistanceTo(from)) is not { } land)
                continue;
            var landing = new Position(land.X, land.Height, land.Y);
            var rest = landing.HorizontalDistanceTo(to) < 0.5f ? 0 : Segment(land.X, land.Y, land.Height, to.X, to.Y)?.Cost;
            if (rest is not { } run)
                continue;
            var points = new List<Position> { from };
            if (run > 0)
                points.Add(landing);
            points.Add(to);
            var result = Result(points, (land.Seconds + Penalty(twice)) * Options.RunSpeed + run, 0, 0)
                with { Jumps = new Dictionary<int, JumpKind> { [0] = twice } };
            if (best is null || result.Seconds < best.Seconds)
                best = result;
        }
        return best;
    }

    private static readonly JumpKind[] Twice = [JumpKind.Single, JumpKind.Double, JumpKind.Long];

    /// <summary>Шаг дуги прыжка при проверке, с.</summary>
    private const float JumpDt = 0.05f;

    /// <summary>Дольше в воздухе не считаем (двойной с вершины +9 м на ровное — ~3,4 с).</summary>
    private const float JumpMaxTime = 4f;

    /// <summary>
    /// Прыжок с земли (ax; ay) на землю в сторону (dx; dy): дуга <see cref="JumpArc"/>, бег вперёд не дальше <paramref name="reach"/> м
    /// (дальше — стоим в воздухе над этой точкой, как в игре: бег до точки и стоп). Где сели: дуга опустилась до рельефа (воды); там не
    /// круче предела и свободно, по пути ноги над землёй и голова не в теле. Null — не сесть (врезались, круто, тело). Нужен ли прыжок
    /// (на уступ, через камень) — решает цена: бегом по ровному быстрее. Модели здесь — только тела (так прыжки ищет сетка поиска);
    /// сесть на модель — <see cref="Jump(float, float, float, float, float, JumpKind, float)"/>.
    /// </summary>
    public JumpLanding? Jump(float ax, float ay, float dx, float dy, JumpKind twice, float reach = float.MaxValue)
        => Jump(ax, ay, dx, dy, twice, reach, out _);

    /// <summary><see cref="Jump(float, float, float, float, JumpKind, float)"/> с причиной, почему не сесть (для Probe).</summary>
    public JumpLanding? Jump(float ax, float ay, float dx, float dy, JumpKind twice, float reach, out string? why)
        => Leap(ax, ay, OnBase(ax, ay), dx, dy, twice, reach, false, out why);

    /// <summary>
    /// <see cref="Jump(float, float, float, float, JumpKind, float)"/> с пола, на котором стоит перс с ногами на высоте
    /// <paramref name="ha"/> (с плиты — с плиты, см. <see cref="Stand"/>), и на пол: ноги дошли до верха модели в круге тела
    /// (<see cref="IFloorSpace.Support"/>) — сели на неё (на плиту 1,4 м с разбега — да, замер 06.12).
    /// </summary>
    public JumpLanding? Jump(float ax, float ay, float ha, float dx, float dy, JumpKind twice, float reach = float.MaxValue)
        => Jump(ax, ay, ha, dx, dy, twice, reach, out _);

    /// <summary><see cref="Jump(float, float, float, float, float, JumpKind, float)"/> с причиной, почему не сесть (для Probe).</summary>
    public JumpLanding? Jump(float ax, float ay, float ha, float dx, float dy, JumpKind twice, float reach, out string? why)
        => Leap(ax, ay, Stand(ax, ay, ha), dx, dy, twice, reach, true, out why);

    // onModels — садиться и на верх моделей; нет — только на рельеф (воду)
    private JumpLanding? Leap(float ax, float ay, Foot? from, float dx, float dy, JumpKind twice, float reach, bool onModels, out string? why)
    {
        why = null;
        if (from is not { } foot)
        {
            why = "земли под стартом нет";
            return null;
        }
        if (!foot.OnModel && InWater(ax, ay))
        {
            why = "старт в воде — из воды не прыгаем";
            return null;
        }
        var start = foot.Height;
        var length = (float)Math.Sqrt(dx * dx + dy * dy);
        if (length < 0.01f)
            return null;
        dx /= length;
        dy /= length;
        var maxRise = MaxRise;
        var floors = onModels ? space as IFloorSpace : null;
        var before = start;
        for (var t = JumpDt; t <= JumpMaxTime; t += JumpDt)
        {
            var run = Math.Min(reach, JumpArc.Forward * t);
            float x = ax + dx * run, y = ay + dy * run;
            var h = start + JumpArc.Height(t, twice);
            if (Ground(x, y) is not { } g)
            {
                why = "земли нет";
                return null;
            }
            // Пол, до которого дошли ноги: верх модели в круге тела, который был под ногами на прошлом шаге дуги, а теперь не ниже
            // их (между шагами ноги падают до метра), или рельеф (вода)
            float? top = null;
            var onModel = false;
            var above = Math.Max(h, before);
            if (floors is not null && floors.ModelsNear(x, y, FloorRules.FootRadius, h - 0.1f, above + 0.1f)
                && floors.Support(x, y, above - FloorRules.StepHeight) is { } floor && floor.Height >= h)
                (top, onModel) = (floor.Height, floor.Kind == FloorKind.Model);
            if (top is null && h <= g)
                top = g;
            before = h;
            if (top is not { } land)
            {
                if (Blocked(x, y, h))
                {
                    why = $"тело на дуге через {run:0.0} м, на {h - start:+0.0;-0.0} м";
                    return null;
                }
                continue;
            }
            // Ноги дошли до пола: на подъёме дуги — врезались в склон; на спуске — сели
            var up = JumpArc.Height(t, twice) > JumpArc.Height(t - JumpDt, twice);
            // Круче предела сесть можно, если склон дальше по ходу идёт вниз — съедем (как бегом вниз по стене); вверх — стена.
            // Верх модели круче предела полом не бывает
            var steepUp = !onModel && Steepness(x, y) > maxRise && !(Ground(x + dx, y + dy) is { } ahead && ahead < g - 0.3f);
            if (up || steepUp || Blocked(x, y, land))
            {
                why = up ? $"врезался в склон через {run:0.0} м" : steepUp ? $"сел на круче предела через {run:0.0} м" : $"у места приземления тело ({run:0.0} м)";
                return null;
            }
            return new JumpLanding(x, y, land, twice, t);
        }
        why = "дольше 4 с в воздухе";
        return null;
    }

    /// <summary>
    /// Прыжок с земли a на землю в сторону b годится (<see cref="Jump(float, float, float, float, JumpKind, float)"/>): садимся рядом
    /// с b (ближе <paramref name="near"/> м, по горизонтали). Цена — в «ровных» метрах (время в воздухе и штраф); null — не годится.
    /// </summary>
    /// <param name="extra">Надбавка к цене, с (прыжок на склоне — <see cref="GroundPathOptions.SlopeJumpPenalty"/>).</param>
    public float? JumpTo(float ax, float ay, float bx, float by, JumpKind twice, float near = 2f, float extra = 0)
        => Hop(ax, ay, OnBase(ax, ay), bx, by, twice, near, extra, false)?.Cost;

    /// <summary>
    /// <see cref="JumpTo(float, float, float, float, JumpKind, float, float)"/> с пола, на котором стоит перс с ногами на высоте
    /// <paramref name="ha"/>, и на пол (<see cref="Jump(float, float, float, float, float, JumpKind, float)"/>): цена и высота, на которую сели.
    /// </summary>
    public GroundRun? JumpTo(float ax, float ay, float ha, float bx, float by, JumpKind twice, float near = 2f, float extra = 0)
        => Hop(ax, ay, Stand(ax, ay, ha), bx, by, twice, near, extra, true);

    private GroundRun? Hop(float ax, float ay, Foot? from, float bx, float by, JumpKind twice, float near, float extra, bool onModels)
    {
        var reach = (float)Math.Sqrt((bx - ax) * (bx - ax) + (by - ay) * (by - ay));
        if (Leap(ax, ay, from, bx - ax, by - ay, twice, reach, onModels, out _) is not { } land)
            return null;
        var miss = (float)Math.Sqrt((land.X - bx) * (land.X - bx) + (land.Y - by) * (land.Y - by));
        return miss <= near ? new GroundRun((land.Seconds + Penalty(twice) + extra) * Options.RunSpeed, land.Height) : null;
    }

    // Высокий двойной дороже (хватает одинарного — он); дальний — чуть-чуть (по ровному при равенстве — одинарный), он для пролёта вниз
    private float Penalty(JumpKind kind) => Options.JumpPenalty + kind switch { JumpKind.Double => Options.DoubleJumpPenalty, JumpKind.Long => 0.1f, _ => 0 };

    private GroundPathResult Search(Position from, Position to, float flat)
    {
        var grid = new Grid(this, from, to, flat);
        if (grid.Cells > 20_000_000)
            return new GroundPathResult([], $"слишком далеко: {flat:0} м", 0);
        if (grid.Anchor(from, true) is not { } start)
            return new GroundPathResult([], "от начала никуда не выйти (стена или препятствие вплотную)", 0) { Cell = grid.Step };
        if (grid.Anchor(to, false) is not { } goal)
            return new GroundPathResult([], "к цели не подойти (стена или препятствие вокруг)", 0) { Cell = grid.Step };

        var (cells, explored, outOfTime) = grid.Search(start, goal, Options.MaxExplored, Options.TimeLimit);
        if (cells is null)
            return new GroundPathResult([], outOfTime ? $"путь не посчитался за {Options.TimeLimit.TotalSeconds:0.#} с (перебрано {explored} клеток)"
                    : explored >= Options.MaxExplored ? $"пути нет: перебрано {explored} клеток" : "пути нет: всё закрыто", explored)
                { Cell = grid.Step };

        var flatRaw = new List<(float X, float Y)> { (from.X, from.Y) };
        flatRaw.AddRange(cells.Select(grid.Center));
        flatRaw.Add((to.X, to.Y));
        // Прыжки сетки (клетка → клетка): срезаем углы только между ними, сам прыжок — как есть
        var leaps = new Dictionary<int, JumpKind>();
        for (var i = 0; i + 1 < cells.Count; i++)
            if (grid.Leap(cells[i], cells[i + 1]) is { } twice)
                leaps[i + 1] = twice;
        // Высота ног в точках сетки — по цепочке отрезков от начала (у прыжка сетки — где сели на рельеф): от неё срез углов
        var raw = new List<(float X, float Y, float H)> { (from.X, from.Y, from.Height) };
        for (var i = 1; i < flatRaw.Count; i++)
        {
            var (a, b) = (raw[i - 1], flatRaw[i]);
            var run = leaps.TryGetValue(i - 1, out var twice)
                ? Hop(a.X, a.Y, OnBase(a.X, a.Y), b.X, b.Y, twice, Grid.LeapNear(grid.Step), 0, false)
                : Segment(a.X, a.Y, a.H, b.X, b.Y);
            raw.Add((b.X, b.Y, Landed(b.X, b.Y, run) ?? Ground(b.X, b.Y) ?? a.H));
        }
        var smooth = new List<(float X, float Y, float H)>();
        var jumps = new Dictionary<int, JumpKind>();
        var piece = 0;
        foreach (var at in leaps.Keys.OrderBy(k => k).Concat([raw.Count - 1]))
        {
            var part = Smooth(raw.GetRange(piece, at - piece + 1));
            if (smooth.Count > 0)
                part.RemoveAt(0);
            smooth.AddRange(part);
            if (leaps.TryGetValue(at, out var twice))
                jumps[smooth.Count - 1] = twice;
            piece = at;
            if (at < raw.Count - 1 && leaps.ContainsKey(at))
            {
                // Прыжок: из at в at + 1 — отдельный отрезок
                smooth.Add(raw[at + 1]);
                piece = at + 1;
            }
        }
        // Цена и высоты точек — по цепочке отрезков готового пути
        var cost = 0f;
        var points = new List<Position> { from };
        var h = from.Height;
        for (var i = 1; i < smooth.Count; i++)
        {
            var (a, b) = (smooth[i - 1], smooth[i]);
            // Прыжки сетки — с рельефа на рельеф, как их нашла сетка (сетка по этажам — потом)
            var run = jumps.TryGetValue(i - 1, out var twice)
                ? Hop(a.X, a.Y, OnBase(a.X, a.Y), b.X, b.Y, twice, Grid.LeapNear(grid.Step), 0, false)
                : Segment(a.X, a.Y, h, b.X, b.Y);
            cost += run?.Cost ?? 0;
            h = Landed(b.X, b.Y, run) ?? b.H;
            points.Add(i == smooth.Count - 1 ? to : new Position(b.X, Ground(b.X, b.Y) is null ? from.Height : h, b.Y));
        }
        return Result(points, cost, explored, grid.Step) with { Jumps = jumps };
    }

    // Высота ног в конце отрезка или прыжка в точке (x; y): после прыжка сели рядом с ней — пол в самой точке около высоты посадки
    private float? Landed(float x, float y, GroundRun? run) => run is { } r ? Stand(x, y, r.Height)?.Height ?? r.Height : null;

    private GroundPathResult Result(List<Position> points, float cost, int explored, float cell)
        => new(points, null, explored) { Seconds = cost / Options.RunSpeed, Cell = cell };

    private float? GroundAt(float x, float y) => Ground(x, y);

    // Где ступает перс: земля, а в воде — её поверхность (см. описание класса)
    private float? Ground(float x, float y)
    {
        if (space.Ground(x, y) is not { } g)
            return null;
        return space is IWaterSpace water && water.WaterSurface(x, y) is { } surface && surface > g ? surface : g;
    }

    private bool InWater(float x, float y)
        => space is IWaterSpace water && space.Ground(x, y) is { } g && water.WaterSurface(x, y) > g;

    // Крутизна поверхности (тангенс угла): перепад по x и по y на полметра в обе стороны
    private float Steepness(float x, float y)
    {
        const float h = 0.5f;
        if (Ground(x - h, y) is not { } w || Ground(x + h, y) is not { } e
            || Ground(x, y - h) is not { } s || Ground(x, y + h) is not { } n)
            return 0;
        float gx = (e - w) / (2 * h), gy = (n - s) / (2 * h);
        return (float)Math.Sqrt(gx * gx + gy * gy);
    }

    /// <summary>
    /// Цена пробежки по прямой с земли (рельеф, в воде — её поверхность; на плитке над ним — с плитки) в «ровных» метрах (длина ×
    /// замедление на склонах); null — не пройти: круче предела или тело на пути. По пути перс ступает и на модели (см.
    /// <see cref="Segment(float, float, float, float, float)"/>).
    /// </summary>
    public float? Segment(float ax, float ay, float bx, float by) => Walk(ax, ay, Ground(ax, ay) is { } g ? Stand(ax, ay, g) : null, bx, by)?.Cost;

    /// <summary>
    /// Пробежка по прямой по полу: перс начинает на полу под ногами (высота <paramref name="ha"/>, см. <see cref="Stand"/>) и на каждом
    /// шаге встаёт на опору (<see cref="IFloorSpace.Support"/>) от прежней высоты. Вверх — уступ до <see cref="FloorRules.StepHeight"/>
    /// или склон и пандус не круче предела; вниз — на любой пол ниже (сходит, съезжает); опоры нет — стена. Так прямая идёт по тому
    /// полу, с которого начали: по мосту — по мосту, под ним — под ним. Цена — как у рельефа (по высотам опоры) и высота ног в конце;
    /// null — не пройти.
    /// <para>Где у моделей пола нет (<see cref="IFloorSpace.ModelsNear"/>), шаг — метр по рельефу, как без моделей; у моделей — по
    /// <see cref="FloorSampleStep"/>: пандус 50° за метр поднимается выше уступа.</para>
    /// </summary>
    public GroundRun? Segment(float ax, float ay, float ha, float bx, float by) => Walk(ax, ay, Stand(ax, ay, ha), bx, by);

    private GroundRun? Walk(float ax, float ay, Foot? start, float bx, float by)
    {
        var length = (float)Math.Sqrt((bx - ax) * (bx - ax) + (by - ay) * (by - ay));
        var steps = Math.Max(1, (int)Math.Ceiling(length / SampleStep));
        var d = length / steps;
        var maxRise = MaxRise;
        var floors = space as IFloorSpace;
        var cost = 0f;
        // Начало тела не проверяет: перс бывает прижат к камню — мешает только то, что дальше
        var foot = start;
        var height = start?.Height ?? 0;
        // Чей агр вокруг: вход в агр нового моба — штраф EntryCost
        var inside = Options.Dangers.Count > 0 ? Groups(ax, ay, foot?.Height) : NoGroups;
        float px = ax, py = ay;
        for (var i = 1; i <= steps; i++)
        {
            var t = (float)i / steps;
            var x = ax + (bx - ax) * t;
            var y = ay + (by - ay) * t;
            // Рядом модели (или стоим на модели) — шаг мельче, по опоре; пола-модели так и не встретили — шаг по рельефу, как без них
            var onFloors = foot is { } f && floors is not null
                           && (f.OnModel || floors.ModelsNear((px + x) / 2, (py + y) / 2, FloorRules.FootRadius + d / 2,
                               f.Height - ModelsBelow, f.Height + FloorRules.StepHeight + maxRise * d + ModelsAbove))
                ? FloorWalk(px, py, x, y, d, i == steps, ref foot, ref cost, ref inside)
                : null;
            if (onFloors is { } walked)
            {
                if (!walked)
                    return null;
            }
            else
            {
                var g = Ground(x, y);
                if (foot?.Height is { } p0 && g is { } g1)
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
                cost += Danger(x, y, g, d, ref inside);
                // Конец (цель у камня, ресурс у стены) — без проверки тел: туда подходит сама игра
                if (i < steps && Blocked(x, y, g))
                    return null;
                foot = g is { } stand ? new Foot(stand, false) : null;
            }
            height = foot?.Height ?? height;
            (px, py) = (x, y);
        }
        return new GroundRun(cost, height);
    }

    /// <summary>Шаг проверки прямой у моделей, м: пандус 55° за шаг поднимается на 0,36 м — ниже уступа <see cref="FloorRules.StepHeight"/>.</summary>
    private const float FloorSampleStep = 0.25f;

    // Модели «рядом» по высоте: верх тела не ниже ног на столько (ниже — под землёй) и низ верха не выше подъёма за шаг на столько
    // (запас на неточность низа верха по сетке точек), м
    private const float ModelsBelow = 3f;
    private const float ModelsAbove = 1f;

    // Опоры на мелких шагах (без тел и цены): чтобы не заводить список на каждый шаг
    private readonly float[] _heights = new float[8];
    private readonly bool[] _flat = new bool[8];

    /// <summary>
    /// Метр прямой (px; py) → (x; y) мелкими шагами по опоре от ног <paramref name="foot"/>. Null — пол-модель не встретился, а начали
    /// не на модели: шаг решает рельеф по-старому (без моделей путь за городом не меняется). True — прошли: где встали — в
    /// <paramref name="foot"/>, цена и агр — в <paramref name="cost"/>; false — стена или тело.
    /// </summary>
    private bool? FloorWalk(float px, float py, float x, float y, float d, bool end, ref Foot? foot, ref float cost, ref HashSet<long> inside)
    {
        var from = foot!.Value;
        var maxRise = MaxRise;
        var n = Math.Max(1, (int)Math.Ceiling(d / FloorSampleStep - 1e-3f));
        var e = d / n;
        var h = from.Height;
        var onModel = from.OnModel;
        var used = onModel;
        _heights[0] = h;
        for (var k = 1; k <= n; k++)
        {
            float qx = px + (x - px) * k / n, qy = py + (y - py) * k / n;
            Floor floor;
            if (space.SupportAt(qx, qy, h) is { } support)
                floor = support;
            else if (end && k == n && Ground(qx, qy) is { } g)
                floor = new Floor(g, FloorKind.Ground, 0, float.PositiveInfinity); // конец — как у рельефа, туда подходит игра
            else
                return used ? false : null;
            var model = floor.Kind == FloorKind.Model;
            var rise = Math.Abs(floor.Height - h) / e;
            var steep = rise > maxRise;
            if (!model)
            {
                // Рельеф и вода — как в шаге по рельефу: стена по крутизне поверхности; по рельефу от рельефа — и по подъёму
                var down = h - floor.Height > e * DownRise;
                var face = Steepness(px + (x - px) * (k - 0.5f) / n, py + (y - py) * (k - 0.5f) / n) > maxRise;
                if ((face || (steep && !onModel)) && !down)
                    return used ? false : null;
                steep |= face;
            }
            // Уступ на модель и спуск с её края — отвесно, цена — длина шага (как съехать по стене)
            _flat[k] = steep;
            _heights[k] = h = floor.Height;
            onModel = model;
            used |= model;
        }
        if (!used)
            return null;

        for (var k = 1; k <= n; k++)
        {
            float qx = px + (x - px) * k / n, qy = py + (y - py) * k / n;
            var rise = (_heights[k] - _heights[k - 1]) / e;
            cost += _flat[k] ? e : e * (1 + rise * rise);
            cost += Danger(qx, qy, _heights[k], e, ref inside);
            // Тела — в конце метра, как у рельефа (шар 0,6 м щелей не оставит); конец прямой — без проверки. Сошли вниз — тело от
            // прежней высоты: шар шире круга опоры и у края уступа задевает его самого (сошли с бока пандуса — упёрлись бы)
            if (k == n && !end && Blocked(qx, qy, Math.Max(_heights[k], _heights[k - 1])))
                return false;
        }
        foot = new Foot(h, onModel);
        return true;
    }

    // Агр в точке шага длиной d: метры в агре дороже, вход в агр нового моба — штраф
    private float Danger(float x, float y, float? h, float d, ref HashSet<long> inside)
    {
        if (Options.Dangers.Count == 0)
            return 0;
        var cost = InDanger(x, y, h) ? (Options.DangerCost - 1) * d : 0;
        var now = Groups(x, y, h);
        foreach (var m in now)
            if (!inside.Contains(m))
                cost += Options.EntryCost;
        inside = now;
        return cost;
    }

    /// <summary>
    /// Где стоит перс с центром в (x; y) и ногами около <paramref name="h"/>: пол не выше h + 0,3 м (высота из памяти чуть врёт) —
    /// <see cref="IFloorSpace.Support"/>; такого нет — рельеф (в воде — её поверхность), как без высоты.
    /// </summary>
    private Foot? Stand(float x, float y, float h)
    {
        // Моделей рядом нет — опора та же, что рельеф (если он не выше ног): без перебора круга
        if (space is IFloorSpace floors && !floors.ModelsNear(x, y, FloorRules.FootRadius, h - ModelsBelow, h + StandAbove + ModelsAbove))
            return OnBase(x, y);
        return space.SupportAt(x, y, h - (FloorRules.StepHeight - StandAbove)) is { } floor ? new Foot(floor.Height, floor.Kind == FloorKind.Model) : OnBase(x, y);
    }

    private const float StandAbove = 0.3f;

    // На рельефе (в воде — на её поверхности)
    private Foot? OnBase(float x, float y) => Ground(x, y) is { } g ? new Foot(g, false) : null;

    /// <summary>Ноги перса: высота и стоит ли он на модели (тогда шаги прямой — по опоре).</summary>
    private readonly record struct Foot(float Height, bool OnModel);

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
            if (InDanger(x, y, Ground(x, y)))
                inside++;
        }
        return length * inside / steps;
    }

    /// <summary>
    /// Можно ли встать в (x; y): там земля (не вода), не круче предела и тело ни во что не упирается (камень, дом, дерево).
    /// Высота земли; null — нельзя.
    /// </summary>
    public float? Footing(float x, float y)
        => space.Ground(x, y) is { } g && !InWater(x, y) && Steepness(x, y) <= MaxRise && !Blocked(x, y, g) ? g : null;

    /// <summary>
    /// Можно ли встать в (x; y), придя туда с ногами около высоты <paramref name="h"/>: пол под ногами (не выше h + 0,3 м, см.
    /// <see cref="Stand"/>; ниже — сходим на него) годен для стояния — не вода, рельеф не круче предела, тело ни во что не упирается.
    /// Высота пола; null — нельзя.
    /// </summary>
    public float? Footing(float x, float y, float h)
    {
        if (space.SupportAt(x, y, h - (FloorRules.StepHeight - StandAbove)) is not { } floor || floor.Kind == FloorKind.Water)
            return null;
        if (floor.Kind == FloorKind.Ground && Steepness(x, y) > MaxRise)
            return null;
        return Blocked(x, y, floor.Height) ? null : floor.Height;
    }

    // Тело в прыжке: ноги на высоте h — столб до роста
    private bool Blocked(float x, float y, float h) => Blocked(x, y, (float?)h);

    private bool Blocked(float x, float y, float? ground)
    {
        if (ground is not { } g)
            return false;
        var r = Options.BodyRadius;
        // Столб от колен до роста — тремя шарами (у воздуха по файлам — за один перебор тел)
        float knee = g + 0.5f + r, waist = g + Options.BodyHeight / 2 + 0.3f, head = g + Options.BodyHeight - r;
        if (space is AirSpace air)
            return air.Blocked(x, y, r, knee, waist, head);
        return space.Blocked(x, knee, y, r) || space.Blocked(x, waist, y, r) || space.Blocked(x, head, y, r);
    }

    // Самые дальние видимые точки, если срез не медленнее срезаемого куска и приходит на тот же пол
    private List<(float X, float Y, float H)> Smooth(List<(float X, float Y, float H)> raw)
    {
        var result = new List<(float X, float Y, float H)> { raw[0] };
        var i = 0;
        while (i < raw.Count - 1)
        {
            var next = i + 1;
            for (var j = raw.Count - 1; j > i + 1; j--)
            {
                if (Segment(raw[i].X, raw[i].Y, raw[i].H, raw[j].X, raw[j].Y) is not { } run
                    || Math.Abs(run.Height - raw[j].H) > FloorRules.StepHeight)
                    continue;
                var cut = run.Cost;
                var along = 0f;
                var ok = true;
                for (var k = i; k < j && ok; k++)
                {
                    if (Segment(raw[k].X, raw[k].Y, raw[k].H, raw[k + 1].X, raw[k + 1].Y) is { } c)
                        along += c.Cost;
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

        // Прыжки, найденные поиском: (откуда, куда) → двойной ли
        private readonly Dictionary<(int, int), JumpKind> _leaps = [];
        // Где уже пробовали прыгать: клетка → куда сели (клетка, цена, двойной)
        private readonly Dictionary<int, List<(int From, int To, float Cost, JumpKind Twice)>> _tried = [];

        /// <summary>Прыгать с разбега: пробуем с клеток до стольких метров перед стеной или камнем (вплотную дуга задевает край).</summary>
        private const float RunUp = 5f;

        /// <summary>Подъём круче этого (тангенс, ~25°) бежать заметно медленнее — пробуем прыжок.</summary>
        private const float SlowRise = 0.47f;

        /// <summary>Сесть ближе этого к центру клетки приземления, м.</summary>
        public static float LeapNear(float step) => Math.Max(1.5f, step * 0.75f);

        /// <summary>Шаг пути из клетки a в b — прыжок (двойной ли); null — бег.</summary>
        public JumpKind? Leap(int a, int b) => _leaps.TryGetValue((a, b), out var twice) ? twice : null;

        // Прыжки у стены или камня (клетка k): по 8 сторонам и к цели, обычный и двойной, с клеток в 0–RunUp м перед k (уже
        // дошли до них — known); сели в свободную клетку — ребро «откуда → куда»
        private List<(int From, int To, float Cost, JumpKind Twice)> Leaps(int k, (float X, float Y) target, Func<int, bool> known, bool slopeOnly)
        {
            var key = slopeOnly ? -1 - k : k;
            if (_tried.TryGetValue(key, out var have))
                return have;
            var result = new List<(int, int, float, JumpKind)>();
            var (kx, ky) = Center(k);
            for (var side = 0; side <= Sides.Length; side++)
            {
                var (ddx, ddy) = side < Sides.Length ? Sides[side] : (target.X - kx, target.Y - ky);
                for (var back = 0f; back <= RunUp; back += Math.Max(2f, Step))
                    for (var kind = 0; kind < Twice.Length; kind++)
                    {
                        var dl = (float)Math.Sqrt(ddx * ddx + ddy * ddy);
                        if (dl < 0.01f)
                            continue;
                        float dx = ddx / dl, dy = ddy / dl;
                        var bi = (int)Math.Round((kx - dx * back - _minX) / Step);
                        var bj = (int)Math.Round((ky - dy * back - _minY) / Step);
                        if (bi < 0 || bj < 0 || bi >= _nx || bj >= _ny)
                            continue;
                        var b = bi * _ny + bj;
                        if (b != k && (!known(b) || !Free(b)))
                            continue;
                        // Прыжок по стороне с той же клетки уже пробовали (у соседней клетки у той же стены) — тот же итог
                        var jumpKey = side < Sides.Length ? (((long)b * Sides.Length + side) * Twice.Length + kind) * 2 + (slopeOnly ? 1 : 0) : -1;
                        if (jumpKey < 0 || !_jumps.TryGetValue(jumpKey, out var jump))
                        {
                            jump = TryFrom(b, dx, dy, Twice[kind], slopeOnly);
                            if (jumpKey >= 0)
                                _jumps[jumpKey] = jump;
                        }
                        if (jump.To >= 0)
                            result.Add((b, jump.To, jump.Cost, Twice[kind]));
                    }
            }
            _tried[key] = result;
            return result;
        }

        // Прыжки, уже посчитанные: (клетка, сторона, какой прыжок, на склоне ли) → куда сели (клетка; -1 — не сели) и цена
        private readonly Dictionary<long, (int To, float Cost)> _jumps = [];

        // Прыжок из клетки b в сторону (dx; dy): сели в свободную другую клетку — она и цена; нет — -1
        private (int To, float Cost) TryFrom(int b, float dx, float dy, JumpKind twice, bool slopeOnly)
        {
            var none = (-1, 0f);
            var (x, y) = Center(b);
            if (_finder.Jump(x, y, dx, dy, twice) is not { } land)
                return none;
            var i = (int)Math.Round((land.X - _minX) / Step);
            var j = (int)Math.Round((land.Y - _minY) / Step);
            if (i < 0 || j < 0 || i >= _nx || j >= _ny)
                return none;
            var n = i * _ny + j;
            if (n == b || !Free(n))
                return none;
            var (cx, cy) = Center(n);
            // Сели не точно в центр клетки: проверяем прыжок прямо в неё
            if (_finder.JumpTo(x, y, cx, cy, twice, LeapNear(Step), slopeOnly ? _finder.Options.SlopeJumpPenalty : 0) is not { } cost)
                return none;
            return (n, cost);
        }

        private static readonly (float, float)[] Sides = [(1, 0), (-1, 0), (0, 1), (0, -1), (1, 1), (1, -1), (-1, 1), (-1, -1)];

        private bool Free(int k)
        {
            if (_free[k] != 0)
                return _free[k] > 0;
            var (x, y) = Center(k);
            var ok = !_finder.Blocked(x, y, _finder.GroundAt(x, y));
            _free[k] = (sbyte)(ok ? 1 : -1);
            return ok;
        }

        /// <summary>
        /// Ближайшая свободная клетка, до которой от точки дойти по прямой: от начала — с его пола (с плиты сходим вниз), к цели — с
        /// рельефа клетки.
        /// </summary>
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
                        if ((isStart ? _finder.Segment(p.X, p.Y, p.Height, x, y)?.Cost : _finder.Segment(x, y, p.X, p.Y)) is { } c && c < bestCost)
                        {
                            best = k;
                            bestCost = c;
                        }
                    }
            return best;
        }

        public (List<int>? Path, int Explored, bool OutOfTime) Search(int start, int goal, int maxExplored, TimeSpan timeLimit)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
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
                    return (path, explored, false);
                }
                if (++explored >= maxExplored)
                    return (null, explored, false);
                // Часы — не на каждой клетке: клетка с прыжками — единицы миллисекунд
                if ((explored & 63) == 0 && clock.Elapsed > timeLimit)
                    return (null, explored, true);

                int i = k / _ny, j = k % _ny;
                var here = Center(k);
                var walled = false;
                var steep = false;
                var downhill = false;
                for (var di = -1; di <= 1; di++)
                    for (var dj = -1; dj <= 1; dj++)
                    {
                        if (di == 0 && dj == 0)
                            continue;
                        int ni = i + di, nj = j + dj;
                        if (ni < 0 || nj < 0 || ni >= _nx || nj >= _ny)
                            continue;
                        var n = ni * _ny + nj;
                        if (closed.Contains(n))
                            continue;
                        if (!Free(n))
                        {
                            walled = true; // камень, ствол — через него можно перепрыгнуть
                            continue;
                        }
                        if (di != 0 && dj != 0 && (!Free(i * _ny + nj) || !Free(ni * _ny + j)))
                            continue;
                        var there = Center(n);
                        if (_finder.Segment(here.X, here.Y, there.X, there.Y) is not { } cost)
                        {
                            walled |= (_finder.GroundAt(there.X, there.Y) ?? 0) > (_finder.GroundAt(here.X, here.Y) ?? 0);
                            continue;
                        }
                        // Крутой подъём или спуск (бежать медленно) — тоже место для прыжка: в прыжке вперёд скорость полная
                        var drop = (_finder.GroundAt(there.X, there.Y) ?? 0) - (_finder.GroundAt(here.X, here.Y) ?? 0);
                        var slow = SlowRise * Step * (di != 0 && dj != 0 ? 1.41f : 1);
                        if (drop > slow)
                            steep = true;
                        else if (-drop > slow)
                            downhill = true; // вниз прыжок почти без риска — без надбавки за склон
                        
                        Relax(k, n, cost, null);
                    }
                // Рядом стена вверх или камень — пробуем запрыгнуть на неё или перепрыгнуть его
                if ((walled || steep || downhill) && _finder.Options.Jumps)
                    foreach (var (b, n, cost, twice) in Leaps(k, target, g.ContainsKey, !walled && !downhill))
                        if (!closed.Contains(n))
                            Relax(b, n, cost, twice);
            }
            return (null, explored, false);

            void Relax(int k, int n, float cost, JumpKind? twice)
            {
                var there = Center(n);
                var total = g[k] + cost;
                if (g.TryGetValue(n, out var old))
                {
                    if (old <= total)
                        return;
                    open.Remove((old + H(there), n));
                }
                g[n] = total;
                parent[n] = k;
                if (twice is { } t)
                    _leaps[(k, n)] = t;
                else
                    _leaps.Remove((k, n));
                open.Add((total + H(there), n));
            }

            float H((float X, float Y) p) => (float)Math.Sqrt((p.X - target.X) * (p.X - target.X) + (p.Y - target.Y) * (p.Y - target.Y));
        }
    }
}
