using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.GameFiles;
using Notes.Core.World;

namespace Notes.Core.Navigation;

/// <summary>Что видит бот в воздухе: высота земли и тела, сквозь которые не пролететь (камни, дома, деревья целиком).</summary>
public interface IAirSpace
{
    /// <summary>Высота земли; null — не знаем (квадрата нет): считаем, что земля не мешает.</summary>
    float? Ground(float x, float y);

    /// <summary>Шар перса радиуса <paramref name="radius"/> с центром в точке задевает тело.</summary>
    bool Blocked(float x, float h, float y, float radius);
}

/// <summary>
/// Вода над картой (по файлам клиента, <see cref="SceneWater"/>): у места, где её не знают (проверки без файлов), — нет. По земле
/// вода — ровное место на уровне поверхности (<see cref="GroundPathFinder"/>): для ходьбы не препятствие, только для наземного пета.
/// </summary>
public interface IWaterSpace
{
    /// <summary>Высота поверхности воды над точкой; null — воды нет. Вода там, где земля ниже поверхности.</summary>
    float? WaterSurface(float x, float y);
}

/// <summary>Шар, куда лучше не залетать: агр моба (радиус агра + запас).</summary>
/// <param name="Mob">Чей шар (WID): у идущего моба шаров несколько — вход в любой из них = одна драка; 0 — сам по себе.</param>
/// <param name="OnGround">Моб наземный: ходит только по земле, шар ездит с ним по земле и вверх не поднимается — над шаром безопасно
/// всегда, а сбоку моб может повернуть к нам. Рядом с таким шаром сбоку и ниже верха метр полёта дороже (<see cref="AirPathOptions.NearBand"/>).</param>
public readonly record struct AirDanger(Position Center, float Radius, string? Name = null, uint Mob = 0, bool OnGround = false)
{
    /// <summary>
    /// Во скольких мобов агр входим на прямой a→b (по шагам <paramref name="step"/> м): был снаружи всех шаров моба — стал внутри
    /// хоть одного. Каждый такой вход — драка; путь выбирает, где их меньше.
    /// </summary>
    public static int Entered(IReadOnlyList<AirDanger> dangers, Position a, Position b, float step = 1f, Func<float, float, float>? height = null)
    {
        if (dangers.Count == 0)
            return 0;
        var length = a.DistanceTo(b);
        var steps = Math.Max(1, (int)Math.Ceiling(length / step));
        var inside = Groups(dangers, a.X, a.Height, a.Y);
        var entered = 0;
        for (var i = 1; i <= steps; i++)
        {
            var t = (float)i / steps;
            float x = a.X + (b.X - a.X) * t, y = a.Y + (b.Y - a.Y) * t;
            var h = height?.Invoke(x, y) ?? a.Height + (b.Height - a.Height) * t;
            var now = Groups(dangers, x, h, y);
            foreach (var g in now)
                if (!inside.Contains(g))
                    entered++;
            inside = now;
        }
        return entered;
    }

    // Чьи шары содержат точку
    private static HashSet<long> Groups(IReadOnlyList<AirDanger> dangers, float x, float h, float y)
    {
        HashSet<long>? result = null;
        for (var i = 0; i < dangers.Count; i++)
            if (dangers[i].Inside(x, h, y))
                (result ??= []).Add(dangers[i].Mob != 0 ? dangers[i].Mob : -1 - i);
        return result ?? None;
    }

    private static readonly HashSet<long> None = [];

    public bool Inside(float x, float h, float y)
    {
        float dx = x - Center.X, dh = h - Center.Height, dy = y - Center.Y;
        return dx * dx + dh * dh + dy * dy < Radius * Radius;
    }

    /// <summary>
    /// Точка рядом с наземным мобом: по горизонтали не дальше <paramref name="band"/> м от края шара и ниже его верха (центр + радиус).
    /// Внутри шара — тоже «рядом». У не наземного — никогда.
    /// </summary>
    public bool Near(float x, float h, float y, float band)
    {
        if (!OnGround || band <= 0 || h >= Center.Height + Radius)
            return false;
        float dx = x - Center.X, dy = y - Center.Y, reach = Radius + band;
        return dx * dx + dy * dy < reach * reach;
    }

    /// <summary>
    /// Агрессивные живые мобы с известным радиусом агра — шары радиусом агра + <paramref name="margin"/> м. Наземный (<see cref="OnGround"/>) —
    /// кто живёт на земле и не летает (земля, земля + вода). Где живёт, неизвестно (поле не найдено для сервера) — тоже наземный: таких
    /// мобов больше всего, и ошибка в эту сторону стоит лишь чуть более длинного пути поверху, а в другую — подлёта сбоку к тому, кто
    /// может повернуть к нам. Летающий (поднимется к нам и над шаром) и водный — не наземные, для них всё как раньше.
    /// </summary>
    /// <param name="motion">Куда идут мобы: идущий — не шар, а «колбаса» шаров от того, где он сейчас, до того, где будет, когда
    /// мы с ним поравняемся (не дальше <see cref="Travel.MobMotion.MaxAhead"/> с); null — только где стоят сейчас.</param>
    /// <param name="from">Откуда идём (для времени до моба).</param>
    /// <param name="speed">Наша скорость, м/с.</param>
    public static IReadOnlyList<AirDanger> FromMobs(IEnumerable<NpcInfo> mobs, float margin, Travel.MobMotion? motion = null, Position? from = null,
        float speed = 5f)
    {
        var result = new List<AirDanger>();
        foreach (var m in mobs.Where(m => m is { Kind: NpcKind.Mob, IsDead: false, Aggressive: true, AggroRadius: > 0 }))
        {
            var radius = m.AggroRadius + margin;
            var onGround = m.Habitat is null || m.Lives(Habitat.Ground) && !m.Lives(Habitat.Air);
            result.Add(new AirDanger(m.Position, radius, m.Name, m.Wid, onGround));
            if (motion is null || from is not { } here)
                continue;
            var v = motion.Velocity(m.Wid);
            if (v.X == 0 && v.Y == 0 && v.Height == 0)
                continue;
            // Пока дойдём до края его агра, моб пройдёт столько; шаги — по полрадиуса, чтобы между шарами не было щелей
            var ahead = Math.Min(Travel.MobMotion.MaxAhead, Math.Max(0, here.DistanceTo(m.Position) - radius) / Math.Max(1f, speed));
            var travel = (float)Math.Sqrt(v.X * v.X + v.Y * v.Y + v.Height * v.Height) * ahead;
            var steps = (int)Math.Ceiling(travel / (radius / 2));
            for (var i = 1; i <= steps; i++)
            {
                var t = ahead * i / steps;
                result.Add(new AirDanger(new Position(m.Position.X + v.X * t, m.Position.Height + v.Height * t, m.Position.Y + v.Y * t), radius, m.Name, m.Wid,
                    onGround));
            }
        }
        return result;
    }
}

