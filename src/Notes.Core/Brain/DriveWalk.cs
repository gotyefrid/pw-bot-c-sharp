using System;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.Travel;
using Notes.Core.World;

namespace Notes.Core.Brain;

/// <summary>
/// Поход водителем у поведения: одно <see cref="DriveAction"/> на цель, итог — итог пути (дошёл, не дойти), а не поворота. Цель
/// движется (моб, пет) — тот же поход, водителю — новое место (<see cref="DriveAction.MoveGoal"/>: путь заново он решает сам). Другая
/// цель или другие условия похода — новый поход. Вытеснил более важный (бой) — на следующем ходу поход заново. Один на поведение:
/// его итоги поведение отдаёт сюда (<see cref="OnOutcome"/>).
/// </summary>
public sealed class DriveWalk
{
    // Цель сдвинулась больше этого — сказать водителю, м (новый путь он берёт сам: дальше 3 м и не чаще раза в секунду)
    private const float GoalMoved = 0.5f;

    // Подход не вышел — столько подходит само действие (игра ведёт сама), новых походов не начинаем
    private static readonly TimeSpan OffFor = TimeSpan.FromSeconds(5);

    // Итог старше этого (поведение не ходило: ход был у других) — уже не про этот ход: новый поход
    private static readonly TimeSpan Stale = TimeSpan.FromSeconds(1);

    private DriveAction? _drive;
    private ActionOutcome? _done;
    private DateTime _doneAt;
    private DateTime _offUntil;

    /// <summary>Идёт ли поход.</summary>
    public bool Active => _drive is not null;

    /// <summary>Куда идёт поход (цель); null — не идём.</summary>
    public Position? Goal => _drive?.Goal;

    /// <summary>Почему не дойти — у последнего <see cref="DriveStatus.Failed"/>.</summary>
    public string Failure { get; private set; } = "";

    /// <summary>Снимок водителя, пока он ведёт наш поход (точки пути, номер следующей); null — не наш или не идём.</summary>
    public DriveState? State(BrainContext c)
        => _drive is { } drive && c.Executor.Control.Driver?.State is { } state && state.Trip == drive.Trip ? state : null;

    /// <summary>
    /// Ход к <paramref name="goal"/>: <see cref="DriveStatus.Walking"/> — идём (и когда тело занято другим: ход занят),
    /// <see cref="DriveStatus.Arrived"/> — дошли, <see cref="DriveStatus.Failed"/> — не дойти (<see cref="Failure"/>).
    /// </summary>
    public DriveStatus Step(BrainContext c, Position goal, DriveOptions options, ActionPriority priority = ActionPriority.Normal)
    {
        if (_done is { } done)
        {
            (_drive, _done) = (null, null);
            if (c.Now - _doneAt > Stale)
                done = done with { Status = ActionStatus.Cancelled };
            if (done.Status == ActionStatus.Confirmed)
                return DriveStatus.Arrived;
            if (done.Status != ActionStatus.Cancelled)
                return Fail(done.Details);
        }

        if (_drive is { } going && c.Mine.Contains(going) && going.Options == options)
        {
            if (going.Goal.DistanceTo(goal) > GoalMoved)
                going.MoveGoal(goal);
            return DriveStatus.Walking;
        }

        var drive = new DriveAction(goal, options) { Priority = priority };
        switch (c.Replace(drive))
        {
            case SubmitStatus.Sent:
                _drive = drive;
                return DriveStatus.Walking;
            case SubmitStatus.Failed:
                _drive = null;
                return Fail("поход не начался");
            default:
                return DriveStatus.Walking;
        }
    }

    /// <summary>
    /// Подойти на дальность <paramref name="reach"/> (по прямой с высотой, <see cref="Reach"/>): пешком — к месту на дальности на этаже
    /// цели, в полёте — к ней самой. <see cref="DriveStatus.Arrived"/> — в дальности (или подходить не нужно): делать действие;
    /// <see cref="DriveStatus.Failed"/> — не дойти, следующие 5 с подходит само действие (новых походов нет).
    /// </summary>
    /// <param name="priority">Важность похода: у копания фоновая — бой, если нападут, её перебьёт.</param>
    /// <param name="avoidAggro">Обходить агр мобов (к ресурсу); к мобу, которого бьём, — нет (если не включено в настройках).</param>
    /// <param name="air">Лететь, даже если стоим на земле (водитель взлетит сам).</param>
    public DriveStatus Approach(BrainContext c, Position target, string what, float reach, ActionPriority priority = ActionPriority.Normal,
        bool avoidAggro = false, bool air = false)
    {
        var host = c.World.Host;
        if (reach <= 0 || Reach.InReach(host.Position, target, reach, host.Flying == false && host.InWater != true, c.Land))
        {
            Stop(c);
            return DriveStatus.Arrived;
        }
        if (c.Now < _offUntil)
            return DriveStatus.Failed;

        var status = Step(c, target, Options(c, what, avoidAggro, air) with { Reach = reach }, priority);
        if (status == DriveStatus.Failed)
            _offUntil = c.Now + OffFor;
        return status;
    }

    /// <summary>Как идти: обход агра (по просьбе поведения или везде по настройке) с запасом из настроек; летим — лётом.</summary>
    public static DriveOptions Options(BrainContext c, string what, bool avoidAggro = false, bool air = false)
        => new()
        {
            What = what,
            AvoidAggro = avoidAggro || c.Settings.Walk.AvoidAggro,
            AggroMargin = c.Settings.Walk.AggroMargin,
            Air = air || c.World.Host.Flying == true ? new AirCosts() : null,
        };

    /// <summary>Итог своего действия (поведение отдаёт все свои итоги — чужие походы здесь не в счёт).</summary>
    public void OnOutcome(BrainContext c, ActionOutcome outcome)
    {
        if (ReferenceEquals(outcome.Action, _drive))
            (_done, _doneAt) = (outcome, c.Now);
    }

    /// <summary>Бросить поход (цель сменилась, дошли сами): водитель — «стоять». Следующий подход — снова водителем.</summary>
    public void Stop(BrainContext c)
    {
        if (_drive is { } drive && c.Mine.Contains(drive))
            c.Forget(drive);
        (_drive, _done, _offUntil) = (null, null, default);
    }

    /// <summary>Сброс без контекста (бот остановлен): походы исполнитель сбросит сам.</summary>
    public void Reset() => (_drive, _done, _offUntil) = (null, null, default);

    private DriveStatus Fail(string why)
    {
        Failure = why;
        return DriveStatus.Failed;
    }
}
