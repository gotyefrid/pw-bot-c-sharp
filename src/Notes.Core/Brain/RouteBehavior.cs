using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.Logging;
using Notes.Core.Profiles;
using Notes.Core.Settings;
using Notes.Core.World;

namespace Notes.Core.Brain;

/// <summary>
/// Обход маршрута в режиме «Собирать ресурсы»: точки по порядку, после последней — снова первая. Сначала добираемся до
/// текущей точки (по дороге ничего не копаем), потом <see cref="GatherBehavior"/> (стоит раньше; что и где копать, говорит
/// обход — <see cref="IGatherScope"/>) копает то, что задано у этой точки, в радиусе от неё; напавших бьёт бой. Копать больше
/// нечего — сразу к следующей точке (не возвращаясь на эту). Путь до точки — наш (<see cref="SmartWalk"/>): в воздухе — полётом
/// по гипотенузе в обход гор, деревьев и агра мобов, по земле — бегом по рельефу в обход агра; холостые точки «облететь
/// гору» не нужны. На подлёте уже видно нужный ресурс у точки — сразу к нему (копание ведёт нашим путём), до самой точки
/// не летим; его не взяли (толпа мобов, нет кирки и т.п.) — тогда всё-таки к точке, а если весь её круг уже на виду (другого
/// нужного там нет) — сразу к следующей. Нашего пути нет (нет рельефа, в воде) — как раньше. Как добираться, решает сама точка. «В воздухе» — летим на её высоте и копаем с полётника (на
/// земле взлетаем, в воде сначала всплываем — <see cref="WaterExit"/>; ниже точки больше чем на 3 м — сначала вертикально
/// вверх на её высоту, потом к ней). На земле — уже летим: долетаем до неё, слезаем с полётника и копаем пешком; идём
/// пешком: так и идём (с автопутём), не взлетаем. Слезаем, только остановившись над точкой (<see cref="LandingStop"/>): на ходу
/// по инерции пролетели бы дальше.
/// <para>
/// У точки нужного нет, а нужный ей ресурс вот-вот появится (знаем, когда он здесь пропал) — не уходим, ждём у самой точки
/// (<see cref="RespawnWait"/>): в полёте — висим на её высоте. Ждём «ходом» обхода — бой, лут и банки работают как обычно.
/// </para>
/// </summary>
/// <param name="start">С какой точки начинать (с 0) — выбранная в окне или ближайшая к персонажу; не настройка, в файл не пишется.</param>
public sealed class RouteBehavior(IReadOnlyCollection<uint> tools, int start = 0) : IBehavior, IRouteProgress, IGatherScope, IWatchingBehavior
{
    // Дошли — ближе этого к точке по земле (высота не важна: в полёте точку могли записать у земли)
    private const float ArriveDistance = 5f;
    private const float MoveTolerance = 3f;
    // Столько раз подряд не дошли до точки (упёрлись) — пропускаем её
    private const int FailuresToSkip = 2;
    // В полёте ниже точки больше чем на столько — сначала подъём на её высоту
    private const float ClimbFirst = 3f;
    // Вещи на земле игра показывает не дальше ~74 м (замер 30.11, 1.3.6: пропадает на 79, появляется на 74,5) — ближе этого
    // видим всё, что лежит
    private const float SightRange = 70f;
    // Не взлетели или не слезли (не отправилось) — пробуем снова не чаще этого
    private static readonly TimeSpan FlyRetry = TimeSpan.FromSeconds(2);

    private int _index;
    // Долетели до текущей точки — теперь копаем у неё (сбрасывается при переходе к следующей)
    private bool _arrived;
    private bool? _inAir;
    private int _failures;
    // Последняя точка, до которой долетели (с 0); null — ещё ни одной
    private int? _lastVisited;
    // Вернуться к точке по-настоящему (с её высотой): после ухода вверх над ней «дошли по горизонтали» — неправда
    private bool _returning;
    // У точки всё выкопано — возвращаемся на неё, чтобы к следующей лететь от точки, а не от последнего ресурса
    private bool _leaving;
    // Подъём на высоту точки перед полётом к ней; не поднялись (потолок, скала) — до следующей точки летим к ней напрямую
    private MoveAction? _climb;
    private bool _climbFailed;
    // Какой маршрут обходим (номер из общего файла): сменили в окне на ходу — начинаем новый с первой точки
    private string? _routeId;
    // Вода: всплыть перед взлётом
    private readonly WaterExit _water = new();
    private DateTime _flyAt = DateTime.MinValue;
    // Наш путь до точки (в обход агра)
    private readonly SmartWalk _walk = new();
    // На точку «пришли» раньше: увидели её ресурс на подлёте; к самой точке не летали
    private bool _early;
    // У этой точки ранний приход уже не вышел (ресурс не взяли) — только долететь до неё
    private bool _noEarly;
    // Ждём у точки ресурс, который вот-вот появится
    private readonly RespawnWait _respawn = new();
    // Перед тем как слезть у точки на земле — остановиться в воздухе
    private readonly LandingStop _landStop = new();

