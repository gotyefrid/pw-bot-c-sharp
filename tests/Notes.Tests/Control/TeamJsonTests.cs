using System;
using System.Linq;
using Newtonsoft.Json.Linq;
using Notes.Core.Brain;
using Notes.Core.Brain.Group;
using Notes.Core.Brain.Team;
using Notes.Core.Control;
using Notes.Core.World;
using Xunit;
using static Notes.Tests.Brain.Team.TeamPlannerTests;

namespace Notes.Tests.Control;

/// <summary>Блок заданий группы для страницы и канала: состояние и фаза шага, роли с расстоянием, очередь, выпавшие, остановка, таблица.</summary>
public class TeamJsonTests
{
    private const QuestStepKind Take = QuestStepKind.Take, Do = QuestStepKind.Do;
    private static readonly Position Spot = new(100, 0, 100);

    private static GroupViewModel View(params string[] nicks)
        => new(1, "s", 10, true, GroupTone.Ok, "", nicks.Select((n, i) => new GroupMemberView(n, i == 0, GroupTone.Ok, "", true, true, true)).ToList(),
            null, null, false);

    private static TeamStep Kill(int quest) => S(Do, quest) with { At = Spot, Targets = [7] };

    // «Только общие»: не общее — своим списком (кому нужно, у кого нет), не в «не берёт»; в таблице — метка
    [Fact]
    public void Uncommon_OwnListAndMarkInTable()
    {
        var board = new TeamBoard();
        board.Publish(M("Альфа", [S(Take, 1), S(Take, 2)]));
        board.Publish(M("Бета", [S(Take, 1)], refused: [(2, 6)]));

        var block = TeamJson.Build(View("Альфа", "Бета"), board, T0, scope: TeamScope.Common);

        Assert.Equal([1], block["queue"]!.Select(q => (int)q["quest"]!));
        Assert.Empty((JArray)block["notTaken"]!);
        var uncommon = block["uncommon"]!.Single();
        Assert.Equal((2, "2", 2), ((int)uncommon["quest"]!, (string)uncommon["name"]!, (int)uncommon["of"]!));
        Assert.Equal(["Альфа"], uncommon["need"]!.Select(n => (string)n!));
        Assert.Equal(["Бета — уже сдано, повторить нельзя"], uncommon["lack"]!.Select(n => (string)n!));
        Assert.Equal(1, (int)block["uncommonCount"]!);
        Assert.Equal([false, true], block["quests"]!.OrderBy(q => (int)q["quest"]!).Select(q => (bool)q["uncommon"]!));
        Assert.Empty((JArray)TeamJson.Build(View("Альфа", "Бета"), board, T0)["uncommon"]!);
    }

    // Задание, которое группа начала и доводит, страница не зовёт «не общим» — считает, как бот (TeamBoard.Started)
    [Fact]
    public void Uncommon_StartedByGroupIsNotListed()
    {
        var board = new TeamBoard();
        board.Step("1", [M("Альфа", [S(Take, 1)]), M("Бета", [S(Take, 1)])], 15, T0, scope: TeamScope.Common);
        QuestFacts[] after = [M("Альфа", [Kill(1)], journal: [1]), M("Бета", refused: [(1, 4)])];
        board.Step("1", after, 15, T0.AddSeconds(1), scope: TeamScope.Common);
        board.Publish(after[0]);
        board.Publish(after[1]);

        var block = TeamJson.Build(View("Альфа", "Бета"), board, T0.AddSeconds(1), scope: TeamScope.Common);

        Assert.Empty((JArray)block["uncommon"]!);
        Assert.Equal([1], block["queue"]!.Select(q => (int)q["quest"]!));
        Assert.Equal([1], board.Started("1"));
    }

    [Fact]
    public void Gather_StepWithRolesDistanceAndCurrentInQueue()
    {
        var board = new TeamBoard();
        QuestFacts[] members = [M("Альфа", [Kill(1)], journal: [1], pos: Spot), M("Бета", [Kill(1)], journal: [1], pos: new Position(130, 0, 140))];
        board.Publish(members[0]);
        board.Publish(members[1]);
        board.Step("1", members, 15, T0);

        var block = TeamJson.Build(View("Альфа", "Бета", "Гамма"), board, T0);

        Assert.Equal("gather", (string)block["state"]!);
        Assert.Equal("сбор 1 из 2", (string)block["phase"]!);
        Assert.Equal("выполнить «1»", (string)block["step"]!["what"]!);
        Assert.Equal("1", (string)block["step"]!["name"]!);
        var roles = (JArray)block["step"]!["roles"]!;
        Assert.Equal(["need", "need", "off"], roles.Select(r => (string)r["kind"]!));
        Assert.Equal([0d, 50d], roles.Take(2).Select(r => (double)r["distance"]!));
        Assert.True((bool)block["queue"]![0]!["current"]!);
        Assert.Equal(["Альфа", "Бета"], block["queue"]![0]!["need"]!.Select(n => (string)n!));
        Assert.Equal([true, true, false], block["members"]!.Select(m => (bool)m["inQuests"]!));
    }

