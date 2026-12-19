using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Notes.Core.Clients;
using Notes.Core.GameFiles;
using Notes.Core.Profiles;
using Notes.Core.Settings;
using Notes.Core.Travel;
using Notes.Core.World;

namespace Notes.Probe;

/// <summary>
/// Путь по навсетке из склада — только расчёт (перс не двигается): состояние места, загрузка, поиск, точки с видом пола и
/// ошибкой высоты сетки, 3D-картинка. «here» — от перса: память только читается, NPC — препятствия, агрессивные мобы — агр.
/// </summary>
internal static class NavPathCommand
{
    public const string Usage =
        "  nav path X1 Y1 H1 X2 Y2 H2 | here X Y H [PID] [файл.html] [--store папка] [--game папка] [--build] [--jumps] [--no-descents] [--iter N]\n"
        + "            путь по навсетке\n"
        + "            (только расчёт): состояние места, загрузка квадратов, поиск, длина, секунды, точки с видом пола и «сетка − Местность»\n"
        + "            по высоте; высота 0 — пол по Местности; here — от перса (память только читается), NPC и агр мобов вокруг;\n"
        + "            --mob X Y R — ненастоящий агрессивный моб с агром R м (обход агра без похода к мобам; можно несколько);\n"
        + "            --build — недостроенный квадрат построить в этом процессе перед поиском; --jumps — с прыжками (без него не прыгает),\n"
        + "            --no-descents — без спусков с края; --iter N — предел шагов A* (у бота 40000; время — 30 с вместо 300 мс):\n"
        + "            режется ли путь пределом;\n"
        + "            переход в пути — строкой (вид, по высоте, длина, время)";

    // Картинка — место вокруг пути с запасом, м
    private const float PictureMargin = 30;