    public string Name => "обход";
    public string? Status { get; private set; }

    /// <summary>Номер текущей точки (с 0).</summary>
    public int Index => _index;

    // Что и где копать при обходе (IGatherScope): только долетев до текущей точки — в радиусе от неё то, что задано у этой точки
    public bool Enabled(BrainContext c) => _arrived && c.Settings.Route.Points.Count > 0;

    public bool InArea(BrainContext c, Position p)
        => Current(c) is { } point && p.HorizontalDistanceTo(point.Position) <= point.Radius;

    public bool Wanted(BrainContext c, string name) => Current(c)?.Wants(name) == true;
    public bool Listed(BrainContext c, string name) => Current(c)?.Lists(name) == true;

    public string Where(BrainContext c)
        => c.Settings.Route.Points.Count > 0 ? $" у точки {_index % c.Settings.Route.Points.Count + 1}/{c.Settings.Route.Points.Count}" : "";

    public NpcInfo? Guard(BrainContext c, Position p) => DangerZones.Guard(c.World, p, c.Settings.Route, c.Settings.Walk.AggroMargin);

    // Обход в полёте — к ресурсу сверху: по земле и в воде путь выбирает игра, как раньше
    public bool FromAbove(BrainContext c) => _inAir == true && c.World.Host.Flying == true;

    // Между ресурсами у точки — на высоте самой точки: она записана в полёте над мобами и рельефом
    public float? FlightHeight(BrainContext c) => FromAbove(c) ? Current(c)?.Position.Height : null;

    public NpcInfo? GuardOnPath(BrainContext c, Position from, Position to) => DangerZones.GuardOnPath(c.World, from, to, c.Settings.Route, c.Settings.Walk.AggroMargin);

    public bool AirPoint(BrainContext c) => Current(c) is { } point && Flies(c, point);

    public bool AlwaysFly(BrainContext c) => !c.Settings.Route.ChooseTravel;

    public bool FlyWhenStuck(BrainContext c) => true;

    // К точке и у неё — лётом: точка записана в полёте, или выключено «Сам выбирать: пешком или лётом» (тогда всё лётом)
    private static bool Flies(BrainContext c, RoutePoint point) => point.Flying || !c.Settings.Route.ChooseTravel;

    private RoutePoint? Current(BrainContext c)
    {
        var points = c.Settings.Route.Points;
        return points.Count == 0 ? null : points[_index % points.Count];
    }

    // Каждый снимок, даже когда ход у копания: на точке — заранее читать место до следующей (иначе после копки перс стоял, пока
    // читался квадрат: 30.11 — 8 с на квадрат с 12 тыс. моделей)
    public void Observe(BrainContext c, IBehavior? acted)
    {
        var points = c.Settings.Route.Points;
        if (_arrived && c.Planner is { } planner && points.Count > 1)
            planner.ReadyToward(c.World.Host.Position, points[(_index + 1) % points.Count].Position);
        // Останавливались перед посадкой, а ход взял другой (бой) — «зависнуть» не держит ему тело
        if (acted is not null && acted != this)
            _landStop.Cancel(c);

        // Ждали ресурс у точки — появился: ждать больше нечего, копает копание (оно раньше нас)
        if (_respawn.Active && Current(c) is { } point
            && c.World.GroundItems.FirstOrDefault(i => i is { Kind: GroundItemKind.Resource, Special: false }
                                                       && i.Position.HorizontalDistanceTo(point.Position) <= point.Radius && point.Wants(i.Name)) is { } item)
            _respawn.Appeared(c, _index, item.Name);
    }

