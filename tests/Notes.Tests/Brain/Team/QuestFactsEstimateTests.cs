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

    private QuestFacts? Estimate(FakeWorld world, IEnumerable<QuestInfo> offers, QuestSettings rules, QuestOrders? orders = null)
        => QuestFacts.Estimate(world.Snapshot(), offers, id => _cards.TryGetValue(id, out var c) ? c : null,
            (card, at) => QuestPlaces.Of(card, _guide, MineSources.Empty, at), rules, orders);

    [Fact]
    public void Plan_by_own_rules_pinned_first_and_unknown_goal_not_taken()
    {
        var wolves = Kill(1, "Волки", Wolf);
        var bears = Kill(2, "Медведи", Bear);
        var escort = new QuestInfo(3, "Проводить купца", 0, 9, Elder, [], []) { GiverNpc = Elder };
        var nobody = Kill(4, "Без NPC", Wolf) with { GiverNpc = 0 };
        var world = new FakeWorld { Name = "Альфа", Quests = [wolves] };

        var facts = Estimate(world, [bears, escort, nobody], new QuestSettings { SkipNames = [] },
            new QuestOrders { State = new QuestOrderState(null, []) { Pinned = ["Медведи"] } })!;

        Assert.Equal("Альфа", facts.Nick);
        Assert.Equal([1], facts.Journal);
        Assert.Equal("взять «Медведи»", facts.Steps[0].What);
        Assert.Equal(1, facts.Steps[0].Urgent);
        Assert.Null(facts.StepOf(1)!.Urgent);
        Assert.All(facts.Steps, s => Assert.True(s.Ready));
        Assert.DoesNotContain(facts.Steps, s => s.Quest is 3 or 4);
        Assert.Equal([3], facts.Held.Select(h => h.Id));
    }

    // «Пройти сейчас» у персонажа — место 0 в его фактах; журнал не читали — фактов нет
    [Fact]
    public void Now_order_is_rank_zero_and_no_journal_no_facts()
    {
        var wolves = Kill(1, "Волки", Wolf);
        var bears = Kill(2, "Медведи", Bear);
        var rules = new QuestSettings { SkipNames = [] };

        var facts = Estimate(new FakeWorld { Quests = [wolves, bears] }, [], rules, new QuestOrders { State = new QuestOrderState(2, []) })!;

        Assert.Equal(0, facts.StepOf(2)!.Urgent);
        Assert.Null(Estimate(new FakeWorld(), [bears], rules));
    }
}
