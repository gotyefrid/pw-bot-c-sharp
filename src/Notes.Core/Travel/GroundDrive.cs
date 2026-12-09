using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Notes.Core.World;

namespace Notes.Core.Travel;

/// <summary>Что водителю нужно от сетки вокруг перса (<see cref="NavMap"/>; в тестах — подделка). Ответы — задачами, водитель не ждёт.</summary>
public interface IDriveMap
{
    Task<NavRoute> FindPath(Position from, Position to, NavCosts? costs = null);

    /// <summary>Цена пути от точки через точки по сетке, как она сейчас; null — непроходим (<see cref="NavMap.RouteCost"/>).</summary>
    Task<float?> RouteCost(Position from, IReadOnlyList<Position> points, NavCosts? costs = null);

    /// <summary>Место застревания — запрет на срок; поиск, спрошенный после, его обходит.</summary>
    Task AddStuck(Position at, float radius, TimeSpan life);

    void SetNpcs(IEnumerable<NavNpc> npcs);

    void SetMobs(IEnumerable<NavMob> mobs, float margin);
}

public enum DriveStatus
{
    /// <summary>Идёт по пути сетки.</summary>
    Walking,

    /// <summary>Идёт напрямик к цели: квадрат не построен, начало вне сетки или сетка не загрузилась за 10 с.</summary>
    Direct,

    /// <summary>Ищет первый путь или ждёт загрузки сетки (стоит, не идёт напрямик — урок 05.12: холодный кеш, взлёт +116 м).</summary>
    Waiting,

    /// <summary>Переход (спуск с края, прыжок — часть 8): место под шаг, в путях переходов пока нет.</summary>
    Link,

    Arrived,
    Failed,

    /// <summary>Остановлен снаружи.</summary>
    Stopped,
}

public enum DriveMove
{
    /// <summary>Бежать в точку («напрямик», как клик по земле).</summary>
    Run,

    /// <summary>Плыть в точку с её высотой (в игре — «лететь в точку»: обычный ход в воде держит глубину).</summary>
    Swim,

    /// <summary>Стоять: бежать в своё место (иначе перс добегает до последней посланной точки).</summary>
    Stand,
}

/// <summary>Команда игре. Команда живёт в игре, пока её не заменят: водитель шлёт её только при смене.</summary>
public readonly record struct DriveCommand(DriveMove Move, Position To);

/// <summary>
/// Перс для водителя: ноги и «плывёт» из памяти (null — флага на сервере нет: по файлам), скорости бега и плавания с бафами (null —
/// не прочитаны: цены по умолчанию).
/// </summary>
public readonly record struct DriveHost(Position At, bool? InWater = null, float? Run = null, float? Swim = null);

/// <summary>Как идти.</summary>
public sealed record DriveOptions
{
    /// <summary>Дошёл: по горизонтали не дальше, м; по высоте — на этаже цели (не дальше max(1 м, допуск)), в воде — не сверяем.</summary>
    public float Tolerance { get; init; } = 1;

    /// <summary>К чему идём — для лога, окна и картинки.</summary>
    public string What { get; init; } = "";

    /// <summary>Не дошёл за это время — «не дойти»; null — без предела.</summary>
    public TimeSpan? Limit { get; init; }

    /// <summary>Обходить агр мобов (<see cref="Driver"/> ставит их препятствиями с запасом <see cref="AggroMargin"/> + 2 м).</summary>
    public bool AvoidAggro { get; init; }

    public float AggroMargin { get; init; }

    public NavCosts? Costs { get; init; }
}

/// <summary>Снимок водителя: что видят поведения (статус, почему, к чему идём, точки пути и номер следующей).</summary>
public sealed record DriveState(DriveStatus Status, string Reason, Position Goal, string What, IReadOnlyList<NavPoint> Points, int Next, int Stuck)
{
    public static readonly DriveState Idle = new(DriveStatus.Stopped, "", default, "", [], 0, 0);

