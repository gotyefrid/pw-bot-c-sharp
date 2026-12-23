using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Notes.Core.World;

namespace Notes.Core.Travel;

/// <summary>Ведение водителем — по земле (<see cref="GroundDrive"/>) или в воздухе (<see cref="AirDrive"/>).</summary>
public interface IDrive
{
    DriveOptions Options { get; }

    bool Done { get; }

    DriveState State { get; }

    DriveStep Tick(DateTime now, DriveHost host);

    DriveStep Stop(DriveHost host);

    /// <summary>Цель сдвинулась: путь к новой, не бросая старого (по нему идём, пока не найден новый); поход тот же.</summary>
    void MoveGoal(Position goal);
}

/// <summary>
/// Ведение в воздухе — чистая логика без потоков и без игры, <see cref="Tick"/> раз в 0,1 с (как <see cref="GroundDrive"/>). На земле —
/// взлёт (без полётника «Полёт» не жать), путь по воздушной карте (<see cref="AirNav"/>) в фоне, «лететь в точку» к ближайшему
/// повороту (путь ищется дольше <see cref="MapWait"/> — карта квадрата строится — напрямик, пока не найдётся: сначала до высоты
/// перелёта; упёрся — висит и ждёт карту, застревание не считается); путь заново раз в
/// секунду — новый берётся, если остаток старого задевает тело или новый дешевле на 10 % (мобы ходят).
/// Точка пути пройдена ближе 1,5 м, только если от перса до следующей прямая свободна (у тела путь сначала отводит от него — угол не
/// срезать). Не ближе к точке 2,5 с — застрял (упёрся в то, чего нет в карте): место впереди дорого для поиска на минуту
/// (<see cref="AirNav.AddStuck"/>), и перс выбирается сам — от места, где упёрся, ниже на рост с запасом и вперёд за него (упёрся
/// головой — проём ниже), не вышло — выше, левее, правее (что свободно по карте и не ниже 1,6 м над опорой: ниже игра не опустит);
/// потом путь заново. Больше 5 раз подряд (30 м пути от места — счёт заново) — «не дойти».
/// У цели — зависнуть; посадка
/// (<see cref="DriveOptions.Land"/>) — после полной остановки, не в воду и не в агр (с запасом), потом ждать, пока не упадёт до земли;
/// слез, а висит над полом — шаг в сторону, два шага не помогли — «завис в воздухе».
/// </summary>
public sealed class AirDrive : IDrive
{
    public static readonly TimeSpan Replan = TimeSpan.FromSeconds(1);
    // Точка пройдена ближе этого (3D: подъём строго вверх — тоже точки), м
    public const float PointReached = 1.5f;
    // За столько до поворота — к следующей точке, если до неё прямая свободна, м
    private const float Lookahead = 2f;
    // К цели ниже перса больше чем на столько — отвесно, когда над ней ближе этого по горизонтали, м
    private const float Descent = 0.5f;
    // «Над цель, потом отвесно» — только ближе этого по горизонтали (последние метры, где наискось упрёшься в пол). Дальше — наискось
    // не в саму цель, а в точку над ней на этой высоте, если перс выше неё и отрезок свободен: с высоты 100 м и 100 м по горизонтали —
    // ~138 м наискось и 5 м отвесно вместо 200; к земле — только отвесно над целью, м
    private const float DescentNear = 5f;
    // Дошёл: по высоте не дальше этого (над ресурсом полётник висит выше земли), м
    private const float GoalHeight = 2f;
    // Застрял: не ближе к точке на Closer за NoCloser; счёт подряд — после GroundDrive.StuckForget м пути от места застревания с нуля
    public static readonly TimeSpan NoCloser = TimeSpan.FromSeconds(2.5);
    private const float Closer = 0.3f;
    public const int MaxStuck = 5;
    // Место застревания: шар радиуса StuckRadius в StuckAhead м впереди, к точке (перс снаружи — вход в него дорог), м
    private const float StuckAhead = 1.5f, StuckRadius = 1.2f;
    // Выбраться, упёршись: сдвиг от места на EscapeStep (рост с запасом: упёрся головой — ниже на столько голова проходит под тем, во
    // что упёрлась) и вперёд за него на EscapeAhead; точка выбора пройдена ближе EscapeReached, м
    private const float EscapeStep = AirMap.BodyHeight + 0.4f, EscapeAhead = 8f, EscapeReached = 0.5f;
    // Ниже стольких метров над опорой (рельеф, вода, верх модели) игра летящего не опустит, м: точку «выбраться» ниже не брать. С
    // допуском MinAirSlack: опора игры — самое высокое под коробкой тела, пол по файлам — под центром, бывает выше на ~0,1 м; на столько
    // игра поднимет, а точка всё равно пройдена (ближе EscapeReached)
    private const float MinAir = 1.6f, MinAirSlack = 0.2f;
    // Взлёт: «в воздухе» после «Полёт» — около секунды; не взлетел за TakeOffWait — ещё раз, всего MaxToggles
    public static readonly TimeSpan TakeOffWait = TimeSpan.FromSeconds(5);
    private const int MaxToggles = 2, WaterToggles = 3;
    // Из воды: всплыть «плыть в точку» выше на SwimRise, следующий шаг — через SwimPatience; всплыл — ноги не глубже глубины
    // плавания + SurfaceSlack (10.12: на 0,37 м ниже «Полёт» не сработал; поверхности не знаем — поднялся за шаг меньше Rose);
    // шагов не больше MaxSwims
    private const float SwimRise = 5f, SurfaceSlack = 0.1f, Rose = 0.5f;
    public static readonly TimeSpan SwimPatience = TimeSpan.FromSeconds(2);
    private const int MaxSwims = 20;
    // Сесть нельзя (вода, агр) — к другому месту не больше стольких раз; место — с запасом LandSpare сверх края агра, м
    private const int MaxLandMoves = 3;
    private const float LandSpare = 2f;
    // Перед посадкой — стоит: сдвиг меньше Still за шаг StillTicks шагов подряд, но не дольше HoverMax
    private const float Still = 0.05f;
    private const int StillTicks = 3;
    public static readonly TimeSpan HoverMax = TimeSpan.FromSeconds(3);
    // Посадка: слезть — до DismountMax (не слез — ещё раз). Сел: ноги у пола Местности (ближе OnFloor) и стоит StillTicks шагов; пола
    // не знаем (нет карты) — стоит LandStillTicks шагов; у пола или без пола — не дольше FallMax (10.12: слез — и ещё 0,3 с висит на
    // месте, потом падает)
    public static readonly TimeSpan DismountMax = TimeSpan.FromSeconds(10), FallMax = TimeSpan.FromSeconds(60);
    private const float OnFloor = 0.3f;
    private const int LandStillTicks = 10;
    // Выше пола: падает — ждать, сколько бы ни падал (судим по высоте, не по времени); за HangWait ниже меньше чем на HangDrop — завис
    // (в игре лечится шагом в свободную сторону): шаг HangStep м, больше MaxHangSteps шагов — «завис в воздухе»
    public static readonly TimeSpan HangWait = TimeSpan.FromSeconds(1);
    private const float HangDrop = 0.1f, HangStep = 1.5f;
    private const int MaxHangSteps = 2;
    // Поиск пути падал с ошибкой столько раз подряд — «не долететь» (иначе строка в лог раз в секунду, а перс висит до срока)
    private const int MaxPlanErrors = 3;
    // Конец пути «не уложился»: ответа поиска ждать не дольше этого (отсюда — с его запуска, начатого с дороги — с прилёта): только от
    // зависшего, холодный поиск идёт до ~10 с
    public static readonly TimeSpan EndWait = TimeSpan.FromSeconds(60);
    // Новый путь лучше старого, если дешевле на столько (доля) и метров
    private const float BetterShare = 0.1f, BetterBy = 5f;
    // Та же команда — ближе этого к посланной, м
    private const float SameCommand = 0.3f;
    // Путь ищется дольше этого — висеть хватит, напрямик (карта квадрата без склада строится до минут: 10.12 — 100 с); нашёлся — по нему
    public static readonly TimeSpan MapWait = TimeSpan.FromSeconds(1);
    private const string MapBuilding = "карта места строится";
    // Напрямик над шарами агра: выше верха самого высокого задетого шара на столько, м
    private const float OverSpare = 2f;
    // Путь заново, если ничего не менялось (цель, цены, мобы, карты), — всё равно не реже этого: на случай перемен, которых ключ не видит
    public static readonly TimeSpan SameKeep = TimeSpan.FromSeconds(10);

