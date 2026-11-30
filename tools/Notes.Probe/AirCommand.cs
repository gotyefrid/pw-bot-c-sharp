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

        var flat = (float)Math.Sqrt((to.X - from.X) * (to.X - from.X) + (to.Y - from.Y) * (to.Y - from.Y));
        var margin2 = Math.Max(40, Math.Min(400, flat * 0.4f)) + 10;
        var (minX, minY) = (Math.Min(from.X, to.X) - margin2, Math.Min(from.Y, to.Y) - margin2);
        var (maxX, maxY) = (Math.Max(from.X, to.X) + margin2, Math.Max(from.Y, to.Y) + margin2);
        var space = map.Space(minX, minY, maxX, maxY);
        Console.WriteLine($"Сцена прочитана за {timer.ElapsedMilliseconds} мс: тел {space.Brushes.Count}, земля под началом "
                          + $"{Fmt(space.Ground(from.X, from.Y))}, под целью {Fmt(space.Ground(to.X, to.Y))}");

        timer.Restart();
        var finder = new AirPathFinder(space, new AirPathOptions { Dangers = dangers, ClimbCost = climb });
        var path = finder.Find(from, to);
        var direct = AirPathResult.Distance(from, to);
        if (path.Found)
        {
            Console.WriteLine($"✅ путь за {timer.ElapsedMilliseconds} мс: отрезков {path.Points.Count - 1}, {path.Length:0} м "
                              + $"(прямо {direct:0} м), набор высоты {path.Climb:0} м, клеток {path.Explored}, шаг сетки {path.Cell:0.#} м");
            foreach (var p in path.Points)
                Console.WriteLine($"   {Fmt(p)}  земля {Fmt(space.Ground(p.X, p.Y))}");
        }
        else
        {
            Console.WriteLine($"❌ пути нет за {timer.ElapsedMilliseconds} мс: {path.Problem}");
        }

        string? groundInfo = null;
        if (args.Contains("--ground"))
        {
            // По земле: самый быстрый путь по рельефу и телам — рисуется вместо полётного, линия — через 2 м по земле
            timer.Restart();
            var walker = new GroundPathFinder(space);
            var walk = walker.Find(from, to);
            var straight = walker.Segment(from.X, from.Y, to.X, to.Y);
            groundInfo = walk.Found
                ? $"по земле {walk.Length:0} м, {walk.Seconds:0} с (прямо {(straight is { } st ? $"{st / walker.Options.RunSpeed:0} с" : "не пройти")}), отрезков {walk.Points.Count - 1}"
                : $"по земле пути нет: {walk.Problem}";
            Console.WriteLine($"{(walk.Found ? "✅" : "❌")} {groundInfo}, {timer.ElapsedMilliseconds} мс, клеток {walk.Explored}, шаг {walk.Cell:0.#} м");
            foreach (var p in walk.Points)
                Console.WriteLine($"   {Fmt(p)}");
            var line = new List<Position>();
            for (var i = 0; i < walk.Points.Count; i++)
            {
                if (i > 0)
                {
                    var a = walk.Points[i - 1];
                    var b = walk.Points[i];
                    var steps = Math.Max(1, (int)(a.HorizontalDistanceTo(b) / 2));
                    for (var k = 1; k < steps; k++)
                    {
                        float x = a.X + (b.X - a.X) * k / steps, y = a.Y + (b.Y - a.Y) * k / steps;
                        line.Add(new Position(x, (space.Ground(x, y) ?? a.Height) + 0.3f, y));
                    }
                }
                line.Add(walk.Points[i]);
            }
            path = walk.Found ? new AirPathResult(line, null, walk.Explored) : new AirPathResult([], walk.Problem, walk.Explored);
        }

        var state = new AirScene.State
        {
            Turns = groundInfo is null ? null : [],
            Host = AirScene.Point(from),
            Name = here ? "перс" : "откуда",
            Goal = AirScene.Point(to),
            GoalName = "куда",
            Path = path.Found ? path.Points.Select(AirScene.Point).ToList() : null,
            Info = groundInfo ?? (path.Found
                ? $"путь {path.Length:0} м (прямо {direct:0} м), отрезков {path.Points.Count - 1}, набор высоты {path.Climb:0} м"
                : $"пути нет: {path.Problem}"),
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