    public bool Done => Status is DriveStatus.Arrived or DriveStatus.Failed or DriveStatus.Stopped;
}

/// <summary>Шаг водителя: команда (null — старая ещё в силе), строки в лог, квадрат, который попросить построить.</summary>
public sealed record DriveStep(DriveCommand? Command, IReadOnlyList<string> Log, int? Build)
{
    public static readonly DriveStep None = new(null, [], null);
}

/// <summary>
/// Ведение по земле — чистая логика без потоков и без игры: <see cref="Tick"/> раз в 0,1 с (свой цикл — <see cref="Driver"/>).
/// Путь просит у сетки и не ждёт ответа: задачу проверяет в следующих шагах. Время — только из <c>now</c>.
/// <para>
/// Путь от перса заново раз в 0,5 с; новый заменяет старый, только если остаток старого непроходим или новый дешевле на секунду
/// бега и на 10 %. Бег — к ближайшему повороту дальше 0,45 м; за 1 м до поворота, если следующая точка видна напрямую, — сразу к
/// ней. Этаж: ноги дальше 1 м от пола пути — путь заново. Застрял (стоит 1,5 с или 2,5 с не ближе к точке) — место впереди
/// запрещается на минуту, путь в обход; больше 8 раз — «не дойти». Цель занята или недостижима — дошёл до ближайшего места, ближе
/// нельзя: «дошёл» с причиной. Конец — «стоять».
/// </para>
/// </summary>
public sealed class GroundDrive
{
    public static readonly TimeSpan Replan = TimeSpan.FromSeconds(0.5);
    // Точка пройдена ближе этого по горизонтали: на углах путь у стен и бортиков (допуск 1 м — упирался в бортик у пандуса), м
    public const float TurnTolerance = 0.45f;
    // За столько до поворота — к следующей точке, если она видна (игра пропускает команду, данную сразу после прихода в точку), м
    public const float Lookahead = 1f;
    // Этаж: ноги не дальше этого от пола пути (пандус 28° — до 0,3; уступ 0,6 — тот же этаж; плита — от 1,4), м
    public const float FloorGap = 1f;
    // Плывёт на столько ниже поверхности (замер 03.12, 1.4.6), м
    public const float SwimBelow = 1.4f;
    // Без флага памяти: вода над ногами глубже этого — плывёт, м
    private const float SwimDepth = 1f;
    // Застрял: сдвиг меньше StillMove (3D: сход с плиты — ход) за StandStill или не ближе к точке на Closer за NoCloser (сервер
    // откидывает назад сквозь Камень грёз)
    public static readonly TimeSpan StandStill = TimeSpan.FromSeconds(1.5), NoCloser = TimeSpan.FromSeconds(2.5);
    private const float StillMove = 0.3f, Closer = 0.3f;
    // Место застревания: круг в StuckAhead м впереди (перс радиуса 0,6 уже в нём — может только выйти), на StuckLife
    private const float StuckAhead = 1.2f, StuckRadius = 0.7f;
    public static readonly TimeSpan StuckLife = TimeSpan.FromSeconds(60);
    public const int MaxStuck = 8;
    public static readonly TimeSpan NoMeshLogEvery = TimeSpan.FromSeconds(30), LoadingWait = TimeSpan.FromSeconds(10);
    // Сошёл с этажа — путь заново не чаще этого (падает с плиты — несколько шагов подряд)
    private static readonly TimeSpan FloorReplanEvery = TimeSpan.FromSeconds(1);
    // Конец пути не у цели (поиск не уложился в предел, этаж) — путь заново оттуда, не больше раз
    public const int MaxRestarts = 3;
    // Та же команда — ближе этого к посланной, м
    private const float SameCommand = 0.3f;
    // Новый путь заменяет годный старый, только если дешевле на секунду бега и на 10 % (иначе у цели перс петлял между почти равными)
    private const float BetterBy = NavCosts.RunSpeed, BetterShare = 0.1f;
    // «Рядовой» новый путь (все точки в стольких м от старого) — без строки в лог
    private const float SameRoute = 3f;

