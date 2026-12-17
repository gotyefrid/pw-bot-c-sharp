using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Notes.Core.GameFiles;
using Notes.Core.World;

namespace Notes.Core.Travel;

/// <summary>
/// Местность: всё, что мозг и путь спрашивают о мире, не двигая перса, — высота земли, полы в столбе, опора, этаж, где встать,
/// вода и суша. Источник — файлы карты (<see cref="MapFiles"/>: тела читаются квадратами по мере надобности) или простые данные
/// для проверок без игры.
/// <para>
/// Полы столба над (x; y): рельеф или поверхность воды (вода мельче <see cref="WetDepth"/> — суша), если их не накрывает тело
/// модели, и верх каждого отрезка тел моделей над точкой не ниже рельефа (тело ниже рельефа — под землёй, начало пандуса в
/// земле). Тела, касающиеся по высоте, — одно целое (стена на плите: под стеной пола нет). Деревья полом не бывают и потолка
/// не дают (крона); трос — не пол, но мешает телу (<see cref="ConvexBrush.Wire"/>).
/// </para>
/// Из любых потоков: квадрат тел строится один раз, рабочие массивы — свои у каждого потока.
/// </summary>
public sealed class Land
{
    /// <summary>Мельче этого (м) — суша: у кромки рельеф и вода из файлов расходятся на сантиметры.</summary>
    public const float WetDepth = 0.1f;

    /// <summary>
    /// Суша — и воды ближе стольких метров нет: наземный пет появляется рядом с персом, бывает — в воде (03.12: вода в 1 м — пет
    /// «не подтвердился» раз за разом). 5 м — с запасом, согласовано с владельцем.
    /// </summary>
    public const float ShoreRadius = 5f;

    /// <summary>Дальше этого сухое место не ищем, м (<see cref="NearestDry"/>).</summary>
    public const float DrySearch = 40f;

    // Тела ближе по высоте — одно тело (стопка), м
    private const float MergeGap = 0.01f;
    // Тело, которое начинается ниже этого над рельефом (водой), накрывает его: пол — верх тела, м
    private const float CoverGap = 0.05f;
    // Высота перса из памяти чуть врёт: пол под ним — не выше ног на столько, м
    private const float FeetSlack = 0.3f;
    // Пол цели может быть выше её высоты на столько (высоту цели задают с запасом вниз: «221» на площадке 221,82), м
    private const float GoalAbove = 1f;
    // Крутизна рельефа — по высотам на столько в четыре стороны, м
    private const float SlopeStep = 0.5f;
    // Опора по кругу — узлы сетки такого шага (от центра), м: 21 точка в круге 0,5 м
    private const float FootStep = 0.25f;

    private readonly Func<float, float, float?> _ground;
    private readonly MapFiles? _map;
    private readonly Func<int, IReadOnlyList<ConvexBrush>?>? _stored;
    private readonly TileCache<BodyIndex>? _quads;
    private readonly BodyIndex? _bodies;
    private SceneWater? _water;

    /// <summary>Дуга прыжка карты: на подземельях с ограничением прыжка — ниже (<see cref="MapFiles.Jumps"/>); простые данные — обычная.</summary>
    public JumpArc Jumps { get; init; } = JumpArc.Normal;

    [ThreadStatic] private static List<Solid>? _solids;
    [ThreadStatic] private static Floor[]? _column;
    [ThreadStatic] private static ConvexBrush[]?[]? _around;
    [ThreadStatic] private static (Land? Owner, int Quad, BodyIndex? Index) _lastQuad;

    /// <summary>
    /// Местность по файлам карты: тела квадрата индексируются при первом вопросе о нём. Тела — из склада
    /// (<paramref name="stored"/>, <see cref="NavStore.BodiesFor"/>: доли секунды), а нет там — из файлов игры (свои и соседних
    /// квадратов: до 20 с).
    /// </summary>
    public Land(MapFiles map, Func<int, IReadOnlyList<ConvexBrush>?>? stored = null)
    {
        _map = map;
        _stored = stored;
        _ground = map.Terrain.GroundAt;
        Jumps = map.Jumps;
        // Индексы — стольких же последних квадратов, сколько тел держит MapFiles
        _quads = new TileCache<BodyIndex>(16);
    }