/// <summary>Настройки полётного пути.</summary>
public sealed record AirPathOptions
{
    /// <summary>Не ниже этого над землёй, м (кроме подлёта к началу и концу пути).</summary>
    public float Clearance { get; init; } = 3f;

    /// <summary>Перс в полёте — шар такого радиуса: на столько держимся от камней, домов и деревьев, м.</summary>
    public float BodyRadius { get; init; } = 1.5f;

    /// <summary>
    /// Во сколько раз метр вверх дороже метра вперёд. Замер 30.11 (Comeback 1.3.6, Probe speed): в полёте скорость одна во все
    /// стороны — 5,5 м/с вперёд, вверх, вниз и наискосок (вектор, не сумма), поэтому 1: самый короткий путь и есть самый быстрый.
    /// Больше 1 — путь охотнее обходит сбоку, чем поднимается.
    /// </summary>
    public float ClimbCost { get; init; } = 1f;

    /// <summary>Шары агра, которые облетать (пусто — не облетаем).</summary>
    public IReadOnlyList<AirDanger> Dangers { get; init; } = [];

    /// <summary>Во сколько раз метр внутри шара агра дороже обычного: насквозь — только если обход совсем далёкий.</summary>
    public float DangerCost { get; init; } = 20f;

    /// <summary>
    /// Вход в агр ещё одного моба — как столько метров крюка: сквозь агр — только если обхода в разумных пределах нет, и тогда —
    /// через как можно меньше мобов (каждый — драка).
    /// </summary>
    public float EntryCost { get; init; } = 300f;

    /// <summary>
    /// Полоса у наземного моба (<see cref="AirDanger.OnGround"/>), м: столько по горизонтали от края шара агра, ниже его верха. Моб
    /// ходит по земле и может повернуть к нам сбоку, а над шаром безопасно всегда — путь охотнее идёт поверху. 0 — полосы нет.
    /// Сам шар не меняется: это агр из файлов игры, полоса — только цена.
    /// </summary>
    public float NearBand { get; init; } = 10f;

