using System;
using System.Diagnostics;
using System.Globalization;
using System.Threading;
using Notes.Core.Actions;
using Notes.Core.Calls;
using Notes.Core.World;

namespace Notes.Core.Navigation;

/// <summary>Чем кончилось ведение: дошёл или нет, почему, где перс.</summary>
public sealed record GoResult(bool Arrived, string Text, Position At, int Replans);

/// <summary>
/// Вести перса нашим умным путём (<see cref="PathPlanner"/> + <see cref="PathFollower"/>) до точки мира: на земле — бегом по рельефу,
/// с прыжками, в воздухе — полётом; с <c>mobMargin</c> — в обход агра. Команды в игру — только «напрямик» (бег или полёт в точку).
/// Вне бота: Probe go и команды агента извне; бот ведёт перса своими поведениями.
/// </summary>
public static class SmartGo
{
    /// <param name="read">Свежий снимок мира (читается раз в 0,1 с, в прыжке — раз в 0,05 с).</param>
    /// <param name="note">Что происходит (строки с временем от начала) — в консоль или лог; null — молча.</param>
    /// <param name="mobMargin">Обходить агр мобов с таким запасом, м; null — не обходить.</param>
    /// <param name="seen">Каждый шаг: снимок и ведение (3D-картинка показывает путь).</param>
    public static GoResult Run(PathPlanner planner, Func<WorldState> read, GameCaller caller, Position goal, TimeSpan limit,
        CancellationToken cancel = default, Action<string>? note = null, float? mobMargin = null, Action<WorldState, PathFollower>? seen = null)
    {
        var world = read();
        planner.UseSpeeds(world.Host.RunSpeed, world.Host.FlySpeed);
        var follower = new PathFollower(planner, goal, world.Host.Flying == true ? PathMode.Air : PathMode.Ground) { Background = true };
        var motion = new Travel.MobMotion();
        var clock = Stopwatch.StartNew();
        void Note(string text) => note?.Invoke($"{clock.Elapsed.TotalSeconds,5:0.0} с  {text}");

        while (clock.Elapsed < limit)
        {
            if (cancel.IsCancellationRequested)
                return Stop("остановлено");

            world = read();
            seen?.Invoke(world, follower);
            follower.SwitchMode(world.Host.Flying == true ? PathMode.Air : PathMode.Ground);
            motion.Observe(DateTime.UtcNow, world.Npcs);
            planner.UseSpeeds(world.Host.RunSpeed, world.Host.FlySpeed);
            var speed = follower.Mode == PathMode.Air ? planner.Fly : planner.Run;
            var dangers = mobMargin is { } margin ? AirDanger.FromMobs(world.Npcs, margin, motion, world.Host.Position, speed) : null;
            var step = follower.Tick(DateTime.UtcNow, world.Host.Position, dangers, GroundPillar.FromNpcs(world.Npcs));
            if (step.Note is { } text)
                Note(text);
            switch (step.State)
            {
                case FollowState.Arrived:
                    return new GoResult(true, $"дошёл за {clock.Elapsed.TotalSeconds:0.0} с: {Fmt(world.Host.Position)}, пересчётов {follower.Replans}",
                        world.Host.Position, follower.Replans);
                case FollowState.Failed:
                    caller.MoveTo(world.Host.Position, MoveWay.Straight);
                    return new GoResult(false, $"не дошёл: {step.Note}", world.Host.Position, follower.Replans);
                case FollowState.Jump when step.Point is { } landing:
                    Note($"⤴ прыжок{(step.Kind == JumpKind.Double ? " двойной" : step.Kind == JumpKind.Long ? " дальний" : "")} к {Fmt(landing)} от {Fmt(world.Host.Position)}");
                    Jump(read, caller, follower, landing, step.Kind, Note);
                    break;
                case FollowState.Go when step.Point is { } point:
                    var sent = follower.Mode == PathMode.Air ? caller.FlyTo(point) : caller.MoveTo(point, MoveWay.Straight);
                    Note($"→ {Fmt(point)}{(sent.Ok ? "" : $" ❌ {sent.Details}")}");
                    break;
            }
            Thread.Sleep(100);
        }

        return Stop($"не дошёл за {limit.TotalSeconds:0} с");

        // Стоять, где стоит: иначе перс добежит до последней точки, которую ему дали
        GoResult Stop(string why)
        {
            var here = read().Host.Position;
            caller.MoveTo(here, MoveWay.Straight);
            return new GoResult(false, $"{why}: {Fmt(here)}", here, follower.Replans);
        }
    }

    // Прыжок до приземления: ведёт JumpRun (второй прыжок в верхней точке), потом ведение сверяет, туда ли сел
    private static void Jump(Func<WorldState> read, GameCaller caller, PathFollower follower, Position landing, JumpKind kind, Action<string> note)
    {
        var run = new JumpRun(landing, kind);
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < TimeSpan.FromSeconds(10))
        {
            var h = read().Host;
            var command = run.Tick(DateTime.UtcNow, h.Jumps, h.JumpSpeed, h.Position);
            if (command == JumpCommand.Jump)
                note($"  прыжок (вверх {h.JumpSpeed:0.0}) {caller.Jump().Details}");
            else if (command == JumpCommand.Run)
                caller.MoveTo(landing, MoveWay.Straight);
            else if (command == JumpCommand.Stop)
                note($"  над местом — стоять {caller.MoveTo(h.Position, MoveWay.Straight).Details}");
            else if (command == JumpCommand.Done)
            {
                var ok = follower.JumpDone(DateTime.UtcNow, h.Position);
                note($"  {(ok ? "сел" : "❌ не туда")}: {Fmt(h.Position)}");
                return;
            }
            Thread.Sleep(50);
        }
    }

    public static string Fmt(Position p) => string.Format(CultureInfo.GetCultureInfo("ru-RU"), "({0:0.0}; {1:0.0}; h {2:0.0})", p.X, p.Y, p.Height);
}