    /// <summary>Местность из простых данных (проверки без игры): высота земли (null — не знаем), тела, вода (null — суша).</summary>
    public Land(Func<float, float, float?> ground, IEnumerable<ConvexBrush> bodies, SceneWater? water = null)
    {
        _ground = ground;
        _water = water ?? SceneWater.None;
        var list = new List<ConvexBrush>(bodies);
        float minX = float.MaxValue, minY = float.MaxValue, maxX = float.MinValue, maxY = float.MinValue;
        foreach (var b in list)
        {
            var pad = Pad(b);
            (minX, minY) = (Math.Min(minX, b.MinX - pad), Math.Min(minY, b.MinY - pad));
            (maxX, maxY) = (Math.Max(maxX, b.MaxX + pad), Math.Max(maxY, b.MaxY + pad));
        }
        _bodies = list.Count == 0 ? BodyIndex.Empty : new BodyIndex(list, minX, minY, maxX, maxY);
    }

    private SceneWater Water => _water ??= _map!.Water;

    /// <summary>
    /// Читать заранее: квадраты, которые задевает прямоугольник мира, читаются в фоне (тела, рельеф, вода) — первый вопрос о новом
    /// квадрате иначе ждёт чтения тел секунды. Уже прочитанные и читающиеся не трогает.
    /// </summary>
    public void Prepare(float minX, float minY, float maxX, float maxY)
    {
        if (_map is null)
            return;
        foreach (var quad in _map.QuadsIn(minX, minY, maxX, maxY))
            if (!_quads!.Contains(quad))
                Task.Run(() =>
                {
                    var (x0, y0, x1, y1) = _map.QuadBounds(quad);
                    _map.Terrain.GroundAt((x0 + x1) / 2, (y0 + y1) / 2);
                    _ = Water;
                    _quads.GetOrAdd(quad, IndexQuad);
                });
    }

    /// <summary>Квадраты прямоугольника прочитаны: вопросы о них быстрые (<see cref="Prepare"/>). Местность из данных — всегда.</summary>
    public bool Ready(float minX, float minY, float maxX, float maxY)
        => _map is null || _map.QuadsIn(minX, minY, maxX, maxY).All(_quads!.IsReady);

    /// <summary>Высота рельефа; null — за краем карты или рельефа не знаем.</summary>
    public float? GroundAt(float x, float y) => _ground(x, y);

    /// <summary>Земля для полёта: рельеф или поверхность воды над ним (в воду в полёте не влететь); null — рельефа не знаем.</summary>
    public float? AirGroundAt(float x, float y) => _ground(x, y) is { } g ? Math.Max(g, Water.SurfaceAt(x, y) ?? g) : null;

    /// <summary>Высота поверхности воды; null — воды здесь нет.</summary>
    public float? WaterSurface(float x, float y) => Water.SurfaceAt(x, y);

    /// <summary>Полы столба над (x; y) снизу вверх; пусто — встать негде (тело до неба) или рельефа не знаем.</summary>
    public IReadOnlyList<Floor> Floors(float x, float y)
    {
        var count = FillColumn(x, y, true);
        var result = new Floor[count];
        Array.Copy(_column!, result, count);
        return result;
    }

    /// <summary>
    /// На чём стоит перс с центром в (x; y) и ногами на высоте около <paramref name="h"/>: выше всего пол для стояния не выше
    /// h + <see cref="HostBody.StepHeight"/> — рельеф и вода под центром, верх моделей — в круге <see cref="HostBody.FootRadius"/>
    /// (перс не проваливается между ступенями и не падает с края плиты, пока центр чуть за краем). Вода — опора и снизу: из-под
    /// воды перс всплывает. null — опоры нет (внутри тела).
    /// </summary>
    public Floor? Support(float x, float y, float h)
    {
        Floor? best = null;
        var count = FillColumn(x, y, false);
        for (var i = 0; i < count; i++)
            Consider(_column![i], h, ref best);

        const float r = HostBody.FootRadius;
        if (ModelsNear(x, y, r))
            for (var i = -2; i <= 2; i++)
                for (var j = -2; j <= 2; j++)
                {
                    if ((i == 0 && j == 0) || i * i + j * j > 4)
                        continue;
                    count = FillColumn(x + i * FootStep, y + j * FootStep, false);
                    for (var k = 0; k < count; k++)
                        if (_column![k].Kind == FloorKind.Model)
                            Consider(_column[k], h, ref best);
                }
        // Крутизну рельефа считаем только у ответа: опору спрашивают часто, а без неё столб втрое дешевле
        return best is { Kind: FloorKind.Ground } ground ? ground with { Slope = GroundSlope(x, y) } : best;
    }