    private enum Phase
    {
        TakeOff,
        Fly,
        Hover,
        Landing,
    }

    // Воздушная карта; null — карты места нет (не главный мир, нет файлов игры): напрямик
    private readonly AirNav? _map;
    private const string NoMap = "карты места нет";
    private readonly bool _background;
    private readonly Land _land;
    // Цель (в снимке) и куда летим: она сама или место посадки рядом (под ней вода или агр)
    private Position _aim, _goal;
    // Долетели до ближайшего места (цель под телом, под землёй): причина «дошёл» — «ближе нельзя: …» (пауза отказов, поведение
    // видит, что не у цели); "" — у самой цели
    private string _arrivedWhy = "";
    // Куда искался путь, ответ которого ждём: цель с тех пор сменилась — ответ не нужен
    private Position _planGoal;
    private readonly DriveOptions _options;
    private int _landMoves;
    // Всплытие перед взлётом: когда послано «плыть вверх», с какой высоты, сколько раз
    private DateTime? _swimAt;
    private float _swimFrom;
    private int _swims;
    private IReadOnlyList<NavMob> _mobs = [];
    // Сторожа цели: пути не помеха (к ним и летим), но сесть рядом нельзя
    private IReadOnlyList<NavMob> _guards = [];
    // Скорость полёта перса с бафами (null — не прочитана: из цен)
    private float? _fly;

    private Phase _phase = Phase.TakeOff;
    private DriveStatus _status = DriveStatus.Waiting;
    private string _reason = "ищу путь";
    private DateTime? _start;
    private NavRoute? _route;
    private int _next;
    private Task<(NavRoute Route, float? Old)>? _plan;
    private DateTime _nextPlan, _planAt;
    // Откуда спрошен идущий поиск; последний ответ к этой цели — откуда спрошен, как кончился, почему; с какого времени висим в конце
    // пути «не уложился» в ожидании ответа отсюда
    private Position _planFrom;
    private (Position From, NavRouteStatus Status, string Reason)? _answer;
    private DateTime? _atEnd;
    // Ответ ищется от места, где висели до «напрямик», — не брать, искать заново отсюда
    private bool _planStale;
    // Напрямик (карта строится) упёрся: висим и ждём ответ поиска, «напрямик» заново не берём, застревание не считаем
    private bool _waitMap;
    private bool _force;
    // Цель сдвинулась (MoveGoal, место посадки) — путь к новой берётся без сравнения цен со старым
    private bool _retarget, _planRetarget;
    // Ошибок поиска пути подряд
    private int _planErrors;
    // Строка «над шарами не обойти» уже в логе этого похода
    private bool _overLogged;
    // Чем спрошен последний поиск (цель, цены с высотой перелёта как для этого места, мобы, карты) и когда: то же — ответ тот же
    private (Position Goal, AirCosts Costs, NavMob[] Mobs, int Built, DateTime At)? _asked;
    // Когда спрошен последний поиск всего пути: между ними из-за мобов ищется только участок рядом (AirNav.FindNear)
    private DateTime _fullAt;

    private DateTime? _toggledAt;
    private int _toggles;
    private DateTime _phaseSince;
    private Position _last;
    private int _stillTicks;
    // Посадка: с какой высоты и когда перс последний раз опустился на HangDrop; сколько шагов в сторону сделано
    private float _fallFrom;
    private DateTime _fallSince;
    private int _hangSteps;

    // Где висеть, пока ищется первый путь (после взлёта перс ещё поднимается — команда «висеть» на каждом шаге)
    private Position? _hold;
    private Position _target;
    private float _best;
    private DateTime _bestSince;
    private int _stuck;
    private Position _stuckAt;
    // Выбраться: точки (в сторону от места, где упёрся, и вперёд за него); пусто — по пути. Место, куда летели (вперёд — к нему), и
    // какой сдвиг пробовали последним (ниже, выше, левее, правее)
    private readonly List<Position> _escape = [];
    private Position _escapeFrom, _escapeTo;
    private int _escapeTry;

    private DriveCommand? _sent;
    private DriveCommand? _out;
    private List<string> _log = [];