    private readonly IDriveMap _map;
    private readonly Land _land;
    private readonly Position _goal;
    private readonly DriveOptions _options;
    private static readonly NavCosts Default = new();
    // Цены шага: из настроек и скоростей перса сейчас (бафы меняют их по ходу)
    private NavCosts _costs = Default;

    private DriveStatus _status = DriveStatus.Waiting;
    private string _reason = "ищу путь";
    private DateTime? _start;
    private NavRoute? _route;
    private int _next;
    private bool _routeEnded;
    private int _restarts;

    private Task<NavRoute>? _plan;
    private Task<float?>? _planOld;
    private bool _planForce, _force;
    private DateTime _nextPlan;
    private (int Index, Task<float?> Task)? _peek;
    private int _peekedAt = -1;
    private DateTime _floorReplanAt;

    private DateTime? _waitSince;
    private DateTime? _noMeshLog;

    private Position _stillAt, _target;
    private DateTime _stillSince;
    private float _best;
    private DateTime _bestSince;
    private int _stuck;

    private DriveCommand? _sent;
    private DriveCommand? _out;
    private List<string> _log = new();
    private int? _build;
    private Floor? _goalFloor;

    public GroundDrive(IDriveMap map, Land land, Position goal, DriveOptions? options = null)
    {
        _map = map;
        _land = land;
        _goal = goal;
        _options = options ?? new DriveOptions();
    }

    public Position Goal => _goal;

    public DriveOptions Options => _options;

    public bool Done => _status is DriveStatus.Arrived or DriveStatus.Failed or DriveStatus.Stopped;

    public DriveState State => new(_status, _reason, _goal, _options.What, _route?.Points ?? [], _next, _stuck);

    /// <summary>Шаг ведения: перс сейчас в <paramref name="host"/>.</summary>
    public DriveStep Tick(DateTime now, DriveHost host)
    {
        if (Done)
            return DriveStep.None;
        var at = host.At;
        var swim = Swimming(host);
        _costs = (_options.Costs ?? Default).WithSpeeds(host.Run, host.Swim);
        if (_start is null)
        {
            _start = now;
            _nextPlan = now;
            Reset(now, at, _goal);
            Log($"Иду{About()}: {_goal}, по прямой {at.HorizontalDistanceTo(_goal):0} м");
        }
        if (_options.Limit is { } limit && now - _start >= limit)
        {
            Finish(DriveStatus.Failed, $"не дошёл за {limit.TotalSeconds:0} с", at, swim);
            return Emit();
        }
        if (ArrivedAt(at, swim))
        {
            Finish(DriveStatus.Arrived, "", at, swim);
            return Emit();
        }

        Collect(now, at, swim);
        if (Done)
            return Emit();
        Plan(now, MapPoint(at, swim));

        if (_status == DriveStatus.Waiting)
        {
            if (_waitSince is not { } since)
                return Emit();
            if (now - since < LoadingWait)
            {
                Send(Stand(at, swim));
                return Emit();
            }
            GoDirect(now, at, $"сетка не загрузилась за {LoadingWait.TotalSeconds:0} с — иду напрямик");
            Log($"Автопуть не работает: {_reason}");
        }

        var target = _status == DriveStatus.Walking ? Follow(now, at, swim) : _goal;
        if (Done)
            return Emit();
        CheckStuck(now, at, target, swim);
        if (Done)
            return Emit();
        Send(swim ? new DriveCommand(DriveMove.Swim, SwimPoint(target)) : new DriveCommand(DriveMove.Run, target));
        return Emit();
    }