    public bool Tick(BrainContext c)
    {
        Status = null;
        var w = c.World;
        var route = c.Settings.Route;
        var points = route.Points;
        if (points.Count == 0)
            return c.RequestStop("маршрут пуст — добавьте точки на вкладке «Ресы»");
        if (tools.Count > 0 && !w.Inventory.Any(i => tools.Contains(i.Tid)))
            return c.RequestStop("нет кирки в сумке");

        if (_inAir is null)
        {
            _inAir = w.Host.Flying == true;
            _index = start >= 0 && start < points.Count ? start : 0;
            c.Log.Info($"Обход: {points.Count} точек, начинаю с {_index + 1}-й, {(_inAir.Value ? "в воздухе" : "по земле")}, "
                       + $"ресурсы в {points[_index].Radius} м от точки");
        }

        if (_routeId is null)
            _routeId = route.RouteId;
        else if (_routeId != route.RouteId)
        {
            _routeId = route.RouteId;
            (_index, _arrived, _returning, _leaving, _failures, _lastVisited, _climbFailed) = (0, false, false, false, 0, null, false);
            _water.Reset();
            _respawn.Reset();
            _flyAt = DateTime.MinValue;
            c.Log.Info($"Маршрут сменился: {points.Count} точек, начинаю с 1-й");
        }

        if (_index >= points.Count)
            _index = 0;
        var point = points[_index];
        if (PrepareTravel(c, point))
            return true;

        var pending = c.Mine.OfType<MoveAction>().FirstOrDefault();
        if (_arrived)
        {
            // Тело занято (подбор, каст, взлёт) — копание получило бы «занято»; это не «копать нечего», ждём
            if (c.Runner.BodyBusy(w) is { } busy)
            {
                Status = $"на точке {_index + 1}/{points.Count}: жду — {busy}";
                return true;
            }

            // У точки копать больше нечего (иначе ход взяло бы копание); полная сумка и ресурсы не влезают — обходить дальше незачем
            if (w.BagFull && w.GroundItems.Any(i => Blocked(c, i)))
                return c.RequestStop("сумка полна — добыча ресурсов не помещается");

            // Без нашего пути — от точки к точке: отошли копать (в полёте — и по высоте) — сначала назад на точку (путь между
            // точками проложен игроком). Нашим путём — сразу к следующей: он сам обойдёт горы и мобов
            var away = _inAir == true ? w.Host.Position.DistanceTo(point.Position) : w.Host.Position.HorizontalDistanceTo(point.Position);
            var missed = _early ? Seen(c, point) : [];
            if (missed.Count > 0 && points.Count > 1 && InSight(c, point))
            {
                // Пришли раньше ради ресурса, копание его пропустило (толпа, «не копаю N мин» и т.п.), а весь круг точки на виду —
                // другого нужного там нет, на саму точку лететь незачем (05.12: летели 17 с, чтобы там сказать «здесь всё»)
                var names = string.Join(", ", missed.Select(i => i.Name).Distinct());
                Next(c, $"{names} на подлёте не взял, весь круг на виду ({w.Host.Position.HorizontalDistanceTo(point.Position):0} м до неё) — на точку не лечу");
                point = points[_index];
                if (PrepareTravel(c, point))
                    return true;
            }
            else if (missed.Count > 0)
            {
                // Пришли раньше ради ресурса, а он всё лежит — копание его не берёт: долетим до самой точки и поищем там
                (_arrived, _early, _noEarly) = (false, false, true);
                c.Log.Info($"Точка {_index + 1}: ресурс на подлёте не взял — лечу на саму точку");
            }
            else if (_respawn.Start(c, point, _index))
            {
                // Нужный ресурс вот-вот появится — ждём у точки; не дождались — дальше
                if (!_respawn.Expired(c))
                    return HoldForRespawn(c, point);
                Next(c, _respawn.GiveUp(c));
                point = points[_index];
                if (PrepareTravel(c, point))
                    return true;
            }
            else if (away > ArriveDistance && !OurPath(c))
            {
                _arrived = false;
                _returning = true;
                _leaving = true;
                c.Log.Info($"Точка {_index + 1} — здесь всё; возвращаюсь на неё, от неё — к следующей");
            }
            else
            {
                Next(c, "здесь всё");
                point = points[_index];
                if (PrepareTravel(c, point))
                    return true;
            }
        }
        else if (!_returning && w.Host.Position.HorizontalDistanceTo(point.Position) <= ArriveDistance && pending?.Point != point.Position)
        {
            if (_leaving && _respawn.Start(c, point, _index))
            {
                // Вернулись на отработанную точку, а нужный ресурс вот-вот появится — ждём здесь (как у точки после поиска)
                (_arrived, _leaving) = (true, false);
                _lastVisited = _index;
                return HoldForRespawn(c, point);
            }
            if (_leaving)
            {
                // Вернулись на отработанную точку — сразу к следующей, без нового поиска
                Next(c, "вернулся на неё");
                point = points[_index];
                if (PrepareTravel(c, point))
                    return true;
            }
            else
            {
                // Точка на земле, а летим (к ней летели на её высоте): слезть с полётника — копать пешком
                if (!Flies(c, point) && w.Host.Flying == true)
                {
                    // Под нами вода — сначала к суше (точка сухая — к ней, иначе к ближайшей): в воде наземного пета не призвать
                    if (DryAbove(c, point.Position) is { } dry)
                    {
                        Status = $"лечу к суше у точки {_index + 1}/{points.Count}, чтобы слезть";
                        if (!c.Mine.OfType<MoveAction>().Any())
                            c.Send(new MoveAction(dry, 2f, fly: true) { Priority = ActionPriority.Normal });
                        return true;
                    }
                    Status = $"слезаю с полётника у точки {_index + 1}/{points.Count}";
                    if (c.Mine.OfType<FlyAction>().Any() || c.Now < _flyAt)
                        return true;
                    if (!_landStop.Stopped(c))
                    {
                        Status = $"останавливаюсь у точки {_index + 1}/{points.Count}, потом слезаю";
                        return true;
                    }
                    if (c.Send(new FlyAction(up: false) { Priority = ActionPriority.Normal }) == SubmitStatus.Failed)
                        _flyAt = c.Now + FlyRetry;
                    return true;
                }

                // Слезли, но ещё падаем до земли — копать рано
                if (c.Mine.OfType<FlyAction>().Any())
                {
                    Status = $"сажусь у точки {_index + 1}/{points.Count}";
                    return true;
                }

                // Долетели совсем (полёт к точке закончился, с высотой): со следующего шага копаем у этой точки
                _arrived = true;
                _lastVisited = _index;
                c.Log.Info($"На точке {_index + 1}/{points.Count} — ищу: {point.Describe()}");
                Status = $"на точке {_index + 1}/{points.Count}";
                return true;
            }
        }

        var distance = w.Host.Position.HorizontalDistanceTo(point.Position);
        var where = $"точке {_index + 1}/{points.Count} ({point.Describe()}), {distance:0} м";

        // Наш путь до точки: в воздухе — полётом, по земле — бегом; агромобов обходим всегда (драка — только у точки)
        if (OurPath(c))
        {
            // Весь круг точки уже на виду, а нужного в нём нет — к следующей, к самой точке лететь незачем. Нужный вот-вот появится —
            // летим на точку ждать его
            if (points.Count > 1 && !_returning && !_leaving && InSight(c, point)
                && !w.GroundItems.Any(i => i.Kind == GroundItemKind.Resource && i.Position.HorizontalDistanceTo(point.Position) <= point.Radius
                                           && (point.Wants(i.Name) || point.Lists(i.Name)))
                && !_respawn.Start(c, point, _index))
            {
                _walk.Stop(c);
                _lastVisited = _index;
                Next(c, $"вся видна ({distance:0} м до неё), нужного нет");
                return true;
            }

            // На подлёте видно нужный ресурс у точки — сразу к нему (так же летим или идём, как у точки)
            if (!_returning && !_leaving && !_noEarly && Flies(c, point) == (w.Host.Flying == true) && SeesResource(c, point))
            {
                _walk.Stop(c);
                (_arrived, _early) = (true, true);
                _lastVisited = _index;
                c.Log.Info($"Вижу ресурс у точки {_index + 1}/{points.Count} ({distance:0} м до точки) — сразу к нему");
                Status = $"на точке {_index + 1}/{points.Count}";
                return true;
            }

            if (!_walk.Active && distance > ArriveDistance)
                c.Log.Info((_inAir == true ? "Лечу к " : "Иду к ") + where + " — нашим путём");
            switch (_walk.Step(c, point.Position, $"точки {_index + 1}", MoveTolerance, ActionPriority.Background, avoidAggro: true))
            {
                case WalkStep.Walking:
                    Status = (_inAir == true ? "лечу к " : "иду к ") + where;
                    return true;
                case WalkStep.Arrived:
                    // Дошли: со следующего хода — «на точке» (возврат на неё — тоже)
                    _returning = false;
                    _failures = 0;
                    return true;
                case WalkStep.Failed:
                    if (++_failures >= FailuresToSkip)
                        Next(c, $"не дошли нашим путём {FailuresToSkip} раза подряд, пропускаю");
                    return true;
            }
        }
        if (pending is not null && pending.Point == point.Position)
        {
            Status = (_inAir == true ? "лечу к " : "иду к ") + where;
            return true;
        }

        // Ниже точки (после копки, ухода от моба) — сначала вертикально вверх на её высоту, потом к ней: не наискосок над мобами
        if (_inAir == true && !_climbFailed && w.Host.Position.Height < point.Position.Height - ClimbFirst && distance > ArriveDistance)
        {
            Status = $"поднимаюсь на высоту точки {_index + 1}/{points.Count}, {point.Position.Height - w.Host.Position.Height:0} м";
            if (pending is not null && ReferenceEquals(pending, _climb))
                return true;

            var climb = new MoveAction(new Position(w.Host.Position.X, point.Position.Height, w.Host.Position.Y), MoveTolerance, fly: true)
                { Priority = ActionPriority.Background };
            var climbing = pending is null ? c.Send(climb) : c.Replace(climb);
            if (climbing == SubmitStatus.Sent)
            {
                _climb = climb;
                c.Log.Info($"Поднимаюсь на высоту точки {_index + 1} (+{point.Position.Height - w.Host.Position.Height:0} м), потом к ней");
            }
            return climbing is SubmitStatus.Sent or SubmitStatus.AlreadyPending;
        }

        var move = MoveTo(c, point);
        // Ещё долетаем до прошлой точки — сразу к новой
        var sent = pending is null ? c.Send(move) : c.Replace(move);
        if (sent == SubmitStatus.Sent)
        {
            _returning = false;
            c.Log.Info((_inAir == true ? "Лечу к " : "Иду к ") + where);
        }
        Status = (_inAir == true ? "лечу к " : "иду к ") + where;
        return sent is SubmitStatus.Sent or SubmitStatus.AlreadyPending;
    }