    public static int Run(ServerProfile profile, string[] args, NavBuildJob job, string? gameDir, IReadOnlyList<string> words)
    {
        // --mob X Y R — ненастоящий агрессивный моб; высота — пол по Местности
        var fakeMobs = new List<(float X, float Y, float R)>();
        var rest = new List<string>();
        int? limit = null;
        for (var i = 0; i < words.Count; i++)
            if (words[i] == "--iter" && i + 1 < words.Count && int.TryParse(words[i + 1], out var n))
                (limit, i) = (n, i + 1);
            else if (words[i] == "--mob" && i + 3 < words.Count && Number(words[i + 1]) is { } mx && Number(words[i + 2]) is { } my
                && Number(words[i + 3]) is { } mr)
            {
                fakeMobs.Add((mx, my, mr));
                i += 3;
            }
            else
                rest.Add(words[i]);
        words = rest;
        var here = words.FirstOrDefault() == "here";
        var build = words.Contains("--build");
        var costs = Costs(words);
        if (limit is { } most)
            costs = costs with { MaxIterations = most, MaxTime = TimeSpan.FromSeconds(30) };
        var file = words.FirstOrDefault(w => w.EndsWith(".html", StringComparison.OrdinalIgnoreCase)) ?? "navpath.html";
        // Число — PID запущенного клиента, а не координата
        var clients = here ? NativeWindows.FindClientProcesses() : [];
        var numbers = words.Where(w => w is not ("here" or "--build" or "--jumps" or "--no-descents")
                                       && !w.EndsWith(".html", StringComparison.OrdinalIgnoreCase)
                                       && !(int.TryParse(w, out var pid) && clients.Contains(pid)))
            .Select(Number).ToList();
        if (numbers.Count != (here ? 3 : 6) || numbers.Any(n => n is null))
        {
            Console.WriteLine(Usage);
            return 1;
        }

        Position from;
        var npcs = new List<NavNpc>();
        var mobs = new List<NavMob>();
        if (here)
        {
            using var game = Program.OpenClient(args);
            gameDir ??= Path.GetDirectoryName(game.MainModulePath)!;
            var world = new WorldReader(game, GameRoots.Find(game, game.MainModuleBase, profile.Data), profile.Data, _ => null).Read();
            from = world.Host.Position;
            job = job with { Map = world.MapFolder };
            Console.WriteLine($"Карта: {world.Map?.ToString() ?? world.MapFolder}");
            costs = costs.WithSpeeds(world.Host.RunSpeed, world.Host.SwimSpeed);
            npcs.AddRange(world.Npcs.Where(n => n is { Kind: NpcKind.Npc, IsDead: false })
                .Select(n => new NavNpc(n.Wid, n.Position, n.Body?.Radius ?? 0, n.Body?.Height ?? 0)));
            mobs.AddRange(world.Mobs.Where(m => m is { IsDead: false, Aggressive: true, AggroRadius: > 0 })
                .Select(m => new NavMob(m.Wid, m.Position, m.AggroRadius)));
            Console.WriteLine($"Перс: {Fmt(from)}{(world.Host.Flying == true ? ", в полёте" : "")}; NPC {npcs.Count}, агрессивных мобов {mobs.Count}");
            // Где агрессивные — чтобы выбрать цель вне агра до похода
            foreach (var m in world.Mobs.Where(m => m is { IsDead: false, Aggressive: true, AggroRadius: > 0 }))
                Console.WriteLine($"  агр {m.AggroRadius} м: {m.Name}, ур. {m.Level}, {Fmt(m.Position)}");
            // NPC — цели для подхода на дальность (nav go --reach)
            foreach (var n in world.Npcs.Where(n => n is { Kind: NpcKind.Npc, IsDead: false }).OrderBy(n => n.Position.HorizontalDistanceTo(from)))
                Console.WriteLine($"  NPC {n.Name}: {Fmt(n.Position)}, {n.Position.HorizontalDistanceTo(from):0} м");
        }
        else
            from = new Position(numbers[0]!.Value, numbers[2]!.Value, numbers[1]!.Value);
        var n0 = here ? 0 : 3;
        var to = new Position(numbers[n0]!.Value, numbers[n0 + 2]!.Value, numbers[n0 + 1]!.Value);

        gameDir ??= Environment.GetEnvironmentVariable("NOTES_" + profile.Name.Replace(".", "").Replace(" ", "").ToUpperInvariant() + "_DIR");
        if (string.IsNullOrEmpty(gameDir))
        {
            Console.WriteLine("❌ не знаю папку игры: --game <папка element>");
            return 2;
        }
        var clock = Stopwatch.StartNew();
        if (MapFiles.Open(gameDir!, job.Map, profile.Data.GameFiles.Pck, out var problem) is not { } files)
        {
            Console.WriteLine($"❌ {problem}");
            return 2;
        }
        var settings = job.Settings;
        var grid = new NavGrid(files.Width, files.Height, settings);
        var store = new NavStore(job.StoreRoot ?? NavStore.DefaultRoot);
        var land = new Land(files, store.BodiesFor(profile.Id, files));

        // Высота 0 — не знаю: пол по Местности у земли
        from = WithFloor(land, from);
        to = WithFloor(land, to);
        mobs.AddRange(fakeMobs.Select((m, i) => new NavMob(-1 - i, WithFloor(land, new Position(m.X, 0, m.Y)), m.R)));
        Console.WriteLine($"Откуда {Fmt(from)}, куда {Fmt(to)}, по прямой {from.HorizontalDistanceTo(to):0} м; склад {store.Root}");

        foreach (var quad in new[] { grid.QuadAt(from.X, from.Y), grid.QuadAt(to.X, to.Y) }.OfType<int>().Distinct())
        {
            var print = NavStore.Fingerprint(files, grid, quad);
            var built = Enumerable.Range(0, grid.PartCount).Count(p => store.IsBuilt(profile.Id, job.Map, quad, p, settings, print));
            Console.WriteLine($"Квадрат {quad}: в складе частей {built} из {grid.PartCount}");
            if (build && built < grid.PartCount)
            {
                var point = grid.QuadAt(from.X, from.Y) == quad ? from : to;
                var code = (job with { Quad = quad, NearX = point.X, NearY = point.Y, GameDirectory = gameDir! }).Build(files, print, quad, Console.WriteLine);
                if (code != NavBuildJob.Ok)
                    return code;
            }
        }

        var memoryBefore = GC.GetTotalMemory(true);
        using var nav = NavMap.Open(store, profile.Id, files, settings, land, log: Console.WriteLine);
        Console.WriteLine($"Место у начала: {Place(nav.Place(from.X, from.Y))}, у цели: {Place(nav.Place(to.X, to.Y))}");
        clock.Restart();
        nav.Prepare(from, to).Wait();
        var stats = nav.Stats().Result;
        Console.WriteLine($"Загрузка: {clock.ElapsedMilliseconds} мс (с Местностью); квадраты {stats.Loaded}; слоёв {stats.Layers} из {stats.Capacity}; "
                          + $"память +{(GC.GetTotalMemory(true) - memoryBefore) / 1024.0 / 1024:0} МБ управляемой, "
                          + $"процесс {Process.GetCurrentProcess().PrivateMemorySize64 >> 20} МБ");
        Console.WriteLine($"Место у начала: {Place(nav.Place(from.X, from.Y))}, у цели: {Place(nav.Place(to.X, to.Y))}");
        if (npcs.Count + mobs.Count > 0)
        {
            clock.Restart();
            nav.SetNpcs(npcs);
            nav.SetMobs(mobs, new WalkSettings().AggroMargin + 2);
            nav.Settle().Wait();
            Console.WriteLine($"Препятствия: NPC {npcs.Count}, агр {mobs.Count} — разложены по кускам за {clock.ElapsedMilliseconds} мс");
        }

        var searchMemory = GC.GetTotalMemory(true);
        var route = nav.FindPath(from, to, costs).Result;
        // Пул узлов поиска растёт и не отдаёт память — сколько взял этот поиск
        var searchGrew = (GC.GetTotalMemory(true) - searchMemory) / 1024.0 / 1024;
        // Второй раз — без первых вызовов (JIT): время поиска как в работе
        var again = nav.FindPath(from, to, costs).Result;
        Console.WriteLine($"{(route.Status == NavRouteStatus.Found ? "✅" : "❌")} {Status(route.Status)}{(route.Reason.Length > 0 ? ": " + route.Reason : "")}");
        Console.WriteLine($"Длина {route.Length:0.0} м, ~{route.Seconds:0.0} с; поиск {route.SearchTime.TotalMilliseconds:0.0} мс (повтор {again.SearchTime.TotalMilliseconds:0.00} мс), "
                          + $"шагов A* {route.Iterations}, точек {route.Points.Count}; память поиска +{searchGrew:0.0} МБ");
        var worst = 0f;
        for (var i = 0; i < route.Points.Count; i++)
        {
            var p = route.Points[i];
            var error = p.MeshHeight - p.At.Height;
            worst = Math.Max(worst, Math.Abs(error));
            Console.WriteLine($"  {i,3} {Fmt(p.At)} {Area(p.Area),-8} сетка − Местность {error:+0.00;-0.00}");
            if (NavLink.KindOf(p.Area) is { } kind && i + 1 < route.Points.Count)
                Console.WriteLine($"      переход: {Link(kind, NavLinkFlags.None, p.At, route.Points[i + 1].At, costs.Run, files.Jumps)}");
        }
        if (route.Points.Count > 0)
            Console.WriteLine($"Ошибка высоты сетки: до {worst:0.00} м");

        var all = route.Points.Select(p => p.At).Concat([from, to]).ToList();
        float minX = all.Min(p => p.X) - PictureMargin, maxX = all.Max(p => p.X) + PictureMargin;
        float minY = all.Min(p => p.Y) - PictureMargin, maxY = all.Max(p => p.Y) + PictureMargin;
        var (polygons, obstacles) = nav.Picture(minX, minY, maxX, maxY).Result;
        var info = $"{Status(route.Status)}{(route.Reason.Length > 0 ? ": " + route.Reason : "")} · {route.Length:0} м, ~{route.Seconds:0} с, "
                   + $"поиск {route.SearchTime.TotalMilliseconds:0.0} мс · многоугольников {polygons.Count}, препятствий {obstacles.Count}";
        File.WriteAllText(file, NavScene.Page(files, minX, minY, maxX, maxY, polygons, obstacles, route, from, to, info,
            nav.Links(minX, minY, maxX, maxY).Result), new UTF8Encoding(false));
        Console.WriteLine($"Картинка: {Path.GetFullPath(file)}");
        return route.Status == NavRouteStatus.Found ? 0 : 3;
    }

