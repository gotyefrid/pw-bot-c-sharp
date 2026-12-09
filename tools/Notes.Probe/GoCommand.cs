using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using Notes.Core.Actions;
using Notes.Core.Calls;
using Notes.Core.GameFiles;
using Notes.Core.Logging;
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
        + "            в воздухе — полётом; --mobs — обходить агр (по земле и в воздухе); пересчёт пути раз в полсекунды; по земле дальние и обходы — по грубому пути (клетки 4 м), точный — этапами по 200 м; --live — 3D-картинка в браузере с путём; Ctrl+C — стоп; --plan — только показать путь, перса не двигать; --no-jumps — без прыжков\n"
        + "            --danger X Y H R — ещё шар агра радиусом R м (моб понарошку, можно несколько); с --plan — сколько считаются пути по земле и по воздуху\n"
        + "            --teleport — далеко, а мастер телепортации рядом переносит заметно ближе к цели — сначала к нему и телепорт (как «идти» агента;\n"
        + "            с --plan — только решение: телепорт или пешком и почему)\n"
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
        var teleport = words.Remove("--teleport");
        var single = words.Remove("--single");
        // Опыт управления в воздухе: --air BX BY T — через T с после отрыва команда «бежать в B»; BX = stop — «стоять» (бег в своё место)
        (float? X, float? Y, float T)? air = null;
        // --land BX BY: прыжок у A ведёт JumpRun (как в боте) с приземлением в B
        (float X, float Y)? land = null;
        var landIdx = words.IndexOf("--land");
        if (landIdx >= 0 && landIdx + 2 < words.Count)
        {
            land = (Number(words[landIdx + 1]) ?? 0, Number(words[landIdx + 2]) ?? 0);
            words.RemoveRange(landIdx, 3);
        }
        var airIdx = words.IndexOf("--air");
        if (airIdx >= 0 && airIdx + 3 < words.Count)
        {
            air = words[airIdx + 1] == "stop" ? (null, null, Number(words[airIdx + 2]) ?? 0) : (Number(words[airIdx + 1]), Number(words[airIdx + 2]), Number(words[airIdx + 3]) ?? 0);
            words.RemoveRange(airIdx, words[airIdx + 1] == "stop" ? 3 : 4);
        }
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
        var extra = new System.Collections.Generic.List<AirDanger>();
        for (var dangerAt = words.IndexOf("--danger"); dangerAt >= 0 && dangerAt + 4 < words.Count; dangerAt = words.IndexOf("--danger"))
        {
            extra.Add(new AirDanger(new Position(Number(words[dangerAt + 1]) ?? 0, Number(words[dangerAt + 3]) ?? 0, Number(words[dangerAt + 2]) ?? 0),
                Number(words[dangerAt + 4]) ?? 0, "понарошку", 0));
            words.RemoveRange(dangerAt, 5);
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
        if (jumpAt is { } landAt && land is { } l)
            return LandTest(reader, calls.Caller, goal, landAt, new Position(l.X, goal.Height, l.Y));
        if (jumpAt is { } airAt && air is { } a)
            return AirTest(reader, calls.Caller, goal, airAt, a.X, a.Y, a.T);
        if (jumpAt is { } at)
            return Leap(reader, calls.Caller, goal, at, single, second);
        var mode = world.Host.Flying == true ? PathMode.Air : PathMode.Ground;
        var canJump = data.CanJump;
        var walkPlanner = new PathPlanner(map) { Ground = new GroundPathOptions { Jumps = canJump && !noJumps } };
        walkPlanner.UseSpeeds(world.Host.RunSpeed, world.Host.FlySpeed);
        var gate = new object();
        WorldState shown = world;
        PathFollower? follower = null;
        using var scene = live ? new LiveScene(map, () =>
        {
            lock (gate)
                return new LiveScene.Now(shown, "Probe go: иду нашим путём", goal, "цель", follower?.Mode != PathMode.Air, follower?.Path);
        }) : null;
        if (scene is not null)
        {
            Console.WriteLine($"3D: {scene.Url}");
            Process.Start(scene.Url);
        }
        Console.WriteLine($"Перс {Fmt(world.Host.Position)}, {(mode == PathMode.Air ? "в воздухе" : "на земле")}; цель {Fmt(goal)}, "
                          + $"{world.Host.Position.DistanceTo(goal):0} м");
        if (teleport && planOnly)
            return Teleport(walkPlanner, reader, () => tracker.Track(reader.Read()), calls.Caller, game, data, goal, mobs, true) ?? 0;
        if (planOnly)
        {
            var planner = new PathPlanner(map) { Ground = new GroundPathOptions { Jumps = canJump && !noJumps } };
            planner.UseSpeeds(world.Host.RunSpeed, world.Host.FlySpeed);
            var dangers0 = mobs is { } m0 ? AirDanger.FromMobs(world.Npcs, m0) : null;
            if (extra.Count > 0)
                dangers0 = [.. dangers0 ?? [], .. extra];
            planner.SpaceAround(world.Host.Position, goal);
            var timer = Stopwatch.StartNew();
            var npcs0 = GroundPillar.FromNpcs(world.Npcs);
            // Как поведёт ведение: дальнюю цель и обход — по грубому пути, этапом
            var planFollower = new PathFollower(planner, goal, mode) { Jumps = !noJumps };
            var plan = planFollower.PlanFrom(world.Host.Position, dangers0, npcs0);
            Console.WriteLine($"путь (перса не двигаю): {plan}; посчитан за {timer.ElapsedMilliseconds} мс");
            timer.Restart();
            planFollower.PlanFrom(world.Host.Position, dangers0, npcs0);
            Console.WriteLine($"  пересчёт с того же места (по ходу — раз в полсекунды): {timer.ElapsedMilliseconds} мс");
            if (mode == PathMode.Ground)
            {
                timer.Restart();
                var route = planner.Route(world.Host.Position, goal);
                Console.WriteLine($"  грубый путь (клетки {GroundRouteMap.Cell:0} м): "
                                  + (route.Found ? $"{route.Length:0} м, перебрано {route.Explored} клеток" : route.Problem) + $"; {timer.ElapsedMilliseconds} мс");
            }
            // Как бот перед подходом к ресурсу (взлетать ли): оба пути
            foreach (var other in new[] { PathMode.Ground, PathMode.Air })
            {
                timer.Restart();
                var both = planner.Plan(world.Host.Position, goal, other, dangers0, noJumps: noJumps, npcs: npcs0);
                Console.WriteLine($"  {(other == PathMode.Ground ? "по земле" : "по воздуху")}: {both}; {timer.ElapsedMilliseconds} мс");
            }
            // Спуски бегом: почему не прыжок
            var finder0 = new GroundPathFinder(planner.SpaceAround(world.Host.Position, goal), planner.Ground);
            for (var i = 0; i + 1 < plan.Points.Count; i++)
            {
                var (pa, pb) = (plan.Points[i], plan.Points[i + 1]);
                if (plan.Jumps.ContainsKey(i) || pa.Height - pb.Height < 4)
                    continue;
                foreach (var tw in new[] { JumpKind.Single, JumpKind.Double, JumpKind.Long })
                {
                    var jl = finder0.Jump(pa.X, pa.Y, pa.Height, pb.X - pa.X, pb.Y - pa.Y, tw, pa.HorizontalDistanceTo(pb), out var why);
                    var run0 = finder0.Segment(pa.X, pa.Y, pa.Height, pb.X, pb.Y)?.Cost;
                    Console.WriteLine($"  спуск {i}→{i + 1} ({pa.HorizontalDistanceTo(pb):0} м, вниз {pa.Height - pb.Height:0} м, бег {run0 / 5.1f:0.0} с), {tw}: "
                                      + (jl is { } q ? $"сел через {pa.HorizontalDistanceTo(new Position(q.X, q.Height, q.Y)):0.0} м за {q.Seconds:0.0} с" : why));
                }
            }
            // Дуга прыжка к цели с места: где земля, где тело
            var here0 = world.Host.Position;
            var space0 = planner.SpaceAround(here0, goal);
            var dx0 = goal.X - here0.X; var dy0 = goal.Y - here0.Y; var len0 = (float)Math.Sqrt(dx0 * dx0 + dy0 * dy0);
            var g0 = space0.Ground(here0.X, here0.Y) ?? here0.Height;
            for (var t = 0.1f; t <= 3.5f; t += 0.1f)
            {
                var run = JumpArc.Forward * t;
                float x = here0.X + dx0 / len0 * run, y = here0.Y + dy0 / len0 * run;
                var h = g0 + JumpArc.Height(t, JumpKind.Double);
                var g = space0.Ground(x, y);
                var body = space0.Blocked(x, h + 1.1f, y, 0.6f) || space0.Blocked(x, h + 0.5f, y, 0.6f);
                var bodyGround = g is { } gg && space0.Blocked(x, gg + 1.1f, y, 0.6f);
                Console.WriteLine($"  t {t:0.0}: {run:0.0} м вперёд, дуга h {h:0.0}, земля {g:0.0}{(body ? "  ТЕЛО на дуге" : "")}{(bodyGround ? "  (у земли тело)" : "")}");
            }
            // Точки пути и их пол (по земле): на чём стоит перс в точке — ведение сверяет с ним высоту ног
            for (var i = 0; i < plan.Points.Count; i++)
            {
                var floor = plan.Mode == PathMode.Ground ? planner.FloorOf(here0, goal, plan.Points[i]) : null;
                var on = floor is { } f ? $"  пол {f.Height:0.00} {(f.Kind == FloorKind.Model ? "модель" : f.Kind == FloorKind.Water ? "вода" : "рельеф")}" : "";
                Console.WriteLine($"  {i}: {Fmt(plan.Points[i])}{on}{(plan.Jumps.TryGetValue(i, out var t) ? $"  ⤴ {t} к следующей" : "")}");
            }
            return 0;
        }
        if (teleport && Teleport(walkPlanner, reader, () => tracker.Track(reader.Read()), calls.Caller, game, data, goal, mobs, planOnly) is { } done)
            return done;
        var result = SmartGo.Run(walkPlanner, () => tracker.Track(reader.Read()), calls.Caller, goal, Limit, note: Console.WriteLine,
            mobMargin: mobs, seen: (w, f) =>
            {
                lock (gate)
                {
                    shown = w;
                    follower = f;
                }
            });
        Console.WriteLine($"{(result.Arrived ? "✅" : "❌")} {result.Text}");
        return result.Arrived ? 0 : 3;
    }

    // Телепорт по дороге, как у агента (TeleportWalk): с --plan — только решение (код выхода 0); иначе — к мастеру и телепорт, дальше
    // (null) — пешком нашим путём
    private static int? Teleport(PathPlanner planner, WorldReader reader, Func<WorldState> read, GameCaller caller, GameProcess game,
        ProfileData data, Position goal, float? mobs, bool planOnly)
    {
        var guide = GuidePoints.LoadFromGameDirectory(Path.GetDirectoryName(game.MainModulePath)!, data.GameFiles, out var problem, out _);
        if (problem is not null)
            Console.WriteLine($"Места NPC: {problem}");
        var log = new Logger { MinLevel = LogLevel.Debug }.AddSink(new ActCommands.ConsoleSink()).For("телепорт");
        var runner = new ActionRunner(new GameControl(caller), log);
        var walk = new TeleportWalk((to, left, c) => SmartGo.Run(planner, read, caller, to, left, c, Console.WriteLine, mobs), reader, read, caller, guide, action => Act(runner, read, action), Console.WriteLine,
            text => Console.WriteLine($"⚠ {text}"), new HashSet<int>());
        if (planOnly)
        {
            // Мастера и подальше, чем смотрит решение: куда вообще можно телепортироваться
            foreach (var master in walk.Nearby(3000))
            {
                Console.WriteLine($"{master.Name} в {Fmt(master.At)}:");
                foreach (var p in master.Points)
                    Console.WriteLine($"  {p.Index} «{p.Name}» (цена {p.Fee}) {Fmt(p.Position)} — до цели {p.Position.HorizontalDistanceTo(goal):0} м");
            }
            var choice = walk.Choose(goal, out var why);
            Console.WriteLine(why);
            if (choice is not null)
                Console.WriteLine($"  к мастеру в {Fmt(choice.Master.At)}, точка «{choice.Point.Name}» (строка {choice.Point.Index}) {Fmt(choice.Point.Position)}");
            return 0;
        }
        Console.WriteLine(walk.Run(goal, Limit, default));
        return null;
    }

    // Действие в игру с проверкой по снимкам (как у агента)
    internal static AgentResult Act(ActionRunner runner, Func<WorldState> read, GameAction action)
    {
        var submit = runner.Submit(new ActionOwner("probe"), action, read());
        if (!submit.Sent)
            return new AgentResult(false, $"не отправлено: {submit.Outcome?.Details ?? submit.Busy}");
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (clock.Elapsed < action.Timeout + TimeSpan.FromSeconds(1))
        {
            System.Threading.Thread.Sleep(200);
            if (runner.Update(read()).FirstOrDefault() is { } outcome)
                return new AgentResult(outcome.Status == ActionStatus.Confirmed, outcome.ToString());
        }
        return new AgentResult(false, $"{action.Name}: нет ответа");
    }

    // Напрямик к точке с прыжком за at м до неё; второй — когда скорость вверх упала до нуля
    // Бег к A, прыжок за at м до A, через t с после отрыва — команда в B (или «стоять»); след раз в 50 мс до приземления + 1,5 с
    private static int AirTest(WorldReader reader, GameCaller caller, Position a, float at, float? bx, float? by, float t)
    {
        var clock = Stopwatch.StartNew();
        Console.WriteLine($"бег к A {Fmt(a)}: {caller.MoveTo(a, MoveWay.Straight).Details}");
        double? off = null, landed = null;
        var sentB = false;
        Position? last = null;
        while (clock.Elapsed < TimeSpan.FromSeconds(25))
        {
            var h = reader.Read().Host;
            var now = clock.Elapsed.TotalSeconds;
            if (off is null && h.Jumps is 0 && h.Position.HorizontalDistanceTo(a) <= at && !sentB)
            {
                caller.Jump();
                Console.WriteLine($"{now,5:0.00} с  прыжок");
                sentB = false;
                off = -1;
            }
            if (off == -1 && h.Jumps > 0)
                off = now;
            if (off > 0 && !sentB && now - off >= t)
            {
                sentB = true;
                var b = bx is { } x && by is { } y ? new Position(x, h.Position.Height, y) : h.Position;
                Console.WriteLine($"{now,5:0.00} с  команда {(bx is null ? "стоять" : $"в B {Fmt(b)}")}: {caller.MoveTo(b, MoveWay.Straight).Details}");
            }
            if (off > 0 && landed is null && h.Jumps == 0)
                landed = now;
            var v = last is { } l ? l.HorizontalDistanceTo(h.Position) / 0.05f : 0;
            Console.WriteLine($"{now,5:0.00} с  {Fmt(h.Position)} прыжков {h.Jumps} вверх {h.JumpSpeed:0.0} скорость {v:0.0} до A {h.Position.HorizontalDistanceTo(a):0.0}");
            last = h.Position;
            if (landed is { } ld && now - ld > 1.5)
                return 0;
            Thread.Sleep(50);
        }
        return 3;
    }

    private static int LandTest(WorldReader reader, GameCaller caller, Position a, float at, Position landing)
    {
        var clock = Stopwatch.StartNew();
        caller.MoveTo(a, MoveWay.Straight);
        JumpRun? run = null;
        while (clock.Elapsed < TimeSpan.FromSeconds(25))
        {
            var h = reader.Read().Host;
            var now = clock.Elapsed.TotalSeconds;
            if (run is null && h.Position.HorizontalDistanceTo(a) <= at)
                run = new JumpRun(landing, JumpKind.Single);
            if (run is not null)
            {
                var cmd = run.Tick(DateTime.UtcNow, h.Jumps, h.JumpSpeed, h.Position);
                if (cmd == JumpCommand.Jump)
                    caller.Jump();
                else if (cmd == JumpCommand.Run)
                    caller.MoveTo(landing, MoveWay.Straight);
                else if (cmd == JumpCommand.Stop)
                    caller.MoveTo(h.Position, MoveWay.Straight);
                if (cmd != JumpCommand.None)
                    Console.WriteLine($"{now,5:0.00} с  {cmd}");
                if (cmd == JumpCommand.Done)
                {
                    for (var i = 0; i < 15; i++)
                    {
                        Thread.Sleep(100);
                        var p = reader.Read().Host.Position;
                        if (i % 5 == 4)
                            Console.WriteLine($"  после: {Fmt(p)}, до места {p.HorizontalDistanceTo(landing):0.0} м");
                    }
                    return 0;
                }
            }
            Console.WriteLine($"{now,5:0.00} с  {Fmt(h.Position)} прыжков {h.Jumps} до места {h.Position.HorizontalDistanceTo(landing):0.0}");
            Thread.Sleep(50);
        }
        return 3;
    }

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