    // Агенту — первые BriefQueue шагов очереди, странице — PageQueue; и сколько всего
    [Fact]
    public void Brief_QueueCutAndCounted()
    {
        var board = new TeamBoard();
        var steps = Enumerable.Range(1, TeamJson.PageQueue + 2).Select(q => S(Take, q)).ToArray();
        board.Publish(M("Альфа", steps));
        board.Publish(M("Бета", steps));

        var brief = TeamJson.Build(View("Альфа", "Бета"), board, T0, full: false);
        var full = TeamJson.Build(View("Альфа", "Бета"), board, T0);

        Assert.Equal(TeamJson.PageQueue + 2, (int)brief["queueCount"]!);
        Assert.Equal(TeamJson.BriefQueue, ((JArray)brief["queue"]!).Count);
        Assert.Equal(TeamJson.PageQueue + 2, (int)full["queueCount"]!);
        Assert.Equal(TeamJson.PageQueue, ((JArray)full["queue"]!).Count);
        Assert.Equal(0, (int)full["catchUp"]!);
    }

    // Общее, нужное одному (остальные помогают), — «только Ник», нужное нескольким — «вместе»
    [Fact]
    public void Queue_CommonForOne_IsOnlyHim()
    {
        var board = new TeamBoard();
        board.Publish(M("Альфа", [S(Take, 1), S(Take, 2)]));
        board.Publish(M("Бета", [S(Take, 2)]));

        var queue = (JArray)TeamJson.Build(View("Альфа", "Бета"), board, T0)["queue"]!;

        Assert.Equal(["вместе", "только Альфа"], queue.OrderBy(q => (int)q["quest"]!).Reverse().Select(q => (string)q["row"]!));
        Assert.Equal(["ok", ""], queue.OrderBy(q => (int)q["quest"]!).Reverse().Select(q => (string)q["tone"]!));
    }

    [Fact]
    public void Hold_ShowsLostAndWhen()
    {
        var board = new TeamBoard();
        QuestFacts[] members = [M("Альфа", [S(Take, 1)]), M("Бета", [S(Take, 1)])];
        board.Publish(members[0]);
        board.Publish(members[1]);
        // Первые секунды запуска Гамма «входит в задания», потом — выпала (ждём от первого «нет»)
        for (var s = 0; s <= TeamBoard.StartGrace.TotalSeconds; s += 5)
            board.Step("1", members, 15, T0.AddSeconds(s), [new TeamAbsent("Гамма", "нет на связи")], TimeSpan.FromMinutes(10));

        var block = TeamJson.Build(View("Альфа", "Бета", "Гамма"), board, T0);

        Assert.Equal("hold", (string)block["state"]!);
        Assert.StartsWith("ждём выпавших до ", (string)block["phase"]!);
        var lost = block["lost"]!.Single();
        Assert.Equal(("Гамма", "нет на связи", true), ((string)lost["nick"]!, (string)lost["why"]!, (bool)lost["waited"]!));
        Assert.Equal(T0.AddMinutes(10).ToLocalTime().ToString("HH:mm"), (string)lost["until"]!);
    }

    [Fact]
    public void Stopped_ShowsReason_WhenBotsStood()
    {
        var board = new TeamBoard();
        QuestFacts[] Members() => [M("Альфа", [S(Take, 2)]), M("Бета", refused: [(2, 7)])];
        for (var at = T0; at <= T0 + TeamBoard.StuckWait; at = at.AddSeconds(1))
            board.Step("1", Members(), 15, at);

        var block = TeamJson.Build(View("Альфа", "Бета"), board, T0 + TeamBoard.StuckWait + TimeSpan.FromSeconds(10));

        Assert.Equal("stopped", (string)block["state"]!);
        Assert.Contains("группа остановлена: подходящих заданий для группы нет", (string)block["phase"]!);
    }