    // Ход к точке одной командой: в воздухе — на её высоту, в воде — плывём в точку с её высотой (обычный ход держит глубину),
    // по земле — автопутём игры
    private MoveAction MoveTo(BrainContext c, RoutePoint point)
        => _inAir == true ? new MoveAction(point.Position, MoveTolerance, fly: true) { Priority = ActionPriority.Background }
            : c.Swimming ? new MoveAction(point.Position, MoveTolerance, swim: true) { Priority = ActionPriority.Background }
            : new MoveAction(point.Position, MoveTolerance, MoveWay.GameRoute) { Priority = ActionPriority.Background };

    // Ждём ресурс у точки: стоим у самой точки (в полёте — висим на её высоте); отошли копать — назад на неё. Ход занят
    private bool HoldForRespawn(BrainContext c, RoutePoint point)
    {
        var w = c.World;
        Status = _respawn.Status(c, _index, c.Settings.Route.Points.Count);
        var away = _inAir == true ? w.Host.Position.DistanceTo(point.Position) : w.Host.Position.HorizontalDistanceTo(point.Position);
        if (away <= ArriveDistance)
            return true;

        if (OurPath(c) && _walk.Step(c, point.Position, $"точки {_index + 1}", MoveTolerance, ActionPriority.Background, avoidAggro: true) == WalkStep.Walking)
            return true;
        if (!c.Mine.OfType<MoveAction>().Any())
            c.Send(MoveTo(c, point));
        return true;
    }