    /// <param name="map">Воздушная карта; null — карты места нет: лететь напрямик.</param>
    /// <param name="background">Путь искать в фоне (проверки без потоков — сразу, в шаге).</param>
    public AirDrive(AirNav? map, Land land, Position goal, DriveOptions? options = null, bool background = true)
    {
        _background = background;
        _map = map;
        _land = land;
        _aim = goal;
        _options = DiveIfDeep(land, goal, options ?? new DriveOptions { Air = new AirCosts() });
        _goal = FlyGoal(goal);
    }

    // Цель под водой глубже, чем достать с поверхности (лут на дне озера): ниже поверхности в полёте не опуститься — висел бы над ней
    // и «застревал»; долететь над ней, слезть в воду и доплыть, как «нырнуть». С дальностью — достать с высоты над поверхностью
    private static DriveOptions DiveIfDeep(Land land, Position goal, DriveOptions options)
        => !options.Dive && !options.Land && land.WaterSurface(goal.X, goal.Y) is { } surface
           && (options.Reach is { } reach ? surface + GoalHeight - goal.Height > reach : surface - goal.Height > GoalHeight)
            ? options with { Dive = true }
            : options;

    public DriveOptions Options => _options;

    public bool Done => _status is DriveStatus.Arrived or DriveStatus.Failed or DriveStatus.Stopped;

    public DriveState State => new(_status, _reason, _aim, _options.What, _route?.Points ?? [], _next, _stuck);

    /// <summary>Цель сдвинулась: путь к ней заново, по старому летим, пока нет нового; висели у старой — летим дальше.</summary>
    public void MoveGoal(Position goal)
    {
        if (Done)
            return;
        (_aim, _goal, _force, _retarget, _landMoves, _arrivedWhy) = (goal, FlyGoal(goal), true, true, 0, "");
        // Напрямик, пока строится карта, — сразу напрямик к новой цели
        if (_status == DriveStatus.Direct && _map is not null)
            (_route, _waitMap) = (null, false);
        if (_phase == Phase.Hover)
            _phase = Phase.Fly;
    }

    /// <summary>Шары агра для пути (водитель — раз в 0,5 с из снимка; пустой — не обходить) и сторожа цели — только для посадки.</summary>
    public void SetMobs(IReadOnlyList<NavMob> mobs, IReadOnlyList<NavMob>? guards = null) => (_mobs, _guards) = (mobs, guards ?? []);

