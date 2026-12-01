using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using Notes.Core.Actions;
using Notes.Core.Calls;
using Notes.Core.GameFiles;
using Notes.Core.Memory;
using Notes.Core.Navigation;
using Notes.Core.Profiles;
using Notes.Core.Session;
using Notes.Core.World;

namespace Notes.Probe;

/// <summary>
/// Вести перса нашим умным путём (<see cref="PathPlanner"/> + <see cref="PathFollower"/>) до точки мира: на земле — бегом по рельефу,
/// в воздухе — полётом; с --mobs — в обход агра (и по земле, и в воздухе). Команды в игру — только «напрямик» (бег или полёт в точку). Вызывает функции
/// клиента — запускает владелец (или по его просьбе).
/// </summary>
internal static class GoCommand
{
    public const string Usage =
        "  go X Y H [--mobs [запас м]] [--live]  вести перса нашим умным путём в точку мира (x, y, высота): на земле — бегом по рельефу,\n"
        + "            в воздухе — полётом; --mobs — обходить агр (по земле и в воздухе); пересчёт пути раз в полсекунды, дальние — по этапам 200 м; --live — 3D-картинка в браузере с путём; Ctrl+C — стоп; --plan — только показать путь, перса не двигать; --no-jumps — без прыжков\n"
        + "  go X Y H --jump D [--single]  опыт прыжка: бежать к точке напрямик (без нашего пути), за D м до неё (по горизонтали) прыгнуть,\n"
        + "            в верхней точке — второй прыжок (--single — без второго; --second V — второй, когда скорость вверх упала до V м/с); раз в 0,1 с — где перс и на какой высоте";

    private static readonly TimeSpan Limit = TimeSpan.FromMinutes(30);

