using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Notes.Core.Actions;
using Notes.Core.Calls;
using Notes.Core.Clients;
using Notes.Core.GameFiles;
using Notes.Core.Logging;
using Notes.Core.Memory;
using Notes.Core.Navigation;
using Notes.Core.Profiles;
using Notes.Core.Session;
using Notes.Core.Settings;
using Notes.Core.Travel;
using Notes.Core.World;

namespace Notes.Probe;

/// <summary>
/// Ведёт перса водителем нового пути (<see cref="Driver"/>) по навсетке из склада: ход в консоль, итог, картинка. Квадрата нет —
/// напрямик и строитель отдельным процессом. Ctrl+C — стоп с «стоять».
/// </summary>
internal static class NavGoCommand
{
    public const string Usage =
        "  nav go X Y H [PID] [--store папка] [--game папка] [--mobs [запас]] [--teleport] [--limit с] [файл.html]  вести перса водителем нового\n"
        + "            пути (по земле): высота 0 — пол по Местности; NPC — препятствия, --mobs — обход агра (запас, м; без числа — из\n"
        + "            настроек); квадрата нет в складе — напрямик и строитель Notes.exe --navmesh отдельным процессом; ход — строками\n"
        + "            (время, где, команда, пересчёты, застревания), в конце итог и картинка; --limit — предел, с (120); --teleport — сначала\n"
        + "            телепорт через мастера, если он заметно быстрее (к мастеру — тем же водителем); --fly — лететь (перс в воздухе —\n"
        + "            всегда): взлёт, путь в воздухе, у цели зависнуть, --land — сесть; --cruise H — высота перелёта; --mob X Y R\n"
        + "            [земля|воздух] — ненастоящий агрессивный моб (с --mobs: проверка обхода агра без настоящих мобов); Ctrl+C — стоп";

    // Картинка — место вокруг пути с запасом, м
    private const float PictureMargin = 30;