    public DriveStep Tick(DateTime now, DriveHost host)
    {
        if (Done)
            return DriveStep.None;
        var at = host.At;
        _fly = host.Fly ?? _fly;
        if (_stuck > 0 && at.DistanceTo(_stuckAt) >= GroundDrive.StuckForget)
            _stuck = 0;
        if (_start is null)
        {
            (_start, _nextPlan, _phaseSince, _last) = (now, now, now, at);
            Log($"Лечу{About()}: {_goal}, по прямой {at.DistanceTo(_goal):0} м");
        }
        if (_options.Limit is { } limit && now - _start >= limit)
            return Finish(DriveStatus.Failed, $"не долетел за {limit.TotalSeconds:0} с", host);
        if (host.Flying is not { } flying)
            return Finish(DriveStatus.Failed, "не знаем, летит ли перс (поле не найдено для этого сервера)", host);

        var moved = at.DistanceTo(_last);
        _last = at;
        switch (_phase)
        {
            case Phase.TakeOff:
                if (flying)
                {
                    Enter(Phase.Fly, now);
                    Log("Взлетел");
                    break;
                }
                // Сесть здесь, а уже на земле — взлетать незачем (на этаже цели: под мостом, когда цель на мосту, — нет)
                if (_options.Land && at.HorizontalDistanceTo(_goal) <= Math.Max(1, _options.Tolerance)
                    && OnGoalFloor(at))
                {
                    Log($"Уже на земле{About()}");
                    return Finish(DriveStatus.Arrived, "уже на земле", host);
                }
                if (host.HasFlyer == false)
                    return Finish(DriveStatus.Failed, "полётника нет — «Полёт» не жму", host);
                var wet = Swimming(host);
                if (wet && !Surfaced(now, at))
                {
                    // Из-под воды «Полёт» не взлетает — сначала всплыть: «плыть в точку» выше на SwimRise, пока поднимается
                    if (_swimAt is { } swum && now - swum < SwimPatience)
                        return Emit();
                    if (++_swims > MaxSwims)
                        return Finish(DriveStatus.Failed, $"не всплыл за {MaxSwims} раз", host);
                    if (_swims == 1)
                        Log("В воде — всплываю, потом взлечу");
                    (_swimAt, _swimFrom, _sent) = (now, at.Height, null);
                    Send(new DriveCommand(DriveMove.Swim, at with { Height = at.Height + SwimRise }));
                    return Emit();
                }
                if (_toggledAt is not { } pressed || now - pressed >= TakeOffWait)
                {
                    if (_toggles >= (wet ? WaterToggles : MaxToggles))
                        return Finish(DriveStatus.Failed, $"не взлетел{(wet ? " из воды" : "")} за {_toggles} раза", host);
                    (_toggledAt, _toggles) = (now, _toggles + 1);
                    _sent = null;
                    Send(new DriveCommand(DriveMove.TakeOff, at));
                }
                return Emit();

            case Phase.Hover:
                _stillTicks = moved < Still ? _stillTicks + 1 : 0;
                if (_stillTicks < StillTicks && now - _phaseSince < HoverMax)
                    return Emit();
                if (!_options.Land && !_options.Dive)
                {
                    Log($"Долетел{About()}");
                    return Finish(DriveStatus.Arrived, _arrivedWhy, host);
                }
                if (_options.Land && NoLanding(at) is { } why)
                {
                    // Сесть нельзя — к ближайшей суше вне агра (на своей высоте), там снова зависнуть и сесть
                    if (++_landMoves > MaxLandMoves || LandingSpot(at) is not { } spot)
                        return Finish(DriveStatus.Failed, $"{why} — садиться негде ближе {Land.DrySearch:0} м", host);
                    Log($"{why} — сяду в {at.HorizontalDistanceTo(spot):0} м: {spot}");
                    (_goal, _route, _hold) = (spot, null, null);
                    (_force, _retarget) = (true, true);
                    Enter(Phase.Fly, now);
                    return Emit();
                }
                Enter(Phase.Landing, now);
                (_toggledAt, _toggles, _fallFrom, _fallSince) = (now, 1, at.Height, now);
                Send(new DriveCommand(DriveMove.Land, at));
                return Emit();

            case Phase.Landing:
                if (flying)
                {
                    (_fallFrom, _fallSince) = (at.Height, now);
                    if (now - _toggledAt!.Value >= DismountMax)
                    {
                        if (_toggles >= MaxToggles)
                            return Finish(DriveStatus.Failed, "не сел", host);
                        (_toggledAt, _toggles) = (now, _toggles + 1);
                        _sent = null;
                        Send(new DriveCommand(DriveMove.Land, at));
                    }
                    return Emit();
                }
                // Нырнуть: упал в воду — плыть к цели с её высотой (с дальностью — до неё: моба бьют издали)
                if (_options.Dive && Swimming(host))
                {
                    if (at.DistanceTo(_aim) <= Math.Max(GroundDrive.DiveTolerance, _options.Reach ?? 0))
                    {
                        Log($"Нырнул{About()}");
                        return Finish(DriveStatus.Arrived, "", host);
                    }
                    if (now - _phaseSince >= FallMax)
                        return Finish(DriveStatus.Failed, $"не доплыл за {FallMax.TotalSeconds:0} с", host);
                    Send(new DriveCommand(DriveMove.Swim, _aim with { Height = Math.Max(_aim.Height, _land.GroundAt(_aim.X, _aim.Y) ?? float.MinValue) }));
                    return Emit();
                }
                _stillTicks = moved < Still ? _stillTicks + 1 : 0;
                // Пол — опора (на краю камня перс стоит на его верхе, а под центром — земля ниже на 0,4 м), нет её — этаж или рельеф
                var floor = _land.Support(at.X, at.Y, at.Height)?.Height ?? _land.FloorNear(at.X, at.Y, at.Height)?.Height ?? _land.GroundAt(at.X, at.Y);
                var above = at.Height - floor;
                if (above is not >= OnFloor)
                {
                    if (_stillTicks >= (above is null ? LandStillTicks : StillTicks) || now - _phaseSince >= FallMax)
                    {
                        _status = DriveStatus.Arrived;
                        _reason = _arrivedWhy;
                        Log($"Сел{About()}");
                    }
                    return Emit();
                }
                if (at.Height <= _fallFrom - HangDrop)
                    (_fallFrom, _fallSince) = (at.Height, now);
                if (now - _fallSince < HangWait)
                    return Emit();
                if (_hangSteps >= MaxHangSteps)
                    return Finish(DriveStatus.Failed, "завис в воздухе", host);
                if (Sidestep(at, floor!.Value) is not { } side)
                {
                    Log($"Завис в воздухе на {above:0.0} м над полом — шагнуть некуда");
                    return Finish(DriveStatus.Failed, "завис в воздухе", host);
                }
                _hangSteps++;
                Log($"Завис в воздухе на {above:0.0} м над полом — шаг в сторону");
                (_fallFrom, _fallSince) = (at.Height, now);
                Send(new DriveCommand(DriveMove.Run, side));
                return Emit();
        }

        // Летит
        if (!flying)
        {
            Log("Не в воздухе — взлетаю снова");
            Enter(Phase.TakeOff, now);
            (_toggledAt, _toggles) = (null, 0);
            return Emit();
        }
        if (Arrived(at) || AtNearest(at))
        {
            if (!Arrived(at))
            {
                Log($"Ближе нельзя: {_route!.Reason}");
                _arrivedWhy = $"ближе нельзя: {_route.Reason}";
            }
            // Сесть, нырнуть или ждать покоя — сначала зависнуть и остановиться
            if (_options.Land || _options.Dive || _options.Settle)
            {
                Enter(Phase.Hover, now);
                _stillTicks = 0;
                Send(new DriveCommand(DriveMove.Fly, at));
                return Emit();
            }
            Log($"Долетел{About()}");
            return Finish(DriveStatus.Arrived, _arrivedWhy, host);
        }

        if (Collect(now, at, host) is { } failed)
            return failed;
        // Долетел до конца пути «поиск не уложился» (до лучшего места) — висеть и спросить поиск отсюда (идущий от другого места —
        // дождаться и спросить снова). Отсюда тоже не полный путь — лётом не долететь: поведение сядет и пойдёт пешком (сетка на земле
        // знает входы), а не висеть здесь до шести застреваний. Полный — его возьмёт Collect. Поиск ограничен кубами и кончается сам,
        // но холодные карты строятся секунды (кэш общий на вкладки): срок EndWait — только от зависшего, свой — с его запуска, чужой —
        // с прилёта сюда
        if (_route is { Status: NavRouteStatus.TooLong } partial && _next >= partial.Points.Count - 1
            && partial.Points[partial.Points.Count - 1].At is var end && at.DistanceTo(end) <= PointReached)
        {
            if (_answer is { } answer && answer.From.DistanceTo(at) <= PointReached && answer.Status != NavRouteStatus.Found)
                return Finish(DriveStatus.Failed, $"не долететь: {answer.Reason}", host);
            _atEnd ??= now;
            if (_plan is null)
                _force = true;
            Plan(now, at);
            var mine = _plan is not null && _planFrom.DistanceTo(at) <= PointReached;
            if (now - (mine ? _planAt : _atEnd.Value) >= EndWait)
                return Finish(DriveStatus.Failed,
                    $"не долететь: {partial.Reason}; поиск {(mine ? "отсюда" : "с дороги")} не ответил за {EndWait.TotalSeconds:0} с", host);
            Send(new DriveCommand(DriveMove.Fly, end));
            return Emit();
        }
        _atEnd = null;
        Plan(now, at);
        if (_route is null)
        {
            // Первый путь ищется — висеть на месте; дольше MapWait (строится карта квадрата) — напрямик, пока не найдётся
            if (_plan is not null && !_waitMap && now - _planAt >= MapWait)
                GoStraight(now, at);
            else
            {
                _hold ??= at;
                Send(new DriveCommand(DriveMove.Fly, _hold.Value));
                return Emit();
            }
        }
        if (_escape.Count > 0 && Escaped(now, at))
            return Emit();
        var target = _escape.Count > 0 ? _escape[0] : Follow(at);
        if (CheckStuck(now, at, target, host))
            return Emit();
        Send(new DriveCommand(DriveMove.Fly, target));
        return Emit();
    }