    /// <summary>
    /// Этаж: пол для стояния в столбе над (x; y), ближайший к высоте <paramref name="h"/> (точки пути сетки — с высотой неточной:
    /// настоящая высота — у этого пола). null — встать негде.
    /// </summary>
    public Floor? FloorNear(float x, float y, float h)
    {
        Floor? best = null;
        foreach (var floor in Floors(x, y))
            if (floor.Standable && (best is not { } have || Math.Abs(floor.Height - h) < Math.Abs(have.Height - h)))
                best = floor;
        return best;
    }

    /// <summary>
    /// Пол цели с высотой <paramref name="h"/>: опора не выше h + 0,3 (высота из памяти чуть врёт) или пол над целью не выше +1 м —
    /// какой ближе к h (высоту цели задают с запасом вниз: «221» на площадке 221,82 — площадка, а не рельеф под ней). Ни того, ни
    /// другого (высота внутри тела: задана по рельефу, а там плита) — ближайший к h пол (<see cref="FloorNear"/>). null — встать негде.
    /// </summary>
    public Floor? GoalFloor(float x, float y, float h)
    {
        var best = Support(x, y, h - (HostBody.StepHeight - FeetSlack));
        foreach (var floor in Floors(x, y))
            if (floor.Standable && floor.Height > h + FeetSlack && floor.Height <= h + GoalAbove
                && (best is not { } b || Math.Abs(floor.Height - h) < Math.Abs(b.Height - h)))
                best = floor;
        return best ?? FloorNear(x, y, h);
    }

    /// <summary>
    /// Можно ли встать в (x; y), придя туда с ногами около <paramref name="h"/>: пол под ногами (не выше h + 0,3; ниже — сходим на
    /// него) — не вода, рельеф не круче <see cref="HostBody.MaxGroundSlope"/>, тело перса ни во что не упирается (камень, дом,
    /// дерево, трос). Высота пола; null — нельзя.
    /// </summary>
    public float? Footing(float x, float y, float h)
    {
        if (Support(x, y, h - (HostBody.StepHeight - FeetSlack)) is not { } floor || floor.Kind == FloorKind.Water)
            return null;
        if (floor.Kind == FloorKind.Ground && floor.Slope > HostBody.MaxGroundSlope)
            return null;
        return Blocked(x, y, floor.Height) ? null : floor.Height;
    }

    /// <summary><see cref="Footing"/> на этаже, ближайшем к высоте <paramref name="h"/> (<see cref="FloorNear"/>): встать у цели на её этаже.</summary>
    public float? FootingNear(float x, float y, float h) => FloorNear(x, y, h) is { } floor ? Footing(x, y, floor.Height) : null;

    /// <summary>
    /// Глубина воды под точкой, м: 0 — суша (или мельче <see cref="WetDepth"/>); null — рельефа не знаем. С высотой ног
    /// <paramref name="h"/> — от пола под ногами (с полёта — куда сядем): на настиле над водой суша (лодка у причала 1.3.6
    /// (1794,5; 1090): настил 218,54, вода 216,00 — по рельефу «в воде» на 12 м). Без высоты — от рельефа.
    /// </summary>
    public float? WaterDepth(float x, float y, float? h = null)
    {
        if (_ground(x, y) is not { } ground)
            return null;
        if (Water.SurfaceAt(x, y) is not { } surface)
            return 0;
        var bottom = h is { } feet && Support(x, y, feet) is { Kind: FloorKind.Model } floor ? Math.Max(ground, floor.Height) : ground;
        var depth = surface - bottom;
        return depth >= WetDepth ? depth : 0;
    }