    /// <summary>Остановить: «стоять».</summary>
    public DriveStep Stop(DriveHost host)
    {
        if (Done)
            return DriveStep.None;
        Finish(DriveStatus.Stopped, "остановлен", host.At, Swimming(host));
        return Emit();
    }

    // ── Путь ──

    private void Plan(DateTime now, Position at)
    {
        if (_plan is not null || (now < _nextPlan && !_force))
            return;
        (_planForce, _force, _nextPlan) = (_force, false, now + Replan);
        _plan = _map.FindPath(at, _goal, _costs);
        _planOld = _status == DriveStatus.Walking && _route is not null && !_planForce
            ? _map.RouteCost(at, _route.Points.Skip(_next).Select(p => p.At).ToList(), _costs)
            : null;
    }

    // Ответ поиска пришёл (и цена остатка старого пути) — решить, что с ним делать
    private void Collect(DateTime now, Position at, bool swim)
    {
        if (_plan is not { IsCompleted: true } plan || _planOld is { IsCompleted: false })
            return;
        var route = plan.Status == TaskStatus.RanToCompletion
            ? plan.Result
            : NavRoute.Fail(NavRouteStatus.StartOff, $"поиск упал: {plan.Exception?.GetBaseException().Message}");
        var checkedOld = _planOld is not null;
        float? oldCost = _planOld is { Status: TaskStatus.RanToCompletion } old ? old.Result : null;
        var force = _planForce;
        (_plan, _planOld) = (null, null);

        switch (route.Status)
        {
            case NavRouteStatus.NoMesh:
                GoDirect(now, at, $"нет сетки: квадрат {route.Quad} строится");
                if (_noMeshLog is null || now - _noMeshLog >= NoMeshLogEvery)
                {
                    _noMeshLog = now;
                    _build = route.Quad;
                    Log($"Автопуть не работает: строится карта квадрата {route.Quad} (готово {(route.Built ?? 0) * 100:0} %) — иду напрямик");
                }
                return;
            case NavRouteStatus.Loading:
                // Уже идём (по пути или напрямик) — не останавливаться; ждать — только если идти не по чему
                if (_status != DriveStatus.Waiting || _waitSince is not null)
                    return;
                (_waitSince, _reason) = (now, "сетка грузится");
                Log($"Жду: сетка грузится (квадрат {route.Quad})");
                return;
            case NavRouteStatus.StartOff:
                if (_status == DriveStatus.Walking && !force && oldCost is not null)
                    return;
                if (_status != DriveStatus.Direct)
                {
                    GoDirect(now, at, $"{route.Reason} — иду напрямик");
                    Log($"Автопуть не работает: {_reason}");
                }
                return;
            case NavRouteStatus.GoalOff:
                Fail($"не дойти: {route.Reason}", at, swim);
                return;
        }
        if (!route.HasPath)
        {
            // Путь из одной точки — уже на месте (дошёл ли — решает проверка цели); цель занята — ближе нельзя, дошёл
            if (route.Status == NavRouteStatus.Nearest)
                Finish(DriveStatus.Arrived, $"ближе нельзя: {route.Reason}", at, swim);
            else if (route.Status != NavRouteStatus.Found)
                Fail($"не дойти: {route.Reason}", at, swim);
            return;
        }
        if (_status != DriveStatus.Walking || _route is null || force)
            Adopt(route, now, at, force ? "заново" : null);
        else if (checkedOld && oldCost is null)
            Adopt(route, now, at, "старый перекрыт");
        else if (oldCost is { } cost && Better(route, cost))
            Adopt(route, now, at, $"быстрее: цена {cost:0} → {route.Cost:0}");
    }

    private bool Better(NavRoute route, float oldCost)
    {
        if ((route.Status == NavRouteStatus.Found) != (_route!.Status == NavRouteStatus.Found))
            return route.Status == NavRouteStatus.Found;
        var gain = oldCost - route.Cost;
        return gain >= BetterBy && gain >= BetterShare * oldCost;
    }