    public DriveStep Stop(DriveHost host) => Done ? DriveStep.None : Finish(DriveStatus.Stopped, "остановлен", host);

    // ── Путь ──

    private void Plan(DateTime now, Position at)
    {
        if (_plan is not null || (now < _nextPlan && !_force))
            return;
        // Карты нет — прямая к цели одна на поход (заново — только к сдвинутой цели или после застревания)
        if (_map is null && _route is not null && !_retarget)
        {
            (_force, _nextPlan) = (false, now + Replan);
            return;
        }
        // Цель, цены, мобы и карты те же, что в прошлом поиске, путь по карте идёт — тот же ответ: не искать (с высоты перелёта цены
        // считаются по месту перса, потому сравниваются они же)
        if (!_force && !_retarget && _map is { } same && _route is not null && _status == DriveStatus.Walking && _asked is { } k
            && now - k.At < SameKeep && k.Goal == _goal && k.Built == same.Built && k.Costs == AirNav.Effective(at, _goal, Costs()) && k.Mobs.SequenceEqual(_mobs))
        {
            _nextPlan = now + Replan;
            return;
        }
        // Изменились только мобы — путь заново только там, где они есть; весь — не реже SameKeep
        var near = !_force && !_retarget && _map is not null && _status == DriveStatus.Walking && _route is { HasPath: true } && now - _fullAt < SameKeep
                   && _asked is { } last && last.Goal == _goal && last.Built == _map.Built && last.Costs == AirNav.Effective(at, _goal, Costs())
            ? (_route, _next, last.Mobs) : ((NavRoute Route, int Next, NavMob[] Before)?)null;
        if (near is null)
            _fullAt = now;
        (_force, _planRetarget, _retarget, _nextPlan, _planAt, _planFrom) = (false, _retarget, false, now + Replan, now, at);
        var (mobs, costs, old, goal) = (_mobs, Costs(), _route is null ? null : Remaining(at), _goal);
        _planGoal = goal;
        if (_map is { } asked)
            _asked = (goal, AirNav.Effective(at, goal, costs), mobs.ToArray(), -1, now);
        if (_map is not { } map)
        {
            _plan = Task.FromResult<(NavRoute, float?)>((Straight(at, goal, costs, mobs), null));
            return;
        }
        (NavRoute, float?) Work() => near is { } n && map.FindNear(at, n.Route, n.Next, mobs, n.Before, costs) is { } part
            ? part
            : (map.FindPath(at, goal, mobs, costs), old is null ? null : map.PathCost(old, mobs, costs));
        _plan = _background ? Task.Run(Work) : Task.FromResult(Work());
    }

    // Без карты места — напрямик: путь из двух точек; cruise — вверх до этой высоты, над цель на ней и к цели. Прямая (или участок на
    // высоте перелёта) задевает шар агра из mobs — вверх, над шарами и к цели (Over)
    private NavRoute Straight(Position at, Position goal, AirCosts costs, IReadOnlyList<NavMob> mobs, float? cruise = null)
    {
        cruise = Over(at, goal, cruise, costs, mobs) ?? cruise;
        var line = cruise is { } up ? new[] { at, at with { Height = up }, goal with { Height = up }, goal } : [at, goal];
        var length = 0f;
        for (var i = 1; i < line.Length; i++)
            length += line[i - 1].DistanceTo(line[i]);
        return new NavRoute(NavRouteStatus.Found, "", line.Select(p => new NavPoint(p, NavArea.Ground, p.Height)).ToList())
        {
            Length = length,
            Seconds = length / costs.FlySpeed,
            Cost = length,
        };
    }

    // Высота, на которой лететь напрямик над шарами агра, если прямая (по профилю высоты перелёта cruise) задевает шар: не ниже
    // перелёта (его нет — не ниже перса) и выше верха самого высокого задетого шара на OverSpare, не выше потолка полёта. null —
    // прямая шаров не задевает, либо и на потолке задевает (моб высоко: лететь как есть, строка в лог один раз за поход). Шары, в
    // которых начало или цель, не считаются: из них выходим и к ним летим
    private float? Over(Position at, Position goal, float? cruise, AirCosts costs, IReadOnlyList<NavMob> mobs)
    {
        var balls = mobs.Select(m => (m.At, Radius: m.AggroRadius + costs.AggroMargin))
            .Where(b => at.DistanceTo(b.At) > b.Radius && goal.DistanceTo(b.At) > b.Radius).ToList();
        List<(Position At, float Radius)> Hit(float? up)
        {
            var line = up is { } h ? new[] { at, at with { Height = h }, goal with { Height = h }, goal } : [at, goal];
            return balls.Where(b => Enumerable.Range(1, line.Length - 1).Any(i => AirNav.SegmentDistance(line[i - 1], line[i], b.At) <= b.Radius)).ToList();
        }
        // Подъём задевает другой шар (выше первого) — ещё выше; выше потолка нельзя — лететь как есть
        var up = cruise;
        for (var hit = Hit(up); hit.Count > 0; hit = Hit(up))
        {
            var higher = Math.Min(Math.Max(up ?? at.Height, hit.Max(b => b.At.Height + b.Radius) + OverSpare), AirMap.Ceiling - 1);
            if (higher <= (up ?? at.Height))
            {
                if (!_overLogged)
                    Log($"Напрямик: агр моба не обойти сверху (потолок полёта {AirMap.Ceiling:0} м) — лечу как есть");
                _overLogged = true;
                return null;
            }
            up = higher;
        }
        return up == cruise ? null : up;
    }

    private void GoStraight(DateTime now, Position at)
    {
        if (_status != DriveStatus.Direct)
            Log($"Путь в воздухе не найден за {MapWait.TotalSeconds:0} с ({MapBuilding}) — лечу напрямик");
        // Карта строится, высота перелёта задана, перс ниже неё — сначала набрать её (как путь по карте): прямая на своей высоте упирается в холм
        var costs = Costs();
        float? cruise = _map is not null && AirNav.Effective(at, _goal, costs).Cruise is { } up && at.Height < up - costs.CruiseSlack ? up : null;
        (_route, _next, _status, _reason, _hold, _planStale) = (Straight(at, _goal, costs, _mobs, cruise), 1, DriveStatus.Direct, MapBuilding, null, true);
        ResetStuck(now, at);
    }