    [Fact]
    public void Quests_CellPerMember_WhatEachLacks()
    {
        var board = new TeamBoard();
        board.Publish(M("Альфа", [S(Take, 1), S(QuestStepKind.TurnIn, 2)], journal: [2]));
        board.Publish(M("Бета", [S(Do, 2) with { Targets = [7] }], journal: [2], refused: [(1, 6)]));
        board.Publish(M("Гамма", refused: [(1, 15)], held: [new QuestHold(2, "2", "на месте 30 с, игра не засчитала", T0.AddMinutes(5))]));

        var block = TeamJson.Build(View("Альфа", "Бета", "Гамма", "Дельта"), board, T0);

        string[] Row(int quest) => ((JArray)block["quests"]!).Single(q => (int)q["quest"]! == quest)["cells"]!.Select(c => (string)c["text"]!).ToArray();
        Assert.Equal(["можно взять", "сдал", "не дошёл", "нет данных"], Row(1));
        Assert.Equal(["готово к сдаче", "выполняет", $"отложено до {T0.AddMinutes(5).ToLocalTime():HH:mm}", "нет данных"], Row(2));
        Assert.False((bool)((JArray)block["quests"]!).Single(q => (int)q["quest"]! == 1)["taken"]!);
        Assert.Null(TeamJson.Build(View("Альфа", "Бета", "Гамма", "Дельта"), board, T0, full: false)["quests"]);
        Assert.True((bool)((JArray)block["quests"]!).Single(q => (int)q["quest"]! == 2)["taken"]!);
    }

    // Счётчики: клетка «Волк 3/5» вместо «выполняет», у шага «выполнили 1 из 2, ждём: Бета (Волк 3/5)», у роли — «нужен (Волк 3/5)»
    [Fact]
    public void Progress_InCellStepAndRole()
    {
        var board = new TeamBoard();
        QuestFacts[] members = [M("Альфа", [S(QuestStepKind.TurnIn, 2)], journal: [2], pos: Spot),
            M("Бета", [Kill(2) with { Progress = "Волк 3/5" }], journal: [2], pos: Spot)];
        board.Publish(members[0]);
        board.Publish(members[1]);
        board.Step("1", members, 15, T0);

        var block = TeamJson.Build(View("Альфа", "Бета"), board, T0);

        Assert.Equal("выполнили 1 из 2, ждём: Бета (Волк 3/5)", (string)block["step"]!["progress"]!);
        Assert.Equal("нужен (Волк 3/5)", (string)block["step"]!["roles"]![1]!["text"]!);
        Assert.Equal("Волк 3/5", (string)((JArray)block["quests"]!).Single(q => (int)q["quest"]! == 2)["cells"]![1]!["text"]!);
    }
    // Боты стоят (на табло фактов нет): очередь группы — прикидкой по фактам без бота; без них — каждый сам
    [Fact]
    public void Standing_group_queue_from_estimate()
    {
        var board = new TeamBoard();
        QuestFacts[] guess = [M("Альфа", [S(Take, 1), S(Take, 2)]), M("Бета", [S(Take, 2)])];

        Assert.Equal("idle", (string)TeamJson.Build(View("Альфа", "Бета"), board, T0)["state"]!);

        var block = TeamJson.Build(View("Альфа", "Бета", "Гамма"), board, T0, estimate: guess);

        Assert.Equal("estimate", (string)block["state"]!);
        Assert.Equal(TeamJson.StandPhase, (string)block["phase"]!);
        Assert.True((bool)block["stand"]!);
        Assert.Equal(2, (int)block["queueCount"]!);
        Assert.NotNull(block["step"]);
        Assert.Equal([1, 2], block["queue"]!.Select(q => (int)q["quest"]!).OrderBy(q => q));
        Assert.Equal([false, false, false], block["members"]!.Select(m => (bool)m["inQuests"]!));
        Assert.Equal(["Альфа", "Бета"], block["quests"]![0]!["cells"]!.Take(2).Select(c => (string)c["nick"]!));
        Assert.Equal("нет данных", (string)block["quests"]![0]!["cells"]![2]!["text"]!);
    }

    // Один бот работает: его живые факты важнее прикидки, но группа не «стоит»; двое в заданиях — прикидка не нужна
    [Fact]
    public void Live_facts_win_over_estimate()
    {
        var board = new TeamBoard();
        board.Publish(M("Альфа", [S(Take, 3)]));
        QuestFacts[] guess = [M("Альфа", [S(Take, 1)]), M("Бета", [S(Take, 1), S(Take, 3)])];

        var block = TeamJson.Build(View("Альфа", "Бета"), board, T0, estimate: guess);

        Assert.False((bool)block["stand"]!);
        Assert.Equal("estimate", (string)block["state"]!);
        Assert.Equal(TeamJson.OnePhase, (string)block["phase"]!);
        Assert.Equal("взять «3»", (string)block["step"]!["what"]!);
        Assert.Equal([true, false], block["members"]!.Select(m => (bool)m["inQuests"]!));

        board.Publish(M("Бета", [S(Take, 1)]));
        block = TeamJson.Build(View("Альфа", "Бета"), board, T0, estimate: guess);
        Assert.False((bool)block["stand"]!);
        Assert.NotEqual(TeamJson.StandPhase, (string)block["phase"]!);
    }