    /// <summary>
    /// Перс с ногами на высоте <paramref name="h"/> в воде — по файлам: память показывает воду только на 1.4.6 и только «плывёт», а
    /// по колено перс в ней «на земле» (наземного пета сервер уже не даёт). В полёте не спрашивать. null — рельефа не знаем.
    /// </summary>
    public bool? InWater(float x, float y, float h) => WaterDepth(x, y, h) is { } depth ? depth > 0 : null;

    /// <summary>
    /// Есть ли вода ближе <paramref name="radius"/> м от точки (под ней или вокруг: кольца через метр, 16 направлений); с высотой ног
    /// <paramref name="h"/> — как <see cref="WaterDepth"/> (с моста вода под ним не в счёт). null — рельефа под точкой не знаем.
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

    /// <summary>
    /// Ближайшая суша вокруг <paramref name="from"/>: кольца через 5 м до <paramref name="search"/> м, 24 направления; суша — и воды
    /// ближе <paramref name="clear"/> м нет (там садятся звать наземного пета). На кольце — место с самой большой оценкой
    /// <paramref name="score"/> (не меньше <paramref name="minScore"/>; например, дальше от зон агра), без оценки — первое. Высота
    /// ответа — как у <paramref name="from"/> (лететь туда и садиться). Где рельефа не знаем — суша. null — суши не нашли.
    /// </summary>
    public Position? NearestDry(Position from, float search = DrySearch, Func<float, float, float>? score = null,
        float minScore = float.MinValue, float clear = ShoreRadius)
    {
        const int directions = 24;
        for (var r = 5f; r <= search; r += 5f)
        {
            Position? best = null;
            var bestScore = minScore;
            for (var i = 0; i < directions; i++)
            {
                var angle = 2 * Math.PI * i / directions;
                var x = from.X + r * (float)Math.Cos(angle);
                var y = from.Y + r * (float)Math.Sin(angle);
                var s = score?.Invoke(x, y) ?? 0;
                if (s < bestScore || (clear <= 0 ? WaterDepth(x, y, from.Height) > 0 : WaterWithin(x, y, clear, from.Height) == true))
                    continue;
                if (score is null)
                    return new Position(x, from.Height, y);
                (best, bestScore) = (new Position(x, from.Height, y), s);
            }
            if (best is not null)
                return best;
        }
        return null;
    }

    /// <summary>
    /// Тело перса с ногами на <paramref name="feet"/> над (x; y) задевает тело модели, дерево или трос: три шара радиуса
    /// <see cref="HostBody.Radius"/> — нижний низом на 0,5 м над ногами (ниже — уступ, его берём шагом), верхний верхом на росте,
    /// средний посередине.
    /// </summary>
    public bool Blocked(float x, float y, float feet) => Blocked(x, y, feet, HostBody.Radius);

    /// <summary>
    /// <see cref="Blocked(float, float, float)"/> шарами радиуса <paramref name="r"/> (меньше 16 м): дуга прыжка — коробкой перса
    /// с углами (сервер откидывает, если коробка задела тело), а не шаром тела.
    /// </summary>
    public bool Blocked(float x, float y, float feet, float r)
    {
        float knee = feet + 0.5f + r, head = Math.Max(knee, feet + HostBody.Height - r), waist = (knee + head) / 2;
        var cells = Around(x, y, r);
        foreach (var cell in cells)
        {
            if (cell is null)
                break;
            foreach (var body in cell)
                if (body.Contains(x, knee, y, r) || body.Contains(x, waist, y, r) || body.Contains(x, head, y, r))
                    return true;
        }
        return false;
    }

    /// <summary>
    /// Ни одно тело (модель, дерево, трос — раздутый) не заходит коробкой в квадрат ±<paramref name="r"/> вокруг (x; y) между высотами
    /// <paramref name="low"/> и <paramref name="high"/>: там ни пола модели, ни преграды — дуга прыжка и бег не спрашивают столб
    /// (по коробкам тел — в разы дешевле <see cref="Support"/> и <see cref="Blocked(float, float, float, float)"/>).
    /// </summary>
    public bool Bare(float x, float y, float r, float low, float high)
    {
        foreach (var cell in Around(x, y, r))
        {
            if (cell is null)
                break;
            foreach (var body in cell)
            {
                var pad = Pad(body);
                if (body.MaxX + pad >= x - r && body.MinX - pad <= x + r && body.MaxY + pad >= y - r && body.MinY - pad <= y + r
                    && body.MaxHeight + pad >= low && body.MinHeight - pad <= high)
                    return false;
            }
        }
        return true;
    }