    // Поход кончился (поиск не нашёл путь, ошибки поиска) — его шаг, с «зависнуть»: без команды перс летел бы дальше по последней; иначе null
    private DriveStep? Collect(DateTime now, Position at, DriveHost host)
    {
        if (_plan is not { IsCompleted: true } done)
            return null;
        _plan = null;
        if (_planStale)
        {
            (_planStale, _force) = (false, true);
            return null;
        }
        if (done.IsFaulted)
        {
            var error = done.Exception?.GetBaseException().Message;
            Log($"Путь в воздухе: ошибка — {error}");
            return ++_planErrors >= MaxPlanErrors
                ? Finish(DriveStatus.Failed, $"не долететь: поиск пути упал {MaxPlanErrors} раза подряд — {error}", host)
                : null;
        }
        _planErrors = 0;
        // Карты, которые поиск сам и построил, — не перемена: считаются после него
        if (_asked is { } asked && _map is { } built)
            _asked = asked with { Built = built.Built };
        var (route, old) = done.Result;
        // Цель сменилась, пока искали: путь к новой — со следующего шага, старый пока в силе
        if (_planGoal != _goal)
            return null;
        _answer = (_planFrom, route.Status, route.Reason);
        // Летим напрямик, пока строилась карта: путь по ней — первый
        var straight = _status == DriveStatus.Direct && _map is not null;
        if (!route.HasPath)
            return _route is null || _planRetarget || straight ? Finish(DriveStatus.Failed, $"не долететь: {route.Reason}", host) : null;
        // Путь к той же цели — новый, только если заметно дешевле; к сдвинутой — всегда; до самой цели вместо пути до лучшего места
        // («не уложился», «ближе нельзя») — тоже всегда: остаток старого до его конца короткий и всегда дешевле
        if (_route is not null && !_planRetarget && !straight && old is { } cost && route.Cost > cost * (1 - BetterShare) - BetterBy
            && !(route.Status == NavRouteStatus.Found && _route.Status != NavRouteStatus.Found))
            return null;
        // Путь до самой цели, остаток которого цел, на путь до лучшего места не менять (мобы или место застревания утяжелили поиск):
        // тот короче и «дешевле», а в его конце пришлось бы сдаться
        if (_route is { Status: NavRouteStatus.Found } && !_planRetarget && !straight && old is not null && route.Status != NavRouteStatus.Found)
            return null;
        var quiet = _route is not null && _planRetarget && !straight;
        var first = _route is null || straight;
        _hold = null;
        _waitMap = false;
        (_route, _next, _status, _reason) = _map is null
            ? (route, 1, DriveStatus.Direct, NoMap)
            : (route, 1, DriveStatus.Walking, route.Status == NavRouteStatus.Found ? "" : route.Reason);
        ResetStuck(now, at);
        if (quiet)
            return null;
        if (_map is null)
            Log($"Лечу напрямик ({NoMap}): {route.Length:0} м, ~{route.Seconds:0} с");
        else
            Log($"{(first ? "Путь" : "Путь (заново)")} в воздухе: {route.Length:0} м, ~{route.Seconds:0} с, точек {route.Points.Count}"
                + (route.Status == NavRouteStatus.Found ? "" : $" — {route.Reason}"));
        return null;
    }

    // Остаток пути от перса: перс и точки с той, к которой летим
    private List<Position> Remaining(Position at)
    {
        var points = new List<Position> { at };
        points.AddRange(_route!.Points.Skip(_next).Select(p => p.At));
        return points;
    }

    private Position Follow(Position at)
    {
        // Напрямик — без карты: её квадрат ещё строится, вопрос к ней ждал бы постройки
        var map = _status == DriveStatus.Direct ? null : _map;
        var points = _route!.Points;
        // Пройдена — если и прямая к следующей свободна: у тела (19.12 Comeback: перс в 1 м от него) путь отводит на метр и обходит,
        // а срезая эти точки, перс упирался в то же тело снова
        while (_next < points.Count - 1 && at.DistanceTo(points[_next].At) <= PointReached && map?.SegmentFree(at, points[_next + 1].At) != false)
            _next++;
        // Поворот близко, до следующей прямая свободна — сразу к ней (игра пропускает команду, данную сразу после прихода в точку)
        if (_next < points.Count - 1 && at.DistanceTo(points[_next].At) <= Lookahead && map?.SegmentFree(at, points[_next + 1].At) == true)
            _next++;
        var target = points[_next].At;
        // К цели внизу вблизи — сначала над неё, потом отвесно: в полёте ниже ~1,6 м над полом не опуститься, наискось перс упирается в пол
        // в стороне от цели и висит (10.12 PW Classic, посадка на крышу: в 1,06 м от цели, застрял 6 раз). Дальше — наискось в точку над
        // целью (на DescentNear выше), если перс выше неё и отрезок свободен (те же тела, что у остальных отрезков пути)
        if (_next == points.Count - 1 && _options.Reach is null && target.Height < at.Height - Descent && at.HorizontalDistanceTo(target) > Descent)
        {
            if (at.HorizontalDistanceTo(target) >= DescentNear && target with { Height = target.Height + DescentNear } is var aim
                && at.Height > aim.Height && map?.SegmentFree(at, aim) != false)
                return aim;
            if (target with { Height = at.Height } is var over && map?.SegmentFree(at, over) != false)
                return over;
        }
        return target;
    }

    private AirCosts Costs()
    {
        var costs = _options.Air ?? new AirCosts();
        return costs with { AggroMargin = _options.AggroMargin, FlySpeed = _fly ?? costs.FlySpeed };
    }

    // На дальности — по прямой с высотой (в полёте — к самой цели или над ней, если она под водой), иначе — над точкой на её высоте
    private bool Arrived(Position at)
        => _options.Reach is { } reach && (_goal == _aim || !_options.Dive && !_options.Land && _goal.X == _aim.X && _goal.Y == _aim.Y)
            ? at.DistanceTo(_aim) <= reach
            : at.HorizontalDistanceTo(_goal) <= Math.Max(1, _options.Tolerance) && Math.Abs(at.Height - _goal.Height) <= Math.Max(GoalHeight, _options.Tolerance);