    /// <summary>
    /// Подготовить способ хода к точке: точка в воздухе — включить полёт (с земли взлететь, из воды всплыть); полётник
    /// потеряли, а точка в воздухе — остановиться. true — ход занят (взлёт, всплытие или остановка), дальше не идём.
    /// </summary>
    private bool PrepareTravel(BrainContext c, RoutePoint point)
    {
        var w = c.World;

        // Точка в воздухе (или всё лётом): пешком до неё не дойти — обязаны лететь. С земли взлетаем, из воды сначала всплывём
        if (Flies(c, point))
        {
            if (!c.Runner.Capabilities.Has(Capability.FlyTo))
                return c.RequestStop($"точка {_index + 1} в воздухе, а летать в точку на этом сервере бот не умеет");
            if (w.Host.Flying != true)
            {
                if (w.Host.Flying is null)
                    return c.RequestStop($"точка {_index + 1} в воздухе, а бот не видит, летит ли персонаж на этом сервере");
                if (w.HasFlyer == false)
                    return c.RequestStop($"точка {_index + 1} в воздухе, а полётника нет");
            }
            if (_inAir != true)
            {
                _inAir = true;
                if (w.Host.Flying != true)
                    c.Log.Info(point.Flying ? $"Точка {_index + 1} в воздухе — взлетаю" : $"Точка {_index + 1} на земле, но всё лётом — взлетаю");
            }
        }

        // Точка на земле, а перс не в воздухе (слез у прошлой точки, упал, полётник сняли) — к ней пешком, не взлетаем
        if (!Flies(c, point) && _inAir == true && w.Host.Flying == false)
        {
            _inAir = false;
            c.Log.Info($"Точка {_index + 1} на земле — дальше пешком");
        }

        // Не в воде (вышли, взлетели) — прошлое всплытие забыть: следующий заход в воду снова с движения вверх
        if (w.Host.InWater != true || w.Host.Flying == true)
            _water.Reset();

        // В воде: сначала всплыть движением, на поверхности — «Полёт»
        if (_inAir == true && w.Host.Flying != true && w.Host.InWater == true)
        {
            _climb = null;
            switch (_water.Step(c))
            {
                case WaterExitStep.Going:
                    Status = _water.Status ?? "всплываю";
                    return true;
                case WaterExitStep.Failed:
                    return c.RequestStop(_water.Failed ?? "не выбрался из воды");
            }
        }

        // Точка в воздухе, а перс на земле (слез у прошлой точки, упал) — взлетаем
        if (_inAir == true && w.Host.Flying == false)
        {
            Status = "взлетаю";
            if (c.Now < _flyAt)
                return true;
            // Пет «на время боя» призван, а боя нет — сначала отозвать: отзыв после взлёта отменил бы полёт
            if (PetBehavior.RecallBeforeTakeOff(c))
            {
                Status = "отзываю пета, потом взлетаю";
                return true;
            }
            var sent = c.Send(new FlyAction(up: true) { Priority = ActionPriority.Normal });
            if (sent == SubmitStatus.Failed)
                _flyAt = c.Now + FlyRetry;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Куда вернуться после смерти (<see cref="DeathReturnBehavior"/>): к последней посещённой точке (ни одной — к текущей), на её
    /// высоте, если она «в воздухе» (на земле — сесть у неё); обход дальше — с неё, искать заново. Маршрут пуст — null (бот остановится).
    /// </summary>
    public Spot? AfterDeath(BrainContext c)
    {
        var points = c.Settings.Route.Points;
        if (points.Count == 0)
            return null;

        BackToLastVisited(c);
        var point = points[_index % points.Count];
        return new Spot(point.Position, Flies(c, point) ? TripEnd.Air : TripEnd.Ground);
    }

    /// <summary>
    /// Снова к последней посещённой точке и искать у неё заново (после ухода от опасного моба: он, скорее всего, отошёл).
    /// Ни одной ещё не было — к текущей.
    /// </summary>
    public void BackToLastVisited(BrainContext c)
    {
        var points = c.Settings.Route.Points;
        if (_lastVisited is int last && last < points.Count)
            _index = last;
        _arrived = false;
        _failures = 0;
        _returning = true;
        _leaving = false;
        _climbFailed = false;
        (_early, _noEarly) = (false, false);
        _respawn.Reset();
    }

    /// <summary>
    /// Бросить точку, у которой напал опасный моб, и уйти к следующей (улететь вверх нельзя — драться не будем). Уже летим к
    /// следующей — так и летим.
    /// </summary>
    public void Skip(BrainContext c, string why)
    {
        if (!_arrived && !_returning)
            return;
        _returning = false;
        Next(c, why);
    }

    // Видно нужный ресурс в радиусе точки, без опасного моба рядом и с местом в сумке
    private bool SeesResource(BrainContext c, RoutePoint point) => Seen(c, point).Count > 0;

    private List<GroundItem> Seen(BrainContext c, RoutePoint point)
        => c.World.GroundItems.Where(i => i.Kind == GroundItemKind.Resource && i.Position.HorizontalDistanceTo(point.Position) <= point.Radius
                                          && (i.Special ? point.Lists(i.Name) : point.Wants(i.Name) && c.World.FitsInBag(i))
                                          && Guard(c, i.Position) is null).ToList();

    // Весь круг ресурсов точки уже на виду: всё, что в нём лежит, видно отсюда
    private static bool InSight(BrainContext c, RoutePoint point) => c.World.Host.Position.DistanceTo(point.Position) + point.Radius <= SightRange;

    // Наш путь есть и годится здесь: рельеф прочитан, не в воде
    // Куда долететь, чтобы слезть не в воду: под нами суша — никуда (null); вода — точка, если она сухая, иначе ближайшая суша;
    // суши рядом нет — слезаем как есть
    private static Position? DryAbove(BrainContext c, Position point)
    {
        var here = c.World.Host.Position;
        if (!DryLand.Wet(c, here.X, here.Y, here.Height))
            return null;
        if (!DryLand.Wet(c, point.X, point.Y, here.Height) && here.HorizontalDistanceTo(point) > 2f)
            return point with { Height = here.Height };
        return DryLand.Nearest(c, here) ?? DryLand.Nearest(c, here, clear: 0);
    }

    // Наш путь — и в воде: вода для пути — земля (поплыли — ведёт дальше, не отдаёт игре)
    private static bool OurPath(BrainContext c) => c.Planner is not null;

    // Нужный обычный ресурс у точки, который не ляжет в сумку
    private bool Blocked(BrainContext c, GroundItem item)
        => item is { Kind: GroundItemKind.Resource, Special: false } && InArea(c, item.Position) && Wanted(c, item.Name)
           && !c.World.FitsInBag(item);

    private void Next(BrainContext c, string why)
    {
        var points = c.Settings.Route.Points;
        var was = _index;
        _index = (_index + 1) % points.Count;
        _arrived = false;
        _leaving = false;
        _failures = 0;
        _climbFailed = false;
        (_early, _noEarly) = (false, false);
        _respawn.Reset();
        c.Log.Info($"Точка {was + 1} — {why}; дальше {_index + 1}/{points.Count}");
    }

    public void OnOutcome(BrainContext c, ActionOutcome outcome)
    {
        _water.OnOutcome(c, outcome);
        if (outcome.Action is FlyAction && outcome.Status is ActionStatus.Failed or ActionStatus.Rejected or ActionStatus.Timeout)
            _flyAt = c.Now + FlyRetry;

        if (outcome.Action is not MoveAction move)
            return;
        if (ReferenceEquals(move, _climb))
        {
            _climb = null;
            // Подъём не дошёл — это не «не дойти до точки»: летим к ней напрямую
            if (outcome.Status == ActionStatus.Rejected)
            {
                _climbFailed = true;
                c.Log.Warning($"Не поднялся на высоту точки ({outcome.Details}) — лечу к ней напрямую");
            }
            return;
        }
        if (outcome.Status == ActionStatus.Confirmed)
        {
            _failures = 0;
            return;
        }
        if (outcome.Status == ActionStatus.Cancelled || c.Settings.Route.Points.Count == 0
            || c.World.Host.Position.HorizontalDistanceTo(move.Point) <= ArriveDistance)
            return;

        _failures++;
        if (_failures < FailuresToSkip)
            return;
        c.Log.Warning($"Не дойти до точки: {outcome.Details}");
        Next(c, $"не дошли {FailuresToSkip} раза подряд, пропускаю");
    }

    public void Reset()
    {
        _index = 0;
        _arrived = false;
        _inAir = null;
        _failures = 0;
        _lastVisited = null;
        _returning = false;
        _leaving = false;
        _climb = null;
        _climbFailed = false;
        _routeId = null;
        _water.Reset();
        _flyAt = DateTime.MinValue;
        _walk.Reset();
        (_early, _noEarly) = (false, false);
        _respawn.Reset();
        _landStop.Reset();
        Status = null;
    }
}