    internal static Position WithFloor(Land land, Position p)
        => p.Height != 0 ? p : new Position(p.X, land.FloorNear(p.X, p.Y, land.GroundAt(p.X, p.Y) ?? 0)?.Height ?? 0, p.Y);

    private static string Place(NavPlace place) => place switch
    {
        NavPlace.OffMap => "за краем карты",
        NavPlace.NotBuilt => "нет в складе",
        NavPlace.Loading => "грузится",
        _ => "готово",
    };

    private static string Status(NavRouteStatus status) => status switch
    {
        NavRouteStatus.Found => "найден",
        NavRouteStatus.Nearest => "до ближайшего места",
        NavRouteStatus.NoMesh => "нет сетки",
        NavRouteStatus.Loading => "грузится",
        NavRouteStatus.TooLong => "не посчитался",
        NavRouteStatus.StartOff => "начало вне сетки",
        _ => "цель вне сетки",
    };

    private static string Area(NavArea area) => area switch
    {
        NavArea.Ground => "земля",
        NavArea.Water => "вода",
        NavArea.WallBand => "у стен",
        NavArea.Aggro => "агр",
        _ => NavLink.KindOf(area) is { } kind ? Kind(kind) : area.ToString(),
    };

    /// <summary>Цены поиска по ключам Probe: прыжки — только с --jumps (опыты не прыгают неожиданно), спуски — без --no-descents.</summary>
    internal static NavCosts Costs(IReadOnlyCollection<string> words)
        => new() { Jumps = words.Contains("--jumps"), Descents = !words.Contains("--no-descents") };

    internal static string Kind(NavLinkKind kind) => kind switch
    {
        NavLinkKind.Descent => "спуск",
        NavLinkKind.Jump => "прыжок",
        NavLinkKind.Jump2 => "двойной",
        _ => "по склону",
    };

    /// <summary>Переход строкой: вид, по высоте, длина по горизонтали, время по дуге с надбавками (как его считает поиск).</summary>
    internal static string Link(NavLinkKind kind, NavLinkFlags flags, Position from, Position to, float run, JumpArc arc)
    {
        var flat = from.HorizontalDistanceTo(to);
        var dh = to.Height - from.Height;
        var time = arc.Time(kind, flat, dh, run) + JumpArc.Extra(kind, flags, dh);
        return $"{Kind(kind)} {dh:+0.0;-0.0} м на {flat:0.0} м, ~{time:0.0} с{((flags & NavLinkFlags.OntoModel) != 0 ? ", на модель" : "")}";
    }

    private static float? Number(string s)
        => float.TryParse(s.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var f) ? f : null;

    private static string Fmt(Position p) => $"({p.X:0.0}; {p.Y:0.0}; h {p.Height:0.00})";
}