    public static int Run(ServerProfile profile, string[] args, NavBuildJob job, string? gameDir, IReadOnlyList<string> words)
    {
        var clients = NativeWindows.FindClientProcesses();
        float? margin = null;
        var teleport = false;
        var fly = false;
        var landAtEnd = false;
        float? cruise = null;
        var fakeMobs = new List<(float X, float Y, float R, bool OnGround)>();
        var limit = 120f;
        string? file = null;
        var numbers = new List<float?>();
        for (var i = 0; i < words.Count; i++)
        {
            var word = words[i];
            if (word == "--mobs")
            {
                margin = new WalkSettings().AggroMargin;
                // Число после --mobs — запас, если координаты уже есть (они первыми)
                if (numbers.Count >= 3 && i + 1 < words.Count && Number(words[i + 1]) is { } m && !IsPid(words[i + 1]))
                    (margin, i) = (m, i + 1);
            }
            else if (word == "--mob" && i + 3 < words.Count && Number(words[i + 1]) is { } mx && Number(words[i + 2]) is { } my
                     && Number(words[i + 3]) is { } mr)
            {
                i += 3;
                var onGround = !(i + 1 < words.Count && words[i + 1] == "воздух");
                if (i + 1 < words.Count && words[i + 1] is "земля" or "воздух")
                    i++;
                fakeMobs.Add((mx, my, mr, onGround));
            }
            else if (word == "--fly")
                fly = true;
            else if (word == "--land")
                landAtEnd = true;
            else if (word == "--cruise" && i + 1 < words.Count && Number(words[i + 1]) is { } height)
                (cruise, i) = (height, i + 1);
            else if (word == "--teleport")
                teleport = true;
            else if (word == "--limit" && i + 1 < words.Count && Number(words[i + 1]) is { } seconds)
                (limit, i) = (seconds, i + 1);
            else if (word.EndsWith(".html", StringComparison.OrdinalIgnoreCase))
                file = word;
            else if (!IsPid(word))
                numbers.Add(Number(word));
        }
        if (numbers.Count != 3 || numbers.Any(n => n is null))
        {
            Console.WriteLine(Usage);
            return 1;
        }
        var goal = new Position(numbers[0]!.Value, numbers[2]!.Value, numbers[1]!.Value);

        using var game = Program.OpenClient(args, GameProcessRights.Execute);
        gameDir ??= Path.GetDirectoryName(game.MainModulePath)!;
        var data = profile.Data;
        var roots = GameRoots.Find(game, game.MainModuleBase, data);
        var reader = new WorldReader(game, roots, data, _ => null);
        var start = reader.Read();
        // В воздухе — только лётом
        fly |= start.Host.Flying == true;
        if (MapFiles.Open(gameDir, job.Map, data.GameFiles.Pck, out var problem) is not { } files)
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

        var clock = Stopwatch.StartNew();
        var gate = new object();
        void Print(string line)
        {
            lock (gate)
                Console.WriteLine($"{clock.Elapsed.TotalSeconds,6:0.0} {line}");
        }

        var store = new NavStore(job.StoreRoot ?? NavStore.DefaultRoot);
        var land = new Land(files, store.BodiesFor(profile.Id, files));
        goal = NavPathCommand.WithFloor(land, goal);
        var from = start.Host.Position;
        Print($"Перс {Fmt(from)}, цель {Fmt(goal)}, по прямой {from.HorizontalDistanceTo(goal):0} м; склад {store.Root}"
              + (margin is { } mm ? $"; обход агра, запас {mm:0.#} м" : ""));
        using var nav = NavMap.Open(store, profile.Id, files, job.Settings, land, log: Print);
        var exe = NavCommand.FindNotesExe();
        if (exe is null)
            Print("⚠ Notes.exe не найден — квадраты без сетки строить некому");
        var builds = exe is null ? null : new NavBuildService(exe, job with { GameDirectory = gameDir }, Print);

        // Снимок мира — каждый шаг водителя (перс), NPC и мобы — из него же
        WorldState world = start;
        DriveHost? Host()
        {
            world = reader.Read();
            return new DriveHost(world.Host.Position, world.Host.InWater, world.Host.RunSpeed, world.Host.SwimSpeed, world.Host.Flying,
                world.HasFlyer, world.Host.FlySpeed);
        }
        DriveWorld? Around() => new(
            world.Npcs.Where(n => n is { Kind: NpcKind.Npc, IsDead: false })
                .Select(n => new NavNpc(n.Wid, n.Position, n.Body?.Radius ?? 0, n.Body?.Height ?? 0)).ToList(),
            world.Mobs.Where(m => m is { IsDead: false, Aggressive: true, AggroRadius: > 0 })
                .Select(m => new NavMob(m.Wid, m.Position, m.AggroRadius, m.Habitat is null || m.Lives(Habitat.Ground) && !m.Lives(Habitat.Air)))
                .Concat(fakeMobs.Select((f, i) => new NavMob(-1 - i, new Position(f.X, files.GroundAt(f.X, f.Y) ?? 0, f.Y), f.R, f.OnGround)))
                .ToList());

        // Воздушные карты квадратов — на лету (0,2–1 с), тела — из склада
        var grid = new NavGrid(files.Width, files.Height, job.Settings);
        var stored = store.BodiesFor(profile.Id, files);
        var air = new AirNav(grid, quad =>
        {
            var (minX, minY, maxX, maxY) = files.QuadBounds(quad);
            var built = Stopwatch.StartNew();
            var map = Notes.Core.Travel.AirMap.Build(minX, minY, files.GroundAt, stored(quad) ?? files.BodiesIn(minX, minY, maxX, maxY));
            Print($"Воздушная карта квадрата {quad}: {built.ElapsedMilliseconds} мс");
            return map;
        }, files.GroundAt, (x, h, y) => land.Blocked(x, y, h));
        using var driver = new Driver(nav, land, new CallerControl(calls.Caller, Print), Host, Around,
            builds is null ? null : (quad, at) => builds.Request(quad, at.X, at.Y), air);
        driver.Log += Print;
        driver.Stepped += (host, step) =>
        {
            if (step.Command is { } c)
                Print($"{Fmt(host.At)} → {Move(c)}");
        };

        using var cancel = new CancellationTokenSource();
        ConsoleCancelEventHandler stop = (_, e) =>
        {
            e.Cancel = true;
            cancel.Cancel();
        };
        Console.CancelKeyPress += stop;
        try
        {
            var options = new DriveOptions
            {
                What = "точке Probe", AvoidAggro = margin is not null, AggroMargin = margin ?? 0,
                Air = fly ? new AirCosts { Cruise = cruise } : null, Land = landAtEnd,
            };
            // Предел — от начала похода: чтение тел квадрата из файлов игры бывает десятки секунд
            var begun = clock.Elapsed;
            var run = Task.Run(() =>
            {
                if (teleport)
                    Print(Teleport(driver, options, reader, calls.Caller, gameDir, data, goal, TimeSpan.FromSeconds(limit), Print, cancel.Token));
                return driver.Run(goal, options, TimeSpan.FromSeconds(limit) - (clock.Elapsed - begun), cancel.Token);
            });
            // Раз в 0,1 с — где и сколько осталось (раз в секунду) и ближе всего к шару агра за поход: «в шар не заходил» — запас > 0
            (float Gap, string Who)? closest = null;
            for (var tick = 1; !run.Wait(100); tick++)
            {
                var at = world.Host.Position;
                foreach (var m in Around()!.Mobs)
                    if (at.HorizontalDistanceTo(m.At) - m.AggroRadius is var gap && gap < (closest?.Gap ?? float.MaxValue))
                        closest = (gap, m.Id < 0 ? "ненастоящий" : $"0x{m.Id:X8}");
                if (tick % 10 != 0)
                    continue;
                var s = driver.State;
                Print($"{Fmt(at)} {Status(s.Status)}, точка {s.Next}/{s.Points.Count}, до цели {at.HorizontalDistanceTo(goal):0.0} м"
                      + (s.Stuck > 0 ? $", застреваний {s.Stuck}" : ""));
            }
            var state = run.Result;
            var end = world.Host.Position;
            Print($"{(state.Status == DriveStatus.Arrived ? "✅" : "❌")} {Status(state.Status)}{(state.Reason.Length > 0 ? ": " + state.Reason : "")}; "
                  + $"перс {Fmt(end)}, до цели {end.HorizontalDistanceTo(goal):0.0} м (по высоте {end.Height - goal.Height:+0.0;-0.0}), "
                  + $"застреваний {state.Stuck}, {clock.Elapsed.TotalSeconds:0} с"
                  + (closest is { } c ? $"; ближе всего к шару агра {c.Gap:+0.0;-0.0} м ({c.Who})" : ""));

            if (file is not null)
            {
                var all = state.Points.Select(p => p.At).Concat([from, goal, end]).ToList();
                float minX = all.Min(p => p.X) - PictureMargin, maxX = all.Max(p => p.X) + PictureMargin;
                float minY = all.Min(p => p.Y) - PictureMargin, maxY = all.Max(p => p.Y) + PictureMargin;
                var (polygons, obstacles) = nav.Picture(minX, minY, maxX, maxY).Result;
                var route = new NavRoute(NavRouteStatus.Found, "", state.Points);
                File.WriteAllText(file, NavScene.Page(files, minX, minY, maxX, maxY, polygons, obstacles, route, end, goal,
                    $"{Status(state.Status)} {state.Reason} · последний путь, перс в конце"), new UTF8Encoding(false));
                Print($"Картинка: {Path.GetFullPath(file)}");
            }
            return state.Status == DriveStatus.Arrived ? 0 : 3;
        }
        finally
        {
            Console.CancelKeyPress -= stop;
        }

        bool IsPid(string word) => int.TryParse(word, out var pid) && clients.Contains(pid);
    }