    private void Adopt(NavRoute route, DateTime now, Position at, string? why)
    {
        var quiet = why is null && _status == DriveStatus.Walking && _route is not null && Similar(_route, _next, route);
        var wasDirect = _status == DriveStatus.Direct;
        (_route, _next, _routeEnded, _peek, _peekedAt) = (route, 1, false, null, -1);
        // Шёл и идёт дальше — счёт «стою» не сбрасывать: рядовой новый путь раз в 0,5 с иначе прятал бы застревание
        if (_status == DriveStatus.Walking)
            Retarget(now, at, route.Points[1].At);
        else
            Reset(now, at, route.Points[1].At);
        (_status, _reason, _waitSince) = (DriveStatus.Walking, route.Reason, null);
        if (!quiet)
            Log($"{(wasDirect ? "Автопуть работает. " : "")}Путь{(why is null ? "" : $" ({why})")}: {route.Length:0} м, ~{route.Seconds:0} с, "
                + $"точек {route.Points.Count}{(route.Status == NavRouteStatus.Found ? "" : " — " + route.Reason)}");
    }

    private void GoDirect(DateTime now, Position at, string reason)
    {
        if (_status != DriveStatus.Direct)
        {
            (_status, _route, _next, _peek, _waitSince) = (DriveStatus.Direct, null, 0, null, null);
            Reset(now, at, _goal);
        }
        _reason = reason;
    }

    // ── Ведение по точкам ──

    private Position Follow(DateTime now, Position at, bool swim)
    {
        var points = _route!.Points;
        while (_next < points.Count - 1 && Passed(at, points[_next], swim))
            Advance(now, at);
        if (_next == points.Count - 1 && Passed(at, points[_next], swim))
        {
            EndOfRoute(at, swim);
            return points[_next].At;
        }

        // Поворот заранее: следующая точка видна напрямую — к ней
        if (_peek is { Task.IsCompleted: true } peek)
        {
            _peek = null;
            if (peek.Index == _next && peek.Task.Status == TaskStatus.RanToCompletion && peek.Task.Result is not null)
                Advance(now, at);
        }
        if (_peek is null && _peekedAt != _next && _next < points.Count - 1 && Flat(at, points[_next].At) <= Lookahead)
        {
            _peek = (_next, _map.RouteCost(MapPoint(at, swim), [points[_next + 1].At], _costs));
            _peekedAt = _next;
        }

        if (!swim && now >= _floorReplanAt && OffFloor(at, points) is { } floor)
        {
            _floorReplanAt = now + FloorReplanEvery;
            _force = true;
            Log($"Не на этаже пути: ноги {at.Height:0.0}, пол пути {floor:0.0} — путь заново");
        }
        return points[_next].At;
    }

    private bool Passed(Position at, NavPoint point, bool swim)
        => Flat(at, point.At) <= TurnTolerance && (swim || point.Area == NavArea.Water || Math.Abs(at.Height - point.At.Height) <= FloorGap);

    private void Advance(DateTime now, Position at)
    {
        _next++;
        _peek = null;
        Retarget(now, at, _route!.Points[_next].At);
    }

    // Дошёл до последней точки, а цель не «дошли»
    private void EndOfRoute(Position at, bool swim)
    {
        if (_routeEnded)
            return;
        _routeEnded = true;
        var route = _route!;
        // Цель занята (NPC, камень) или недостижима — дошёл до ближайшего места, ближе нельзя
        if (route.Status == NavRouteStatus.Nearest)
        {
            Finish(DriveStatus.Arrived, $"ближе нельзя: {route.Reason}", at, swim);
            return;
        }
        var why = route.Status == NavRouteStatus.TooLong ? route.Reason : "конец пути не у цели";
        if (++_restarts > MaxRestarts)
        {
            Fail($"не дойти: {why}", at, swim);
            return;
        }
        _force = true;
        Log($"Конец пути ({why}) — путь заново отсюда ({_restarts}/{MaxRestarts})");
    }