    /// <summary>
    /// Во сколько раз метр в полосе у наземного моба (<see cref="NearBand"/>) дороже обычного: сбоку — только если поверху сильно
    /// дальше (скала, мост, потолок).
    /// </summary>
    public float NearCost { get; init; } = 3f;

    /// <summary>
    /// Потолок полёта во всей игре, как в памяти: 71 по высоте на экране игры (на экране — память / 10; выше 72 игра не пускает,
    /// берём на 1 ниже). Высота абсолютная, не от земли. Проверить на другом клиенте: взлететь до упора, посмотреть высоту.
    /// </summary>
    public const float MapCeiling = 710f;

    /// <summary>Выше не летать (потолок карты), м; null — без потолка.</summary>
    public float? Ceiling { get; init; } = MapCeiling;

    /// <summary>
    /// Высота перелёта, м (абсолютная, как у перса); null — не держим, летим как короче. Путь набирает её по пути, держит, облетая
    /// препятствия, и снижается к цели; ниже неё метр дороже в <see cref="LowCost"/> раз. Короткий перелёт (по горизонтали меньше
    /// <see cref="CruiseRatio"/> подъёмов до неё) — без неё: подъём не окупится.
    /// </summary>
    public float? Cruise { get; init; }

    /// <summary>Во сколько раз метр ниже высоты перелёта дороже обычного.</summary>
    public float LowCost { get; init; } = 2f;

    /// <summary>Перелёт по горизонтали короче стольких подъёмов до высоты перелёта — без неё.</summary>
    public const float CruiseRatio = 2f;

    /// <summary>Больше клеток не перебирать — пути нет.</summary>
    public int MaxExplored { get; init; } = 400_000;
}

/// <summary>Полётный путь: точки по порядку (первая — откуда, последняя — куда) или причина, почему пути нет.</summary>
public sealed record AirPathResult(IReadOnlyList<Position> Points, string? Problem, int Explored)
{
    public bool Found => Problem is null;

    /// <summary>Шаг сетки поиска (по земле), м; 0 — прямая, сетку не строили.</summary>
    public float Cell { get; init; }

    public float Length => Segments().Sum(s => Distance(s.A, s.B));

    /// <summary>Набор высоты по пути, м.</summary>
    public float Climb => Segments().Sum(s => Math.Max(0, s.B.Height - s.A.Height));

    private IEnumerable<(Position A, Position B)> Segments() => Points.Zip(Points.Skip(1), (a, b) => (a, b));

    public static float Distance(Position a, Position b)
    {
        float dx = a.X - b.X, dh = a.Height - b.Height, dy = a.Y - b.Y;
        return (float)Math.Sqrt(dx * dx + dh * dh + dy * dy);
    }
}

/// <summary>
/// Путь в полёте в обход рельефа (гор, холмов), камней, домов и деревьев и, если просят, шаров агра мобов: прямая свободна —
/// прямая; иначе поиск A* по объёмной сетке вокруг начала и цели (26 соседей), цена — длина (подъём можно сделать дороже, <see cref="AirPathOptions.ClimbCost"/>)
/// + метры в агре дороже (<see cref="AirPathOptions.DangerCost"/>) + метры сбоку от наземного моба дороже (<see cref="AirPathOptions.NearBand"/>).
/// Так сам выходит выбор «над горой или сбоку»: что дешевле.
/// Потом из пути оставляются самые дальние точки, до которых видно по прямой — выходят несколько отрезков.
/// <para>
/// Начало и цель могут быть у самой земли (перс стоит, ресурс лежит): у них запас над землёй не нужен — подлёт к ним свободен,
/// если не задевает землю и тела.
/// </para>
/// </summary>
public sealed class AirPathFinder(IAirSpace space, AirPathOptions? options = null)
{
    /// <summary>Шаг проверки прямой, м.</summary>
    private const float SampleStep = 1f;

    // У начала и конца пути можно ниже запаса — до самой земли (перс стоит, ресурс лежит; высоты в файле и у перса расходятся на дециметры)
    private const float NearGround = -1f;

    public AirPathOptions Options { get; } = options ?? new AirPathOptions();

