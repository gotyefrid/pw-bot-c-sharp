using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Notes.Core.Profiles;
using Notes.Core.Travel;

namespace Notes.Probe;

/// <summary>
/// Склад сеток нового пути (<see cref="NavStore"/>): постройка квадрата по файлам игры (клиент не нужен), что лежит в складе, путь
/// (<see cref="NavPathCommand"/>), ход водителем (<see cref="NavGoCommand"/>).
/// </summary>
internal static class NavCommand
{
    public const string Usage =
        "  nav build КВАДРАТ | X Y [--near X Y] [--game папка element] [--process [Notes.exe]] [--store папка] [--threads N]\n"
        + "            [--cell 0,25] [--half 0,5] [--band 0,4]  построить квадрат навсетки в склад по частям (ближние к точке — первыми):\n"
        + "            время, куски, слои (до скольки на кусок), размер, память; --process — отдельным процессом Notes.exe --navmesh;\n"
        + "            без --game — папка из NOTES_<ПРОФИЛЬ>_DIR; --store — склад не в %AppData%\\Notes\\navmesh\n"
        + "  nav store [--store папка]  что лежит в складе: квадраты, готовые части, размер, когда построены (--server — только он)\n"
        + "  nav prepare X Y [X Y …] [--game папка] [--process [Notes.exe]]  подготовить карту места: квадраты точек и соседние (точка\n"
        + "            ближе 200 м к их краю) — непостроенные построить по очереди, готовые пропустить\n"
        + NavAirCommand.Usage + "\n"
        + NavPathCommand.Usage + "\n"
        + NavGoCommand.Usage;

    public static int Run(ServerProfile profile, string[] args)
    {
        var job = new NavBuildJob { Server = profile.Id };
        var words = new List<string>();
        if (NavBuildJob.ParseOptions(args, ref job, words) is { } wrong)
        {
            Console.WriteLine($"❌ {wrong}");
            return 1;
        }

        string? gameDir = null, exe = null;
        var process = false;
        var rest = new List<string>();
        for (var i = 0; i < words.Count; i++)
        {
            switch (words[i])
            {
                case "--server" when i + 1 < words.Count:
                    i++;
                    break;
                case "--game" when i + 1 < words.Count:
                    gameDir = words[++i];
                    break;
                case "--process":
                    process = true;
                    if (i + 1 < words.Count && words[i + 1].EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                        exe = words[++i];
                    break;
                default:
                    rest.Add(words[i]);
                    break;
            }
        }

        switch (rest.FirstOrDefault())
        {
            case "store":
                return Store(job.StoreRoot ?? NavStore.DefaultRoot, args.Contains("--server") ? profile.Id : null);
            case "build":
                break;
            case "air":
                return NavAirCommand.Run(profile, job, gameDir, rest.Skip(1).ToList());
            case "prepare":
                return Prepare(profile, job, gameDir, process ? exe ?? FindNotesExe() ?? "" : null, rest.Skip(1).ToList());
            case "path":
                return NavPathCommand.Run(profile, args, job, gameDir, rest.Skip(1).ToList());
            case "go":
                return NavGoCommand.Run(profile, args, job, gameDir, rest.Skip(1).ToList());
            default:
                Console.WriteLine(Usage);
                return 1;
        }

        var numbers = rest.Skip(1).Select(Number).ToList();
        if (numbers.Count is not (1 or 2) || numbers.Any(n => n is null))
        {
            Console.WriteLine(Usage);
            return 1;
        }
        if (numbers.Count == 1)
            job = job with { Quad = (int)numbers[0]!.Value };
        else if (job.NearX is not null)
        {
            // Квадрат точки ищется по --near: два места сразу не задать
            Console.WriteLine("❌ X Y и --near вместе не задать: квадрат — числом, ближние части — --near");
            return 1;
        }
        else
            job = job with { NearX = numbers[0], NearY = numbers[1] };

        gameDir ??= Environment.GetEnvironmentVariable("NOTES_" + profile.Name.Replace(".", "").Replace(" ", "").ToUpperInvariant() + "_DIR");
        if (string.IsNullOrEmpty(gameDir))
        {
            Console.WriteLine("❌ не знаю папку игры: --game <папка element>");
            return 2;
        }
        job = job with { GameDirectory = gameDir! };

        var clock = Stopwatch.StartNew();
        var code = process ? RunProcess(job, exe) : job.Run(Console.WriteLine);
        using var self = Process.GetCurrentProcess();
        Console.WriteLine($"Код выхода {code}, {clock.Elapsed.TotalSeconds:0} с" + (process ? "" : $"; пик памяти Probe {self.PeakWorkingSet64 >> 20} МБ"));
        return code;
    }

    // Подготовить карту места: квадраты точек и соседей у края (как подгружает сетка), непостроенные — по очереди
    private static int Prepare(ServerProfile profile, NavBuildJob job, string? gameDir, string? exe, IReadOnlyList<string> words)
    {
        var numbers = words.Select(Number).ToList();
        if (numbers.Count == 0 || numbers.Count % 2 != 0 || numbers.Any(n => n is null))
        {
            Console.WriteLine(Usage);
            return 1;
        }
        gameDir ??= Environment.GetEnvironmentVariable("NOTES_" + profile.Name.Replace(".", "").Replace(" ", "").ToUpperInvariant() + "_DIR");
        if (string.IsNullOrEmpty(gameDir))
        {
            Console.WriteLine("❌ не знаю папку игры: --game <папка element>");
            return 2;
        }
        if (MapFiles.Open(gameDir!, job.Map, profile.Data.GameFiles.Pck, out var problem) is not { } files)
        {
            Console.WriteLine($"❌ {problem}");
            return 2;
        }
        var grid = new NavGrid(files.Width, files.Height, job.Settings);
        var store = new NavStore(job.StoreRoot ?? NavStore.DefaultRoot);
        // Квадрат — с первой точкой, которой он нужен: её части строятся первыми
        var quads = new Dictionary<int, (float X, float Y)>();
        for (var i = 0; i < numbers.Count; i += 2)
            foreach (var quad in grid.QuadsAround(numbers[i]!.Value, numbers[i + 1]!.Value, new NavMapOptions().NeighbourReach))
                if (!quads.ContainsKey(quad))
                    quads[quad] = (numbers[i]!.Value, numbers[i + 1]!.Value);
        Console.WriteLine($"Квадратов места: {quads.Count} ({string.Join(", ", quads.Keys)})");
        var clock = Stopwatch.StartNew();
        var built = 0;
        foreach (var (quad, near) in quads.Select(q => (q.Key, q.Value)))
        {
            var print = NavStore.Fingerprint(gameDir!, job.Map, grid, quad);
            var ready = Enumerable.Range(0, grid.PartCount).Count(p => store.IsBuilt(profile.Id, job.Map, quad, p, job.Settings, print));
            if (ready == grid.PartCount)
            {
                Console.WriteLine($"Квадрат {quad}: готов");
                continue;
            }
            Console.WriteLine($"Квадрат {quad}: готово частей {ready} из {grid.PartCount} — строю");
            var task = job with { Quad = quad, NearX = near.X, NearY = near.Y, GameDirectory = gameDir! };
            var code = exe is null ? task.Build(files, print, quad, Console.WriteLine) : RunProcess(task, exe);
            if (code != NavBuildJob.Ok)
            {
                Console.WriteLine($"❌ квадрат {quad} не построен, код {code}");
                return code;
            }
            built++;
        }
        Console.WriteLine($"Готово: построено квадратов {built}, были готовы {quads.Count - built}, {clock.Elapsed.TotalSeconds:0} с");
        return 0;
    }

    // Строитель отдельным процессом — как его запустит бот: Notes.exe --navmesh <профиль> <папка> <карта> <квадрат> [ключи]
    private static int RunProcess(NavBuildJob job, string? exe)
    {
        exe ??= FindNotesExe();
        if (exe is null || !File.Exists(exe))
        {
            Console.WriteLine("❌ Notes.exe не найден: --process <путь к Notes.exe>");
            return 2;
        }
        var start = new ProcessStartInfo(exe, job.CommandLine())
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            StandardOutputEncoding = Encoding.UTF8,
            CreateNoWindow = true,
        };
        Console.WriteLine($"Строитель: {exe} {start.Arguments}");
        using var builder = Process.Start(start)!;
        while (builder.StandardOutput.ReadLine() is { } line)
            Console.WriteLine(line);
        builder.WaitForExit();
        return builder.ExitCode;
    }

