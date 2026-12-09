using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Notes.Core.Actions;
using Notes.Core.Logging;
using Notes.Core.Navigation;
using Notes.Core.World;

namespace Notes.Core.Brain;

/// <summary>Чем кончился ход <see cref="SmartWalk"/>.</summary>
public enum WalkStep
{
    /// <summary>Идём (ход занят).</summary>
    Walking,

    /// <summary>Дошли.</summary>
    Arrived,

    /// <summary>Не дойти: пути нет или застряли (сказано в лог).</summary>
    Failed,

    /// <summary>Нашего пути здесь нет (нет рельефа) или место ещё читается — поведение ходит по-своему.</summary>
    Unavailable,
}

/// <summary>
/// Наш умный путь в боте: ведение (<see cref="PathFollower"/>) по пути из <see cref="BrainContext.Planner"/> командами «напрямик»
/// (по земле — бег, в воздухе — полёт). Вода для пути — та же земля: поплыли — ведём дальше той же командой, она в воде держит
/// глубину (перс плывёт у поверхности), на берегу — снова бег; управление игре не отдаём. Одна на поведение: её действия ходьбы — его. Путь считается в фоне: ход мозга ждёт его
/// не дольше 50 мс (обычно хватает), первое чтение места (секунды) — не ждёт, результат берётся на следующем ходу. У планировщика
/// без фона (<see cref="PathPlanner.Background"/>, проверки без игры) — прямо в ходе.
/// </summary>
public sealed class SmartWalk
{
    // Цель сдвинулась дальше — ведение заново
    private const float GoalMoved = 3f;


    // Сколько ход мозга ждёт ход ведения, прежде чем отложить его на следующий
    private static readonly TimeSpan TickWait = TimeSpan.FromMilliseconds(50);

    // Куда идут мобы (для обхода агра)
    private readonly Travel.MobMotion _motion = new();
    private PathFollower? _follower;
    private Task<FollowStep>? _tick;
    private string _what = "";
    private MoveAction? _move;
    // Прыжок по пути: пока идёт, ведение не тикаем
    private JumpRun? _jump;

    /// <summary>Идём ли сейчас нашим путём.</summary>
    public bool Active => _follower is not null;

    /// <summary>Путь уже дал шаг (команда ходьбы ушла).</summary>
    public bool Moving => _move is not null;

    /// <summary>Ход к <paramref name="goal"/>.</summary>
    /// <param name="what">Куда идём — для лога («центр фарма»).</param>
    /// <param name="tolerance">Ближе — дошли, м (по земле — по горизонтали).</param>
    /// <param name="cruise">Высота перелёта в полёте (<see cref="AirPathOptions.Cruise"/>); null — не держим.</param>
    /// <param name="avoidAggro">Обходить агр мобов (по земле и в воздухе); false — на мобов не смотрим (идём к мобу бить).</param>
    /// <param name="near">К чему идём, если <paramref name="goal"/> — место рядом с ним (встать на дальности): мобы у него — не помеха.</param>
    public WalkStep Step(BrainContext c, Position goal, string what, float tolerance = 1f, ActionPriority priority = ActionPriority.Normal,
        bool avoidAggro = false, float? cruise = null, Position? near = null)
    {
        var w = c.World;
        if (!c.Settings.Walk.Smart || c.Planner is not { } planner || w.Host.Flying is null)
        {
            Reset();
            return WalkStep.Unavailable;
        }

        _motion.Observe(c.Now, w.Npcs);
        var mode = w.Host.Flying == true ? PathMode.Air : PathMode.Ground;
        // Место ещё не прочитано (первый раз здесь, секунды) — не стоим: пока ходим по-своему, место читается в фоне. Уже идём —
        // не бросаем: ведение само дочитает следующий квадрат, а перс тем временем идёт к последней точке
        if (_follower is null && !planner.ReadyToward(w.Host.Position, goal))
            return WalkStep.Unavailable;
        if (_follower is null || _follower.Goal.DistanceTo(goal) > GoalMoved || Math.Abs(_follower.Tolerance - tolerance) > 0.01f
            || _follower.Cruise != cruise)
        {
            Reset();
            _follower = new PathFollower(planner, goal, mode, tolerance, cruise) { Background = planner.Background };
            _what = what;
        }
        _follower.SwitchMode(mode);
        _follower.Jumps = c.Settings.Walk.Jumps;

        if (_jump is not null)
            return Jumping(c);

        // Ход ведения — в фоне: обычно готов за десятки мс (ждём до TickWait и исполняем сразу), первое чтение места — секунды
        // (тогда ход мозга не ждёт: результат возьмём на следующем)
        if (_tick is null)
        {
            var follower = _follower;
            var now = c.Now;
            var here = w.Host.Position;
            // Агр обходим, где просит поведение или везде по настройке; моб в цели и сторожа цели — не помеха
            var dangers = avoidAggro || c.Settings.Walk.AvoidAggro
                ? WithoutGuards(AirDanger.FromMobs(w.Npcs.Where(n => n.Wid != w.Host.TargetWid),
                    c.Settings.Walk.AggroMargin, _motion, here, mode == PathMode.Air ? planner.Fly : planner.Run), mode, goal, near)
                : null;
            // NPC по земле — столбы: перс в них упирается и стоит (город: шёл к NPC, а на прямой стоял другой). К кому идём — тоже
            // столб: путь кончается у его края
            var npcs = GroundPillar.FromNpcs(w.Npcs);
            // Планировщик без фона (проверки без игры) — ход ведения прямо здесь: результат в этом же ходу, а не «успел ли за 50 мс»
            _tick = new Task<FollowStep>(() => follower.Tick(now, here, dangers, npcs));
            if (planner.Background)
                _tick.Start();
            else
                _tick.RunSynchronously();
        }
        if (!_tick.Wait(TickWait))
            return WalkStep.Walking;

        var done = _tick;
        _tick = null;
        c.Walk = new WalkShown(_follower.Goal, _what, _follower.Path, c.Now, _follower.Next);
        var result = Apply(c, done.Status == TaskStatus.RanToCompletion ? done.Result : new FollowStep(FollowState.Failed, Note: "путь не посчитался"),
            priority);
        if (result != WalkStep.Walking)
            Reset();
        return result;
    }