    public AirPathResult Find(Position from, Position to)
    {
        var o = Options;
        var flat = (float)Math.Sqrt((to.X - from.X) * (to.X - from.X) + (to.Y - from.Y) * (to.Y - from.Y));
        // Высота перелёта: не выше потолка; короткий перелёт — без неё
        if (o.Cruise is { } cruise)
        {
            cruise = Math.Min(cruise, o.Ceiling ?? cruise);
            var climb = cruise - Math.Max(from.Height, to.Height);
            var keep = climb > 0 && flat >= climb * AirPathOptions.CruiseRatio;
            if (!keep || cruise != o.Cruise)
                return new AirPathFinder(space, o with { Cruise = keep ? cruise : null }).Find(from, to);
        }
        if (SegmentFree(from, to, true, true) && DangerLength(from, to) <= 0 && LowLength(from, to) <= 0 && NearLength(from, to) <= 0)
            return new AirPathResult([from, to], null, 0);

        var grid = new Grid(this, from, to, flat);
        if (grid.Cells > 40_000_000)
            return new AirPathResult([], $"слишком далеко: {flat:0} м", 0);

        if (grid.Anchor(from, true) is not { } start)
            return new AirPathResult([], "от начала некуда взлететь (вокруг земля или препятствия)", 0) { Cell = grid.Step };
        if (grid.Anchor(to, false) is not { } goal)
            return new AirPathResult([], "к цели не подлететь (вокруг земля или препятствия)", 0) { Cell = grid.Step };

        var (cells, explored) = grid.Search(start, goal, o.MaxExplored);
        if (cells is null)
            return new AirPathResult([], explored >= o.MaxExplored ? $"пути нет: перебрано {explored} клеток" : "пути нет: всё закрыто", explored)
                { Cell = grid.Step };

        var raw = new List<Position> { from };
        raw.AddRange(cells.Select(grid.Center));
        raw.Add(to);
        return new AirPathResult(Smooth(raw), null, explored) { Cell = grid.Step };
    }

    /// <summary>Пролёт по прямой свободен: не ниже запаса над землёй (у отмеченных концов — у самой земли) и не сквозь тела.</summary>
    public bool SegmentFree(Position a, Position b, bool nearA, bool nearB)
    {
        var length = AirPathResult.Distance(a, b);
        var steps = Math.Max(1, (int)Math.Ceiling(length / SampleStep));
        // У концов, отмеченных «у земли», запас над землёй растёт от 0 до полного за столько метров
        var ramp = Options.Clearance * 3;
        for (var i = 0; i <= steps; i++)
        {
            var t = (float)i / steps;
            var x = a.X + (b.X - a.X) * t;
            var h = a.Height + (b.Height - a.Height) * t;
            var y = a.Y + (b.Y - a.Y) * t;
            var fromA = length * t;
            var fromB = length - fromA;
            var need = Options.Clearance;
            if (nearA)
                need = Math.Min(need, NearGround + Options.Clearance * fromA / ramp);
            if (nearB)
                need = Math.Min(need, NearGround + Options.Clearance * fromB / ramp);
            if (space.Ground(x, y) is { } ground && h < ground + need)
                return false;
            // Тела: у самого конца (ресурс бывает вплотную к камню) — без раздувания
            var body = (nearA && fromA < Options.BodyRadius * 2) || (nearB && fromB < Options.BodyRadius * 2) ? 0 : Options.BodyRadius;
            if (space.Blocked(x, h, y, body))
                return false;
        }
        return true;
    }

    /// <summary>Сколько метров прямой проходит внутри шаров агра.</summary>
    public float DangerLength(Position a, Position b)
    {
        if (Options.Dangers.Count == 0)
            return 0;
        var length = AirPathResult.Distance(a, b);
        var steps = Math.Max(1, (int)Math.Ceiling(length / SampleStep));
        var inside = 0;
        for (var i = 0; i < steps; i++)
        {
            var t = (i + 0.5f) / steps;
            if (InDanger(a.X + (b.X - a.X) * t, a.Height + (b.Height - a.Height) * t, a.Y + (b.Y - a.Y) * t))
                inside++;
        }
        return length * inside / steps;
    }

