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
}

/// <summary>
/// Ведение в воздухе — чистая логика без потоков и без игры, <see cref="Tick"/> раз в 0,1 с (как <see cref="GroundDrive"/>). На земле —
/// взлёт (без полётника «Полёт» не жать), путь по воздушной карте (<see cref="AirNav"/>) в фоне, «лететь в точку» к ближайшему
/// повороту; путь заново раз в секунду — новый берётся, если остаток старого задевает тело или новый дешевле на 10 % (мобы ходят).
/// Не ближе к точке 2,5 с — застрял: путь заново, больше 5 раз — «не дойти». У цели — зависнуть; посадка
/// (<see cref="DriveOptions.Land"/>) — после полной остановки, не в воду и не в агр (с запасом), потом ждать, пока не упадёт до земли.
/// </summary>
public sealed class AirDrive : IDrive
{
    public static readonly TimeSpan Replan = TimeSpan.FromSeconds(1);
    // Точка пройдена ближе этого (3D: подъём строго вверх — тоже точки), м
    public const float PointReached = 1.5f;
    // За столько до поворота — к следующей точке, если до неё прямая свободна, м
    private const float Lookahead = 2f;
    // Дошёл: по высоте не дальше этого (над ресурсом полётник висит выше земли), м
    private const float GoalHeight = 2f;
    // Застрял: не ближе к точке на Closer за NoCloser
    public static readonly TimeSpan NoCloser = TimeSpan.FromSeconds(2.5);
    private const float Closer = 0.3f;
    public const int MaxStuck = 5;
    // Взлёт: «в воздухе» после «Полёт» — около секунды; не взлетел за TakeOffWait — ещё раз, всего MaxToggles
    public static readonly TimeSpan TakeOffWait = TimeSpan.FromSeconds(5);
    private const int MaxToggles = 2;
    // Перед посадкой — стоит: сдвиг меньше Still за шаг StillTicks шагов подряд, но не дольше HoverMax
    private const float Still = 0.05f;
    private const int StillTicks = 3;
    public static readonly TimeSpan HoverMax = TimeSpan.FromSeconds(3);
    // Посадка: слезть — до DismountMax (не слез — ещё раз), упасть до земли — до FallMax (не ждать вечно). Сел: ноги у пола Местности
    // (ближе OnFloor) и стоит StillTicks шагов; пола рядом нет (тело не знаем) — стоит LandStillTicks шагов (10.12: слез — и ещё
    // 0,3 с висит на месте, потом падает)
    public static readonly TimeSpan DismountMax = TimeSpan.FromSeconds(10), FallMax = TimeSpan.FromSeconds(60);
    private const float OnFloor = 0.3f;
    private const int LandStillTicks = 10;
    // Новый путь лучше старого, если дешевле на столько (доля) и метров
    private const float BetterShare = 0.1f, BetterBy = 5f;
    // Та же команда — ближе этого к посланной, м
    private const float SameCommand = 0.3f;

    private enum Phase
    {
        TakeOff,
        Fly,
        Hover,
        Landing,
    }

    private readonly AirNav _map;
    private readonly bool _background;
    private readonly Land _land;
    private readonly Position _goal;
    private readonly DriveOptions _options;
    private IReadOnlyList<NavMob> _mobs = [];
    // Скорость полёта перса с бафами (null — не прочитана: из цен)
    private float? _fly;

    private Phase _phase = Phase.TakeOff;
    private DriveStatus _status = DriveStatus.Waiting;
    private string _reason = "ищу путь";
    private DateTime? _start;
    private NavRoute? _route;
    private int _next;
    private Task<(NavRoute Route, float? Old)>? _plan;
    private DateTime _nextPlan;
    private bool _force;

    private DateTime? _toggledAt;
    private int _toggles;
    private DateTime _phaseSince;
    private Position _last;
    private int _stillTicks;

    // Где висеть, пока ищется первый путь (после взлёта перс ещё поднимается — команда «висеть» на каждом шаге)
    private Position? _hold;
    private Position _target;
    private float _best;
    private DateTime _bestSince;
    private int _stuck;

    private DriveCommand? _sent;
    private DriveCommand? _out;
    private List<string> _log = [];

    /// <param name="background">Путь искать в фоне (проверки без потоков — сразу, в шаге).</param>
    public AirDrive(AirNav map, Land land, Position goal, DriveOptions? options = null, bool background = true)
    {
        _background = background;
        _map = map;
        _land = land;
        _goal = goal;
        _options = options ?? new DriveOptions { Air = new AirCosts() };
    }

    public DriveOptions Options => _options;

    public bool Done => _status is DriveStatus.Arrived or DriveStatus.Failed or DriveStatus.Stopped;

    public DriveState State => new(_status, _reason, _goal, _options.What, _route?.Points ?? [], _next, _stuck);

    /// <summary>Шары агра для пути (водитель — раз в 0,5 с из снимка; пустой — не обходить).</summary>
    public void SetMobs(IReadOnlyList<NavMob> mobs) => _mobs = mobs;

