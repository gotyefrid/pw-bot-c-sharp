using System.Collections.Generic;
using System.Linq;
using Notes.Core.Brain;
using Notes.Core.Brain.Team;
using Notes.Core.GameFiles;
using Notes.Core.Settings;
using Notes.Core.World;
using Notes.Tests.Fakes;
using Xunit;

namespace Notes.Tests.Brain.Team;

/// <summary>Факты участника без бота (прикидка очереди группы, пока боты стоят): план по его правилам, места важных, что не берётся.</summary>
public class QuestFactsEstimateTests
{
    private const uint Elder = 100, Wolf = 300, Bear = 400;

    private readonly GuidePoints _guide = new(new Dictionary<int, List<Position>>
    {
        [(int)Elder] = [new Position(100, 0, 0)],
        [(int)Wolf] = [new Position(10, 0, 0)],
        [(int)Bear] = [new Position(110, 0, 0)],
    });

    private readonly Dictionary<int, QuestCard> _cards = [];

    private QuestInfo Kill(int id, string name, uint mob)
    {
        var q = new QuestInfo(id, name, 0, QuestGoals.Kill, Elder, [new QuestTarget(mob, 5, 0)], []) { GiverNpc = Elder };
        _cards[id] = new QuestCard(q);
        return q;
    }

    private QuestFacts? Estimate(FakeWorld world, IEnumerable<QuestInfo> offers, QuestSettings rules)
        => QuestFacts.Estimate(world.Snapshot(), offers, id => _cards.TryGetValue(id, out var c) ? c : null,
            (card, at) => QuestPlaces.Of(card, _guide, MineSources.Empty, at), rules);

    [Fact]
    public void Plan_by_own_rules_and_unknown_goal_not_taken()
    {
        var wolves = Kill(1, "Волки", Wolf);
        var bears = Kill(2, "Медведи", Bear);
        var escort = new QuestInfo(3, "Проводить купца", 0, 9, Elder, [], []) { GiverNpc = Elder };
        var nobody = Kill(4, "Без NPC", Wolf) with { GiverNpc = 0 };
        var world = new FakeWorld { Name = "Альфа", Quests = [wolves] };

        var facts = Estimate(world, [bears, escort, nobody], new QuestSettings { SkipNames = [] })!;

        Assert.Equal("Альфа", facts.Nick);
        Assert.Equal([1], facts.Journal);
        Assert.Contains(facts.Steps, s => s.What == "взять «Медведи»");
        Assert.Contains(facts.Steps, s => s.What == "выполнить «Волки»");
        Assert.All(facts.Steps, s => Assert.True(s.Ready));
        Assert.DoesNotContain(facts.Steps, s => s.Quest is 3 or 4);
        Assert.Equal([3], facts.Held.Select(h => h.Id));
    }

    // Строка задания другого класса — не его шаг: в прикидке он помогает
    [Fact]
    public void ByQueue_other_class_quest_is_not_offered()
    {
        Kill(1, "Волки", Wolf);
        var queue = new QuestQueue();
        queue.Add(1, true, r => [r.Id], i => i.ToString());
        IEnumerable<int> Steps(int cls) => QuestFacts.EstimateByQueue(new FakeWorld { Name = "Альфа", Class = cls, Quests = [], QuestsDone = [] }.Snapshot(), [],
            id => _cards.TryGetValue(id, out var c) ? c : null, (card, at) => QuestPlaces.Of(card, _guide, MineSources.Empty, at),
            new QuestSettings { SkipNames = [] }, queue, new QuestChains([new QuestLink(1, 0, [], 0, [4])]))!.Steps.Select(s => s.Quest);

        Assert.Equal([1], Steps(4));
        Assert.Empty(Steps(3));
    }

    // Журнал не читали — фактов нет
    [Fact]
    public void No_journal_no_facts()
        => Assert.Null(Estimate(new FakeWorld(), [Kill(2, "Медведи", Bear)], new QuestSettings { SkipNames = [] }));
    // По очереди группы — как бот: звено строки, которого нет в «Доступных», — тоже предложение; «не брать» строку очереди не отсеивает
    [Fact]
    public void ByQueue_link_missing_from_available_and_never_list_ignored()
    {
        Kill(1, "Волки", Wolf);
        var bears = Kill(2, "Медведи", Bear);
        var queue = new QuestQueue();
        queue.Add(1, false, r => [r.Id], i => i.ToString());
        queue.Add(2, false, r => [r.Id], i => i.ToString());

        var facts = QuestFacts.EstimateByQueue(new FakeWorld { Name = "Альфа", Quests = [], QuestsDone = [] }.Snapshot(), [bears],
            id => _cards.TryGetValue(id, out var c) ? c : null, (card, at) => QuestPlaces.Of(card, _guide, MineSources.Empty, at),
            new QuestSettings { SkipNames = ["Медведи"] }, queue, null)!;

        Assert.Equal([(1, 0), (2, 1)], facts.Steps.Select(s => (s.Quest, s.Queue ?? -1)).OrderBy(x => x.Item1));
        var choice = TeamPlanner.Choose([facts, facts with { Nick = "Бета" }], queued: true);
        Assert.Equal(1, choice.Step!.Step.Quest);
    }

    // Боты стоят: варианты подготовленного квеста у разных уровней — один шаг группы; мал уровень — помогает
    [Fact]
    public void ByQueue_prepared_variants_are_one_step()
    {
        var jade = Notes.Core.Brain.Quests.PreparedQuests.Embedded.For("comeback146").Single(q => q.Key == "jade");
        int Id(int level) => jade.VariantAt(level)!.IdAt(level)!.Value;
        var queue = new QuestQueue();
        queue.Add(Id(60), false, r => [r.Id], i => i.ToString());
        QuestCard Card(int id) => new(new QuestInfo(id, $"Камень {id}", 0, QuestGoals.Parts, 0, [], []) { GiverNpc = 100 });
        QuestFacts Of(string nick, int level) => QuestFacts.EstimateByQueue(new FakeWorld { Name = nick, Level = level, Quests = [], QuestsDone = [] }.Snapshot(), [],
            Card, (card, at) => QuestPlaces.Of(card, _guide, MineSources.Empty, at), new QuestSettings { SkipNames = [] }, queue, null, [jade])!;

        var step = TeamPlanner.Choose([Of("Альфа", 45), Of("Бета", 52), Of("Гамма", 20)], queued: true).Step!;

        Assert.Equal((QuestStepKind.Take, Id(45), 0), (step.Step.Kind, step.Step.Quest, step.Step.Queue));
        Assert.Equal(["Альфа", "Бета"], step.Needers);
        Assert.Equal("помогает (мал уровень)", step.Roles.Single(r => r.Nick == "Гамма").Text);
    }
}