    /// <summary>Сколько метров прямой в полосе у наземных мобов (<see cref="AirPathOptions.NearBand"/>); полосы нет или она не дороже — 0.</summary>
    public float NearLength(Position a, Position b)
    {
        if (Options.Dangers.Count == 0 || Options.NearBand <= 0 || Options.NearCost <= 1)
            return 0;
        var length = AirPathResult.Distance(a, b);
        var steps = Math.Max(1, (int)Math.Ceiling(length / SampleStep));
        var near = 0;
        for (var i = 0; i < steps; i++)
        {
            var t = (i + 0.5f) / steps;
            if (InNear(a.X + (b.X - a.X) * t, a.Height + (b.Height - a.Height) * t, a.Y + (b.Y - a.Y) * t))
                near++;
        }
        return length * near / steps;
    }

    /// <summary>Сколько метров прямой ниже высоты перелёта (0 — её нет).</summary>
    public float LowLength(Position a, Position b)
    {
        if (Options.Cruise is not { } cruise)
            return 0;
        var length = AirPathResult.Distance(a, b);
        var steps = Math.Max(1, (int)Math.Ceiling(length / SampleStep));
        var low = 0;
        for (var i = 0; i < steps; i++)
            if (a.Height + (b.Height - a.Height) * (i + 0.5f) / steps < cruise - LowSlack)
                low++;
        return length * low / steps;
    }

    // Ниже высоты перелёта на столько — ещё не «ниже» (сетка по высоте — слоями)
    private const float LowSlack = 2f;

    private bool InDanger(float x, float h, float y)
    {
        foreach (var d in Options.Dangers)
            if (d.Inside(x, h, y))
                return true;
        return false;
    }

    private bool InNear(float x, float h, float y)
    {
        foreach (var d in Options.Dangers)
            if (d.Near(x, h, y, Options.NearBand))
                return true;
        return false;
    }