    public static int Run(ServerProfile profile, string[] args)
    {
        var words = args.TakeWhile(a => a != "--server").ToList();
        float? mobs = null;
        var live = words.Remove("--live");
        var noJumps = words.Remove("--no-jumps");
        var planOnly = words.Remove("--plan");
        var single = words.Remove("--single");
        var second = 0.5f;
        var secondIdx = words.IndexOf("--second");
        if (secondIdx >= 0 && secondIdx + 1 < words.Count)
        {
            second = Number(words[secondIdx + 1]) ?? second;
            words.RemoveRange(secondIdx, 2);
        }
        float? jumpAt = null;
        var jumpIdx = words.IndexOf("--jump");
        if (jumpIdx >= 0 && jumpIdx + 1 < words.Count)
        {
            jumpAt = Number(words[jumpIdx + 1]);
            words.RemoveRange(jumpIdx, 2);
        }
        var mobsAt = words.IndexOf("--mobs");
        if (mobsAt >= 0)
        {
            mobs = mobsAt + 1 < words.Count && Number(words[mobsAt + 1]) is { } m and < 100 ? m : 5f;
            if (mobsAt + 1 < words.Count && Number(words[mobsAt + 1]) is < 100)
                words.RemoveAt(mobsAt + 1);
            words.RemoveAt(mobsAt);
        }
        var clients = Notes.Core.Clients.NativeWindows.FindClientProcesses();
        var numbers = words.Where(w => !(int.TryParse(w, out var pid) && clients.Contains(pid))).Select(Number).ToList();
        if (numbers.Count != 3 || numbers.Any(n => n is null))
        {
            Console.WriteLine(Usage);
            return 1;
        }
        var goal = new Position(numbers[0]!.Value, numbers[2]!.Value, numbers[1]!.Value);

        using var game = Program.OpenClient(args, GameProcessRights.Execute);
        var data = profile.Data;
        var roots = GameRoots.Find(game, game.MainModuleBase, data);
        var reader = new WorldReader(game, roots, data, _ => null);
        var tracker = new NpcTracker();
        if (AirMap.Open(Path.GetDirectoryName(game.MainModulePath)!, GuidePoints.MainWorld, data.GameFiles.Pck, out var problem) is not { } map)
        {
            Console.WriteLine($"❌ {problem}");
            return 2;
        }
        using var calls = GameCalls.Open(game, roots, data, CallTransport.Window, out var callsProblem);
        if (calls is null)
        {
            Console.WriteLine($"❌ вызовы не подключились: {callsProblem}");
            return 4;
        }

        var world = tracker.Track(reader.Read());
        if (jumpAt is { } at)
            return Leap(reader, calls.Caller, goal, at, single, second);
        var mode = world.Host.Flying == true ? PathMode.Air : PathMode.Ground;
        var canJump = data.Packets.JumpMessage != 0 && data.Host.JumpCount != 0 && data.Host.JumpSpeed != 0;
        var follower = new PathFollower(new PathPlanner(map) { Ground = new GroundPathOptions { Jumps = canJump && !noJumps } }, goal, mode);
        var gate = new object();
        var motion = new MobMotion();
        WorldState shown = world;
        using var scene = live ? new LiveScene(map, () =>
        {
            lock (gate)
                return new LiveScene.Now(shown, "Probe go: иду нашим путём", goal, "цель", follower.Mode == PathMode.Ground, follower.Path);
        }) : null;
        if (scene is not null)
        {
            Console.WriteLine($"3D: {scene.Url}");
            Process.Start(scene.Url);
        }
        Console.WriteLine($"Перс {Fmt(world.Host.Position)}, {(mode == PathMode.Air ? "в воздухе" : "на земле")}; цель {Fmt(goal)}, "
                          + $"{world.Host.Position.DistanceTo(goal):0} м");
        if (planOnly)
        {
            var planner = new PathPlanner(map) { Ground = new GroundPathOptions { Jumps = canJump && !noJumps } };
            var dangers0 = mobs is { } m0 ? AirDanger.FromMobs(world.Npcs, m0) : null;
            var plan = planner.Plan(world.Host.Position, goal, mode, dangers0, noJumps: noJumps);
            Console.WriteLine($"путь (перса не двигаю): {plan}");
            // Дуга прыжка к цели с места: где земля, где тело
            var here0 = world.Host.Position;
            var space0 = planner.SpaceAround(here0, goal);
            var dx0 = goal.X - here0.X; var dy0 = goal.Y - here0.Y; var len0 = (float)Math.Sqrt(dx0 * dx0 + dy0 * dy0);
            var g0 = space0.Ground(here0.X, here0.Y) ?? here0.Height;
            for (var t = 0.1f; t <= 3.5f; t += 0.1f)
            {
                var run = JumpArc.Forward * t;
                float x = here0.X + dx0 / len0 * run, y = here0.Y + dy0 / len0 * run;
                var h = g0 + JumpArc.Height(t, true);
                var g = space0.Ground(x, y);
                var body = space0.Blocked(x, h + 1.1f, y, 0.6f) || space0.Blocked(x, h + 0.5f, y, 0.6f);
                var bodyGround = g is { } gg && space0.Blocked(x, gg + 1.1f, y, 0.6f);
                Console.WriteLine($"  t {t:0.0}: {run:0.0} м вперёд, дуга h {h:0.0}, земля {g:0.0}{(body ? "  ТЕЛО на дуге" : "")}{(bodyGround ? "  (у земли тело)" : "")}");
            }
            for (var i = 0; i < plan.Points.Count; i++)
                Console.WriteLine($"  {i}: {Fmt(plan.Points[i])}{(plan.Jumps.TryGetValue(i, out var t) ? (t ? "  ⤴ двойной к следующей" : "  ⤴ прыжок к следующей") : "")}");
            return 0;
        }
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < Limit)
        {
            world = tracker.Track(reader.Read());
            lock (gate)
                shown = world;
            follower.SwitchMode(world.Host.Flying == true ? PathMode.Air : PathMode.Ground);
            motion.Observe(DateTime.UtcNow, world.Npcs);
            var speed = follower.Mode == PathMode.Air ? PathPlanner.FlySpeed : 5.1f;
            var dangers = mobs is { } margin ? AirDanger.FromMobs(world.Npcs, margin, motion, world.Host.Position, speed) : null;
            var step = follower.Tick(DateTime.UtcNow, world.Host.Position, dangers);
            if (step.Note is { } note)
                Console.WriteLine($"{clock.Elapsed.TotalSeconds,5:0.0} с  {note}");
            switch (step.State)
            {
                case FollowState.Arrived:
                    Console.WriteLine($"✅ дошёл за {clock.Elapsed.TotalSeconds:0.0} с: {Fmt(world.Host.Position)}, пересчётов {follower.Replans}");
                    return 0;
                case FollowState.Failed:
                    Console.WriteLine($"❌ не дошёл: {step.Note}");
                    calls.Caller.MoveTo(world.Host.Position, MoveWay.Straight);
                    return 3;
                case FollowState.Jump when step.Point is { } landing:
                {
                    Console.WriteLine($"{clock.Elapsed.TotalSeconds,5:0.0} с  ⤴ прыжок{(step.Twice ? " двойной" : "")} к {Fmt(landing)} от {Fmt(world.Host.Position)}");
                    var run = new JumpRun(landing, step.Twice);
                    while (true)
                    {
                        var h = reader.Read().Host;
                        var cmd = run.Tick(DateTime.UtcNow, h.Jumps, h.JumpSpeed);
                        if (cmd == JumpCommand.Jump)
                            Console.WriteLine($"{clock.Elapsed.TotalSeconds,5:0.0} с    прыжок (вверх {h.JumpSpeed:0.0}) {calls.Caller.Jump().Details}");
                        else if (cmd == JumpCommand.Run)
                            calls.Caller.MoveTo(landing, MoveWay.Straight);
                        else if (cmd == JumpCommand.Done)
                        {
                            var ok = follower.JumpDone(DateTime.UtcNow, h.Position);
                            Console.WriteLine($"{clock.Elapsed.TotalSeconds,5:0.0} с    {(ok ? "сел" : "❌ не туда")}: {Fmt(h.Position)}");
                            break;
                        }
                        Thread.Sleep(50);
                    }
                    break;
                }
                case FollowState.Go when step.Point is { } point:
                    var sent = follower.Mode == PathMode.Air ? calls.Caller.FlyTo(point) : calls.Caller.MoveTo(point, MoveWay.Straight);
                    Console.WriteLine($"{clock.Elapsed.TotalSeconds,5:0.0} с  → {Fmt(point)}{(sent.Ok ? "" : $" ❌ {sent.Details}")}");
                    break;
            }
            Thread.Sleep(100);
        }

