using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Notes.Core.Clients;
using Notes.Core.GameFiles;
using Notes.Core.Memory;
using Notes.Core.Navigation;
using Notes.Core.Profiles;
using Notes.Core.World;

namespace Notes.Probe;

/// <summary>
/// Полётный путь в обход рельефа, камней, домов, деревьев (и агра мобов) и 3D-картинка того, как бот видит место: файл .html,
/// открыть в браузере (крутить мышью). Без клиента — по координатам мира; с «here» — от перса, мобы вокруг — шары агра.
/// </summary>
internal static class AirCommand
{
    public const string Usage =
        "  air X1 Y1 H1 X2 Y2 H2 [файл.html] [--game папка element]  полётный путь между точками мира (x, y, высота) в обход\n"
        + "            рельефа, камней, домов и деревьев; рисует 3D-сцену в .html (открыть в браузере). Клиент не нужен;\n"
        + "  air here X2 Y2 H2 [файл.html] [--mobs [запас м]] [--climb N]  от перса (клиент запущен); --mobs — облетать агр\n"
        + "            агрессивных мобов вокруг (шары радиуса агра + запас, 5 м); --climb — цена метра вверх (1: в полёте скорость одна во все стороны);\n"
        + "            --ground — путь по земле (рельеф: склоны медленнее, круче 55° — стена) вместо полётного;\n"
        + "  air live [X Y H]  живая 3D-картинка в браузере от перса (как Ctrl+Shift+D в боте), только чтение памяти; с точкой —\n"
        + "            умный путь до неё; Enter — выход";

