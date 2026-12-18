using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Notes.Core.Brain;
using Notes.Core.Brain.Team;
using Notes.Core.Clients;
using Notes.Core.GameFiles;
using Notes.Core.Memory;
using Notes.Core.Profiles;
using Notes.Core.Session;
using Notes.Core.Settings;
using Notes.Core.World;

namespace Notes.Probe;

/// <summary>
/// Прикидка общего шага группы без бота (часть 3а): на двух-трёх клиентах читает журнал и «Доступные», проверку игры «можно взять»
/// (её коды), строит план каждого по правилам по умолчанию (без «не брать» персонажа, отложенного и отказов бота) и печатает факты
/// участников, очередь общих шагов с ролями и что группа не берёт. Команд в игру не шлёт — только проверку «можно взять», как окно.
/// teamplan PID PID [PID]
/// </summary>
internal static class TeamPlanCommands
{
    public static int Run(ServerProfile profile, string[] args)
    {
        var clients = NativeWindows.FindClientProcesses();
        var pids = args.Select(a => int.TryParse(a, out var n) ? n : -1).Where(clients.Contains).Distinct().ToList();
        if (pids.Count < 2)
        {
            Console.WriteLine("❌ нужно: teamplan PID PID [PID] — PID запущенных клиентов (порядок — порядок группы)");
            return 2;
        }

        var settings = new BotSettings().Quests;
        var facts = new List<QuestFacts>();
        foreach (var pid in pids)
        {
            using var game = GameProcess.Open(pid, GameProcessRights.Execute);
            var roots = GameRoots.Find(game, game.MainModuleBase, profile.Data);
            using var calls = GameCalls.Open(game, roots, profile.Data, CallTransport.Window, out var problem);
            if (calls is null)
            {
                Console.WriteLine($"❌ PID {pid}: вызовы не подключились: {problem}");
                return 3;
            }

            var reader = new WorldReader(game, roots, profile.Data);
            reader.Requests.Quests = true;
            var world = reader.Read();
            if (world.Quests is not { } taken)
            {
                Console.WriteLine($"❌ PID {pid}: журнал заданий не прочитан");
                return 4;
            }

            var points = GuidePoints.LoadFromGameDirectory(Path.GetDirectoryName(game.MainModulePath)!, profile.Data.GameFiles, out _, out _);
            var refused = new List<(QuestInfo Quest, uint Code)>();
            var offers = QuestOffers.Takeable(world, calls.Caller.QuestChecks, settings, out var check, refused) ?? [];
            if (check is not null)
                Console.WriteLine($"⚠ {world.Host.Name}: проверка «можно взять» не вышла ({check}) — по списку игры");
            var plan = QuestRules.Plan(world, taken, offers.Where(q => q.GiverNpc != 0), reader.ReadQuestCard,
                (card, at) => QuestPlaces.Of(card, points, MineSources.Empty, at), settings, null);
            var firsts = plan.Steps.GroupBy(s => s.Quest.Id).Select(g => g.First());
            QuestInfo? Parent(int id) => taken.FirstOrDefault(q => q.Id == id);
            // shortcut: готовность шага без бота не проверяем (NPC, цель) — все шаги «готовы»
            var mine = QuestFacts.Of(world, firsts, _ => true, refused.GroupBy(r => r.Quest.Id).ToDictionary(g => g.Key, g => g.First().Code), [],
                q => QuestRules.Urgent(q, settings, null, Parent), reader.ReadQuestCard, null);
            facts.Add(mine);

            Console.WriteLine($"{mine.Nick} (PID {pid}), ур. {mine.Level}: в журнале {taken.Count}, шагов {mine.Steps.Count}");
            foreach (var s in mine.Steps.Take(8))
                Console.WriteLine($"    {s.What}{(s.Root != s.Quest ? $" (верхнее {s.Root}, подзадание {s.Part})" : "")}{(s.Timed ? ", идёт время" : "")}");
            foreach (var code in mine.Refused.GroupBy(r => r.Value).Where(g => g.Key is 6 or 7 or 8 or 15).OrderBy(g => g.Key))
                Console.WriteLine($"    код {code.Key} ({QuestRefusals.Text(code.Key)}): {code.Count()} зад.");
        }

        var choice = TeamPlanner.Choose(facts);
        Console.WriteLine(choice.Step is { } step ? $"Общий шаг был бы: {step.Text}" : "Общих шагов нет");
        Console.WriteLine("Очередь:");
        foreach (var c in choice.Queue.Take(15))
            Console.WriteLine($"  [{c.Row}] {c.Text}");
        foreach (var no in choice.NotTaken)
            Console.WriteLine($"  не берём: {no}");
        return 0;
    }
}
