using System;
using System.Linq;
using System.Threading.Tasks;
using Notes.Core.Travel;
using Notes.Core.World;

namespace Notes.Tests.Fakes;

/// <summary>
/// Водитель без хода: просьбы — строками в общий журнал вызовов (<see cref="FakeActions.Calls"/>, по порядку с остальными):
/// «drive (x, h, y) [воздух] [сесть] [дальность R] [покой] [через N точек подхода] — к чему», «drive (x, h, y) стоять», «drive отпущен», «drive цель (x, h, y)». Итог похода
/// задаёт тест (<see cref="Finish"/>) или <see cref="Teleport"/>: перс сразу у цели (на следующем снимке), «дошёл».
/// </summary>
internal sealed class FakeDriver(FakeActions actions, FakeWorld world) : IDriver
{
    public DriveState State { get; private set; } = DriveState.Idle;

    /// <summary>Как идти у последнего похода.</summary>
    public DriveOptions? Options { get; private set; }

    /// <summary>Поход сразу кончается у цели: перс там, «дошёл».</summary>
    public bool Teleport { get; set; }

    public int Go(Position goal, DriveOptions? options = null)
    {
        Options = options ??= new DriveOptions();
        actions.Calls.Add($"drive {goal}{(options.Air is null ? "" : " воздух")}{(options.Land ? " сесть" : "")}"
                          + (options.Reach is { } reach ? $" дальность {reach:0.#}" : "") + (options.Settle ? " покой" : "")
                          + (options.Via is { Count: > 0 } via ? $" через {via.Count}" : "")
                          + (options.What.Length > 0 ? " — " + options.What : ""));
        State = new DriveState(DriveStatus.Walking, "", goal, options.What, [], 0, 0) { Trip = State.Trip + 1 };
        if (Teleport)
        {
            world.Position = goal;
            if (options.Air is not null)
                world.Flying = !options.Land;
            Finish(DriveStatus.Arrived);
        }
        return State.Trip;
    }

    public void MoveGoal(Position goal)
    {
        if (State.Done)
            return;
        actions.Calls.Add($"drive цель {goal}");
        State = State with { Goal = goal };
    }

    public void Stop()
    {
        if (State.Done)
            return;
        actions.Calls.Add($"drive {world.Position} стоять");
        Finish(DriveStatus.Stopped, "остановлен");
    }

    public void Release(int trip)
    {
        if (trip != State.Trip || State.Done)
            return;
        actions.Calls.Add("drive отпущен");
        Finish(DriveStatus.Stopped, "отпущен");
    }

    /// <summary>Секунды пешком и лётом для <see cref="Estimate"/> (задаёт тест); по умолчанию — не узнать.</summary>
    public Func<Position, Position, (float? Ground, float? Air)> Estimates { get; set; } = (_, _) => (null, null);

    /// <summary>Оценка задачей (ещё считается — незавершённая); null — сразу по <see cref="Estimates"/>.</summary>
    public Func<Position, Position, Task<(float? Ground, float? Air)>?>? EstimateTasks { get; set; }

    /// <summary>Длина дороги пешком, м, когда пешком путь есть; по умолчанию — по прямой.</summary>
    public Func<Position, Position, float> Roads { get; set; } = (from, to) => from.HorizontalDistanceTo(to);

    /// <summary>Сколько раз спрашивали оценку.</summary>
    public int Asked { get; private set; }

    public Task<(float? Ground, float? Air, float? Road)> Estimate(Position from, Position to, float reach = 0)
    {
        Asked++;
        return (EstimateTasks?.Invoke(from, to) ?? Task.FromResult(Estimates(from, to))).ContinueWith(
            t => (t.Result.Ground, t.Result.Air, t.Result.Ground is null ? (float?)null : Roads(from, to)), TaskContinuationOptions.ExecuteSynchronously);
    }

    /// <summary>Путь, которым водитель ведёт текущий поход.</summary>
    public void Route(params Position[] points) => State = State with { Points = [.. points.Select(p => new NavPoint(p, default, p.Height))] };

    /// <summary>Итог текущего похода (дошёл, не дойти и почему).</summary>
    public void Finish(DriveStatus status, string reason = "") => State = State with { Status = status, Reason = reason };
}