    // Пол пути под персом (пол столба, ближайший к высоте отрезка в этом месте) дальше 1 м от ног — упал с моста или плиты (или
    // забрался не туда); на воде не сверяем. Пол — число, иначе null
    private float? OffFloor(Position at, IReadOnlyList<NavPoint> points)
    {
        if (_next == 0)
            return null;
        var (a, b) = (points[_next - 1], points[_next]);
        if (a.Area == NavArea.Water)
            return null;
        float dx = b.At.X - a.At.X, dy = b.At.Y - a.At.Y;
        var t = Math.Max(0, Math.Min(1, ((at.X - a.At.X) * dx + (at.Y - a.At.Y) * dy) / Math.Max(1e-6f, dx * dx + dy * dy)));
        var h = a.At.Height + t * (b.At.Height - a.At.Height);
        if (_land.FloorNear(at.X, at.Y, h) is not { } floor || floor.Kind == FloorKind.Water)
            return null;
        return Math.Abs(at.Height - floor.Height) > FloorGap ? floor.Height : null;
    }

    // ── Застревание ──

    private void CheckStuck(DateTime now, Position at, Position target, bool swim)
    {
        if (at.DistanceTo(_stillAt) >= StillMove)
            (_stillAt, _stillSince) = (at, now);
        var distance = Flat(at, target);
        if (distance < _best - Closer)
            (_best, _bestSince) = (distance, now);
        var why = now - _stillSince >= StandStill ? "стою" : now - _bestSince >= NoCloser ? "не ближе к точке" : null;
        if (why is null)
            return;
        if (++_stuck > MaxStuck)
        {
            Fail($"не дойти: застреваю ({MaxStuck} мест)", at, swim);
            return;
        }
        if (_status == DriveStatus.Walking)
        {
            var ahead = Ahead(at, target);
            _map.AddStuck(ahead, StuckRadius, StuckLife);
            _force = true;
            Log($"Застрял ({why}) у {at} — место {ahead} запрещено на {StuckLife.TotalSeconds:0} с, путь в обход ({_stuck}/{MaxStuck})");
        }
        else
            Log($"Застрял ({why}) у {at} — команда заново ({_stuck}/{MaxStuck})");
        _sent = null;
        Reset(now, at, target);
    }

    // Место впереди по ходу: к точке, а у самой точки — по отрезку к ней
    private Position Ahead(Position at, Position target)
    {
        float dx = target.X - at.X, dy = target.Y - at.Y;
        if (dx * dx + dy * dy < 0.09f && _route is { } route && _next > 0)
            (dx, dy) = (target.X - route.Points[_next - 1].At.X, target.Y - route.Points[_next - 1].At.Y);
        var length = (float)Math.Sqrt(dx * dx + dy * dy);
        return length < 1e-3f ? at : new Position(at.X + dx / length * StuckAhead, at.Height, at.Y + dy / length * StuckAhead);
    }

    // Счёт застревания заново: стоять — с этого места, «ближе» — к этой точке
    private void Reset(DateTime now, Position at, Position target)
    {
        (_stillAt, _stillSince) = (at, now);
        (_target, _best, _bestSince) = (target, Flat(at, target), now);
    }

    // Новая точка (другое место, а не та же из нового пути) — «ближе» считать к ней; «стою» — как было
    private void Retarget(DateTime now, Position at, Position target)
    {
        if (target.DistanceTo(_target) >= SameCommand)
            (_target, _best, _bestSince) = (target, Flat(at, target), now);
    }

    // ── Цель, вода, команды ──

    private bool ArrivedAt(Position at, bool swim)
    {
        var tolerance = _options.Tolerance;
        if (Flat(at, _goal) > tolerance)
            return false;
        if (swim)
            return true;
        _goalFloor ??= _land.GoalFloor(_goal.X, _goal.Y, _goal.Height);
        if (_goalFloor is { Kind: FloorKind.Water })
            return true;
        return Math.Abs(at.Height - (_goalFloor?.Height ?? _goal.Height)) <= Math.Max(FloorGap, tolerance);
    }

