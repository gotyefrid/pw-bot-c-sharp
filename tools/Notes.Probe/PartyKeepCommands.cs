using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using Notes.Core.Actions;
using Notes.Core.Brain.Group;
using Notes.Core.Clients;
using Notes.Core.Logging;
using Notes.Core.Memory;
using Notes.Core.Profiles;
using Notes.Core.Session;
using Notes.Core.World;

namespace Notes.Probe;

/// <summary>
/// Опыт: сторож пати (<see cref="PartyKeeper"/>) без бота и заданий — на двух-трёх клиентах сразу, один процесс. Каждые 250 мс читает
/// мир каждого клиента, решает за него и шлёт команду пати. ШЛЁТ КОМАНДЫ В ИГРУ — запускает тот, кто отвечает за этих персонажей.
/// partykeep PID PID [PID] [--seconds N]
/// </summary>
internal static class PartyKeepCommands
{
    private sealed class Tab(GameProcess game, WorldReader reader, GameCalls calls, ActionRunner runner)
    {
        public GameProcess Game { get; } = game;
        public WorldReader Reader { get; } = reader;
        public GameCalls Calls { get; } = calls;
        public ActionRunner Runner { get; } = runner;
        public KeeperMemory Memory { get; } = new();
        public ActionOwner Owner { get; } = new("partykeep");
        public WorldState? World { get; set; }
        public string Last { get; set; } = "";
    }

    public static int Run(ServerProfile profile, string[] args)
    {
        var clients = NativeWindows.FindClientProcesses();
        var pids = args.Select(a => int.TryParse(a, out var n) ? n : -1).Where(clients.Contains).Distinct().ToList();
        var seconds = Arg(args, "--seconds", 60);
        var group = "1"; // группа пробы — одна, её номер
        if (pids.Count < 2)
        {
            Console.WriteLine("❌ нужно: partykeep PID PID [PID] [--seconds N] — PID запущенных клиентов");
            return 2;
        }

        var tabs = new List<Tab>();
        try
        {
            foreach (var pid in pids)
            {
                var game = GameProcess.Open(pid, GameProcessRights.Execute);
                var roots = GameRoots.Find(game, game.MainModuleBase, profile.Data);
                var calls = GameCalls.Open(game, roots, profile.Data, CallTransport.Window, out var problem);
                if (calls is null)
                {
                    Console.WriteLine($"❌ PID {pid}: вызовы не подключились: {problem}");
                    return 3;
                }

                var log = new Logger { MinLevel = LogLevel.Info }.AddSink(new ActCommands.ConsoleSink()).For("keep");
                var reader = new WorldReader(game, roots, profile.Data);
                reader.Requests.PartyInvites = true;
                tabs.Add(new Tab(game, reader, calls, new ActionRunner(new GameControl(calls.Caller), log)));
            }

            var board = new GroupBoard();
            foreach (var tab in tabs)
                tab.World = tab.Reader.Read();
            board.SetGroups([new Notes.Core.Settings.GroupInfo { Id = 1, Server = profile.Data.Id, Members = tabs.Select(t => t.World!.Host.Name).ToList() }]);
            foreach (var tab in tabs)
                board.Report(tab.World!.Host.Name, true);
            Console.WriteLine($"Группа {group}: {string.Join(", ", tabs.Select(t => $"{t.World!.Host.Name} (PID {t.Game.Pid})"))}; {seconds} с");

            var watch = System.Diagnostics.Stopwatch.StartNew();
            while (watch.Elapsed.TotalSeconds < seconds)
            {
                foreach (var tab in tabs)
                    tab.World = tab.Reader.Read();
                foreach (var tab in tabs)
                {
                    var me = tab.World!;
                    tab.Runner.Update(me);
                    var mates = tabs.Select(t => new KeeperMate(t.World!.Host.Name, true, t.World)).ToList();
                    PartyKeeper.Settle(me, mates, board);
                    var decision = PartyKeeper.Decide(me, group, mates, board, tab.Memory, me.Time, tab.Runner.IsPending(ActionSlot.Party));
                    var line = $"{me.Host.Name}: {decision.Status}{(decision.Warning is null ? "" : " ⚠ " + decision.Warning)}";
                    if (line != tab.Last)
                    {
                        Console.WriteLine($"{watch.Elapsed.TotalSeconds,5:0.0} с  {line}");
                        tab.Last = line;
                    }

                    if (tab.Memory is { } m && me.Party.InParty)
                        m.LootSent = false;
                    if (decision.Action is not { } action)
                        continue;
                    var submit = tab.Runner.Submit(tab.Owner, action, me);
                    Console.WriteLine($"{watch.Elapsed.TotalSeconds,5:0.0} с  {me.Host.Name}: → {decision.Log} ({(submit.Sent ? "отправлено" : "не отправлено: " + submit.Outcome?.Details)})");
                    if (submit.Sent)
                        PartyKeeper.Sent(decision, me.Host.Name, board, tab.Memory, me.Time);
                }

                Thread.Sleep(250);
            }

            Console.WriteLine("Итог: " + string.Join("; ", tabs.Select(t => $"{t.World!.Host.Name}: {(t.World.Party.InParty ? $"в пати {t.World.Party.Members.Count} чел., лидер 0x{t.World.Party.LeaderWid:X}" : "вне пати")}")));
            return 0;
        }
        finally
        {
            foreach (var tab in tabs)
            {
                tab.Calls.Dispose();
                tab.Game.Dispose();
            }
        }
    }

    private static int Arg(string[] args, string name, int fallback)
    {
        var at = Array.IndexOf(args, name);
        return at >= 0 && at + 1 < args.Length && int.TryParse(args[at + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : fallback;
    }
}