    // Перс на этаже цели — как у «дошёл» по земле (GroundDrive.ArrivedAt): пол цели по Местности (не высота цели как есть: у мест
    // заданий она неточна), в воде или без пола Местности — по плоскости
    private bool OnGoalFloor(Position at)
        => _land.GoalFloor(_goal.X, _goal.Y, _goal.Height) is not { Kind: not FloorKind.Water } floor
           || GroundDrive.SameFloor(_land, at, floor.Height, _options.Tolerance);

    // Цель под телом (навес на лодке): путь — до ближайшего места над её полом, долетел до его конца — ближе нельзя
    private bool AtNearest(Position at)
        => _route is { Status: NavRouteStatus.Nearest } route && _next >= route.Points.Count - 1
           && at.DistanceTo(route.Points[route.Points.Count - 1].At) <= PointReached;

    // ── Вода и посадка ──

    // Куда лететь: точка «в воде» (нырнуть) или под водой на дальности (моб в воде: воздушная карта считает поверхность полом — цель
    // была бы «в теле») — над ней, над поверхностью (под водой не летают)
    private Position FlyGoal(Position goal)
        => (_options.Dive || _options.Reach is not null && !_options.Land) && _land.WaterSurface(goal.X, goal.Y) is { } surface
           && goal.Height < surface + GoalHeight
            ? goal with { Height = surface + GoalHeight }
            : goal;

    // Плывёт: флаг памяти, без него — вода над ногами глубже метра (по файлам)
    private bool Swimming(DriveHost host)
        => host.Flying != true && (host.InWater ?? _land.WaterSurface(host.At.X, host.At.Y) is { } s && s - host.At.Height >= 1);

    // Всплыл: поверхность по файлам — ноги на глубине плавания перса (SwimBelow), ИЛИ за SwimPatience поднялся меньше Rose и ноги не
    // глубже самой большой глубины плавания (рослый перс держится ниже SwimBelow; упёршийся под водой в тело — глубже, не всплыл);
    // поверхности не знаем — только «перестал подниматься»
    private bool Surfaced(DateTime now, Position at)
    {
        var surface = _land.WaterSurface(at.X, at.Y);
        if (surface is { } s && at.Height >= s - GroundDrive.SwimBelow - SurfaceSlack)
            return true;
        var stalled = _swimAt is { } swum && now - swum >= SwimPatience && at.Height - _swimFrom < Rose;
        return stalled && (surface is not { } deep || at.Height >= deep - GroundDrive.SwimBelowMax - SurfaceSlack);
    }

    // Почему здесь не сесть: вода внизу, внизу не встать (круча, тело) или агр моба рядом (наземный подойдёт к севшему: 10.12 сел в 10 м от скорпиона с агром 8 —
    // убит); null — можно
    private string? NoLanding(Position at)
    {
        if (_land.WaterDepth(at.X, at.Y, at.Height) is > 0)
            return "под персом вода";
        if (!Stands(at.X, at.Y, at.Height))
            return "внизу не встать";
        foreach (var m in _mobs.Concat(_guards))
            if (at.HorizontalDistanceTo(m.At) <= m.AggroRadius + _options.AggroMargin)
                return m.Id < 0 ? "рядом «Камень грез»" : $"рядом агр моба ({at.HorizontalDistanceTo(m.At):0} м, агр {m.AggroRadius:0} м)";
        return null;
    }

    // Внизу можно встать (Land.Footing: не вода, не круча, не в тело); рельефа не знаем — не судим: пол неизвестен и при посадке
    private bool Stands(float x, float y, float h) => _land.GroundAt(x, y) is null || _land.Footing(x, y, h) is not null;

    // Где сесть: ближайшая суша (воды ближе 5 м нет) не дальше 40 м, где можно встать, на кольце — дальше всех от края зон агра (с запасом
    // LandSpare)
    private Position? LandingSpot(Position at)
    {
        var mobs = _mobs.Concat(_guards).ToList();
        var margin = _options.AggroMargin;
        // Нельзя встать — оценка ниже любого минимума: место не берётся. Встаём на верхний пол столба: берег бывает выше перса
        float Clearance(float x, float y)
            => !Stands(x, y, Math.Max(at.Height, TopFloor(x, y))) ? float.MinValue
                : mobs.Count == 0 ? float.MaxValue : mobs.Min(m => m.At.HorizontalDistanceTo(new Position(x, at.Height, y)) - m.AggroRadius - margin);
        // Высота — над верхним полом места: берег бывает выше перса над водой (10.12: висел у склона на 3 м ниже его верха)
        return _land.NearestDry(at, Land.DrySearch, Clearance, LandSpare) is { } spot
            ? spot with { Height = Math.Max(at.Height, TopFloor(spot.X, spot.Y) + GoalHeight) }
            : null;
    }

    // Верхний пол для стояния в столбе над (x; y); пола нет — 0
    private float TopFloor(float x, float y) => _land.Floors(x, y).Where(f => f.Standable).Select(f => f.Height).DefaultIfEmpty(0).Max();

    // Куда шагнуть зависшему: HangStep м в одну из 8 сторон — по пути тело на своей высоте ни во что не упирается, внизу можно встать
    // (Land.Footing: не вода, не круча, не в тело) не ниже своего пола больше чем на этаж (не к обрыву); из таких — пол ближе к своему
    private Position? Sidestep(Position at, float floor)
    {
        Position? best = null;
        for (var i = 0; i < 8; i++)
        {
            var angle = 2 * Math.PI * i / 8;
            float dx = HangStep * (float)Math.Cos(angle), dy = HangStep * (float)Math.Sin(angle);
            if (_land.Blocked(at.X + dx / 2, at.Y + dy / 2, at.Height) || _land.Blocked(at.X + dx, at.Y + dy, at.Height)
                || _land.Footing(at.X + dx, at.Y + dy, at.Height) is not { } foot || foot < floor - GroundDrive.FloorGap)
                continue;
            if (best is not { } b || Math.Abs(foot - floor) < Math.Abs(b.Height - floor))
                best = new Position(at.X + dx, foot, at.Y + dy);
        }
        return best;
    }

    // ── Застревание ──

    private void ResetStuck(DateTime now, Position at)
    {
        _target = default;
        (_best, _bestSince) = (float.MaxValue, now);
    }