    // Где перс для сетки: плывёт — на поверхности (пол воды в сетке — поверхность, а перс на 1,4 м ниже: «начало вне сетки»)
    private Position MapPoint(Position at, bool swim)
        => swim && _land.WaterSurface(at.X, at.Y) is { } surface && surface > at.Height ? at with { Height = surface } : at;

    private bool Swimming(DriveHost host)
        => host.InWater ?? _land.WaterSurface(host.At.X, host.At.Y) is { } surface && surface - host.At.Height >= SwimDepth;

    // Точка для «плыть»: над водой — на 1,4 м ниже поверхности (или ниже, если сама точка ниже: цель на дне), не ниже дна
    private Position SwimPoint(Position p)
    {
        if (_land.WaterSurface(p.X, p.Y) is not { } surface)
            return p;
        var ground = _land.GroundAt(p.X, p.Y) ?? float.MinValue;
        if (surface - ground < Land.WetDepth)
            return p;
        return p with { Height = Math.Max(ground, Math.Min(surface - SwimBelow, p.Height)) };
    }

    private static DriveCommand Stand(Position at, bool swim) => new(swim ? DriveMove.Swim : DriveMove.Stand, at);

    private void Send(DriveCommand command)
    {
        if (_sent is { } sent && sent.Move == command.Move && sent.To.DistanceTo(command.To) < SameCommand)
            return;
        _sent = _out = command;
    }

    private void Finish(DriveStatus status, string reason, Position at, bool swim)
    {
        (_status, _reason) = (status, reason);
        _sent = null;
        Send(Stand(at, swim));
        Log(status switch
        {
            DriveStatus.Arrived => $"Дошёл{About()}" + (reason.Length > 0 ? $" ({reason})" : ""),
            DriveStatus.Stopped => $"Остановлен{About()}",
            _ => $"Не дошёл{About()}: {reason}",
        });
    }

    private void Fail(string reason, Position at, bool swim) => Finish(DriveStatus.Failed, reason, at, swim);

    private string About() => _options.What.Length > 0 ? $" к {_options.What}" : "";

    private void Log(string line) => _log.Add(line);

    private DriveStep Emit()
    {
        var step = _out is null && _log.Count == 0 && _build is null ? DriveStep.None : new DriveStep(_out, _log, _build);
        (_out, _build) = (null, null);
        if (_log.Count > 0)
            _log = new List<string>();
        return step;
    }

    // Все точки нового пути — у старого (с непройденной части), и наоборот
    private static bool Similar(NavRoute old, int next, NavRoute route)
    {
        var rest = old.Points.Skip(Math.Max(0, next - 1)).Select(p => p.At).ToList();
        var fresh = route.Points.Select(p => p.At).ToList();
        return fresh.All(p => Near(p, rest)) && rest.All(p => Near(p, fresh));
    }

    private static bool Near(Position p, List<Position> line)
    {
        if (line.Count == 1)
            return Flat(p, line[0]) <= SameRoute;
        for (var i = 1; i < line.Count; i++)
        {
            var (a, b) = (line[i - 1], line[i]);
            float dx = b.X - a.X, dy = b.Y - a.Y;
            var t = Math.Max(0, Math.Min(1, ((p.X - a.X) * dx + (p.Y - a.Y) * dy) / Math.Max(1e-6f, dx * dx + dy * dy)));
            float px = a.X + t * dx - p.X, py = a.Y + t * dy - p.Y;
            if (px * px + py * py <= SameRoute * SameRoute)
                return true;
        }
        return false;
    }

    private static float Flat(Position a, Position b) => a.HorizontalDistanceTo(b);
}
