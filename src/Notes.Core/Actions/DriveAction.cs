using System;
using Notes.Core.Calls;
using Notes.Core.Travel;
using Notes.Core.World;

namespace Notes.Core.Actions;

/// <summary>
/// Поход водителем (<see cref="GameControl.Driver"/>) одним действием: у поведения одно действие на весь путь, итог — итог пути, а не
/// поворота. Отправка — <see cref="IDriver.Go"/>, подтверждение — по <see cref="IDriver.State"/> своего похода: дошёл — да, не дойти —
/// отказ с причиной, остановлен или поход уже чужой — отменено. Вытеснили или срок вышел — поход отпускается без «стоять» (тело уже
/// у другого действия), забыл сам хозяин или бот остановлен — «стоять» (<see cref="Dropped"/>).
/// </summary>
public sealed class DriveAction(Position goal, DriveOptions? options = null) : GameAction
{
    // Без предела в настройках похода — 3000 м пешком
    internal static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(15);

    private IDriver? _driver;

    /// <summary>Куда идём; меняет <see cref="MoveGoal"/>.</summary>
    public Position Goal { get; private set; } = goal;

    public DriveOptions Options { get; } = options ?? new();

    /// <summary>К чему идём (для лога и окна).</summary>
    public string What => Options.What;

    /// <summary>Номер похода у водителя (после отправки).</summary>
    public int Trip { get; private set; }

    /// <summary>Поход прервали посреди пути (забыли или вытеснили), а не водитель его кончил: до цели не пробовали — идти заново.</summary>
    public bool Interrupted { get; private set; }

    public override string Name => $"{(Options.Air is null ? "идти" : "лететь")}{(What.Length > 0 ? " к " + What : "")} в {Goal}";
    public override ActionSlot Slot => ActionSlot.Movement;
    public override ActionResource Resource => ActionResource.Body;
    public override TimeSpan Timeout => Options.Limit ?? DefaultTimeout;

    public override CallResult Send(GameControl control, WorldState now)
    {
        if (control.Driver is not { } driver)
            return CallResult.Refused("водителя нет");
        _driver = driver;
        Trip = driver.Go(Goal, Options);
        return CallResult.Done;
    }

    public override Verdict Check(WorldState start, WorldState now)
    {
        var state = _driver!.State;
        if (state.Trip != Trip)
            return Verdict.Cancelled("водитель ведёт другой поход");
        return state.Status switch
        {
            DriveStatus.Arrived => Verdict.Confirmed(state.Reason),
            DriveStatus.Failed => Verdict.Rejected(state.Reason),
            DriveStatus.Stopped => Verdict.Cancelled(state.Reason),
            _ => Verdict.Pending,
        };
    }

    /// <summary>Цель движется: водитель возьмёт новый путь сам (сдвиг > 3 м, не чаще 1 с). Чужой поход не трогает.</summary>
    public void MoveGoal(Position goal)
    {
        Goal = goal;
        if (_driver is { } driver && driver.State.Trip == Trip)
            driver.MoveGoal(goal);
    }

    public override void Dropped(GameControl control, bool stop)
    {
        Interrupted = true;
        if (_driver is not { } driver)
            return;
        if (stop && driver.State.Trip == Trip)
            driver.Stop();
        else
            driver.Release(Trip);
    }
}
