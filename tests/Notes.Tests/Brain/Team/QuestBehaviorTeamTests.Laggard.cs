using System.Collections.Generic;
using System.Linq;
using Notes.Core.Brain;
using Notes.Core.World;
using Xunit;

namespace Notes.Tests.Brain.Team;

/// <summary>
/// Строка очереди — задание из подзаданий, одно из которых «поговорить с NPC»: кто-то его уже сдал, а у другого оно готово. Группа идёт
/// сдавать вместе; идти и правда некуда — стоп с причиной, что мешает и кому.
/// </summary>
public partial class QuestBehaviorTeamTests
{
    private const int RankQuest = 6516, RankPart = 6933;

    private static List<QuestInfo> RankJournal(uint npc, int goal = QuestGoals.Talk) =>
    [
        new(RankQuest, "Воинское звание", 0, QuestGoals.Parts, 0, [], []),
        new(RankPart, "Распределитель", RankQuest, goal, npc, goal == QuestGoals.Kill ? [new QuestTarget(Moth, 5, 0)] : [], []),
    ];

    private QuestQueue RankGroup(uint npc, bool alphaDone, bool betaDone, int goal = QuestGoals.Talk, bool byNpc = true, int? wait = null)
    {
        _cardOf = id => RankJournal(npc, goal).FirstOrDefault(q => q.Id == id) is { } q
            ? new QuestCard(q) { ByNpc = q.ParentId != 0 && byNpc, RecordsDone = q.ParentId == 0, WaitSeconds = q.ParentId != 0 ? wait : null } : null;
        var queue = GroupQueue(RankQuest);
        foreach (var (nick, wid, done) in new[] { ("Альфа", 0x100u, alphaDone), ("Бета", 0x200u, betaDone) })
        {
            var m = Add(nick, wid, Spot);
            m.World.Quests = done ? [] : RankJournal(npc, goal);
            m.World.QuestsDone = done ? [new QuestDone(RankQuest, false)] : [];
            if (done)
                m.Actions.QuestCheckAnswers[RankQuest] = 6;
        }
        return queue;
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void Queue_Group_ReadyPart_GroupGoesToTurnIn(bool alphaDone, bool betaDone)
    {
        var queue = RankGroup(Elder, alphaDone, betaDone);
        var behind = _members.Where((_, i) => !(i == 0 ? alphaDone : betaDone)).ToList();
        for (var i = 0; i < 80 && behind.Any(m => !m.Actions.Calls.Contains($"return-task {RankPart} 0")); i++)
            Round();

        Assert.Null(_team.Stopped("1"));
        Assert.All(behind, m => Assert.Contains(m.Actions.Calls, c => c.StartsWith($"return-task {RankPart}")));
        Assert.Single(queue.State.Rows);
        // Сдавший идёт вместе с ним
        Assert.All(_members.Except(behind), m => Assert.Contains(m.Log, e => e.Message.Contains("шаг — сдать «Распределитель»") && e.Message.Contains("помогает")));
    }

    [Fact]
    public void Queue_Group_PartTakenNotReady_GroupDoesIt()
    {
        RankGroup(Elder, alphaDone: true, betaDone: false, goal: QuestGoals.Kill);
        for (var i = 0; i < 40; i++)
            Round();

        Assert.Null(_team.Stopped("1"));
        Assert.Equal((QuestStepKind.Do, RankPart), (_team.Current("1")!.Step.Kind, _team.Current("1")!.Step.Quest));
        Assert.Equal(["Бета"], _team.Current("1")!.Candidate.Needers);
    }

    // Кто принимает, не знаем (в записи пусто, в списках NPC нет) — стоп, но с причиной и ником
    [Fact]
    public void Queue_Group_TurnInNpcUnknown_StopsWithReason()
    {
        RankGroup(0, alphaDone: true, betaDone: false);
        for (var i = 0; i < 12; i++)
            Round(1);

        Assert.Contains("Бета: не знаю, где NPC, которому сдавать", _team.Stopped("1"));
        Assert.DoesNotContain("делать нечего;", _team.Stopped("1") + ";");
    }

    // Шага нет ни у кого (сдаётся само, а игра не засчитывает) — причина тоже с ником
    [Fact]
    public void Queue_Group_NobodyHasStep_StopsWithReason()
    {
        RankGroup(0, alphaDone: true, betaDone: false, byNpc: false);
        for (var i = 0; i < 12; i++)
            Round(1);

        Assert.Contains("Бета: взято, а шага нет", _team.Stopped("1"));
    }

    // Засчитается само через время — сдавший ждёт, а не останавливает группу
    [Fact]
    public void Queue_Group_PartWaitsForTime_DoneOneWaits()
    {
        RankGroup(0, alphaDone: true, betaDone: false, goal: QuestGoals.Instant, byNpc: false, wait: 600);
        for (var i = 0; i < 20; i++)
            Round(1);

        Assert.Null(_team.Stopped("1"));
        Assert.Equal("очередь группы: жду — у Бета задание засчитается само", _members[0].Brain.Status);
    }
}
