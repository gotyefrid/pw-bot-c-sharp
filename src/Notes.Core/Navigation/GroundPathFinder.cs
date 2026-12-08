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

    /// <summary>NPC на земле (<see cref="GroundPillar"/>): обходить, как камни и стволы. Пусто — на NPC не смотрим.</summary>
    public IReadOnlyList<GroundPillar> Pillars { get; init; } = [];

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

    /// <summary>
    /// Прыжок сетки на модель выше пола, с которого прыгаем, больше чем на столько метров дороже (<see cref="ModelClimbPenalty"/>), м:
    /// на плиту 1,4–1,6 м (замер 06.12) — как обычный прыжок. Высоту прыжка ограничивает только его дуга (одинарный — до +5 м,
    /// двойной — до +10).
    /// </summary>
    public float ModelClimbFree { get; init; } = 2f;

    /// <summary>
    /// Надбавка за каждый метр подъёма прыжком на модель сверх <see cref="ModelClimbFree"/>, с. Чем выше, тем дороже промах (край
    /// крыши, неточный верх модели), а поиск без надбавки в городе лазает по крышам: Город Драконов, путь 125 м — двойным на крышу
    /// +9,3 м и одинарным ещё +3,5, 21 с. С 0,5 — одинарным на площадку +2,9 м и по площадкам, тоже 21 с (по земле — 25); на настил
    /// +2,4 м (PW Classic) — +0,2 с.
    /// Прыжок прямо к цели на пол, где она стоит (на плиту), — без надбавки; через крышу к цели за ней — с надбавкой.
    /// </summary>
    public float ModelClimbPenalty { get; init; } = 0.5f;

    /// <summary>
    /// Метр по крыше (пол-модель выше рельефа или воды под ним больше чем на <see cref="RoofHeight"/>) дороже обычного на столько
    /// метров: по земле, где можно пройти, лучше, чем по крышам — на крыше тросы и края, которых файлы не передают точно (08.12, шатёр
    /// Города оборотней: путь шёл по крыше и упёрся в растяжку). Мост через реку — тоже «крыша», но обход ему обычно дороже.
    /// </summary>
    public float RoofCost { get; init; } = 0.5f;

    /// <summary>Пол-модель выше рельефа (воды) больше чем на столько — крыша (<see cref="RoofCost"/>), м: плиты города (1,4 м) — не крыша.</summary>
    public float RoofHeight { get; init; } = 3f;

    /// <summary>
    /// Искать только в коридоре вокруг грубого пути (<see cref="GroundRouteMap"/>): клетки сетки дальше <see cref="GroundCorridor.Width"/>
    /// от его ломаной — как стена. null — в прямоугольнике вокруг начала и цели, как обычно.
    /// </summary>
    public GroundCorridor? Corridor { get; init; }

    /// <summary>
    /// Пробежки и прыжки сетки, посчитанные прошлыми поисками в этом же месте (<see cref="GroundGridCache"/>): пересчёт пути раз в
    /// полсекунды идёт по тем же клеткам (сетка привязана к миру), а пробежка — микросекунды, прыжок с каждого склона — до сотни.
    /// null — не запоминать.
    /// </summary>
    internal GroundGridCache? GridCache { get; init; }
}

/// <summary>Коридор поиска пути по земле: ломаная (грубый путь) и сколько метров в обе стороны от неё можно отходить.</summary>
public sealed record GroundCorridor(IReadOnlyList<Position> Line, float Width);

