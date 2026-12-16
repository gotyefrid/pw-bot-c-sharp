using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Notes.Core.GameFiles;
using Notes.Core.Profiles;
using Notes.Core.Travel;
using Notes.Core.World;

namespace Notes.Probe;

/// <summary>Полёт нового пути: воздушная карта квадрата (<see cref="AirMap"/>) и путь в воздухе (<see cref="AirNav"/>) — расчёт без игры.</summary>
internal static class NavAirCommand
{
    public const string Usage =
        "  nav air build КВАДРАТ [КВАДРАТ …] [--game папка]  построить воздушную карту квадрата (тела — из склада, нет — из файлов\n"
        + "            игры): время, узлы (свободные, занятые, делятся, кирпичи), размер\n"
        + "  nav air path X1 Y1 H1 X2 Y2 H2 [--cruise H] [--mob X Y R [земля|воздух]] … [--game папка] [файл.html]  путь в воздухе:\n"
        + "            высота 0 — пол по Местности; --cruise — высота перелёта; --mob — шар агра (наземный по умолчанию); длина, время,\n"
        + "            кубов перебрано, точки, картинка";

    // Картинка — место вокруг пути с запасом, м
    private const float PictureMargin = 30;

    public static int Run(ServerProfile profile, NavBuildJob job, string? gameDir, IReadOnlyList<string> words)
    {
        gameDir ??= Environment.GetEnvironmentVariable("NOTES_" + profile.Name.Replace(".", "").Replace(" ", "").ToUpperInvariant() + "_DIR");
        if (string.IsNullOrEmpty(gameDir) || MapFiles.Open(gameDir!, job.Map, profile.Data.GameFiles.Pck, out _) is not { } files)
        {
            Console.WriteLine("❌ не знаю папку игры: --game <папка element>");
            return 2;
        }
        var stored = new NavStore(job.StoreRoot ?? NavStore.DefaultRoot).BodiesFor(profile.Id, files);
        IReadOnlyList<ConvexBrush> Bodies(int quad)
        {
            var (minX, minY, maxX, maxY) = files.QuadBounds(quad);
            return stored(quad) ?? AirMap.BodiesAround(files, minX, minY, maxX, maxY);
        }
        return words.FirstOrDefault() switch
        {
            "build" => Build(files, Bodies, words.Skip(1).ToList()),
            "path" => Path(files, job, Bodies, stored, words.Skip(1).ToList()),
            _ => Wrong(),
        };
    }

    private static int Wrong()
    {
        Console.WriteLine(Usage);
        return 1;
    }

    private static int Build(MapFiles files, Func<int, IReadOnlyList<ConvexBrush>> bodiesOf, IReadOnlyList<string> words)
    {
        var quads = words.Select(w => int.TryParse(w, NumberStyles.Integer, CultureInfo.InvariantCulture, out var q) ? q : (int?)null).ToList();
        if (quads.Count == 0 || quads.Any(q => q is null))
            return Wrong();
        foreach (var quad in quads.Select(q => q!.Value))
        {
            var (minX, minY, _, _) = files.QuadBounds(quad);
            var clock = Stopwatch.StartNew();
            var bodies = bodiesOf(quad);
            var read = clock.ElapsedMilliseconds;
            files.GroundAt(minX + 1, minY + 1);
            clock.Restart();
            var map = AirMap.Build(minX, minY, files.GroundAt, bodies);
            var built = clock.ElapsedMilliseconds;
            var (free, solid, mixed, bits) = map.Count();
            Console.WriteLine($"Квадрат {quad}: тел {bodies.Count} (деревьев {bodies.Count(b => b.Kind == BrushKind.Tree)}), чтение {read} мс; "
                              + $"карта {built} мс, узлов {map.Nodes} (свободных {free}, занятых {solid}, делятся {mixed}, кирпичей {bits}), "
                              + $"{map.Bytes / 1024.0 / 1024:0.0} МБ");
            // Где лес гуще всего — место для проверки пролёта между кронами
            var dense = bodies.Where(b => b.Kind == BrushKind.Tree)
                .GroupBy(b => ((int)Math.Floor((b.MinX + b.MaxX) / 2 / 64), (int)Math.Floor((b.MinY + b.MaxY) / 2 / 64)))
                .OrderByDescending(g => g.Count()).Take(3)
                .Select(g => $"({g.Key.Item1 * 64 + 32}; {g.Key.Item2 * 64 + 32}) — {g.Count()}");
            Console.WriteLine($"  гуще всего деревьев (на 64×64 м): {string.Join(", ", dense)}");
        }
        return 0;
    }