    public DriveStep Tick(DateTime now, DriveHost host)
    {
        if (Done)
            return DriveStep.None;
        var at = host.At;
        _fly = host.Fly ?? _fly;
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
                if (host.HasFlyer == false)
                    return Finish(DriveStatus.Failed, "полётника нет — «Полёт» не жму", host);
                if (_toggledAt is not { } pressed || now - pressed >= TakeOffWait)
                {
                    if (_toggles >= MaxToggles)
                        return Finish(DriveStatus.Failed, $"не взлетел за {_toggles} раза", host);
                    (_toggledAt, _toggles) = (now, _toggles + 1);
                    _sent = null;
                    Send(new DriveCommand(DriveMove.TakeOff, at));
                }
                return Emit();

            case Phase.Hover:
                _stillTicks = moved < Still ? _stillTicks + 1 : 0;
                if (_stillTicks < StillTicks && now - _phaseSince < HoverMax)
                    return Emit();
                if (_land.WaterDepth(at.X, at.Y) is > 0)
                    return Finish(DriveStatus.Failed, "под персом вода — не сажусь", host);
                // Наземный моб рядом подойдёт к севшему (10.12: сел в 10 м от скорпиона с агром 8 — убит); в воздухе над ним — висеть
                if (_mobs.FirstOrDefault(m => at.HorizontalDistanceTo(m.At) <= m.AggroRadius + _options.AggroMargin) is { Id: not 0 } mob)
                    return Finish(DriveStatus.Failed, $"рядом агр моба ({at.HorizontalDistanceTo(mob.At):0} м, агр {mob.AggroRadius:0} м) — не сажусь", host);
                Enter(Phase.Landing, now);
                (_toggledAt, _toggles) = (now, 1);
                Send(new DriveCommand(DriveMove.Land, at));
                return Emit();

            case Phase.Landing:
                if (flying)
                {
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
                _stillTicks = moved < Still ? _stillTicks + 1 : 0;
                var floor = _land.FloorNear(at.X, at.Y, at.Height)?.Height ?? _land.GroundAt(at.X, at.Y);
                var onFloor = floor is { } f && at.Height - f < OnFloor;
                if (onFloor && _stillTicks >= StillTicks || _stillTicks >= LandStillTicks || now - _phaseSince >= FallMax)
                {
                    _status = DriveStatus.Arrived;
                    _reason = "";
                    Log($"Сел{About()}");
                }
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
        if (Arrived(at))
        {
            if (_options.Land)
            {
                Enter(Phase.Hover, now);
                _stillTicks = 0;
                Send(new DriveCommand(DriveMove.Fly, at));
                return Emit();
            }
            Log($"Долетел{About()}");
            return Finish(DriveStatus.Arrived, "", host);
        }

        Collect(now, at);
        if (Done)
            return Emit();
        Plan(now, at);
        if (_route is null)
        {
            // Первый путь ищется (карта квадрата строится до секунды) — висеть на месте
            _hold ??= at;
            Send(new DriveCommand(DriveMove.Fly, _hold.Value));
            return Emit();
        }
        var target = Follow(at);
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
        (_force, _nextPlan) = (false, now + Replan);
        var (mobs, costs, old) = (_mobs, Costs(), _route is null ? null : Remaining(at));
        (NavRoute, float?) Work() => (_map.FindPath(at, _goal, mobs, costs), old is null ? null : _map.PathCost(old, mobs, costs));
        _plan = _background ? Task.Run(Work) : Task.FromResult(Work());
    }

    private void Collect(DateTime now, Position at)
    {
        if (_plan is not { IsCompleted: true } done)
            return;
        _plan = null;
        if (done.IsFaulted)
        {
            Log($"Путь в воздухе: ошибка — {done.Exception?.GetBaseException().Message}");
            return;
        }
        var (route, old) = done.Result;
        if (!route.HasPath)
        {
            if (_route is null)
                Finish(DriveStatus.Failed, $"не долететь: {route.Reason}", null);
            return;
        }
        if (_route is not null && old is { } cost && route.Cost > cost * (1 - BetterShare) - BetterBy)
            return;
        var first = _route is null;
        _hold = null;
        (_route, _next, _status, _reason) = (route, 1, DriveStatus.Walking, route.Status == NavRouteStatus.Found ? "" : route.Reason);
        ResetStuck(now, at);
        Log($"{(first ? "Путь" : "Путь (заново)")} в воздухе: {route.Length:0} м, ~{route.Seconds:0} с, точек {route.Points.Count}"
            + (route.Status == NavRouteStatus.Found ? "" : $" — {route.Reason}"));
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
        var points = _route!.Points;
        while (_next < points.Count - 1 && at.DistanceTo(points[_next].At) <= PointReached)
            _next++;
        // Поворот близко, до следующей прямая свободна — сразу к ней (игра пропускает команду, данную сразу после прихода в точку)
        if (_next < points.Count - 1 && at.DistanceTo(points[_next].At) <= Lookahead && _map.SegmentFree(at, points[_next + 1].At))
            _next++;
        return points[_next].At;
    }

    private AirCosts Costs()
    {
        var costs = _options.Air ?? new AirCosts();
        return costs with { AggroMargin = _options.AggroMargin, FlySpeed = _fly ?? costs.FlySpeed };
    }

    private bool Arrived(Position at)
        => at.HorizontalDistanceTo(_goal) <= Math.Max(1, _options.Tolerance) && Math.Abs(at.Height - _goal.Height) <= Math.Max(GoalHeight, _options.Tolerance);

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
        _stuck++;
        if (_stuck > MaxStuck)
        {
            Finish(DriveStatus.Failed, $"застрял {_stuck} раз", host);
            return true;
        }
        Log($"Застрял в воздухе у {at} ({_stuck}) — путь заново");
        (_route, _force) = (null, true);
        ResetStuck(now, at);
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
        // Конец: в воздухе — зависнуть на месте, на земле — стоять
        if (host is { } h)
        {
            _sent = null;
            Send(new DriveCommand(h.Flying == true ? DriveMove.Fly : DriveMove.Stand, h.At));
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
