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
        + "            [земля|воздух] — ненастоящий агрессивный моб (с --mobs: проверка обхода агра без настоящих мобов); --reach R — подойти на\n"
        + "            дальность R м по прямой с высотой (к NPC, ресурсу); --settle — у цели встать и ждать покоя; --dive — кончить в воде на\n"
        + "            высоте цели; --gather — дошёл: сразу копать ресурс у цели (как бот после похода); --jumps — с прыжками (без него\n"
        + "            не прыгает), --no-descents — без спусков с края; Ctrl+C — стоп";

    // Картинка — место вокруг пути с запасом, м
    private const float PictureMargin = 30;

    public static int Run(ServerProfile profile, string[] args, NavBuildJob job, string? gameDir, IReadOnlyList<string> words)
    {
        var clients = NativeWindows.FindClientProcesses();
        float? margin = null;
        var teleport = false;
        var fly = false;
        var landAtEnd = false;
        float? reach = null;
        var settle = false;
        var dive = false;
        var gather = false;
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
            else if (word == "--reach" && i + 1 < words.Count && Number(words[i + 1]) is { } r)
                (reach, i) = (r, i + 1);
            else if (word == "--settle")
                settle = true;
            else if (word == "--dive")
                dive = true;
            else if (word == "--gather")
                gather = true;
            else if (word == "--land")
                landAtEnd = true;
            else if (word == "--cruise" && i + 1 < words.Count && Number(words[i + 1]) is { } height)
                (cruise, i) = (height, i + 1);
            else if (word == "--teleport")
                teleport = true;
            else if (word is "--jumps" or "--no-descents")
                continue; // цены пути — NavPathCommand.Costs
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

        var exe = NavCommand.FindNotesExe();
        if (exe is null)
            Print("⚠ Notes.exe не найден — квадраты без сетки строить некому");
        Print($"Карта: {start.Map?.ToString() ?? start.MapFolder}");
        using var travel = TravelKit.Open(job with { GameDirectory = gameDir, Map = start.MapFolder }, data.GameFiles.Pck, exe, Print);
        if (travel is not { Files: { } files, Nav: { } nav })
        {
            Console.WriteLine($"❌ {travel.Problem}");
            return 2;
        }
        var land = travel.Land;
        goal = NavPathCommand.WithFloor(land, goal);
        var from = start.Host.Position;
        Print($"Перс {Fmt(from)}, цель {Fmt(goal)}, по прямой {from.HorizontalDistanceTo(goal):0} м; склад {travel.Store.Root}"
              + (margin is { } mm ? $"; обход агра, запас {mm:0.#} м" : ""));

        // Снимок мира — каждый шаг водителя (перс), NPC и мобы — из него же
        WorldState world = start;
        DriveHost? Host()
        {
            world = reader.Read();
            return new DriveHost(world.Host.Position, world.Host.InWater, world.Host.RunSpeed, world.Host.SwimSpeed, world.Host.Flying,
                world.HasFlyer, world.Host.FlySpeed, world.Host.Jumps, world.Host.JumpSpeed);
        }
        DriveWorld? Around() => new(
            world.Npcs.Where(n => n is { Kind: NpcKind.Npc, IsDead: false })
                .Select(n => new NavNpc(n.Wid, n.Position, n.Body?.Radius ?? 0, n.Body?.Height ?? 0)).ToList(),
            world.Mobs.Where(m => m is { IsDead: false, Aggressive: true, AggroRadius: > 0 })
                .Select(m => new NavMob(m.Wid, m.Position, m.AggroRadius, m.Habitat is null || m.Lives(Habitat.Ground) && !m.Lives(Habitat.Air)))
                .Concat(fakeMobs.Select((f, i) => new NavMob(-1 - i, new Position(f.X, files.GroundAt(f.X, f.Y) ?? 0, f.Y), f.R, f.OnGround)))
                .ToList());

        using var driver = travel.Open(new CallerDriveControl(calls.Caller, text => Print($"⚠ {text}")), Host, Around);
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
                Air = fly ? new AirCosts { Cruise = cruise } : null, Land = landAtEnd, Reach = reach, Settle = settle, Dive = dive,
                Costs = NavPathCommand.Costs(words),
            };
            // Предел — от начала похода: чтение тел квадрата из файлов игры бывает десятки секунд
            var begun = clock.Elapsed;
            var run = Task.Run(() =>
            {
                if (teleport)
                    Print(Teleport(driver, options, reader, calls.Caller, gameDir, data, goal, TimeSpan.FromSeconds(limit), Print, cancel.Token));
                return driver.Run(goal, options, TimeSpan.FromSeconds(limit) - (clock.Elapsed - begun), cancel.Token);
            });
            // Раз в 0,1 с — где и сколько осталось (раз в секунду) и ближе всего к шару агра (3D) за поход: «в шар не заходил» — запас > 0
            (float Gap, string Who)? closest = null;
            for (var tick = 1; !run.Wait(100); tick++)
            {
                var at = world.Host.Position;
                foreach (var m in Around()!.Mobs)
                    if (at.DistanceTo(m.At) - m.AggroRadius is var gap && gap < (closest?.Gap ?? float.MaxValue))
                        closest = (gap, m.Id < 0 ? "ненастоящий" : $"0x{m.Id:X8}");
                if (tick % 10 != 0)
                    continue;
                var s = driver.State;
                Print($"{Fmt(at)} {Status(s.Status)}, точка {s.Next}/{s.Points.Count}, до цели {at.HorizontalDistanceTo(goal):0.0} м"
                      + (s.Stuck > 0 ? $", застреваний {s.Stuck}" : ""));
            }
            var state = run.Result;
            // Копать сразу, как бот после похода: ресурс у цели — ближайший к ней
            if (gather && state.Status == DriveStatus.Arrived)
            {
                var near = reader.Read().GroundItems.Where(i => i.Kind == GroundItemKind.Resource).OrderBy(i => i.Position.DistanceTo(goal))
                    .FirstOrDefault();
                var runner = new ActionRunner(new GameControl(calls.Caller), new Logger().For("копание"));
                Print(near is null ? "❌ у цели нет ресурса" : $"Копаю {near.Name}: {Act(runner, reader.Read, new GatherAction(near)).Text}");
            }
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

    private static string Move(DriveCommand c) => c.Move switch
    {
        DriveMove.Run => $"бежать {Fmt(c.To)}",
        DriveMove.Swim => $"плыть {Fmt(c.To)}",
        DriveMove.Fly => $"лететь {Fmt(c.To)}",
        DriveMove.TakeOff => "взлететь",
        DriveMove.Land => "сесть",
        DriveMove.Jump => "прыжок",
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
            return new GoResult(s.Status == DriveStatus.Arrived, s.Reason.Length > 0 ? s.Reason : Status(s.Status), reader.Read().Host.Position);
        }
        var walk = new TeleportWalk(Walk, reader, reader.Read, guide, a => Act(runner, reader.Read, a), print,
            text => print($"⚠ {text}"), new HashSet<int>());
        return walk.Run(goal, limit, cancel);
    }

    // Действие одной командой с проверкой итога (для «привет» и телепорта у мастера)
    private static AgentResult Act(ActionRunner runner, Func<WorldState> read, GameAction action)
    {
        var submit = runner.Submit(new ActionOwner("probe"), action, read());
        if (!submit.Sent)
            return new AgentResult(false, $"не отправлено: {submit.Outcome?.Details ?? submit.Busy}");
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < action.Timeout + TimeSpan.FromSeconds(1))
        {
            Thread.Sleep(200);
            if (runner.Update(read()).FirstOrDefault() is { } outcome)
                return new AgentResult(outcome.Status == ActionStatus.Confirmed, outcome.ToString());
        }
        return new AgentResult(false, $"{action.Name}: нет ответа");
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
