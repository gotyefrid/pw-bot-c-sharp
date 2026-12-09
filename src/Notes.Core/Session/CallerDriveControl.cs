using System;
using Notes.Core.Actions;
using Notes.Core.Calls;
using Notes.Core.Travel;
using Notes.Core.World;

namespace Notes.Core.Session;

/// <summary>
/// Команды водителя (<see cref="IDriveControl"/>) — вызовами игры напрямую, а не через <see cref="ActionRunner"/>: исполнитель
/// держит свой замок, пока отпускает поход водителя (<see cref="IDriver.Release"/> ждёт замок водителя), а шаг водителя держит
/// свой, пока шлёт команду, — через исполнителя они ждали бы друг друга. Бег — «напрямик», «плыть» — полёт в точку (нет его на
/// сервере — бег), «стоять» — бег в своё место.
/// </summary>
/// <param name="warning">Команда не ушла — почему.</param>
public sealed class CallerDriveControl(IGameActions caller, Action<string> warning) : IDriveControl
{
    public void RunTo(Position point) => Report(caller.MoveTo(point, MoveWay.Straight));

    public void SwimTo(Position point) => Report(caller.FlyTo(point) is { Ok: true } done ? done : caller.MoveTo(point, MoveWay.Straight));

    public void Stand(Position at) => Report(caller.MoveTo(at, MoveWay.Straight));

    public void FlyTo(Position point) => Report(caller.FlyTo(point));

    public void ToggleFly() => Report(caller.ToggleFly());

    private void Report(CallResult result)
    {
        if (!result.Ok)
            warning($"Водитель: команда не ушла — {result.Details}");
    }
}