    private static int Path(MapFiles files, NavBuildJob job, Func<int, IReadOnlyList<ConvexBrush>> bodiesOf,
        Func<int, IReadOnlyList<ConvexBrush>?> stored, IReadOnlyList<string> words)
    {
        float? cruise = null;
        string? file = null;
        var mobs = new List<NavMob>();
        var numbers = new List<float?>();
        for (var i = 0; i < words.Count; i++)
        {
            var w = words[i];
            if (w == "--cruise" && i + 1 < words.Count)
                cruise = Number(words[++i]);
            else if (w == "--mob" && i + 3 < words.Count)
            {
                var (x, y, r) = (Number(words[i + 1]), Number(words[i + 2]), Number(words[i + 3]));
                if (x is null || y is null || r is null)
                    return Wrong();
                i += 3;
                var onGround = true;
                if (i + 1 < words.Count && words[i + 1] is "земля" or "воздух")
                    onGround = words[++i] == "земля";
                mobs.Add(new NavMob(-1 - mobs.Count, new Position(x.Value, files.GroundAt(x.Value, y.Value) ?? 0, y.Value), r.Value, onGround));
            }
            else if (w.EndsWith(".html", StringComparison.OrdinalIgnoreCase))
                file = w;
            else
                numbers.Add(Number(w));
        }
        if (numbers.Count != 6 || numbers.Any(n => n is null))
            return Wrong();

        var land = new Land(files, stored);
        var from = NavPathCommand.WithFloor(land, new Position(numbers[0]!.Value, numbers[2]!.Value, numbers[1]!.Value));
        var to = NavPathCommand.WithFloor(land, new Position(numbers[3]!.Value, numbers[5]!.Value, numbers[4]!.Value));
        var grid = new NavGrid(files.Width, files.Height, job.Settings);
        var builds = new List<string>();
        var nav = new AirNav(grid, quad =>
        {
            var clock = Stopwatch.StartNew();
            var (minX, minY, _, _) = files.QuadBounds(quad);
            var map = AirMap.Build(minX, minY, files.GroundAt, bodiesOf(quad));
            lock (builds)
                builds.Add($"{quad} — {clock.ElapsedMilliseconds} мс");
            return map;
        }, files.GroundAt, (x, h, y) => land.Blocked(x, y, h), land.FootingNear);
        Console.WriteLine($"Откуда {Fmt(from)}, куда {Fmt(to)}, по прямой {from.DistanceTo(to):0} м"
                          + (cruise is { } c ? $"; высота перелёта {c:0}" : "") + (mobs.Count > 0 ? $"; мобов {mobs.Count}" : ""));
        var costs = new AirCosts { Cruise = cruise };
        var route = nav.FindPath(from, to, mobs, costs);
        var again = nav.FindPath(from, to, mobs, costs);
        Console.WriteLine($"Карты квадратов: {string.Join(", ", builds)}");
        Console.WriteLine($"{(route.Status == NavRouteStatus.Found ? "✅" : "❌")} {route.Status}{(route.Reason.Length > 0 ? ": " + route.Reason : "")}");
        Console.WriteLine($"Длина {route.Length:0.0} м, ~{route.Seconds:0.0} с, цена {route.Cost:0}; поиск {route.SearchTime.TotalMilliseconds:0.0} мс "
                          + $"(повтор {again.SearchTime.TotalMilliseconds:0.0} мс), кубов {route.Iterations}, точек {route.Points.Count}");
        foreach (var p in route.Points)
            Console.WriteLine($"  {Fmt(p.At)}{(p.Area == NavArea.Aggro ? "  агр" : "")}"
                              + (files.GroundAt(p.At.X, p.At.Y) is { } g ? $"  над землёй {p.At.Height - g:0.0}" : ""));

        if (file is not null)
        {
            var all = route.Points.Select(p => p.At).Concat([from, to]).ToList();
            float minX = all.Min(p => p.X) - PictureMargin, maxX = all.Max(p => p.X) + PictureMargin;
            float minY = all.Min(p => p.Y) - PictureMargin, maxY = all.Max(p => p.Y) + PictureMargin;
            var spheres = mobs.Select(m => new NavObstacleShape(m.At.X, m.At.Height - m.AggroRadius, m.At.Y, m.AggroRadius, 2 * m.AggroRadius, NavArea.Aggro));
            var info = $"Полёт: {route.Status}, {route.Length:0} м, ~{route.Seconds:0} с, поиск {route.SearchTime.TotalMilliseconds:0} мс, кубов {route.Iterations}";
            File.WriteAllText(file, NavScene.Page(files, minX, minY, maxX, maxY, [], spheres, route, from, to, info), new UTF8Encoding(false));
            Console.WriteLine($"Картинка: {System.IO.Path.GetFullPath(file)}");
        }
        return route.Status == NavRouteStatus.Found ? 0 : 3;
    }

    private static string Fmt(Position p) => $"({p.X:0.0}; {p.Y:0.0}; h {p.Height:0.00})";

    private static float? Number(string s)
        => float.TryParse(s.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var f) ? f : null;
}
