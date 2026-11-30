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
        + "            в воздухе — полётом; --mobs — обходить агр (по земле и в воздухе); пересчёт пути раз в полсекунды, дальние — по этапам 200 м; --live — 3D-картинка в браузере с путём; Ctrl+C — стоп";

    private static readonly TimeSpan Limit = TimeSpan.FromMinutes(30);

    public static int Run(ServerProfile profile, string[] args)
    {
        var words = args.TakeWhile(a => a != "--server").ToList();
        float? mobs = null;
        var live = words.Remove("--live");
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
        var mode = world.Host.Flying == true ? PathMode.Air : PathMode.Ground;
        var follower = new PathFollower(new PathPlanner(map), goal, mode);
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

    private static float? Number(string s)
        => float.TryParse(s.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var f) ? f : null;

    private static string Fmt(Position p) => $"({p.X:0.0}; {p.Y:0.0}; h {p.Height:0.0})";
}