    private static void Consider(Floor floor, float h, ref Floor? best)
    {
        if (floor.Standable && (floor.Kind == FloorKind.Water || floor.Height <= h + HostBody.StepHeight)
            && (best is null || floor.Height > best.Value.Height))
            best = floor;
    }

    // Полы столба — в рабочий массив потока (_column), число полов в ответе: столбы спрашивают тысячами, без лишних списков
    private int FillColumn(float x, float y, bool slope)
    {
        var solids = Solids(x, y);
        var floors = _column is { } have && have.Length > solids.Count ? have : _column = new Floor[solids.Count + 8];
        var count = 0;
        var baseFloor = Base(x, y, slope);
        if (baseFloor is { } b)
        {
            var covered = false;
            foreach (var s in solids)
                covered |= s.Low < b.Height + CoverGap && s.High >= b.Height;
            if (!covered)
                floors[count++] = b with { Clearance = ClearanceAbove(solids, b.Height) };
        }
        // Отрезки отсортированы и не касаются друг друга: верхи — по возрастанию; ниже рельефа (воды) — под землёй
        foreach (var s in solids)
            if (baseFloor is not { } under || s.High >= under.Height)
                floors[count++] = new Floor(s.High, FloorKind.Model, s.Slope, ClearanceAbove(solids, s.High));
        return count;
    }

    private static float ClearanceAbove(List<Solid> solids, float h)
    {
        foreach (var s in solids)
            if (s.Low > h + MergeGap)
                return s.Low - h;
        return float.PositiveInfinity;
    }

    // Рельеф или вода над ним (мельче WetDepth — рельеф); null — рельефа не знаем
    private Floor? Base(float x, float y, bool slope)
    {
        if (_ground(x, y) is not { } ground)
            return null;
        if (Water.SurfaceAt(x, y) is { } surface && surface - ground >= WetDepth)
            return new Floor(surface, FloorKind.Water, 0, float.PositiveInfinity);
        return new Floor(ground, FloorKind.Ground, slope ? GroundSlope(x, y) : 0, float.PositiveInfinity);
    }

    // Крутизна рельефа (в воде — её ровной поверхности), градусы: перепад по x и по y на полметра в обе стороны
    private float GroundSlope(float x, float y)
    {
        const float d = SlopeStep;
        if (Level(x - d, y) is not { } w || Level(x + d, y) is not { } e || Level(x, y - d) is not { } s || Level(x, y + d) is not { } n)
            return 0;
        float gx = (e - w) / (2 * d), gy = (n - s) / (2 * d);
        return (float)(Math.Atan(Math.Sqrt(gx * gx + gy * gy)) * 180 / Math.PI);
    }

    private float? Level(float x, float y)
        => _ground(x, y) is { } g && Water.SurfaceAt(x, y) is { } s && s - g >= WetDepth ? s : _ground(x, y);