        Console.WriteLine($"❌ не дошёл за {Limit.TotalMinutes:0} мин");
        return 3;
    }

    // Напрямик к точке с прыжком за at м до неё; второй — когда скорость вверх упала до нуля
    private static int Leap(WorldReader reader, GameCaller caller, Position goal, float at, bool single, float second)
    {
        var clock = Stopwatch.StartNew();
        // Уже близко — прыжок с места, бег — сразу после него (вместе с бегом игра прыжок не берёт); далеко — сначала бег
        var start = reader.Read().Host.Position;
        var ranFirst = start.HorizontalDistanceTo(goal) > at;
        if (ranFirst)
        {
            var sent = caller.MoveTo(goal, MoveWay.Straight);
            Console.WriteLine($"бегу напрямик к {Fmt(goal)}{(sent.Ok ? "" : $" ❌ {sent.Details}")}");
        }
        var jumped = 0;
        var ranAfter = ranFirst;
        var top = float.MinValue;
        var wasAir = false;
        while (clock.Elapsed < TimeSpan.FromSeconds(20))
        {
            var h = reader.Read().Host;
            var flat = h.Position.HorizontalDistanceTo(goal);
            top = Math.Max(top, h.Position.Height);
            if (!ranAfter && h.Jumps >= 1)
            {
                ranAfter = true;
                Console.WriteLine($"{clock.Elapsed.TotalSeconds,5:0.0} с  в воздухе — бег к цели: {caller.MoveTo(goal, MoveWay.Straight).Details}");
            }
            else if (jumped == 1 && h.Jumps == 0 && !wasAir && clock.Elapsed.TotalSeconds > 0.5)
            {
                Console.WriteLine($"{clock.Elapsed.TotalSeconds,5:0.0} с  прыжок 1 не взят — снова: {caller.Jump().Details}");
            }
            if (jumped == 0 && flat <= at)
            {
                Console.WriteLine($"{clock.Elapsed.TotalSeconds,5:0.0} с  прыжок 1: {caller.Jump().Details}");
                jumped = 1;
            }
            else if (jumped == 1 && !single && h.Jumps == 1 && h.JumpSpeed <= second)
            {
                Console.WriteLine($"{clock.Elapsed.TotalSeconds,5:0.0} с  прыжок 2: {caller.Jump().Details}");
                jumped = 2;
            }
            Console.WriteLine($"{clock.Elapsed.TotalSeconds,5:0.0} с  {Fmt(h.Position)} до цели {flat:0.0} м, прыжков {h.Jumps}, вверх {h.JumpSpeed:0.0}");
            wasAir |= h.Jumps > 0;
            if (jumped > 0 && wasAir && h.Jumps == 0 && (flat < 1.5f || clock.Elapsed.TotalSeconds > 1))
            {
                Thread.Sleep(600);
                var end = reader.Read().Host.Position;
                Console.WriteLine($"приземлился: {Fmt(end)}, до цели {end.HorizontalDistanceTo(goal):0.0} м, выше всего h {top:0.0}");
                return 0;
            }
            Thread.Sleep(100);
        }
        Console.WriteLine("❌ за 20 с не прыгнул и не приземлился");
        return 3;
    }

    private static float? Number(string s)
        => float.TryParse(s.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var f) ? f : null;

    private static string Fmt(Position p) => $"({p.X:0.0}; {p.Y:0.0}; h {p.Height:0.0})";
}