    // Из пути — самые дальние видимые точки: срезать можно, если прямая свободна и в агре, в полосе у наземных мобов и ниже высоты
    // перелёта по ней не дольше, чем по срезаемому куску
    private List<Position> Smooth(List<Position> raw)
    {
        var result = new List<Position> { raw[0] };
        var i = 0;
        while (i < raw.Count - 1)
        {
            var next = i + 1;
            for (var j = raw.Count - 1; j > i + 1; j--)
            {
                if (!SegmentFree(raw[i], raw[j], i == 0, j == raw.Count - 1))
                    continue;
                var along = 0f;
                for (var k = i; k < j; k++)
                    along += DangerLength(raw[k], raw[k + 1]);
                var entries = 0;
                for (var k = i; k < j; k++)
                    entries += AirDanger.Entered(Options.Dangers, raw[k], raw[k + 1]);
                var low = 0f;
                for (var k = i; k < j; k++)
                    low += LowLength(raw[k], raw[k + 1]);
                var near = 0f;
                for (var k = i; k < j; k++)
                    near += NearLength(raw[k], raw[k + 1]);
                if (DangerLength(raw[i], raw[j]) <= along + 0.5f && AirDanger.Entered(Options.Dangers, raw[i], raw[j]) <= entries
                    && LowLength(raw[i], raw[j]) <= low + 0.5f && NearLength(raw[i], raw[j]) <= near + 0.5f)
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

    /// <summary>Объёмная сетка вокруг начала и цели: по земле шаг <see cref="Step"/>, по высоте <see cref="Layer"/>.</summary>
    private sealed class Grid
    {
        private readonly AirPathFinder _finder;
        private readonly float _minX, _minY, _base;
        private readonly int _nx, _ny, _nz;
        private readonly sbyte[] _free; // 0 — не смотрели, 1 — свободно, -1 — занято
        private readonly float[] _ground; // по столбцам; NaN — земли не знаем

        public Grid(AirPathFinder finder, Position from, Position to, float flat)
        {
            _finder = finder;
            var o = finder.Options;
            Step = Clamp(flat / 60, 4, 24);
            Layer = Clamp(Step / 2, 2, 8);
            var margin = Clamp(flat * 0.4f, 40, 400);
            _minX = Math.Min(from.X, to.X) - margin;
            _minY = Math.Min(from.Y, to.Y) - margin;
            _nx = (int)Math.Ceiling((Math.Max(from.X, to.X) + margin - _minX) / Step) + 1;
            _ny = (int)Math.Ceiling((Math.Max(from.Y, to.Y) + margin - _minY) / Step) + 1;

            // Земля по столбцам — самая высокая из центра и углов клетки: между узлами сетки гора не должна «пропасть»
            _ground = new float[_nx * _ny];
            float low = Math.Min(from.Height, to.Height), high = Math.Max(from.Height, to.Height);
            for (var i = 0; i < _nx; i++)
                for (var j = 0; j < _ny; j++)
                {
                    var x = _minX + i * Step;
                    var y = _minY + j * Step;
                    var g = float.NaN;
                    foreach (var (dx, dy) in Probe)
                        if (finder.Ground(x + dx * Step, y + dy * Step) is { } h)
                            g = float.IsNaN(g) ? h : Math.Max(g, h);
                    _ground[i * _ny + j] = g;
                    if (!float.IsNaN(g))
                    {
                        low = Math.Min(low, g + o.Clearance);
                        high = Math.Max(high, g + o.Clearance);
                    }
                }

            _base = (float)Math.Floor(low);
            if (o.Cruise is { } cruise)
                high = Math.Max(high, cruise);
            // Над шаром наземного моба (в пределах сетки) — место, чтобы его перелететь: иначе сетка ниже его верха и поверху не пройти
            if (o.NearBand > 0 && o.NearCost > 1)
                foreach (var d in o.Dangers)
                    if (d.OnGround && d.Center.X + d.Radius > _minX && d.Center.Y + d.Radius > _minY
                        && d.Center.X - d.Radius < _minX + (_nx - 1) * Step && d.Center.Y - d.Radius < _minY + (_ny - 1) * Step)
                        high = Math.Max(high, d.Center.Height + d.Radius);
            var top = high + Step * 3;
            if (o.Ceiling is { } ceiling)
                top = Math.Min(top, Math.Max(ceiling, Math.Max(from.Height, to.Height)));
            _nz = Math.Max(1, (int)Math.Ceiling((top - _base) / Layer) + 1);
            Cells = (long)_nx * _ny * _nz;
            _free = Cells <= 40_000_000 ? new sbyte[Cells] : [];
        }

        private static readonly (float, float)[] Probe = [(0, 0), (-0.5f, -0.5f), (0.5f, -0.5f), (-0.5f, 0.5f), (0.5f, 0.5f)];

        public float Step { get; }
        public float Layer { get; }
        public long Cells { get; }

        public Position Center(int k)
        {
            var (i, j, l) = Split(k);
            return new Position(_minX + i * Step, _base + l * Layer, _minY + j * Step);
        }

        private (int I, int J, int L) Split(int k) => (k / (_ny * _nz), k / _nz % _ny, k % _nz);
        private int Key(int i, int j, int l) => (i * _ny + j) * _nz + l;

        private bool Free(int k)
        {
            if (_free[k] != 0)
                return _free[k] > 0;
            var (i, j, l) = Split(k);
            var p = Center(k);
            var ground = _ground[i * _ny + j];
            var ok = (float.IsNaN(ground) || p.Height >= ground + _finder.Options.Clearance)
                     && !_finder.Blocked(p.X, p.Height, p.Y, _finder.Options.BodyRadius);
            _free[k] = (sbyte)(ok ? 1 : -1);
            return ok;
        }

        /// <summary>Клетка рядом с точкой, свободная и видная из неё по прямой: сначала ближайшие, потом выше.</summary>
        public int? Anchor(Position p, bool isStart)
        {
            var ci = (int)Math.Round((p.X - _minX) / Step);
            var cj = (int)Math.Round((p.Y - _minY) / Step);
            var cl = (int)Math.Round((p.Height - _base) / Layer);
            int? best = null;
            var bestCost = float.MaxValue;
            for (var r = 0; r <= 2 && best is null; r++)
                for (var i = ci - r; i <= ci + r; i++)
                    for (var j = cj - r; j <= cj + r; j++)
                    {
                        if (i < 0 || j < 0 || i >= _nx || j >= _ny)
                            continue;
                        // Вверх — до тех пор, пока не найдётся свободная клетка в столбце
                        for (var l = Math.Max(0, cl - 1); l < _nz; l++)
                        {
                            var k = Key(i, j, l);
                            if (!Free(k))
                                continue;
                            var c = Center(k);
                            var cost = AirPathResult.Distance(p, c);
                            if (cost < bestCost && (isStart ? _finder.SegmentFree(p, c, true, false) : _finder.SegmentFree(c, p, false, true)))
                            {
                                best = k;
                                bestCost = cost;
                            }
                            break;
                        }
                    }
            return best;
        }

        public (List<int>? Path, int Explored) Search(int start, int goal, int maxExplored)
        {
            var o = _finder.Options;
            var target = Center(goal);
            var g = new Dictionary<int, float> { [start] = 0 };
            var parent = new Dictionary<int, int>();
            var closed = new HashSet<int>();
            var open = new MinHeap();
            open.Push(start, Heuristic(Center(start), target, o));
            var explored = 0;
            while (open.Count > 0)
            {
                var k = open.Pop();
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

                var (i, j, l) = Split(k);
                var here = Center(k);
                var gk = g[k];
                for (var di = -1; di <= 1; di++)
                    for (var dj = -1; dj <= 1; dj++)
                        for (var dl = -1; dl <= 1; dl++)
                        {
                            if (di == 0 && dj == 0 && dl == 0)
                                continue;
                            int ni = i + di, nj = j + dj, nl = l + dl;
                            if (ni < 0 || nj < 0 || nl < 0 || ni >= _nx || nj >= _ny || nl >= _nz)
                                continue;
                            var n = Key(ni, nj, nl);
                            if (closed.Contains(n) || !Free(n))
                                continue;
                            // Наискосок — оба соседа по сторонам тоже свободны: угол горы или дома не срезать
                            if ((di != 0 && !Free(Key(i + di, j, l))) || (dj != 0 && !Free(Key(i, j + dj, l)))
                                || (dl != 0 && !Free(Key(i, j, l + dl))))
                                continue;
                            var there = Center(n);
                            var length = AirPathResult.Distance(here, there);
                            var cost = length + (o.ClimbCost - 1) * Math.Max(0, there.Height - here.Height);
                            if (o.Dangers.Count > 0 && _finder.InDanger((here.X + there.X) / 2, (here.Height + there.Height) / 2, (here.Y + there.Y) / 2))
                                cost += (o.DangerCost - 1) * length;
                            if (o.Dangers.Count > 0)
                                cost += o.EntryCost * AirDanger.Entered(o.Dangers, here, there, length);
                            // Сбоку от наземного моба, ниже верха его шара: он может повернуть к нам, поверху безопаснее
                            if (o.Dangers.Count > 0 && o.NearBand > 0 && o.NearCost > 1
                                && _finder.InNear((here.X + there.X) / 2, (here.Height + there.Height) / 2, (here.Y + there.Y) / 2))
                                cost += (o.NearCost - 1) * length;
                            if (o.Cruise is { } cruise && (here.Height + there.Height) / 2 < cruise - LowSlack)
                                cost += (o.LowCost - 1) * length;
                            var total = gk + cost;
                            if (g.TryGetValue(n, out var old) && old <= total)
                                continue;
                            g[n] = total;
                            parent[n] = k;
                            open.Push(n, total + Heuristic(there, target, o));
                        }
            }
            return (null, explored);
        }

        private static float Heuristic(Position a, Position b, AirPathOptions o)
            => AirPathResult.Distance(a, b) + (o.ClimbCost - 1) * Math.Max(0, b.Height - a.Height);

        private static float Clamp(float v, float min, float max) => Math.Max(min, Math.Min(max, v));
    }

    private float? Ground(float x, float y) => space.Ground(x, y);
    private bool Blocked(float x, float h, float y, float radius) => space.Blocked(x, h, y, radius);

    /// <summary>Двоичная куча (ключ, приоритет): повторы допускаются, лишние отсеивает «закрытое».</summary>
    private sealed class MinHeap
    {
        private readonly List<(int Key, float Priority)> _items = [];
        public int Count => _items.Count;

        public void Push(int key, float priority)
        {
            _items.Add((key, priority));
            var i = _items.Count - 1;
            while (i > 0)
            {
                var up = (i - 1) / 2;
                if (_items[up].Priority <= _items[i].Priority)
                    break;
                (_items[up], _items[i]) = (_items[i], _items[up]);
                i = up;
            }
        }

        public int Pop()
        {
            var top = _items[0].Key;
            var last = _items.Count - 1;
            _items[0] = _items[last];
            _items.RemoveAt(last);
            var i = 0;
            while (true)
            {
                int l = i * 2 + 1, r = l + 1, m = i;
                if (l < _items.Count && _items[l].Priority < _items[m].Priority)
                    m = l;
                if (r < _items.Count && _items[r].Priority < _items[m].Priority)
                    m = r;
                if (m == i)
                    break;
                (_items[m], _items[i]) = (_items[i], _items[m]);
                i = m;
            }
            return top;
        }
    }
}