    // Отрезки тел моделей на вертикали снизу вверх (деревья и тросы — не полы); касающиеся слиты в один, крутизна — у верхнего
    private List<Solid> Solids(float x, float y)
    {
        var solids = _solids ??= [];
        solids.Clear();
        if (Cell(x, y) is not { } cell)
            return solids;
        foreach (var body in cell)
        {
            if (!IsFloorBody(body) || body.VerticalSpan(x, y, out var slope) is not { } span)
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

    private static bool IsFloorBody(ConvexBrush body) => body.Kind == BrushKind.Model && !body.Wire;

    // Есть ли тело модели, задевающее коробкой квадрат вокруг (x; y): нет — опора по кругу та же, что под центром
    private bool ModelsNear(float x, float y, float r)
    {
        foreach (var cell in Around(x, y, r))
        {
            if (cell is null)
                break;
            foreach (var body in cell)
                if (IsFloorBody(body) && body.MaxX >= x - r && body.MinX <= x + r && body.MaxY >= y - r && body.MinY <= y + r)
                    return true;
        }
        return false;
    }

    // Клетки индекса, которые задевает квадрат со стороной 2r вокруг точки (r меньше клетки — их не больше четырёх, по углам):
    // массив потока, без повторов, в конце — null
    private ConvexBrush[]?[] Around(float x, float y, float r)
    {
        var cells = _around ??= new ConvexBrush[]?[5];
        var n = 0;
        Add(Cell(x - r, y - r));
        Add(Cell(x + r, y - r));
        Add(Cell(x - r, y + r));
        Add(Cell(x + r, y + r));
        cells[n] = null;
        return cells;

        void Add(ConvexBrush[]? cell)
        {
            if (cell is null)
                return;
            for (var i = 0; i < n; i++)
                if (ReferenceEquals(cells[i], cell))
                    return;
            cells[n++] = cell;
        }
    }

    private ConvexBrush[]? Cell(float x, float y)
    {
        if (_bodies is not null)
            return _bodies.At(x, y);
        if (_map!.Terrain.TileAt(x, y) is not { } quad)
            return null;
        // Прошлый квадрат потока: строитель переходов спрашивает столбы миллионами из 8 потоков, а счётчик свежести кеша квадратов
        // общий — его толкотня была заметной долей времени
        var last = _lastQuad;
        if (!ReferenceEquals(last.Owner, this) || last.Quad != quad)
            _lastQuad = last = (this, quad, _quads!.GetOrAdd(quad, IndexQuad));
        return last.Index!.At(x, y);
    }

    // Тела квадрата и заходящие в него из соседних — в клетках только его прямоугольника
    private BodyIndex IndexQuad(int quad)
    {
        var (minX, minY, maxX, maxY) = _map!.QuadBounds(quad);
        return new BodyIndex(_stored?.Invoke(quad) ?? AirMap.BodiesAround(_map, minX, minY, maxX, maxY), minX, minY, maxX, maxY);
    }

    // Трос раздут (ConvexBrush.WirePad) — лежит во всех клетках, которые задевает раздутый
    private static float Pad(ConvexBrush body) => body.Wire ? ConvexBrush.WirePad : 0;

    private readonly record struct Solid(float Low, float High, float Slope);

    /// <summary>
    /// Тела по клеткам 16 м прямоугольника: тело — в каждой клетке, которую задевает его коробка. Столб спрашивает одну клетку,
    /// а не все тела квадрата (в городе их десятки тысяч). Строится целиком, потом только читается.
    /// </summary>
    private sealed class BodyIndex
    {
        private const float Size = 16f;
        private readonly int _x0, _y0, _columns, _rows;
        private readonly ConvexBrush[]?[] _cells;

        public static readonly BodyIndex Empty = new([], 0, 0, -1, -1);

        public BodyIndex(IReadOnlyList<ConvexBrush> bodies, float minX, float minY, float maxX, float maxY)
        {
            (_x0, _y0) = (Index(minX), Index(minY));
            _columns = Math.Max(0, Index(maxX) - _x0 + 1);
            _rows = Math.Max(0, Index(maxY) - _y0 + 1);
            var lists = new List<ConvexBrush>?[_columns * _rows];
            foreach (var body in bodies)
            {
                var pad = Pad(body);
                int i0 = Math.Max(0, Index(body.MinX - pad) - _x0), i1 = Math.Min(_columns - 1, Index(body.MaxX + pad) - _x0);
                int j0 = Math.Max(0, Index(body.MinY - pad) - _y0), j1 = Math.Min(_rows - 1, Index(body.MaxY + pad) - _y0);
                for (var i = i0; i <= i1; i++)
                    for (var j = j0; j <= j1; j++)
                        (lists[i * _rows + j] ??= []).Add(body);
            }
            _cells = new ConvexBrush[]?[lists.Length];
            for (var k = 0; k < lists.Length; k++)
                _cells[k] = lists[k]?.ToArray();
        }

        public ConvexBrush[]? At(float x, float y)
        {
            int i = Index(x) - _x0, j = Index(y) - _y0;
            return (uint)i < (uint)_columns && (uint)j < (uint)_rows ? _cells[i * _rows + j] : null;
        }

        private static int Index(float v) => (int)Math.Floor(v / Size);
    }
}