/// <summary>
/// Столб на земле, в который перс упирается и стоит: NPC (торговец, страж, мастер телепортации). Файлы клиента его не знают — он
/// из снимка мира. Круг <see cref="Radius"/> вокруг ног (X; Y; высота <see cref="Height"/>) и от них на <see cref="Tall"/> вверх: по
/// земле путь держится от круга ещё на радиус перса (<see cref="GroundPathOptions.BodyRadius"/>); над ним и под ним (мост) — не
/// мешает; в полёте — тоже.
/// </summary>
public readonly record struct GroundPillar(float X, float Y, float Height, float Radius = GroundPillar.NpcRadius, float Tall = GroundPillar.NpcTall)
{
    /// <summary>
    /// Радиус тела NPC, м — меньше не бывает: перс упирается в NPC-человека примерно на таком расстоянии от его центра (с радиусом
    /// перса <see cref="GroundPathOptions.BodyRadius"/> путь держится в 1,6 м от центра). Он же — у NPC без размера модели.
    /// </summary>
    public const float NpcRadius = 1f;

    /// <summary>Рост NPC (тело от ног вверх), м — меньше не бывает: мешает только на своём этаже, мост над ним и дорога под ним — свободны.</summary>
    public const float NpcTall = 2f;

    /// <summary>
    /// NPC из снимка мира (<see cref="NpcKind.Npc"/>, живые): мобы — агр (<see cref="AirDanger"/>), питомцы игроков ходят — не столбы.
    /// Радиус и рост — по модели NPC (<see cref="NpcInfo.Body"/>), но не меньше <see cref="NpcRadius"/> и <see cref="NpcTall"/>:
    /// огромного NPC (зверь, статуя) путь обходит по краю его модели, человека — кругом 1 м.
    /// </summary>
    public static IReadOnlyList<GroundPillar> FromNpcs(IEnumerable<NpcInfo> npcs)
        => npcs.Where(n => n is { Kind: NpcKind.Npc, IsDead: false })
            .Select(n => new GroundPillar(n.Position.X, n.Position.Y, n.Position.Height,
                Math.Max(NpcRadius, n.Body?.Radius ?? 0), Math.Max(NpcTall, n.Body?.Height ?? 0)))
            .ToList();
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
/// прыжок напрямик садится на верх модели. Сетка поиска — по этажам: узел — клетка и пол в ней (под мостом и на мосту — разные),
/// сосед — пол, куда приводит прямая; прыжки сетки — с пола на пол. Начало — пол под персом, цель — пол, ближайший к её высоте:
/// путь, пришедший к цели на другой пол (под плиту, на которой она стоит), не годится.</para>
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
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var flat = from.HorizontalDistanceTo(to);
        // Пол цели: на плите — плита, под мостом — дорога. Путь, пришедший к цели на другой пол (снизу под плиту), не годится
        var goal = GoalFloor(to);
        if (Segment(from.X, from.Y, from.Height, to.X, to.Y) is { } line && SameFloor(line.Height, goal))
        {
            // Прямая проходима; сетка нужна, только если обход может быть быстрее (прямо через гору) — ищем и сравниваем
            var direct = line.Cost;
            var straight = Result([from, to], direct, 0, 0);
            if (direct <= flat * 1.05f)
                return straight;
            var around = Search(from, to, flat, goal);
            return around.Found && around.Seconds < straight.Seconds ? around : straight;
        }
        var search = PreferWalk(Search(from, to, flat, goal), from, to, flat, goal, clock);
        // Напрямик прыжком к цели (уступ перед ней): сели — дальше бегом по прямой; быстрее обхода — он. Через крышу (сели на модель
        // не на полу цели) — с надбавкой за подъём, как у прыжков сетки
        if (DirectJump(from, to, goal) is { } leap && (!search.Found || leap.Path.Seconds + leap.Climb < search.Seconds))
            return leap.Path;
        return search;
    }

    /// <summary>
    /// Прыжок сетки на модель или с неё (на плиту рядом с пандусом): сетка сравнивает пешие пути по клеткам (с изломами), а прыжок —
    /// напрямик, и пешком через пандус после среза углов бывает быстрее прыжка (06.12, Город Драконов: на плиту прыжком 6 с, по
    /// пандусу 5 с). Тогда — тот же поиск без прыжков в оставшееся время, и из двух — быстрейший, при равенстве — пешком. Прыжки по
    /// рельефу (за городом) так не перепроверяются: там путь прежний.
    /// </summary>
    private GroundPathResult PreferWalk(GroundPathResult found, Position from, Position to, float flat, float? goal, System.Diagnostics.Stopwatch clock)
    {
        if (!found.Found || !Options.Jumps || !found.Jumps.Keys.Any(i => OnModel(found.Points[i]) || OnModel(found.Points[i + 1])))
            return found;
        var left = Options.TimeLimit - clock.Elapsed;
        if (left <= TimeSpan.Zero)
            return found;
        var walk = new GroundPathFinder(space, Options with { Jumps = false, TimeLimit = left }).Search(from, to, flat, goal);
        return walk.Found && walk.Seconds <= found.Seconds ? walk : found;
    }

    // Точка пути — на модели: выше рельефа (воды) заметно больше неточности высоты
    private bool OnModel(Position p) => Ground(p.X, p.Y) is { } g && p.Height > g + 0.3f;

    /// <summary>
    /// Пол, на котором стоит цель: ближайший к её высоте — опора не выше неё (<see cref="Stand"/>) или пол над ней не выше
    /// <see cref="GoalAbove"/> (высоту цели задают и с запасом вниз: «221» на площадке 221,82 — это площадка, а не рельеф под ней).
    /// null — земли под ней не знаем.
    /// </summary>
    private float? GoalFloor(Position to)
    {
        var best = Stand(to.X, to.Y, to.Height)?.Height;
        foreach (var floor in space.FloorsAt(to.X, to.Y))
            if (floor.Standable && floor.Height > to.Height + StandAbove && floor.Height <= to.Height + GoalAbove
                && (best is not { } b || Math.Abs(floor.Height - to.Height) < Math.Abs(b - to.Height)))
                best = floor.Height;
        return best;
    }

    // Пол цели может быть выше её высоты на столько, м
    private const float GoalAbove = 1f;

    /// <summary>
    /// Пол точки (цели, этапа пути) с его видом — рельеф, вода, модель: как пол цели у поиска — опора не выше её высоты или пол над
    /// ней не выше 1 м. Высота точки внутри тела (задана по рельефу, а там плита) — ближайший к ней настоящий пол столба (верх плиты).
    /// null — земли под точкой не знаем.
    /// </summary>
    public Floor? FloorOf(Position p)
    {
        var floors = space.FloorsAt(p.X, p.Y);
        var best = space.SupportAt(p.X, p.Y, p.Height - (FloorRules.StepHeight - StandAbove));
        // Опоры нет — рельеф под точкой, если он настоящий пол (тела на нём нет)
        if (best is null && FloorSpace.Base(space, p.X, p.Y, false) is { } ground
            && (space is not IFloorSpace || floors.Any(f => f.Kind != FloorKind.Model && Math.Abs(f.Height - ground.Height) < 0.05f)))
            best = ground;
        foreach (var floor in floors)
            if (floor.Standable && floor.Height > p.Height + StandAbove && floor.Height <= p.Height + GoalAbove
                && (best is not { } b || Math.Abs(floor.Height - p.Height) < Math.Abs(b.Height - p.Height)))
                best = floor;
        if (best is null)
            foreach (var floor in floors)
                if (floor.Standable && (best is not { } b || Math.Abs(floor.Height - p.Height) < Math.Abs(b.Height - p.Height)))
                    best = floor;
        return best ?? FloorSpace.Base(space, p.X, p.Y, false);
    }

    /// <summary>
    /// Шаг готового пути (годен ли остаток, <see cref="PathPlanner.StillGood"/>): с пола под <paramref name="a"/> (ноги на его высоте)
    /// к точке <paramref name="b"/> бегом или прыжком <paramref name="jump"/> — и пришли на её этаж: на пол около её высоты (± уступ),
    /// а у конца пути (<paramref name="last"/>) — на пол цели, как у <see cref="Find"/>. Перс под мостом, точка на мосту — не годится.
    /// Прыжок по рельефу (за городом) — как его нашла сетка, с рельефа на рельеф (не вышло — с пола на пол), без сверки этажа; на модель
    /// или с неё — только с пола на пол и с посадкой на этаж точки. Цена в «ровных» метрах; null — не годится.
    /// </summary>
    public float? PathStep(Position a, Position b, JumpKind? jump, float near, bool last)
    {
        GroundRun? run;
        if (jump is { } twice)
        {
            if (!OnModel(a) && !OnModel(b))
                return JumpTo(a.X, a.Y, b.X, b.Y, twice, near) ?? JumpTo(a.X, a.Y, a.Height, b.X, b.Y, twice, near)?.Cost;
            run = JumpTo(a.X, a.Y, a.Height, b.X, b.Y, twice, near);
        }
        else
        {
            run = Segment(a.X, a.Y, a.Height, b.X, b.Y);
        }
        if (run is not { } r)
            return null;
        var floor = last ? GoalFloor(b) : Ground(b.X, b.Y) is null ? null : b.Height;
        return SameFloor(Landed(b.X, b.Y, r) ?? r.Height, floor) ? r.Cost : null;
    }

    // Пришли на тот же пол, что у цели (не под плиту и не на мост над ней): разница — не больше шага
    private static bool SameFloor(float height, float? goal) => goal is not { } g || Math.Abs(height - g) <= FloorRules.StepHeight;

    // Прыжок с места в сторону цели, после приземления — бег по прямой до неё; Climb — надбавка за подъём на модель не на полу цели, с
    private (GroundPathResult Path, float Climb)? DirectJump(Position from, Position to, float? goal)
    {
        if (!Options.Jumps)
            return null;
        (GroundPathResult Path, float Climb)? best = null;
        foreach (var twice in Twice)
        {
            if (Jump(from.X, from.Y, from.Height, to.X - from.X, to.Y - from.Y, twice, to.HorizontalDistanceTo(from)) is not { } land)
                continue;
            var landing = new Position(land.X, land.Height, land.Y);
            var end = landing.HorizontalDistanceTo(to) < 0.5f ? new GroundRun(0, land.Height) : Segment(land.X, land.Y, land.Height, to.X, to.Y);
            if (end is not { } after || !SameFloor(after.Height, goal))
                continue;
            var run = after.Cost;
            var points = new List<Position> { from };
            if (run > 0)
                points.Add(landing);
            points.Add(to);
            var result = Result(points, (land.Seconds + Penalty(twice)) * Options.RunSpeed + run, 0, 0)
                with { Jumps = new Dictionary<int, JumpKind> { [0] = twice } };
            var climb = SameFloor(land.Height, goal) || !OnModel(landing) ? 0 : ClimbPenalty(land.Height - from.Height);
            if (best is not { } b || result.Seconds + climb < b.Path.Seconds + b.Climb)
                best = (result, climb);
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
    /// (на уступ, через камень) — решает цена: бегом по ровному быстрее. Модели здесь — только тела;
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
        => Leap(ax, ay, from, dx, dy, twice, reach, onModels, out why, out _);

    // end — время в дуге, на котором всё решилось (сели или нет); до него дуга шла только по своим точкам: у двойного, решившегося
    // раньше второго нажатия, итог тот же, что у одинарного (см. Grid.Flights)
    private JumpLanding? Leap(float ax, float ay, Foot? from, float dx, float dy, JumpKind twice, float reach, bool onModels, out string? why,
        out float end)
    {
        why = null;
        end = 0;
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
        // Моделей у всей дуги нет (за городом почти всегда) — садимся только на рельеф, без вопроса о моделях на каждом шаге
        var span = Math.Min(reach, JumpArc.Forward * JumpMaxTime) / 2;
        if (floors is not null && !floors.ModelsNear(ax + dx * span, ay + dy * span, span + FloorRules.FootRadius, float.MinValue, float.MaxValue))
            floors = null;
        var before = start;
        for (var t = JumpDt; t <= JumpMaxTime; t += JumpDt)
        {
            end = t;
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
        end = float.MaxValue;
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

    // Прыжок с пола foot к точке (bx; by), как JumpTo с пола: где сели (ближе near к точке) и время конца дуги (см. Leap)
    private JumpLanding? HopLanding(float ax, float ay, Foot? foot, float bx, float by, JumpKind twice, float near, out float end)
    {
        var reach = (float)Math.Sqrt((bx - ax) * (bx - ax) + (by - ay) * (by - ay));
        if (Leap(ax, ay, foot, bx - ax, by - ay, twice, reach, true, out _, out end) is not { } land)
            return null;
        var miss = (float)Math.Sqrt((land.X - bx) * (land.X - bx) + (land.Y - by) * (land.Y - by));
        return miss <= near ? land : null;
    }

    // Надбавка за подъём прыжком на модель на rise м (GroundPathOptions.ModelClimbPenalty), с
    private float ClimbPenalty(float rise) => rise > Options.ModelClimbFree ? (rise - Options.ModelClimbFree) * Options.ModelClimbPenalty : 0;

    // Высокий двойной дороже (хватает одинарного — он); дальний — чуть-чуть (по ровному при равенстве — одинарный), он для пролёта вниз
    private float Penalty(JumpKind kind) => Options.JumpPenalty + kind switch { JumpKind.Double => Options.DoubleJumpPenalty, JumpKind.Long => 0.1f, _ => 0 };

    private GroundPathResult Search(Position from, Position to, float flat, float? goalFloor)
    {
        var grid = new Grid(this, from, to, flat);
        if (grid.Cells > 20_000_000)
            return new GroundPathResult([], $"слишком далеко: {flat:0} м", 0);
        if (grid.Anchor(from, true, null) is not { } start)
            return new GroundPathResult([], "от начала никуда не выйти (стена или препятствие вплотную)", 0) { Cell = grid.Step };
        if (grid.Anchor(to, false, goalFloor) is not { } goal)
            return new GroundPathResult([], "к цели не подойти (стена или препятствие вокруг)", 0) { Cell = grid.Step };

        var (nodes, explored, outOfTime) = grid.Search(start, goal, Options.MaxExplored, Options.TimeLimit);
        if (nodes is null)
            return new GroundPathResult([], outOfTime ? $"путь не посчитался за {Options.TimeLimit.TotalSeconds:0.#} с (перебрано {explored} клеток)"
                    : grid.Fence ? "пути нет: цель в закрытом месте — не дойти и не допрыгнуть"
                    : explored >= Options.MaxExplored ? $"пути нет: перебрано {explored} клеток" : "пути нет: всё закрыто", explored)
                { Cell = grid.Step };

        // Прыжки сетки (узел → узел): срезаем углы только между ними, сам прыжок — как есть
        var leaps = new Dictionary<int, JumpKind>();
        for (var i = 0; i + 1 < nodes.Count; i++)
            if (grid.Leap(nodes[i], nodes[i + 1]) is { } twice)
                leaps[i + 1] = twice;
        // Высота ног в точках сетки — пол узла (с опорой по кругу тела): от неё срез углов; у цели — её пол
        var raw = new List<(float X, float Y, float H)> { (from.X, from.Y, from.Height) };
        foreach (var node in nodes)
        {
            var (x, y) = grid.Center(node);
            var level = grid.Height(node) ?? raw[raw.Count - 1].H;
            raw.Add((x, y, Stand(x, y, level)?.Height ?? level));
        }
        raw.Add((to.X, to.Y, goalFloor ?? to.Height));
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
            // Прыжки сетки — с пола на пол, как их нашла сетка
            var run = jumps.TryGetValue(i - 1, out var twice)
                ? Hop(a.X, a.Y, Stand(a.X, a.Y, h), b.X, b.Y, twice, Grid.LeapNear(grid.Step), 0, true)
                : Segment(a.X, a.Y, h, b.X, b.Y);
            cost += run?.Cost ?? 0;
            h = Landed(b.X, b.Y, run) ?? b.H;
            points.Add(i == smooth.Count - 1 ? to : new Position(b.X, Ground(b.X, b.Y) is null ? from.Height : h, b.Y));
        }
        return Result(points, cost, explored, grid.Step) with { Jumps = jumps };
    }

    /// <summary>Срез углов грубого пути — не дальше стольких его точек вперёд (по 4 м — до ~50 м).</summary>
    private const int RouteWindow = 12;

    /// <summary>
    /// Путь по готовой цепочке проходимых прямых — грубому пути (<see cref="GroundRouteMap"/>) от точки <paramref name="first"/> до
    /// точки <paramref name="last"/>: углы срезаются, где срез проходим и не медленнее, цена — по отрезкам с пола на пол. Отрезок не
    /// прошёл (место изменилось: NPC встал) — пути нет.
    /// </summary>
    internal GroundPathResult Along(IReadOnlyList<Position> line, int first, int last)
    {
        var raw = new List<(float X, float Y, float H)>(last - first + 1);
        for (var i = first; i <= last; i++)
            raw.Add((line[i].X, line[i].Y, line[i].Height));
        var smooth = Smooth(raw, RouteWindow);
        var cost = 0f;
        var points = new List<Position>(smooth.Count) { line[first] };
        var h = line[first].Height;
        for (var i = 1; i < smooth.Count; i++)
        {
            var (a, b) = (smooth[i - 1], smooth[i]);
            if (Segment(a.X, a.Y, h, b.X, b.Y) is not { } run)
                return new GroundPathResult([], $"грубый путь не проходится у {SmartGo.Fmt(new Position(a.X, h, a.Y))}", 0) { Cell = GroundRouteMap.Cell };
            cost += run.Cost;
            h = Landed(b.X, b.Y, run) ?? b.H;
            points.Add(i == smooth.Count - 1 ? line[last] : new Position(b.X, h, b.Y));
        }
        return Result(points, cost, 0, GroundRouteMap.Cell);
    }

    // Высота ног в конце отрезка или прыжка в точке (x; y): после прыжка сели рядом с ней — пол в самой точке около высоты посадки
    private float? Landed(float x, float y, GroundRun? run) => run is { } r ? Stand(x, y, r.Height)?.Height ?? r.Height : null;

    private GroundPathResult Result(List<Position> points, float cost, int explored, float cell)
        => new(points, null, explored) { Seconds = cost / Options.RunSpeed, Cell = cell };

    internal float? GroundAt(float x, float y) => Ground(x, y);

    // Для грубой карты (GroundRouteMap): пол цели, пробежка с пола, тот ли пол, тело в точке
    internal float? GoalFloorOf(Position to) => GoalFloor(to);

    internal GroundRun? RunFromFloor(float ax, float ay, float h, float bx, float by) => RunFrom(ax, ay, h, bx, by);

    internal static bool OnFloor(float height, float? goal) => SameFloor(height, goal);

    internal bool BlockedAt(float x, float y, float h) => Blocked(x, y, h);

    private IAirSpace Space => space;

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
    public float? Segment(float ax, float ay, float bx, float by) => RunFrom(ax, ay, Ground(ax, ay), bx, by)?.Cost;

    // Пробежка с пола около высоты h (null — земли под началом нет: шаги по рельефу, как без моделей)
    private GroundRun? RunFrom(float ax, float ay, float? h, float bx, float by) => Walk(ax, ay, h is { } v ? Stand(ax, ay, v) : null, bx, by);

    /// <summary>
    /// Пробежка по прямой по полу: перс начинает на полу под ногами (высота <paramref name="ha"/>, см. <see cref="Stand"/>) и на каждом
    /// шаге встаёт на опору (<see cref="IFloorSpace.Support"/>) от прежней высоты. Вверх — уступ до <see cref="FloorRules.StepHeight"/>
    /// или склон и пандус не круче предела; вниз — на любой пол ниже (сходит, съезжает); опоры нет — стена. Так прямая идёт по тому
    /// полу, с которого начали: по мосту — по мосту, под ним — под ним. Цена — как у рельефа (по высотам опоры) и высота ног в конце;
    /// null — не пройти.
    /// <para>Где у моделей пола нет (<see cref="IFloorSpace.ModelsNear"/>), шаг — метр по рельефу, как без моделей; у моделей — по
    /// <see cref="FloorSampleStep"/>: пандус 50° за метр поднимается выше уступа.</para>
    /// <para>Начало — там, где стоит перс (или точка пути): пол под ним годен, даже если по нашим правилам на нём не стоять (просвет
    /// меньше роста, круче предела) — игра его сюда пустила. Над началом тесно (просвет меньше роста) — пока не вышли туда, где тело
    /// во весь рост свободно, рост — не выше просвета в начале, а пол — не теснее, чем там: где перс уже стоит, там и пройдёт.</para>
    /// </summary>
    public GroundRun? Segment(float ax, float ay, float ha, float bx, float by)
        => Walk(ax, ay, Here(ax, ay, ha, out var room), bx, by, room < Options.BodyHeight ? room - CrampSlack : null);

    /// <summary>Рост в тесном начале — ниже просвета над ним на столько (потолок над соседним шагом бывает чуть ниже), м.</summary>
    private const float CrampSlack = 0.05f;

    /// <summary>
    /// Где стоит перс с ногами около <paramref name="h"/>: как <see cref="Stand"/>, но и на полу, где по правилам не стоять (просвет
    /// меньше роста, верх модели круче предела) — перс уже здесь. <paramref name="room"/> — просвет над этим полом (бесконечность —
    /// тел над ним нет или стоим на опоре по кругу, выше пола под центром).
    /// </summary>
    private Foot? Here(float x, float y, float h, out float room)
    {
        var foot = Stand(x, y, h);
        room = float.PositiveInfinity;
        // Коробки модели над центром нет — полы только рельеф и вода, над ними свободно
        if (space is not IFloorSpace floors || !floors.ModelsNear(x, y, 0, float.MinValue, float.MaxValue))
            return foot;
        Floor? under = null;
        // По номеру, а не foreach: перебор списка через интерфейс выделяет память на каждый вызов
        var column = floors.Floors(x, y);
        for (var i = 0; i < column.Count; i++)
            if (column[i] is var floor && floor.Height <= h + StandAbove && (under is null || floor.Height > under.Value.Height))
                under = floor;
        if (under is not { } u || (foot is { } f && f.Height > u.Height + SameLevel))
            return foot;
        room = u.Clearance;
        return foot is { } g && g.Height >= u.Height - SameLevel ? g : new Foot(u.Height, u.Kind == FloorKind.Model);
    }

    // Высоты пола ближе этого — тот же пол, м
    private const float SameLevel = 0.05f;

    /// <summary>
    /// Пол в тесном начале пути (см. <see cref="Segment(float, float, float, float, float)"/>): самый высокий в столбе, на который
    /// шагнуть с высоты <paramref name="h"/>, с просветом не меньше <paramref name="low"/>. null — такого нет.
    /// </summary>
    private Floor? Cramped(float x, float y, float h, float low)
    {
        Floor? best = null;
        var column = space.FloorsAt(x, y);
        for (var i = 0; i < column.Count; i++)
            if (column[i] is var floor && floor.Clearance >= low && FloorSpace.Reaches(floor, h) && (best is null || floor.Height > best.Value.Height))
                best = floor;
        return best;
    }

    /// <summary>
    /// Тело в точке шага: свободно во весь рост — тесное начало кончилось (<paramref name="cramped"/> = null); упёрлись — в тесном
    /// начале годится и тело ростом <paramref name="cramped"/>.
    /// </summary>
    private bool Fits(float x, float y, float? ground, ref float? cramped, Ends ends)
    {
        if (!Blocked(x, y, ground, Options.BodyHeight, ends))
        {
            cramped = null;
            return true;
        }
        return cramped is { } low && !Blocked(x, y, ground, low, ends);
    }

    /// <summary>
    /// Начало и конец прямой, которую проверяем: внутри круга NPC (<see cref="GroundPillar"/>), где она начинается или кончается, шаг
    /// годится, если не глубже этого конца (<see cref="HitsPillar"/>).
    /// </summary>
    private readonly record struct Ends(float Ax, float Ay, float Bx, float By);

    private GroundRun? Walk(float ax, float ay, Foot? start, float bx, float by, float? cramped = null)
    {
        var ends = new Ends(ax, ay, bx, by);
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
                ? FloorWalk(px, py, x, y, d, i == steps, ref foot, ref cost, ref inside, ref cramped, ends)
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
                if (i < steps && !Fits(x, y, g, ref cramped, ends))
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
    private readonly bool[] _roof = new bool[8];

    /// <summary>
    /// Метр прямой (px; py) → (x; y) мелкими шагами по опоре от ног <paramref name="foot"/>. Null — пол-модель не встретился, а начали
    /// не на модели: шаг решает рельеф по-старому (без моделей путь за городом не меняется). True — прошли: где встали — в
    /// <paramref name="foot"/>, цена и агр — в <paramref name="cost"/>; false — стена или тело.
    /// </summary>
    private bool? FloorWalk(float px, float py, float x, float y, float d, bool end, ref Foot? foot, ref float cost, ref HashSet<long> inside,
        ref float? cramped, Ends ends)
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
            else if (cramped is { } low && Cramped(qx, qy, h, low) is { } tight)
                floor = tight;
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
            _roof[k] = model && Options.RoofCost > 0 && Ground(qx, qy) is { } under && floor.Height - under > Options.RoofHeight;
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
            if (_roof[k])
                cost += e * Options.RoofCost;
            cost += Danger(qx, qy, _heights[k], e, ref inside);
            // Тела — в конце метра, как у рельефа (шар 0,6 м щелей не оставит); конец прямой — без проверки. Сошли вниз — тело от
            // прежней высоты: шар шире круга опоры и у края уступа задевает его самого (сошли с бока пандуса — упёрлись бы)
            if (k == n && !end && !Fits(qx, qy, Math.Max(_heights[k], _heights[k - 1]), ref cramped, ends))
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

    private bool Blocked(float x, float y, float? ground) => Blocked(x, y, ground, Options.BodyHeight);

    // Столб тела высотой height (в тесном начале пути — ниже роста, см. Walk); ends — прямая, на которой шаг (см. HitsPillar)
    private bool Blocked(float x, float y, float? ground, float height, Ends? ends = null)
    {
        if (ground is not { } g)
            return false;
        // Столб ниже 0,5 м + два радиуса — шары уже, чтобы уместиться в нём
        var r = Math.Min(Options.BodyRadius, Math.Max(0.1f, (height - 0.5f) / 2));
        if (Options.Pillars.Count > 0 && HitsPillar(x, y, g, height, r, ends))
            return true;
        // Столб от колен до роста — тремя шарами (у воздуха по файлам — за один перебор тел): низ нижнего — на 0,5 м (ниже — уступ,
        // его берём шагом), верх верхнего — на росте, средний — посередине между ними (при высоком росте закрывает щель)
        float knee = g + 0.5f + r, head = Math.Max(knee, g + height - r), waist = (knee + head) / 2;
        if (space is AirSpace air)
            return air.Blocked(x, y, r, knee, waist, head);
        return space.Blocked(x, knee, y, r) || space.Blocked(x, waist, y, r) || space.Blocked(x, head, y, r);
    }

    /// <summary>Внутри круга NPC шаг прямой может быть мельче на столько, чем её конец, и всё равно «не глубже» (неточность чисел), м.</summary>
    private const float PillarSlack = 0.05f;

    /// <summary>
    /// Тело перса радиусом <paramref name="r"/> (ноги на <paramref name="g"/>, рост <paramref name="height"/>) задевает NPC
    /// (<see cref="GroundPathOptions.Pillars"/>): по горизонтали ближе его радиуса + r, по высоте столбы перекрываются. На прямой
    /// <paramref name="ends"/>, которая начинается или кончается в этом же круге, шаг не глубже этого конца — годится: перс упёрся в NPC
    /// вплотную — выходит от него (вглубь и сквозь — нет); цель у самого NPC (подойти, поговорить) — путь кончается у его края.
    /// </summary>
    private bool HitsPillar(float x, float y, float g, float height, float r, Ends? ends)
    {
        foreach (var p in Options.Pillars)
        {
            if (g + height <= p.Height || g >= p.Height + p.Tall)
                continue;
            var keep = p.Radius + r;
            var d = Apart(x, y, p);
            if (d >= keep)
                continue;
            if (ends is { } e && (Leaving(Apart(e.Ax, e.Ay, p)) || Leaving(Apart(e.Bx, e.By, p))))
                continue;
            return true;

            // Конец прямой в круге, а шаг — не глубже него
            bool Leaving(float end) => end < keep && d >= end - PillarSlack;
        }
        return false;
    }

    private static float Apart(float x, float y, GroundPillar p) => (float)Math.Sqrt((x - p.X) * (x - p.X) + (y - p.Y) * (y - p.Y));

    // Самые дальние видимые точки, если срез не медленнее срезаемого куска и приходит на тот же пол
    // (window — смотреть не дальше стольких точек вперёд: у длинной цепочки иначе проверок — квадрат её длины)
    private List<(float X, float Y, float H)> Smooth(List<(float X, float Y, float H)> raw, int window = int.MaxValue)
    {
        var result = new List<(float X, float Y, float H)> { raw[0] };
        var i = 0;
        while (i < raw.Count - 1)
        {
            var next = i + 1;
            for (var j = (int)Math.Min(raw.Count - 1, (long)i + window); j > i + 1; j--)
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

    /// <summary>
    /// Сетка поиска по этажам. Узел — клетка и пол в ней (номер узла = клетка × <see cref="Layers"/> + номер пола снизу): под мостом и
    /// на мосту — разные узлы. Где моделей нет, у клетки один пол — рельеф (в воде — её поверхность), и всё считается как без
    /// моделей: те же проверки тем же порядком, номер узла — клетка × <see cref="Layers"/>.
    /// </summary>
    private sealed class Grid
    {
        /// <summary>Полов в клетке не больше этого (выше — не смотрим).</summary>
        private const int Layers = 8;

        private readonly GroundPathFinder _finder;
        private readonly float _minX, _minY;
        private readonly int _nx, _ny;
        // Свободен ли пол 0 клетки (0 — не смотрели); полы выше — в словаре
        private readonly sbyte[] _free;
        private readonly Dictionary<int, bool> _freeUp = [];
        // Полы клетки: 0 — не смотрели, 1 — один пол, рельеф (как без моделей), 2 — полы с моделями (высоты в _levels)
        private readonly byte[] _kind;
        private readonly Dictionary<int, float[]> _levels = [];

        public Grid(GroundPathFinder finder, Position from, Position to, float flat)
        {
            _finder = finder;
            Step = Math.Max(1f, Math.Min(8f, (float)Math.Round(flat / 120 * 4) / 4));
            float minX = Math.Min(from.X, to.X), minY = Math.Min(from.Y, to.Y), maxX = Math.Max(from.X, to.X), maxY = Math.Max(from.Y, to.Y);
            var corridor = finder.Options.Corridor;
            var margin = Math.Max(60, Math.Min(400, flat * 0.5f));
            if (corridor is not null)
            {
                // В коридоре: прямоугольник — вокруг его ломаной, с шириной коридора
                foreach (var p in corridor.Line)
                    (minX, minY, maxX, maxY) = (Math.Min(minX, p.X), Math.Min(minY, p.Y), Math.Max(maxX, p.X), Math.Max(maxY, p.Y));
                margin = corridor.Width + 2 * Step;
            }
            _minX = minX - margin;
            _minY = minY - margin;
            // Сетка привязана к миру (центры клеток — на кратных шагу, шаг — кратный четверти метра): у соседних пересчётов клетки те
            // же, прыжки с них берутся из памяти места (GroundGridCache)
            (_gi0, _gj0) = ((int)Math.Floor(_minX / Step), (int)Math.Floor(_minY / Step));
            (_minX, _minY) = (_gi0 * Step, _gj0 * Step);
            _cache = finder.Options.GridCache;
            _nx = (int)Math.Ceiling((maxX + margin - _minX) / Step) + 1;
            _ny = (int)Math.Ceiling((maxY + margin - _minY) / Step) + 1;
            Cells = (long)_nx * _ny;
            _free = Cells <= 20_000_000 ? new sbyte[Cells] : [];
            _kind = Cells <= 20_000_000 ? new byte[Cells] : [];
            if (corridor is not null && Cells <= 20_000_000)
                _inside = Mask(corridor, from, to);
        }

        // Клетки коридора (null — без коридора): центр клетки не дальше ширины от ломаной, и клетки у начала и цели
        private readonly bool[]? _inside;

        // Сетка коридора: номер первой клетки по миру и прыжки прошлых поисков (null — не запоминаем)
        private readonly int _gi0, _gj0;
        private readonly GroundGridCache? _cache;

        private bool[] Mask(GroundCorridor corridor, Position from, Position to)
        {
            var inside = new bool[Cells];
            var line = corridor.Line;
            var width = corridor.Width;
            Paint(from.X, from.Y, from.X, from.Y);
            Paint(to.X, to.Y, to.X, to.Y);
            for (var k = 0; k < line.Count; k++)
                Paint(line[k].X, line[k].Y, line[Math.Min(k + 1, line.Count - 1)].X, line[Math.Min(k + 1, line.Count - 1)].Y);
            return inside;

            // Клетки не дальше width от отрезка (ax; ay) — (bx; by)
            void Paint(float ax, float ay, float bx, float by)
            {
                int i0 = Math.Max(0, (int)Math.Floor((Math.Min(ax, bx) - width - _minX) / Step));
                int i1 = Math.Min(_nx - 1, (int)Math.Ceiling((Math.Max(ax, bx) + width - _minX) / Step));
                int j0 = Math.Max(0, (int)Math.Floor((Math.Min(ay, by) - width - _minY) / Step));
                int j1 = Math.Min(_ny - 1, (int)Math.Ceiling((Math.Max(ay, by) + width - _minY) / Step));
                float dx = bx - ax, dy = by - ay, len2 = dx * dx + dy * dy;
                for (var i = i0; i <= i1; i++)
                    for (var j = j0; j <= j1; j++)
                    {
                        float x = _minX + i * Step, y = _minY + j * Step;
                        var t = len2 > 0 ? Math.Max(0, Math.Min(1, ((x - ax) * dx + (y - ay) * dy) / len2)) : 0;
                        float ox = x - ax - dx * t, oy = y - ay - dy * t;
                        if (ox * ox + oy * oy <= width * width)
                            inside[i * _ny + j] = true;
                    }
            }
        }

        // Клетка в коридоре (без коридора — любая)
        private bool Allowed(int cell) => _inside is null || _inside[cell];

        public float Step { get; }
        public long Cells { get; }

        /// <summary>Центр клетки узла.</summary>
        public (float X, float Y) Center(int node) => CellCenter(node / Layers);

        private (float X, float Y) CellCenter(int k) => (_minX + k / _ny * Step, _minY + k % _ny * Step);

        /// <summary>Высота пола узла; null — земли под клеткой не знаем.</summary>
        public float? Height(int node)
        {
            var k = node / Layers;
            if (Levels(k) is { } levels)
                return levels[node % Layers];
            var (x, y) = CellCenter(k);
            return _finder.GroundAt(x, y);
        }

        /// <summary>
        /// Полы клетки снизу вверх (на которых можно стоять: над полом рост свободен, верх модели не круче предела); null — один пол,
        /// рельеф: моделей над центром клетки нет. Считаются один раз на клетку.
        /// </summary>
        private float[]? Levels(int k)
        {
            switch (_kind[k])
            {
                case 1:
                    return null;
                case 2:
                    return _levels[k];
            }
            var (x, y) = CellCenter(k);
            float[]? result = null;
            // Коробка модели над центром — тогда столб (перебор тел дороже коробок); верха моделей в столбе нет — рельеф, как раньше
            if (_finder.Space is IFloorSpace floors && floors.ModelsNear(x, y, 0, float.MinValue, float.MaxValue))
            {
                var column = floors.Floors(x, y);
                var models = false;
                foreach (var floor in column)
                    models |= floor.Kind == FloorKind.Model;
                if (models)
                {
                    var list = new List<float>(column.Count);
                    foreach (var floor in column)
                        if (floor.Standable && list.Count < Layers)
                            list.Add(floor.Height);
                    result = list.ToArray();
                }
            }
            if (result is null)
            {
                _kind[k] = 1;
                return null;
            }
            _levels[k] = result;
            _kind[k] = 2;
            return result;
        }

        /// <summary>
        /// Пол клетки, на котором оказался перс с ногами на высоте <paramref name="h"/> (пришёл сюда отрезком или прыжком): выше всех,
        /// но не выше h + шаг (опора по кругу тела бывает выше пола под центром). -1 — такого нет (стоим не на полу клетки).
        /// </summary>
        private int LevelAt(int k, float h)
        {
            if (Levels(k) is not { } levels)
                return 0;
            for (var l = levels.Length - 1; l >= 0; l--)
                if (levels[l] <= h + FloorRules.StepHeight)
                    return l;
            return -1;
        }

        // Сколько полов у клетки
        private int Count(int k) => Levels(k)?.Length ?? 1;

        // Самый верхний пол клетки (у рельефа — сам рельеф, неизвестный — 0)
        private float Top(int k)
        {
            if (Levels(k) is { } levels)
                return levels.Length > 0 ? levels[levels.Length - 1] : float.MinValue;
            var (x, y) = CellCenter(k);
            return _finder.GroundAt(x, y) ?? 0;
        }

        // Прыжки, найденные поиском: (откуда, куда) → двойной ли
        private readonly Dictionary<(int, int), JumpKind> _leaps = [];
        // Где уже пробовали прыгать: узел → куда сели (узел, цена, двойной)
        private readonly Dictionary<int, List<(int From, int To, float Cost, JumpKind Twice)>> _tried = [];

        /// <summary>Прыгать с разбега: пробуем с клеток до стольких метров перед стеной или камнем (вплотную дуга задевает край).</summary>
        private const float RunUp = 5f;

        /// <summary>Подъём круче этого (тангенс, ~25°) бежать заметно медленнее — пробуем прыжок.</summary>
        private const float SlowRise = 0.47f;

        /// <summary>Сесть ближе этого к центру клетки приземления, м.</summary>
        public static float LeapNear(float step) => Math.Max(1.5f, step * 0.75f);

        /// <summary>Шаг пути из узла a в b — прыжок (двойной ли); null — бег.</summary>
        public JumpKind? Leap(int a, int b) => _leaps.TryGetValue((a, b), out var twice) ? twice : null;

        // Прыжки у стены или камня (узел k): по 8 сторонам и к цели, обычный и двойной, с узлов в 0–RunUp м перед k (уже дошли до
        // них — known), с их пола; сели на свободный пол другой клетки — ребро «откуда → куда»
        private List<(int From, int To, float Cost, JumpKind Twice)> Leaps(int k, (float X, float Y) target, Func<int, bool> known, bool slopeOnly)
        {
            var key = slopeOnly ? -1 - k : k;
            if (_tried.TryGetValue(key, out var have))
                return have;
            var result = new List<(int, int, float, JumpKind)>();
            var kc = k / Layers;
            var (kx, ky) = CellCenter(kc);
            var runUps = new List<(int B, (int To, float Seconds, float Climb)[] Flights)>();
            for (var side = 0; side <= Sides.Length; side++)
            {
                var (ddx, ddy) = side < Sides.Length ? Sides[side] : (target.X - kx, target.Y - ky);
                var dl = (float)Math.Sqrt(ddx * ddx + ddy * ddy);
                if (dl < 0.01f)
                    continue;
                float dx = ddx / dl, dy = ddy / dl;
                for (var back = 0f; back <= RunUp; back += Math.Max(2f, Step))
                {
                    var bi = (int)Math.Round((kx - dx * back - _minX) / Step);
                    var bj = (int)Math.Round((ky - dy * back - _minY) / Step);
                    if (bi < 0 || bj < 0 || bi >= _nx || bj >= _ny)
                        continue;
                    var bc = bi * _ny + bj;
                    runUps.Clear();
                    if (bc == kc)
                        runUps.Add((k, Flights(k, side, dx, dy)));
                    else
                        for (var l = 0; l < Count(bc); l++)
                            if (known(bc * Layers + l) && Free(bc * Layers + l))
                                runUps.Add((bc * Layers + l, Flights(bc * Layers + l, side, dx, dy)));
                    for (var kind = 0; kind < Twice.Length; kind++)
                        foreach (var (b, flights) in runUps)
                            if (flights[kind].To >= 0)
                                result.Add((b, flights[kind].To, Cost(flights[kind].Seconds, Twice[kind], slopeOnly, flights[kind].Climb), Twice[kind]));
                }
            }
            _tried[key] = result;
            return result;
        }

        // Цена прыжка в «ровных» метрах — как у JumpTo: время в воздухе, штраф, на склоне — надбавка, высоко на модель — ещё (climb, с)
        private float Cost(float seconds, JumpKind twice, bool slopeOnly, float climb)
            => (seconds + _finder.Penalty(twice) + (slopeOnly ? _finder.Options.SlopeJumpPenalty : 0) + climb) * _finder.Options.RunSpeed;

        // Прыжки, уже посчитанные: (узел, сторона) → по каждому виду прыжка куда сели (узел; -1 — не сели), время в воздухе и надбавка
        // за подъём на модель
        private readonly Dictionary<long, (int To, float Seconds, float Climb)[]> _jumps = [];

        // Прыжки с узла b по стороне side (8 — к цели: направление своё у каждого k, не запоминаем)
        private (int To, float Seconds, float Climb)[] Flights(int b, int side, float dx, float dy)
        {
            if (side >= Sides.Length)
                return _cache is { } remember && Lasting(b) ? Remembered(remember, b, side, dx, dy) : Flights(b, dx, dy);
            var key = (long)b * Sides.Length + side;
            if (!_jumps.TryGetValue(key, out var flights))
                _jumps[key] = flights = _cache is { } cache && Lasting(b) ? Remembered(cache, b, side, dx, dy) : Flights(b, dx, dy);
            return flights;
        }

        // Прыжок с узла b можно брать из памяти и запоминать: рядом нет NPC (они ходят, а тело перса в прыжке и на посадке их задевает)
        private bool Lasting(int b) => Lasting(b, LastingNpc, false);

        // Дальше прыжок (4 с в воздухе, ~20 м) с запасом на радиусы тела и NPC не достаёт, м
        private const float LastingNpc = 26f;

        // Шаг или прыжок с узла b не дальше reach м не зависит от NPC (тело задевает их не дальше их радиуса и своего), а с
        // dangers — и от агра (цена метра в нём): тогда его можно брать из памяти места и запоминать
        private bool Lasting(int b, float reach, bool dangers)
        {
            var (x, y) = Center(b);
            var options = _finder.Options;
            foreach (var p in options.Pillars)
            {
                var r = reach + p.Radius + options.BodyRadius;
                if ((p.X - x) * (p.X - x) + (p.Y - y) * (p.Y - y) < r * r)
                    return false;
            }
            if (dangers)
                foreach (var d in options.Dangers)
                {
                    var r = reach + d.Radius;
                    if ((d.Center.X - x) * (d.Center.X - x) + (d.Center.Y - y) * (d.Center.Y - y) < r * r)
                        return false;
                }
            return true;
        }

        // Прыжки с узла b по стороне из памяти места (клетки — по миру); нет — посчитать и запомнить, если посадка не за краем сетки
        private (int To, float Seconds, float Climb)[] Remembered(GroundGridCache cache, int b, int side, float dx, float dy)
        {
            var bc = b / Layers;
            // К цели — направление своё у каждой стены: в ключе само направление (та же цель и стена — то же направление)
            var direction = side < Sides.Length ? 0 : (long)Math.Round(dx * 1e6) << 32 | (uint)(int)Math.Round(dy * 1e6);
            var key = (GroundGridCache.Key(Step, _gi0 + bc / _ny, _gj0 + bc % _ny, b % Layers * (Sides.Length + 1) + side), direction);
            if (!cache.TryGet(key, out var known))
            {
                var flights = Flights(b, dx, dy, false, out var outside);
                known = new GroundGridCache.Landing[flights.Length];
                for (var kind = 0; kind < flights.Length; kind++)
                    known[kind] = flights[kind].To < 0 ? GroundGridCache.Landing.None
                        : new GroundGridCache.Landing(_gi0 + flights[kind].To / Layers / _ny, _gj0 + flights[kind].To / Layers % _ny,
                            flights[kind].To % Layers, flights[kind].Seconds, flights[kind].Climb);
                if (!outside)
                    cache.Add(key, known);
            }
            // По миру — в эту сетку: за её краем и вне коридора — не сели
            var result = new (int To, float Seconds, float Climb)[known.Length];
            for (var kind = 0; kind < known.Length; kind++)
            {
                var land = known[kind];
                int i = land.I - _gi0, j = land.J - _gj0;
                result[kind] = land.Level < 0 || i < 0 || j < 0 || i >= _nx || j >= _ny || !Allowed(i * _ny + j)
                    ? (-1, 0, 0)
                    : ((i * _ny + j) * Layers + land.Level, land.Seconds, land.Climb);
            }
            return result;
        }

        /// <summary>
        /// Прыжки с пола узла b в сторону (dx; dy) — каждого вида из <see cref="Twice"/>: сели на свободный пол другой клетки — узел,
        /// время в воздухе и надбавка за подъём на модель (<see cref="GroundPathOptions.ModelClimbPenalty"/>); нет — -1. Двойной до
        /// второго нажатия летит как одинарный: дуга одинарного решилась раньше (сел, врезался) — у двойного она та же, заново не считаем.
        /// Сели в клетку, где все полы уже закрыты поиском, — как не сели: путь туда уже найден, и ребро поиск всё равно не взял бы.
        /// </summary>
        private (int To, float Seconds, float Climb)[] Flights(int b, float dx, float dy) => Flights(b, dx, dy, true, out _);

        // search = false — без отбора по ходу поиска (коридор, закрытые клетки) — для памяти прыжков; outside — какой-то прыжок сел за
        // краем сетки (такой ответ зависит от сетки — не запоминать)
        private (int To, float Seconds, float Climb)[] Flights(int b, float dx, float dy, bool search, out bool outside)
        {
            outside = false;
            var result = new (int To, float Seconds, float Climb)[Twice.Length];
            for (var kind = 0; kind < result.Length; kind++)
                result[kind] = (-1, 0, 0);
            var (x, y) = Center(b);
            if (Height(b) is not { } hb)
                return result;
            var foot = _finder.Stand(x, y, hb);
            // Одинарный: дуга по стороне и дуга в центр клетки, где сел (клетка и конец дуги)
            JumpLanding? single = null, singleHop = null;
            float singleEnd = 0, singleHopEnd = 0;
            var singleCell = -1;
            for (var kind = 0; kind < Twice.Length; kind++)
            {
                var twice = Twice[kind];
                var split = SecondPress(twice);
                JumpLanding? land;
                if (kind > 0 && singleEnd < split)
                {
                    land = single;
                }
                else
                {
                    land = _finder.Leap(x, y, foot, dx, dy, twice, float.MaxValue, true, out _, out var end);
                    if (kind == 0)
                        (single, singleEnd) = (land, end);
                }
                if (land is not { } at)
                    continue;
                var i = (int)Math.Round((at.X - _minX) / Step);
                var j = (int)Math.Round((at.Y - _minY) / Step);
                if (i < 0 || j < 0 || i >= _nx || j >= _ny)
                {
                    outside = true;
                    continue;
                }
                var n = i * _ny + j;
                if (n == b / Layers || (search && !Allowed(n)) || LevelAt(n, at.Height) is not (>= 0 and var l) || !Free(n * Layers + l)
                    || (search && Settled(n)))
                    continue;
                var (cx, cy) = CellCenter(n);
                // Сели не точно в центр клетки: проверяем прыжок прямо в неё
                JumpLanding? hop;
                if (kind > 0 && singleCell == n && singleHopEnd < split)
                {
                    hop = singleHop;
                }
                else
                {
                    hop = _finder.HopLanding(x, y, foot, cx, cy, twice, LeapNear(Step), out var end);
                    if (kind == 0)
                        (singleHop, singleHopEnd, singleCell) = (hop, end, n);
                }
                if (hop is not { } run || LevelAt(n, run.Height) is not (>= 0 and var to) || !Free(n * Layers + to))
                    continue;
                result[kind] = (n * Layers + to, run.Seconds, Climb(n, run.Height, hb));
            }
            return result;
        }

        // Время второго нажатия (до него двойной летит как одинарный) с запасом в полшага дуги; у одинарного — никогда
        private static float SecondPress(JumpKind twice)
            => JumpArc.SecondSpeed(twice) is { } at ? (JumpArc.Speed - at) / JumpArc.Gravity - JumpDt / 2 : float.MaxValue;

        // Все свободные полы клетки уже закрыты поиском (у каждого найден лучший путь)
        private bool Settled(int k)
        {
            if (_closed is not { } closed)
                return false;
            for (var l = 0; l < Count(k); l++)
                if (Free(k * Layers + l) && !closed.Contains(k * Layers + l))
                    return false;
            return true;
        }

        // Закрытые узлы идущего поиска
        private HashSet<int>? _closed;

        // Надбавка за подъём прыжком на модель (в клетке k есть модели) с высоты from на height, с
        private float Climb(int k, float height, float from) => Levels(k) is not null ? _finder.ClimbPenalty(height - from) : 0;

        private static readonly (float, float)[] Sides = [(1, 0), (-1, 0), (0, 1), (0, -1), (1, 1), (1, -1), (-1, 1), (-1, -1)];

        /// <summary>Перс стоит на полу узла и ни во что не упирается.</summary>
        private bool Free(int node)
        {
            var k = node / Layers;
            var l = node % Layers;
            if (l == 0 && _free[k] != 0)
                return _free[k] > 0;
            if (l > 0 && _freeUp.TryGetValue(node, out var have))
                return have;
            var (x, y) = CellCenter(k);
            bool ok;
            if (Levels(k) is { } levels)
                ok = l < levels.Length && !_finder.Blocked(x, y, levels[l]);
            else
                ok = !_finder.Blocked(x, y, _finder.GroundAt(x, y));
            if (l == 0)
                _free[k] = (sbyte)(ok ? 1 : -1);
            else
                _freeUp[node] = ok;
            return ok;
        }

        // Есть ли у клетки свободный пол
        private bool AnyFree(int k)
        {
            for (var l = 0; l < Count(k); l++)
                if (Free(k * Layers + l))
                    return true;
            return false;
        }

        // Угол клетки при ходе наискось: свободен пол, на котором окажемся с высоты h (у рельефа — он сам)
        private bool Corner(int k, float h) => LevelAt(k, h) is >= 0 and var l && Free(k * Layers + l);

        // Пробежка от пола узла по прямой до точки
        private GroundRun? Run(int node, float bx, float by)
        {
            var (x, y) = Center(node);
            return _finder.RunFrom(x, y, Height(node), bx, by);
        }

        /// <summary>
        /// Ближайший свободный узел, до которого от точки дойти по прямой: от начала — с его пола в пол клетки, куда пришли (с плиты —
        /// на плиту или вниз); к цели — с пола узла, и прийти надо на пол цели <paramref name="goalFloor"/> (не под плиту, на которой
        /// цель). У цели узел на её же полу лучше узла на модели этажом выше или ниже, даже если с того шаг до цели короче: цель
        /// внизу у края плиты — подходим по земле, а не через пандус на плиту и с неё вниз.
        /// </summary>
        public int? Anchor(Position p, bool isStart, float? goalFloor)
        {
            var ci = (int)Math.Round((p.X - _minX) / Step);
            var cj = (int)Math.Round((p.Y - _minY) / Step);
            int? best = null;
            var bestCost = float.MaxValue;
            // Пока не нашли — «лучший не на полу цели»: первый годный узел берём любой
            var bestAside = true;
            for (var r = 0; r <= 3 && best is null; r++)
                for (var i = ci - r; i <= ci + r; i++)
                    for (var j = cj - r; j <= cj + r; j++)
                    {
                        if (i < 0 || j < 0 || i >= _nx || j >= _ny)
                            continue;
                        var k = i * _ny + j;
                        var (x, y) = CellCenter(k);
                        GroundRun? into = null;
                        for (var l = 0; l < Count(k); l++)
                        {
                            var node = k * Layers + l;
                            if (!Free(node))
                                continue;
                            // От начала — от точки к клетке, к цели — от клетки к точке: вниз по стене можно, вверх нет
                            GroundRun? run;
                            if (isStart)
                            {
                                run = into ??= _finder.Segment(p.X, p.Y, p.Height, x, y);
                                if (run is { } got && LevelAt(k, got.Height) != l)
                                    continue;
                            }
                            else
                            {
                                run = Run(node, p.X, p.Y);
                                if (run is { } got && !SameFloor(got.Height, goalFloor))
                                    continue;
                            }
                            if (run?.Cost is not { } c)
                                continue;
                            // Узел на модели не на полу цели (где моделей нет, полы не сравниваем — как без них)
                            var aside = !isStart && goalFloor is { } floor && Levels(k) is { } levels && Math.Abs(levels[l] - floor) > FloorRules.StepHeight;
                            // Цена NaN (прямая нулевой длины) не годится никогда — как в сравнении «c < лучшей»
                            if ((bestAside && !aside && c < float.MaxValue) || (aside == bestAside && c < bestCost))
                            {
                                best = node;
                                bestCost = c;
                                bestAside = aside;
                            }
                        }
                    }
            return best;
        }

        /// <summary>
        /// Шаг пешком с узла k (клетка i, j; пол на высоте hk) в соседнюю клетку (ni, nj): узел, куда пришли, и пробежка. -1 — не
        /// пройти (<paramref name="wall"/> — упёрлись в стену или камень: место для прыжка); -2 — узел уже закрыт поиском
        /// (<paramref name="closed"/>), не считаем: у клетки с одним полом — ещё до пробежки.
        /// </summary>
        private int Walk(int k, int i, int j, float hk, int ni, int nj, HashSet<int>? closed, out GroundRun run, out bool wall)
        {
            run = default;
            wall = false;
            var nc = ni * _ny + nj;
            if (!Allowed(nc))
                return -1;
            var levels = Levels(nc);
            // Один пол (рельеф): узел известен заранее — закрытый не считаем, как без моделей
            if (levels is null && closed is not null && closed.Contains(nc * Layers))
                return -2;
            var l = _cache is { } cache && Lasting(k, 1.5f * Step + 1, true)
                ? RememberedPass(cache, k, i, j, hk, ni, nj, out run, out wall)
                : Pass(k, i, j, hk, ni, nj, levels, out run, out wall);
            if (l < 0)
                return -1;
            var n = nc * Layers + l;
            if (levels is not null && closed is not null && closed.Contains(n))
                return -2;
            return n;
        }

        // Пробежка с узла k в соседнюю клетку (без поиска: закрытых узлов и коридора не смотрит): на какой пол пришли (-1 — не пройти,
        // wall — упёрлись в стену или камень)
        private int Pass(int k, int i, int j, float hk, int ni, int nj, float[]? levels, out GroundRun run, out bool wall)
        {
            run = default;
            wall = false;
            var nc = ni * _ny + nj;
            if (levels is null ? !Free(nc * Layers) : !AnyFree(nc))
            {
                wall = true; // камень, ствол — через него можно перепрыгнуть
                return -1;
            }
            if (ni != i && nj != j && (!Corner(i * _ny + nj, hk) || !Corner(ni * _ny + j, hk)))
                return -1;
            var there = CellCenter(nc);
            if (Run(k, there.X, there.Y) is not { } got)
            {
                wall = Top(nc) > hk;
                return -1;
            }
            run = got;
            // Пол, куда пришли: у рельефа — он сам; у моделей — по высоте конца (по мосту — мост, под ним — дорога)
            if (levels is null)
                return 0;
            var l = LevelAt(nc, got.Height);
            if (l < 0 || !Free(nc * Layers + l))
            {
                wall = true;
                return -1;
            }
            return l;
        }

        // Пробежка из памяти места (клетки — по миру); нет — посчитать и запомнить
        private int RememberedPass(GroundGridCache cache, int k, int i, int j, float hk, int ni, int nj, out GroundRun run, out bool wall)
        {
            var key = GroundGridCache.Key(Step, _gi0 + i, _gj0 + j, k % Layers * 9 + (ni - i + 1) * 3 + nj - j + 1);
            if (cache.TryGet(key, out var known))
            {
                run = new GroundRun(known.Cost, known.Height);
                wall = known.Wall;
                return known.Level;
            }
            var l = Pass(k, i, j, hk, ni, nj, Levels(ni * _ny + nj), out run, out wall);
            cache.Add(key, new GroundGridCache.Step(l, wall, run.Cost, run.Height));
            return l;
        }

        // Крутой подъём (1) или спуск (-1) по рельефу из клетки kc (пол hk) в узел n — бежать медленно, тоже место для прыжка: в прыжке
        // вперёд скорость полная. Пандус и край модели — нет (0): на пандус прыжок не быстрее, с края сходим и так
        private int Slope(int kc, int n, float hk, bool diagonal)
        {
            var drop = (Height(n) ?? 0) - hk;
            var slow = SlowRise * Step * (diagonal ? 1.41f : 1);
            var terrain = Levels(n / Layers) is null && Levels(kc) is null;
            return terrain && drop > slow ? 1 : terrain && -drop > slow ? -1 : 0;
        }

        /// <summary>Поиск кончился на закрытом дворе цели (<see cref="Fenced"/>): пути нет.</summary>
        public bool Fence { get; private set; }

        // Двор цели проверяем, когда поиск перебрал столько узлов: близкий путь находится раньше и проверки не ждёт
        private const int YardCheckAt = 500;

        // Двор больше стольких узлов — не закрытое место, проверку бросаем
        private const int YardMax = 400;

        // Прыжков, которые могут сесть во двор, проверяем не больше стольких; больше — ищем как обычно
        private const int FenceFlights = 4000;

        /// <summary>
        /// Цель в закрытом месте (комната, павильон, площадка без подъёма): пешком к ней приходят только из узлов её «двора» (откуда до
        /// цели дойти пешком), начала в нём нет и поиск в него ещё не пришёл (<paramref name="known"/>), а ни один прыжок, который может
        /// попробовать поиск, во двор не садится. Тогда пути нет, и полный перебор (секунды: прыжки с каждого склона на сотню метров
        /// вокруг) не нужен. Прыжки — все, что берёт <see cref="Leaps"/> у любого узла рядом, где он прыгает (стена, камень, склон),
        /// с любого узла разбега, долетевшие бы до двора по лучу: их не меньше, чем попробует поиск, — найденный путь проверка не
        /// теряет. Двор велик или прыжков слишком много — false, ищем как обычно.
        /// </summary>
        private bool Fenced(int start, int goal, (float X, float Y) target, Func<int, bool> known)
        {
            // Двор: от цели назад — соседи, с которых шаг пешком приходит в узел двора
            var yard = new HashSet<int> { goal };
            var queue = new Queue<int>();
            queue.Enqueue(goal);
            while (queue.Count > 0)
            {
                var m = queue.Dequeue();
                var mc = m / Layers;
                int mi = mc / _ny, mj = mc % _ny;
                for (var di = -1; di <= 1; di++)
                    for (var dj = -1; dj <= 1; dj++)
                    {
                        int pi = mi + di, pj = mj + dj;
                        if (di == 0 && dj == 0 || pi < 0 || pj < 0 || pi >= _nx || pj >= _ny)
                            continue;
                        var pc = pi * _ny + pj;
                        for (var l = 0; l < Count(pc); l++)
                        {
                            var p = pc * Layers + l;
                            if (yard.Contains(p) || !Free(p) || Walk(p, pi, pj, Height(p) ?? 0, mi, mj, null, out _, out _) != m)
                                continue;
                            if (p == start || known(p) || yard.Count >= YardMax)
                                return false;
                            yard.Add(p);
                            queue.Enqueue(p);
                        }
                    }
            }
            if (known(goal) || !_finder.Options.Jumps)
                return !known(goal);

            // Клетки двора и их рамка
            var cells = new HashSet<int>();
            float x0 = float.MaxValue, y0 = float.MaxValue, x1 = float.MinValue, y1 = float.MinValue;
            foreach (var m in yard)
            {
                cells.Add(m / Layers);
                var (x, y) = CellCenter(m / Layers);
                (x0, y0, x1, y1) = (Math.Min(x0, x), Math.Min(y0, y), Math.Max(x1, x), Math.Max(y1, y));
            }
            // Прыжок садится на луче от узла разбега не дальше reach (4 с в воздухе); узел разбега — не дальше RunUp от узла, где прыгают
            var reach = JumpArc.Forward * JumpMaxTime + Step;
            var around = reach + RunUp + 2 * Step;
            int i0 = Math.Max(0, (int)Math.Floor((x0 - around - _minX) / Step));
            int i1 = Math.Min(_nx - 1, (int)Math.Ceiling((x1 + around - _minX) / Step));
            int j0 = Math.Max(0, (int)Math.Floor((y0 - around - _minY) / Step));
            int j1 = Math.Min(_ny - 1, (int)Math.Ceiling((y1 + around - _minY) / Step));
            // Узлы, где поиск может прыгать, — от ближних к двору: прыжок во двор (если он есть) находится быстрее
            var near = new List<(float D, int Cell)>();
            for (var i = i0; i <= i1; i++)
                for (var j = j0; j <= j1; j++)
                {
                    var (x, y) = CellCenter(i * _ny + j);
                    float ox = Math.Max(0, Math.Max(x0 - x, x - x1)), oy = Math.Max(0, Math.Max(y0 - y, y - y1));
                    near.Add((ox * ox + oy * oy, i * _ny + j));
                }
            near.Sort((a, b) => a.D.CompareTo(b.D));
            var flights = 0;
            var tries = new List<(int Side, float Dx, float Dy, int Bc)>();
            foreach (var (_, kc) in near)
            {
                if (cells.Contains(kc))
                    continue;
                int i = kc / _ny, j = kc % _ny;
                var (kx, ky) = CellCenter(kc);
                // Лучи разбега клетки, которые проходят через двор (у всех полов клетки одни и те же)
                tries.Clear();
                for (var side = 0; side <= Sides.Length; side++)
                {
                    var (ddx, ddy) = side < Sides.Length ? Sides[side] : (target.X - kx, target.Y - ky);
                    var dl = (float)Math.Sqrt(ddx * ddx + ddy * ddy);
                    if (dl < 0.01f)
                        continue;
                    float dx = ddx / dl, dy = ddy / dl;
                    for (var back = 0f; back <= RunUp; back += Math.Max(2f, Step))
                    {
                        var bi = (int)Math.Round((kx - dx * back - _minX) / Step);
                        var bj = (int)Math.Round((ky - dy * back - _minY) / Step);
                        if (bi < 0 || bj < 0 || bi >= _nx || bj >= _ny)
                            continue;
                        var (bx, by) = CellCenter(bi * _ny + bj);
                        if (Hits(cells, (x0, y0, x1, y1), bx, by, dx, dy, reach))
                            tries.Add((side, dx, dy, bi * _ny + bj));
                    }
                }
                if (tries.Count == 0)
                    continue;
                for (var lk = 0; lk < Count(kc); lk++)
                {
                    var k = kc * Layers + lk;
                    if (!Free(k) || !Springs(k, i, j))
                        continue;
                    foreach (var (side, dx, dy, bc) in tries)
                        for (var l = 0; l < (bc == kc ? 1 : Count(bc)); l++)
                        {
                            var b = bc == kc ? k : bc * Layers + l;
                            if (!Free(b))
                                continue;
                            if (++flights > FenceFlights)
                                return false;
                            foreach (var (to, _, _) in Flights(b, side, dx, dy))
                                if (to >= 0 && yard.Contains(to))
                                    return false;
                        }
                }
            }
            return true;
        }

        // Прыгает ли поиск с узла k (клетка i, j): рядом стена или камень, крутой подъём или спуск — как в Search, но без закрытых узлов
        private bool Springs(int k, int i, int j)
        {
            var hk = Height(k) ?? 0;
            for (var di = -1; di <= 1; di++)
                for (var dj = -1; dj <= 1; dj++)
                {
                    int ni = i + di, nj = j + dj;
                    if (di == 0 && dj == 0 || ni < 0 || nj < 0 || ni >= _nx || nj >= _ny)
                        continue;
                    var n = Walk(k, i, j, hk, ni, nj, null, out _, out var wall);
                    if (wall || n >= 0 && Slope(k / Layers, n, hk, di != 0 && dj != 0) != 0)
                        return true;
                }
            return false;
        }

        // Луч от (x; y) в сторону (dx; dy) длиной reach проходит через клетку двора (точка посадки округляется до ближайшей клетки)
        private bool Hits(HashSet<int> cells, (float X0, float Y0, float X1, float Y1) box, float x, float y, float dx, float dy, float reach)
        {
            var near = Step * 0.75f;
            // Сначала — рамка двора: луч проходит мимо неё (по отрезку луча через её расширенную рамку) — мимо всех клеток
            float t0 = -near, t1 = reach + near;
            if (!Clip(x, dx, box.X0 - near, box.X1 + near, ref t0, ref t1) || !Clip(y, dy, box.Y0 - near, box.Y1 + near, ref t0, ref t1))
                return false;
            foreach (var c in cells)
            {
                var (cx, cy) = CellCenter(c);
                float ox = cx - x, oy = cy - y;
                var along = ox * dx + oy * dy;
                if (along >= -near && along <= reach + near && Math.Abs(ox * dy - oy * dx) <= near)
                    return true;
            }
            return false;
        }

        // Отрезок луча p + d·t, t в [t0; t1], внутри полосы lo…hi по одной оси: сужает t0, t1; false — мимо
        private static bool Clip(float p, float d, float lo, float hi, ref float t0, ref float t1)
        {
            if (Math.Abs(d) < 1e-6f)
                return p >= lo && p <= hi;
            float a = (lo - p) / d, b = (hi - p) / d;
            if (a > b)
                (a, b) = (b, a);
            t0 = Math.Max(t0, a);
            t1 = Math.Min(t1, b);
            return t0 <= t1;
        }

        public (List<int>? Path, int Explored, bool OutOfTime) Search(int start, int goal, int maxExplored, TimeSpan timeLimit)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var target = Center(goal);
            var g = new Dictionary<int, float> { [start] = 0 };
            var parent = new Dictionary<int, int>();
            var closed = _closed = new HashSet<int>();
            // Очередь — куча: старая запись узла (нашёлся путь дешевле) не убирается, а пропускается, когда дойдёт (узел уже закрыт)
            var open = new GroundRouteMap.Heap();
            open.Push(H(Center(start)), start, 0);
            var explored = 0;
            while (open.Count > 0)
            {
                var (_, k, _) = open.Pop();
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

                var kc = k / Layers;
                int i = kc / _ny, j = kc % _ny;
                var here = Center(k);
                var hk = Height(k) ?? 0;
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
                        var n = Walk(k, i, j, hk, ni, nj, closed, out var run, out var wall);
                        walled |= wall;
                        if (n < 0)
                            continue;
                        var slope = Slope(kc, n, hk, di != 0 && dj != 0);
                        if (slope > 0)
                            steep = true;
                        else if (slope < 0)
                            downhill = true; // вниз прыжок почти без риска — без надбавки за склон

                        Relax(k, n, run.Cost, null);
                    }
                // Двор цели закрыт и в него не допрыгнуть — пути нет, дальше не перебираем
                if (explored == YardCheckAt && Fenced(start, goal, target, g.ContainsKey))
                {
                    Fence = true;
                    return (null, explored, false);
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
                if (g.TryGetValue(n, out var old) && old <= total)
                    return;
                g[n] = total;
                parent[n] = k;
                if (twice is { } t)
                    _leaps[(k, n)] = t;
                else
                    _leaps.Remove((k, n));
                open.Push(total + H(there), n, total);
            }

            float H((float X, float Y) p) => (float)Math.Sqrt((p.X - target.X) * (p.X - target.X) + (p.Y - target.Y) * (p.Y - target.Y));
        }
    }
}