    // До «Старт» шаг — по очереди группы: прикидка без бота (план по правилам персонажа) — места по очереди, не из очереди остаётся сдача
    [Fact]
    public void Estimate_ByQueue_NotOldOrder()
    {
        var queue = new QuestQueue();
        queue.Add(2, false, r => [r.Id], i => i.ToString());
        var places = QuestQueue.Places(queue.State.Rows, r => [r.Id]);
        QuestFacts Guess(string nick) => M(nick, [S(Take, 9), S(Take, 2), S(QuestStepKind.TurnIn, 5)], journal: [5]).ByQueue(places);

        var block = TeamJson.Build(View("Альфа", "Бета"), new TeamBoard(), T0, estimate: [Guess("Альфа"), Guess("Бета")], groupQueue: queue);

        Assert.Equal([2], block["queue"]!.Select(q => (int)q["quest"]!));
        Assert.Equal(2, (int)block["step"]!["quest"]!);
        Assert.Equal("очередь, строка 1", (string)block["step"]!["why"]!);
    }

    [Fact]
    public void EmptyQueue_SaidSo()
    {
        var block = TeamJson.Build(View("Альфа", "Бета"), new TeamBoard(), T0, estimate: [M("Альфа", [S(Take, 1)]), M("Бета", [S(Take, 1)])],
            groupQueue: new QuestQueue());

        Assert.Equal(TeamView.EmptyQueue, (string)block["phase"]!);
    }

    // Вкладка «Группа» окна: боты стоят — шага не прикинуть, но что в очереди — видно
    [Fact]
    public void Window_StoppedBots_QueueRowsOrEmpty()
    {
        var queue = new QuestQueue();
        Assert.Equal(TeamView.EmptyQueue, TeamView.Add(View("Альфа", "Бета"), new TeamBoard(), T0, queue: queue).Step);
        queue.Add(2, false, r => [r.Id], i => i.ToString());
        Assert.Equal("в очереди группы строк: 1 — после «Старт» группа пойдёт по ней сверху", TeamView.Add(View("Альфа", "Бета"), new TeamBoard(), T0, queue: queue).Step);

        // Боты в заданиях: прикидка по очереди, а не по ближнему
        var board = new TeamBoard();
        board.Publish(M("Альфа", [S(Take, 9), S(Take, 2) with { Queue = 0 }]));
        board.Publish(M("Бета", [S(Take, 2) with { Queue = 0 }]));
        Assert.StartsWith("шаг (прикидка): взять «2» (очередь, строка 1)", TeamView.Add(View("Альфа", "Бета"), board, T0, queue: queue).Step);
    }

    // Странице — уровни и порядок: таблица, «не общие» и «не берёт» от низких к высоким, очередь шагов — как решила группа
    [Fact]
    public void Levels_SortListsButNotStepQueue()
    {
        var board = new TeamBoard();
        board.Publish(M("Альфа", [S(Take, 1), S(Take, 2), S(Take, 3), S(Take, 4)]));
        board.Publish(M("Бета", [S(Take, 1), S(Take, 2)], refused: [(3, 7), (4, 7)]));
        var block = TeamJson.Build(View("Альфа", "Бета"), board, T0);
        // Чем выше номер, тем ниже уровень
        QuestLevels Of(int quest, int root) => new(50 - quest * 10, 0);

        foreach (var key in new[] { "quests", "notTakenRows" })
            QueueJson.AddLevels(block, key, Of, sort: true);
        QueueJson.AddLevels(block, "queue", Of, sort: false);

        Assert.Equal([4, 3, 2, 1], block["quests"]!.Select(q => (int)q["quest"]!));
        Assert.Equal([("4", "(10+)", "«4»: не по уровню для Бета"), ("3", "(20+)", "«3»: не по уровню для Бета")],
            block["notTakenRows"]!.Select(q => ((string)q["name"]!, (string)q["lv"]!, (string)q["text"]!)));
        Assert.Equal([(1, "(40+)"), (2, "(30+)")], block["queue"]!.Select(q => ((int)q["quest"]!, (string)q["lv"]!)));
        // Агенту — прежние строки без уровня
        Assert.Equal(["«3»: не по уровню для Бета", "«4»: не по уровню для Бета"], block["notTaken"]!.Select(x => (string)x!));
    }
}
