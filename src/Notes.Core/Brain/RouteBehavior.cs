using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.Logging;
using Notes.Core.Profiles;
using Notes.Core.Settings;
using Notes.Core.Travel;
using Notes.Core.World;

namespace Notes.Core.Brain;

/// <summary>
/// Обход маршрута в режиме «Собирать ресурсы»: точки по порядку, после последней — снова первая. Сначала добираемся до
/// текущей точки (по дороге ничего не копаем), потом <see cref="GatherBehavior"/> (стоит раньше; что и где копать, говорит
/// обход — <see cref="IGatherScope"/>) копает то, что задано у этой точки, в радиусе от неё; напавших бьёт бой. Копать больше
/// нечего — сразу к следующей точке (не возвращаясь на эту). До точки ведёт водитель (<see cref="DriveWalk"/>, один поход на
/// точку): в воздухе — полётом в обход гор, деревьев и агра мобов, по земле — по рельефу в обход агра; холостые точки «облететь
/// гору» не нужны. На подлёте уже видно нужный ресурс у точки — сразу к нему (копание ведёт водителем), до самой точки
/// не летим; его не взяли (толпа мобов, нет кирки и т.п.) — тогда всё-таки к точке, а если весь её круг уже на виду (другого
/// нужного там нет) — сразу к следующей. Как добираться, решает сама точка. «В воздухе» — летим на её высоте и копаем с полётника
/// (с земли и из воды взлетит водитель). На земле — уже летим: водитель долетает и садится у неё (не в воду и не в агр), копаем
/// пешком; идём пешком: так и идём, не взлетаем. Не дошли до точки дважды подряд — пропускаем её.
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
    // Вещи на земле игра показывает не дальше ~74 м (замер 30.11, 1.3.6: пропадает на 79, появляется на 74,5) — ближе этого
    // видим всё, что лежит
    private const float SightRange = 70f;

    private int _index;
    // Долетели до текущей точки — теперь копаем у неё (сбрасывается при переходе к следующей)
    private bool _arrived;
    private bool? _inAir;
    private int _failures;
    // Последняя точка, до которой долетели (с 0); null — ещё ни одной
    private int? _lastVisited;
    // Вернуться к точке по-настоящему (с её высотой): после ухода вверх над ней «дошли по горизонтали» — неправда
    private bool _returning;
    // Какой маршрут обходим (номер из общего файла): сменили в окне на ходу — начинаем новый с первой точки
    private string? _routeId;
    // Поход водителя к точке; условия похода — на точку, решаем в начале похода (сели по дороге — тот же поход)
    private readonly DriveWalk _walk = new();
    private DriveOptions _options = new();
    private int _optionsFor = -1;
    // На точку «пришли» раньше: увидели её ресурс на подлёте; к самой точке не летали
    private bool _early;
    // У этой точки ранний приход уже не вышел (ресурс не взяли) — только долететь до неё
    private bool _noEarly;
    // Ждём у точки ресурс, который вот-вот появится
    private readonly RespawnWait _respawn = new();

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

    // Каждый снимок, даже когда ход у копания
    public void Observe(BrainContext c, IBehavior? acted)
    {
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
            (_index, _arrived, _returning, _failures, _lastVisited) = (0, false, false, 0, null);
            _respawn.Reset();
            c.Log.Info($"Маршрут сменился: {points.Count} точек, начинаю с 1-й");
        }

        if (_index >= points.Count)
            _index = 0;
        var point = points[_index];
        if (PrepareTravel(c, point))
            return true;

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

            // Копать нечего — сразу к следующей: водитель сам обойдёт горы и мобов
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
            else
            {
                Next(c, "здесь всё");
                point = points[_index];
                if (PrepareTravel(c, point))
                    return true;
            }
        }
        // Дошли (поход кончился; точка на земле — уже не в воздухе: садит водитель): со следующего шага копаем у этой точки
        else if (!_returning && !_walk.Active && w.Host.Position.HorizontalDistanceTo(point.Position) <= ArriveDistance
                 && (Flies(c, point) || w.Host.Flying != true))
        {
            _arrived = true;
            _lastVisited = _index;
            c.Log.Info($"На точке {_index + 1}/{points.Count} — ищу: {point.Describe()}");
            Status = $"на точке {_index + 1}/{points.Count}";
            return true;
        }

        var distance = w.Host.Position.HorizontalDistanceTo(point.Position);
        var where = $"точке {_index + 1}/{points.Count} ({point.Describe()}), {distance:0} м";

        // Весь круг точки уже на виду, а нужного в нём нет — к следующей, к самой точке лететь незачем. Нужный вот-вот появится —
        // летим на точку ждать его
        if (points.Count > 1 && !_returning && InSight(c, point)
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
        if (!_returning && !_noEarly && Flies(c, point) == (w.Host.Flying == true) && SeesResource(c, point))
        {
            _walk.Stop(c);
            (_arrived, _early) = (true, true);
            _lastVisited = _index;
            c.Log.Info($"Вижу ресурс у точки {_index + 1}/{points.Count} ({distance:0} м до точки) — сразу к нему");
            Status = $"на точке {_index + 1}/{points.Count}";
            return true;
        }

        // К точке — водитель: в воздухе — полётом, по земле — по рельефу; агромобов обходим всегда (драка — только у точки). В лог — когда
        // поход начался: пока тело занято (зовём пета), поход не начинается, и строка шла бы каждый ход
        var starting = !_walk.Active && distance > ArriveDistance;
        var travel = Travel(c, point);
        if (starting && _walk.Active)
            c.Log.Info((_inAir == true ? "Лечу к " : "Иду к ") + where);
        switch (travel)
        {
            case DriveStatus.Walking:
                Status = (_inAir == true ? "лечу к " : "иду к ") + where;
                return true;
            case DriveStatus.Arrived:
                // Дошли: со следующего хода — «на точке» (возврат на неё — тоже)
                _returning = false;
                _failures = 0;
                return true;
            default:
                // Не взлетели к точке в воздухе — обойти маршрут нельзя
                if (Flies(c, point) && w.Host.Flying != true)
                    return c.RequestStop($"точка {_index + 1} в воздухе, а взлететь не вышло: {_walk.Failure}");
                c.Log.Warning($"Не дойти до точки {_index + 1}: {_walk.Failure}");
                if (++_failures >= FailuresToSkip)
                    Next(c, $"не дошли {FailuresToSkip} раза подряд, пропускаю");
                return true;
        }
    }

    // Поход к точке. Точка в воздухе — лётом на её высоте (с земли и из воды взлетит водитель); на земле, а летим — долететь и сесть
    // (не в воду и не в агр); пешком — пешком. Фоновый: бой его перебьёт
    private DriveStatus Travel(BrainContext c, RoutePoint point)
    {
        if (!_walk.Active || _optionsFor != _index)
        {
            var air = Flies(c, point);
            _options = DriveWalk.Options(c, $"точки {_index + 1}", avoidAggro: true, air: air) with { Tolerance = MoveTolerance };
            if (air)
                _options = _options with { Air = new AirCosts { Cruise = point.Position.Height } };
            else if (_options.Air is not null)
                _options = _options with { Land = true };
            _optionsFor = _index;
        }
        return _walk.Step(c, point.Position, _options, ActionPriority.Background);
    }

    // Ждём ресурс у точки: стоим у самой точки (в полёте — висим на её высоте); отошли копать — назад на неё. Ход занят
    private bool HoldForRespawn(BrainContext c, RoutePoint point)
    {
        var w = c.World;
        Status = _respawn.Status(c, _index, c.Settings.Route.Points.Count);
        var away = _inAir == true ? w.Host.Position.DistanceTo(point.Position) : w.Host.Position.HorizontalDistanceTo(point.Position);
        if (away > ArriveDistance || _walk.Active)
            Travel(c, point);
        return true;
    }

    /// <summary>
    /// Подготовить способ хода к точке: точка в воздухе — лететь (взлетит водитель; призванного «на время боя» пета — сначала
    /// отозвать); полётник потеряли, а точка в воздухе — остановиться. true — ход занят (отзыв пета или остановка), дальше не идём.
    /// </summary>
    private bool PrepareTravel(BrainContext c, RoutePoint point)
    {
        var w = c.World;

        // Точка в воздухе (или всё лётом): пешком до неё не дойти — обязаны лететь. С земли и из воды взлетит водитель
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

        // Точка в воздухе, а перс не в воздухе (слез у прошлой точки, упал). Пет «на время боя» призван, а боя нет — сначала отозвать:
        // отзыв после взлёта отменил бы полёт
        if (_inAir == true && w.Host.Flying != true && PetBehavior.RecallBeforeTakeOff(c))
        {
            Status = "отзываю пета, потом взлетаю";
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
        _failures = 0;
        (_early, _noEarly) = (false, false);
        _respawn.Reset();
        c.Log.Info($"Точка {was + 1} — {why}; дальше {_index + 1}/{points.Count}");
    }

    public void OnOutcome(BrainContext c, ActionOutcome outcome) => _walk.OnOutcome(c, outcome);

    public void Reset()
    {
        _index = 0;
        _arrived = false;
        _inAir = null;
        _failures = 0;
        _lastVisited = null;
        _returning = false;
        _routeId = null;
        _walk.Reset();
        _optionsFor = -1;
        (_early, _noEarly) = (false, false);
        _respawn.Reset();
        Status = null;
    }
}