    private bool CheckStuck(DateTime now, Position at, Position target, DriveHost host)
    {
        if (target != _target)
        {
            (_target, _best, _bestSince) = (target, at.DistanceTo(target), now);
            return false;
        }
        var left = at.DistanceTo(target);
        if (left < _best - Closer)
        {
            (_best, _bestSince) = (left, now);
            return false;
        }
        if (now - _bestSince < NoCloser)
            return false;
        if (_status == DriveStatus.Direct && _map is not null)
        {
            // Напрямик, пока строится карта, упёрся — не застревание: висеть и ждать путь по карте (напрямик в тот же холм — снова)
            Log("Напрямик упёрся — жду карту места");
            (_route, _waitMap, _hold) = (null, true, at);
            ResetStuck(now, at);
            Send(new DriveCommand(DriveMove.Fly, at));
            return true;
        }
        (_stuck, _stuckAt) = (_stuck + 1, at);
        var way = at.DistanceTo(target);
        var ahead = way < 0.01f ? at : new Position(at.X + (target.X - at.X) / way * StuckAhead, at.Height + (target.Height - at.Height) / way * StuckAhead,
            at.Y + (target.Y - at.Y) / way * StuckAhead);
        _map?.AddStuck(ahead, StuckRadius, GroundDrive.StuckLife);
        if (_stuck > MaxStuck)
        {
            Finish(DriveStatus.Failed, $"застрял {_stuck} раз", host);
            return true;
        }
        // Упёрся, летя по пути, — выбираться от этого места к точке, куда летел; упёрся, выбираясь, — следующий сдвиг от того же места
        if (_escape.Count == 0)
            (_escapeFrom, _escapeTo, _escapeTry) = (at, target, 0);
        _escape.Clear();
        ResetStuck(now, at);
        if (Escape(at) is { } way2)
        {
            Log($"Застрял в воздухе у {at} ({_stuck}) — место впереди обхожу {GroundDrive.StuckLife.TotalSeconds:0} с, выбираюсь: {way2}");
            Send(new DriveCommand(DriveMove.Fly, _escape[0]));
            return true;
        }
        Log($"Застрял в воздухе у {at} ({_stuck}) — место впереди обхожу {GroundDrive.StuckLife.TotalSeconds:0} с, путь заново");
        (_route, _force) = (null, true);
        Send(new DriveCommand(DriveMove.Fly, at));
        return true;
    }

    // Следующий сдвиг от места, где упёрся (ниже, выше, левее, правее — первый, куда по карте можно: от перса к месту сбоку, оттуда
    // вперёд за место): точки в _escape и слово для лога; null — сдвиги кончились
    private string? Escape(Position at)
    {
        var (from, to) = (_escapeFrom, _escapeTo);
        float dx = to.X - from.X, dy = to.Y - from.Y;
        var flat = (float)Math.Sqrt(dx * dx + dy * dy);
        // Вперёд — по горизонтали к точке, куда летел (над ней — отвесно: вперёд некуда, только сдвиг)
        float fx = flat < 0.1f ? 0 : dx / flat, fy = flat < 0.1f ? 0 : dy / flat, forward = Math.Min(EscapeAhead, flat);
        (string Name, float X, float H, float Y)[] shifts =
        [
            ("ниже", 0, -EscapeStep, 0), ("выше", 0, EscapeStep, 0),
            ("левее", -fy * EscapeStep, 0, fx * EscapeStep), ("правее", fy * EscapeStep, 0, -fx * EscapeStep),
        ];
        while (_escapeTry < shifts.Length)
        {
            var (name, sx, sh, sy) = shifts[_escapeTry++];
            if (flat < 0.1f && sh == 0)
                continue;
            var side = new Position(from.X + sx, from.Height + sh, from.Y + sy);
            var past = new Position(side.X + fx * forward, side.Height, side.Y + fy * forward);
            if (!Open(at, side) || !Open(side, past))
                continue;
            _escape.Add(side);
            if (forward > EscapeReached)
                _escape.Add(past);
            return $"{name} на {EscapeStep:0.0} м и вперёд на {forward:0} м";
        }
        return null;
    }

    // Отрезок свободен по карте (карты нет — не ниже земли), конец — не ниже MinAir над опорой под ним
    private bool Open(Position a, Position b)
        => (_map is { } map ? map.Free(b.X, b.Height, b.Y) && map.SegmentFree(a, b)
               : _land.GroundAt(b.X, b.Y) is not { } ground || b.Height > ground + AirMap.GroundGap)
           && _land.Floors(b.X, b.Y).Where(f => f.Height <= b.Height).Select(f => f.Height).DefaultIfEmpty(float.MinValue).Max() + MinAir
           <= b.Height + MinAirSlack;

    // Выбирается: точка пройдена — к следующей; все пройдены — путь заново отсюда (висеть, пока не найден). true — шаг уже решён
    private bool Escaped(DateTime now, Position at)
    {
        while (_escape.Count > 0 && at.DistanceTo(_escape[0]) <= EscapeReached)
            _escape.RemoveAt(0);
        if (_escape.Count > 0)
            return false;
        (_route, _force) = (null, true);
        ResetStuck(now, at);
        _hold = at;
        Send(new DriveCommand(DriveMove.Fly, at));
        return true;
    }

    // ── Итог и команды ──

    private void Enter(Phase phase, DateTime now) => (_phase, _phaseSince) = (phase, now);

    private DriveStep Finish(DriveStatus status, string reason, DriveHost? host)
    {
        (_status, _reason) = (status, reason);
        if (status == DriveStatus.Failed)
            Log($"Не долететь{About()}: {reason}");
        // Конец: в воздухе — зависнуть на месте, в воде — плыть в своё место, на земле — стоять
        if (host is { } h)
        {
            _sent = null;
            Send(new DriveCommand(h.Flying == true ? DriveMove.Fly : Swimming(h) ? DriveMove.Swim : DriveMove.Stand, h.At));
        }
        return Emit();
    }

    private void Send(DriveCommand command)
    {
        if (_sent is { } old && old.Move == command.Move && old.To.DistanceTo(command.To) < SameCommand)
            return;
        _sent = _out = command;
    }

    private DriveStep Emit()
    {
        if (_out is null && _log.Count == 0)
            return DriveStep.None;
        var step = new DriveStep(_out, _log, null);
        (_out, _log) = (null, []);
        return step;
    }

    private void Log(string line) => _log.Add(line);

    private string About() => _options.What.Length > 0 ? $" к {_options.What}" : "";
}