    public static int Run(ServerProfile profile, string[] args)
    {
        if (args.FirstOrDefault() == "live")
            return Live(profile, args);

        var words = new List<string>();
        string? gameDir = null;
        float? mobs = null;
        var climb = new AirPathOptions().ClimbCost;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--game" when i + 1 < args.Length:
                    gameDir = args[++i];
                    break;
                case "--server" when i + 1 < args.Length:
                    i++;
                    break;
                case "--climb" when i + 1 < args.Length:
                    climb = Number(args[++i]) ?? climb;
                    break;
                case "--ground":
                    break;
                case "--mobs":
                    mobs = 5f;
                    if (i + 1 < args.Length && Number(args[i + 1]) is { } m && m < 100)
                    {
                        mobs = m;
                        i++;
                    }
                    break;
                default:
                    words.Add(args[i]);
                    break;
            }
        }

        var file = words.FirstOrDefault(w => w.EndsWith(".html", StringComparison.OrdinalIgnoreCase)) ?? "air.html";
        var here = words.FirstOrDefault() == "here";
        // Число — PID запущенного клиента (выбор окна) — не координата
        var clients = NativeWindows.FindClientProcesses();
        var numbers = words.Where(w => w != "here" && !w.EndsWith(".html", StringComparison.OrdinalIgnoreCase)
                                        && !(int.TryParse(w, out var pid) && clients.Contains(pid)))
            .Select(Number).ToList();
        if (numbers.Any(n => n is null) || numbers.Count != (here ? 3 : 6))
        {
            Console.WriteLine(Usage);
            return 1;
        }

        Position from;
        var dangers = new List<AirDanger>();
        var mobsSeen = new List<NpcInfo>();
        if (here)
        {
            using var game = Program.OpenClient(args);
            gameDir ??= Path.GetDirectoryName(game.MainModulePath)!;
            var roots = GameRoots.Find(game, game.MainModuleBase, profile.Data);
            var world = new WorldReader(game, roots, profile.Data, _ => null).Read();
            from = world.Host.Position;
            mobsSeen.AddRange(world.Mobs.Where(m => !m.IsDead));
            if (mobs is { } margin)
                dangers.AddRange(AirDanger.FromMobs(world.Mobs, margin));
            Console.WriteLine($"Перс: {Fmt(from)}{(world.Host.Flying == true ? ", в полёте" : "")}; мобов рядом {mobsSeen.Count}, агр облетаем: {dangers.Count}");
        }
        else
        {
            from = new Position(numbers[0]!.Value, numbers[2]!.Value, numbers[1]!.Value);
        }

        var n0 = here ? 0 : 3;
        var to = new Position(numbers[n0]!.Value, numbers[n0 + 2]!.Value, numbers[n0 + 1]!.Value);
        gameDir ??= Environment.GetEnvironmentVariable("NOTES_" + profile.Name.Replace(".", "").Replace(" ", "").ToUpperInvariant() + "_DIR");
        if (string.IsNullOrEmpty(gameDir))
        {
            Console.WriteLine("❌ не знаю папку игры: --game <папка element> или запустить клиент и «here»");
            return 2;
        }

        var timer = Stopwatch.StartNew();
        if (AirMap.Open(gameDir!, GuidePoints.MainWorld, profile.Data.GameFiles.Pck, out var problem, Console.WriteLine) is not { } map)
        {
            Console.WriteLine($"❌ {problem}");
            return 2;
        }

        // Тот же наш путь, что поведёт бота: PathPlanner (по воздуху — с облётом агра; --ground — по земле)
        var mode = args.Contains("--ground") ? PathMode.Ground : PathMode.Air;
        var planner = new PathPlanner(map) { Air = new AirPathOptions { ClimbCost = climb }, Ground = new GroundPathOptions { Jumps = profile.Data.CanJump } };
        var space = (AirSpace)planner.SpaceAround(from, to);
        Console.WriteLine($"Место прочитано за {timer.ElapsedMilliseconds} мс: тел {space.Brushes.Count}, земля под началом "
                          + $"{Fmt(space.Ground(from.X, from.Y))}, под целью {Fmt(space.Ground(to.X, to.Y))}");

        timer.Restart();
        // По земле — как ведение: дальнюю цель и обход — по грубому пути, этапом
        var path = mode == PathMode.Ground ? new PathFollower(planner, to, mode).PlanFrom(from, dangers) : planner.Plan(from, to, mode, dangers);
        Console.WriteLine($"{(path.Found ? "✅" : "❌")} {path}, {timer.ElapsedMilliseconds} мс");
        foreach (var p in path.Points)
            Console.WriteLine($"   {Fmt(p)}  земля {Fmt(space.Ground(p.X, p.Y))}");

        var reach = Math.Max(60, Math.Min(400, from.HorizontalDistanceTo(to) * 0.4f)) + 10;
        var (minX, minY) = (Math.Min(from.X, to.X) - reach, Math.Min(from.Y, to.Y) - reach);
        var (maxX, maxY) = (Math.Max(from.X, to.X) + reach, Math.Max(from.Y, to.Y) + reach);
        var state = new AirScene.State
        {
            Host = AirScene.Point(from),
            Name = here ? "перс" : "откуда",
            Goal = AirScene.Point(to),
            GoalName = "куда",
            Path = path.Found ? AirScene.Line(path, space).Select(AirScene.Point).ToList() : null,
            Turns = path.Found && mode == PathMode.Ground ? path.Points.Skip(1).Take(path.Points.Count - 2).Select(AirScene.Point).ToList() : null,
            Info = path.ToString(),
            Dangers = dangers.Select(d => new[] { d.Center.X, d.Center.Height, d.Center.Y, d.Radius }).ToList(),
            Mobs = mobsSeen.Select(m => new AirScene.Mob { P = AirScene.Point(m.Position), Name = m.Name, Aggressive = m.Aggressive == true, AggroRadius = m.AggroRadius }).ToList(),
        };
        File.WriteAllText(file, AirScene.SnapshotPage(AirScene.SceneJson(space, space.Brushes, minX, minY, maxX, maxY), state), new UTF8Encoding(false));
        Console.WriteLine($"Картинка: {Path.GetFullPath(file)}");
        return path.Found ? 0 : 3;
    }

    private static float? Number(string s)
        => float.TryParse(s.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var f) ? f : null;

    private static string Fmt(Position p) => $"({p.X:0.0}; {p.Y:0.0}; h {p.Height:0.0})";
    private static string Fmt(float? h) => h is { } v ? v.ToString("0.0", CultureInfo.InvariantCulture) : "?";


    private static int Live(ServerProfile profile, string[] args)
    {
        var numbers = args.Skip(1).TakeWhile(a => a != "--server").Select(Number).Where(n => n is not null).Select(n => n!.Value).ToList();
        Position? goal = numbers.Count >= 3 ? new Position(numbers[0], numbers[2], numbers[1]) : null;
        using var game = Program.OpenClient(args);
        var roots = GameRoots.Find(game, game.MainModuleBase, profile.Data);
        var reader = new WorldReader(game, roots, profile.Data, _ => null);
        var tracker = new NpcTracker();
        var gate = new object();
        if (AirMap.Open(Path.GetDirectoryName(game.MainModulePath)!, GuidePoints.MainWorld, profile.Data.GameFiles.Pck, out var problem,
                Console.WriteLine) is not { } map)
        {
            Console.WriteLine($"❌ {problem}");
            return 2;
        }

        using var live = new LiveScene(map, () =>
        {
            lock (gate)
                return new LiveScene.Now(tracker.Track(reader.Read()), "Probe: только смотрю", goal, goal is null ? null : "точка");
        });
        Console.WriteLine($"Открываю {live.Url} — Enter, чтобы закончить");
        if (!args.Contains("--no-open"))
            Process.Start(live.Url);
        Console.ReadLine();
        return 0;
    }
}