    // Высота груди над землёй: по земле шар агра проверяется на ней (как в GroundPathFinder)
    private const float Chest = 1f;

    /// <summary>
    /// Шары агра без сторожей цели: моб, чей шар (как его обходит путь — с <see cref="PathFollower.DangerSlack"/>) накрывает цель пути
    /// или то, к чему идём (<paramref name="near"/>), — все его шары (и «колбаса» идущего). Его всё равно не обойти: идём к ресурсу
    /// у него, драться будем там. Без этого каждый путь к цели платил вход в его агр, перебор шёл на сотни метров — путь не
    /// считался за 2 с (игра бежала напрямик) или выходил крюк, новый при каждом пересчёте (05.12: прямо 11 м — путь 98 м).
    /// Остальных мобов обходим как раньше. По земле цель проверяем на высоте груди, в воздухе — как есть.
    /// </summary>
    public static IReadOnlyList<AirDanger> WithoutGuards(IReadOnlyList<AirDanger> dangers, PathMode mode, Position goal, Position? near = null)
    {
        var lift = mode == PathMode.Ground ? Chest : 0f;
        var guards = new HashSet<uint>();
        var covers = new bool[dangers.Count];
        for (var i = 0; i < dangers.Count; i++)
        {
            var wide = dangers[i] with { Radius = dangers[i].Radius + PathFollower.DangerSlack };
            covers[i] = wide.Inside(goal.X, goal.Height + lift, goal.Y) || near is { } n && wide.Inside(n.X, n.Height + lift, n.Y);
            if (covers[i] && dangers[i].Mob != 0)
                guards.Add(dangers[i].Mob);
        }
        if (!covers.Contains(true))
            return dangers;
        return dangers.Where((d, i) => !covers[i] && !(d.Mob != 0 && guards.Contains(d.Mob))).ToList();
    }

    private WalkStep Apply(BrainContext c, FollowStep step, ActionPriority priority)
    {
        var follower = _follower!;
        if (step.Note is { } note)
        {
            if (step.State == FollowState.Failed)
                c.Log.Warning($"Наш путь до {_what}: {note}");
            else if (step.Minor)
                c.Log.Debug($"Наш путь до {_what}: {note}"); // почти тот же путь — в лог незачем (в полёте: 75 м… 72 м… 70 м… каждые 0,5 с)
            else
                c.Log.Info($"Наш путь до {_what}: {note}");
        }

        switch (step.State)
        {
            case FollowState.Arrived:
                return WalkStep.Arrived;
            case FollowState.Failed:
                return WalkStep.Failed;
            case FollowState.Jump when step.Point is { } landing:
                c.Log.Info($"Наш путь до {_what}: {KindText(step.Kind)} — {(landing.Height - c.World.Host.Position.Height > 1.5f ? "на уступ" : "через препятствие")}");
                _jump = new JumpRun(landing, step.Kind);
                return Jumping(c);
            case FollowState.Go when step.Point is { } point:
                var move = new MoveAction(point, follower.Reached, fly: follower.Mode == PathMode.Air) { Priority = priority };
                if (c.Replace(move) == SubmitStatus.Failed)
                    c.Log.Debug($"Наш путь до {_what}: команда не отправилась");
                else
                    _move = move;
                return WalkStep.Walking;
            default:
                return WalkStep.Walking;
        }
    }

    private static string KindText(JumpKind kind) => kind switch
    {
        JumpKind.Double => "двойной прыжок",
        JumpKind.Long => "дальний двойной прыжок",
        _ => "прыжок",
    };

    // Ход прыжка: прыжок, бег в воздухе к месту приземления, второй прыжок; сели — ведение дальше (не вышло — оно само решит)
    private WalkStep Jumping(BrainContext c)
    {
        var run = _jump!;
        var host = c.World.Host;
        switch (run.Tick(c.Now, host.Jumps, host.JumpSpeed, host.Position))
        {
            case JumpCommand.Jump:
                c.Send(new JumpAction());
                break;
            case JumpCommand.Run:
                var move = new MoveAction(run.Landing, 1f) { Priority = ActionPriority.Normal };
                if (c.Replace(move) != SubmitStatus.Failed)
                    _move = move;
                break;
            case JumpCommand.Stop:
                var stop = new MoveAction(host.Position, 1f) { Priority = ActionPriority.Normal };
                if (c.Replace(stop) != SubmitStatus.Failed)
                    _move = stop;
                break;
            case JumpCommand.Done:
                _jump = null;
                if (!_follower!.JumpDone(c.Now, host.Position))
                    c.Log.Info($"Наш путь до {_what}: прыжок не вышел — путь заново");
                break;
        }
        return WalkStep.Walking;
    }

    /// <summary>Бросить путь (цель сменилась, ход забрал другой): свою команду ходьбы забываем.</summary>
    public void Stop(BrainContext c)
    {
        if (_move is not null && c.Mine.Contains(_move))
            c.Forget(_move);
        Reset();
    }

    /// <summary>Сброс без контекста (бот остановлен): действия ходьбы исполнитель сбросит сам.</summary>
    public void Reset()
    {
        _follower = null;
        _tick = null;
        _move = null;
        _jump = null;
    }
}