    // Сборка из этой же копии репозитория: tools\Notes.Probe\bin\Release\net48 → src\Notes.App\bin\Release\net48
    internal static string? FindNotesExe()
    {
        for (var dir = new DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var exe = Path.Combine(dir.FullName, "src", "Notes.App", "bin", "Release", "net48", "Notes.exe");
            if (File.Exists(exe))
                return exe;
        }
        return null;
    }

    private static int Store(string root, string? server)
    {
        Console.WriteLine($"Склад: {root}");
        if (!Directory.Exists(root))
        {
            Console.WriteLine("  пусто");
            return 0;
        }
        var store = new NavStore(root);
        foreach (var serverDir in Directory.GetDirectories(root).Where(d => server is null || Path.GetFileName(d) == server))
            foreach (var mapDir in Directory.GetDirectories(serverDir))
            {
                var (s, map) = (Path.GetFileName(serverDir), Path.GetFileName(mapDir));
                var index = store.ReadIndex(s, map);
                Console.WriteLine($"{s} / {map}: квадратов {index.Quads.Count}");
                foreach (var pair in index.Quads.OrderBy(q => int.TryParse(q.Key, out var n) ? n : 0))
                {
                    var parts = pair.Value.Parts.Values.ToList();
                    var stale = parts.Count(p => p.Version != NavStore.FormatVersion);
                    Console.WriteLine($"  квадрат {pair.Key,3}: частей {parts.Count}, {parts.Sum(p => p.Bytes) / 1024.0 / 1024:0.0} МБ, "
                                      + $"слоёв на кусок до {(parts.Count == 0 ? 0 : parts.Max(p => p.MaxLayers))}, "
                                      + $"построен {(parts.Count == 0 ? "-" : parts.Max(p => p.Built).ToLocalTime().ToString("dd.MM HH:mm"))}, "
                                      + $"отпечаток {pair.Value.Fingerprint}"
                                      + (stale > 0 ? $"; старой версии {stale}" : "")
                                      + (parts.Sum(p => p.Errors) is var errors and > 0 ? $"; кусков с ошибкой {errors}" : ""));
                }
            }
        return 0;
    }

    private static float? Number(string s)
        => float.TryParse(s.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var f) ? f : null;
}