    // Команды водителя — вызовами игры: бег напрямик, «плыть» — полёт в точку (нет FlyTo на сервере — бег), «стоять» — бег в своё место
    private sealed class CallerControl(GameCaller caller, Action<string> log) : IDriveControl
    {
        public void RunTo(Position point) => Report(caller.MoveTo(point, MoveWay.Straight));

        public void SwimTo(Position point) => Report(caller.FlyTo(point) is { Ok: true } done ? done : caller.MoveTo(point, MoveWay.Straight));

        public void Stand(Position at) => Report(caller.MoveTo(at, MoveWay.Straight));

        public void FlyTo(Position point) => Report(caller.FlyTo(point));

        public void ToggleFly() => Report(caller.ToggleFly());

        private void Report(CallResult result)
        {
            if (!result.Ok)
                log($"⚠ команда не ушла: {result.Details}");
        }
    }

    private static string Move(DriveCommand c) => c.Move switch
    {
        DriveMove.Run => $"бежать {Fmt(c.To)}",
        DriveMove.Swim => $"плыть {Fmt(c.To)}",
        DriveMove.Fly => $"лететь {Fmt(c.To)}",
        DriveMove.TakeOff => "взлететь",
        DriveMove.Land => "сесть",
        _ => "стоять",
    };

    // Телепорт по дороге (TeleportWalk): к мастеру — этим же водителем; не вышло — строка почему, дальше пешком
    private static string Teleport(Driver driver, DriveOptions options, WorldReader reader, GameCaller caller, string gameDir, ProfileData data,
        Position goal, TimeSpan limit, Action<string> print, CancellationToken cancel)
    {
        var guide = GuidePoints.LoadFromGameDirectory(gameDir, data.GameFiles, out var problem, out _);
        if (problem is not null)
            print($"Места NPC: {problem}");
        var log = new Logger { MinLevel = LogLevel.Debug }.AddSink(new ActCommands.ConsoleSink()).For("телепорт");
        var runner = new ActionRunner(new GameControl(caller), log);
        GoResult Walk(Position to, TimeSpan left, CancellationToken c)
        {
            var s = driver.Run(to, options with { What = "мастеру телепортации" }, left, c);
            return new GoResult(s.Status == DriveStatus.Arrived, s.Reason.Length > 0 ? s.Reason : Status(s.Status), reader.Read().Host.Position, 0);
        }
        var walk = new TeleportWalk(Walk, reader, reader.Read, caller, guide, a => GoCommand.Act(runner, reader.Read, a), print,
            text => print($"⚠ {text}"), new HashSet<int>());
        return walk.Run(goal, limit, cancel);
    }

    private static string Status(DriveStatus status) => status switch
    {
        DriveStatus.Walking => "иду по пути",
        DriveStatus.Direct => "иду напрямик",
        DriveStatus.Waiting => "жду сетку",
        DriveStatus.Link => "переход",
        DriveStatus.Arrived => "дошёл",
        DriveStatus.Failed => "не дойти",
        _ => "остановлен",
    };

    private static float? Number(string s)
        => float.TryParse(s.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var f) ? f : null;

    private static string Fmt(Position p) => $"({p.X:0.0}; {p.Y:0.0}; h {p.Height:0.00})";
}
