using System;
using System.Collections.Generic;
using Notes.Core.World;

namespace Notes.Core.Navigation;

/// <summary>Что делать на этом ходу ведения по пути.</summary>
public enum FollowState
{
    /// <summary>Послать команду «напрямик» в <see cref="FollowStep.Point"/> (по земле — бег, в воздухе — полёт).</summary>
    Go,

    /// <summary>Команда уже идёт — ждать.</summary>
    Wait,

    /// <summary>Дошли до цели.</summary>
    Arrived,

    /// <summary>Не дойти: пути нет или застряли — причина в <see cref="FollowStep.Note"/>.</summary>
    Failed,
}

/// <summary>Ход ведения: что делать, куда слать, и что сказать в лог (новый путь, застряли; null — нечего).</summary>
public readonly record struct FollowStep(FollowState State, Position? Point = null, string? Note = null);

/// <summary>
/// Ведение по нашему пути (<see cref="PathPlanner"/>): каждый ход говорит, куда послать команду «напрямик», дошли ли, застряли ли.
/// Сам в игру ничего не шлёт — шлёт вызывающий (бот, Probe), поэтому одно ведение на всех и проверяется без игры.
/// <para>
/// Путь пересчитывается от текущего места раз в <see cref="ReplanPeriod"/> (мобы двигаются, видно новых; от нового места прямая
/// часто уже свободна — угол срезается сам), и сразу, если застряли. Точка пути пройдена — ближе <see cref="Reached"/> (по земле —
/// по горизонтали, в воздухе — в 3D): допуск игры в 2 м здесь не годится, срезает углы о стену. Стоим на месте
/// <see cref="StuckTime"/> — команду ещё раз, потом пересчёт; <see cref="MaxStucks"/> раз подряд — не дойти.
/// </para>
/// </summary>
public sealed class PathFollower
{
    public static readonly TimeSpan ReplanPeriod = TimeSpan.FromSeconds(1);
    public static readonly TimeSpan StuckTime = TimeSpan.FromSeconds(1.5);
    public const float StuckMove = 0.3f;
    public const int MaxStucks = 4;

    private readonly PathPlanner _planner;
    private PathMode _mode;
    private PlannedPath? _path;
    private int _next;
    private DateTime _plannedAt = DateTime.MinValue;
    private Position? _sent;
    private Position _lastPlace;
    private DateTime _movedAt;
    private int _stucks;

    /// <param name="tolerance">До цели ближе — дошли, м (по земле — по горизонтали).</param>
    public PathFollower(PathPlanner planner, Position goal, PathMode mode, float tolerance = 1f)
    {
        _planner = planner;
        Goal = goal;
        _mode = mode;
        Tolerance = tolerance;
    }

    public Position Goal { get; }
    public float Tolerance { get; }
    public PathMode Mode => _mode;

    /// <summary>Текущий путь (для показа); null — ещё не строили.</summary>
    public PlannedPath? Path => _path;

    /// <summary>Сколько раз пересчитали путь (для лога).</summary>
    public int Replans { get; private set; }

    /// <summary>Точка пути, к которой идём сейчас.</summary>
    public Position? Target => _path is { Found: true } p && _next < p.Points.Count ? p.Points[_next] : null;

    /// <summary>Точка пройдена ближе этого, м: по земле — 0,5 (по горизонтали), в воздухе — 1.</summary>
    public float Reached => _mode == PathMode.Ground ? 0.5f : 1f;

    /// <summary>Перс сел или взлетел — дальше вести так (путь пересчитается сразу).</summary>
    public void SwitchMode(PathMode mode)
    {
        if (mode == _mode)
            return;
        _mode = mode;
        _plannedAt = DateTime.MinValue;
    }

    /// <summary>Ход ведения: где перс сейчас, когда, и шары агра (для полёта; null — не облетать).</summary>
    public FollowStep Tick(DateTime now, Position here, IReadOnlyList<AirDanger>? dangers = null)
    {
        if (Distance(here, Goal) <= Tolerance)
            return new FollowStep(FollowState.Arrived);

        // Стоим ли: с прошлого сдвига меньше StuckMove за StuckTime
        if (_sent is null || Distance(here, _lastPlace) > StuckMove)
        {
            if (_sent is not null)
                _stucks = 0;
            (_lastPlace, _movedAt) = (here, now);
        }
        var stuck = _sent is not null && now - _movedAt >= StuckTime;
        string? note = null;
        if (stuck)
        {
            if (++_stucks > MaxStucks)
                return new FollowStep(FollowState.Failed, Note: $"застрял {MaxStucks} раза подряд, до цели {Distance(here, Goal):0.0} м");
            note = $"стою {StuckTime.TotalSeconds:0.0} с — пересчитываю путь";
            _movedAt = now;
            _sent = null;
            _plannedAt = DateTime.MinValue;
        }

        if (_path is null || now - _plannedAt >= ReplanPeriod)
        {
            var path = _planner.Plan(here, Goal, _mode, dangers);
            _plannedAt = now;
            if (path.Found)
            {
                if (_path is null || !SameStart(path, _path))
                    note ??= _path is null ? $"путь: {path}" : $"новый путь: {path}";
                _path = path;
                _next = 1;
                Replans++;
            }
            else if (_path is null)
            {
                return new FollowStep(FollowState.Failed, Note: path.ToString());
            }
        }

        // Пройденные точки — дальше (последнюю — нет: это цель, до неё — Tolerance)
        var points = _path.Points;
        while (_next < points.Count - 1 && Distance(here, points[_next]) <= Reached)
            _next++;
        var target = points[_next];

        if (_sent is { } sent && Distance(sent, target) < 0.3f)
            return new FollowStep(FollowState.Wait, Note: note);
        _sent = target;
        return new FollowStep(FollowState.Go, target, note);
    }

    private float Distance(Position a, Position b) => _mode == PathMode.Ground ? a.HorizontalDistanceTo(b) : a.DistanceTo(b);

    // Тот же путь: первая точка, куда идти, почти та же
    private bool SameStart(PlannedPath a, PlannedPath b)
        => a.Points.Count > 1 && b.Points.Count > _next && Distance(a.Points[1], b.Points[Math.Min(_next, b.Points.Count - 1)]) < 1f;
}
