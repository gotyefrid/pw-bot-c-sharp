using System.Collections.Generic;
using System.Linq;
using Notes.Core.Brain;
using Notes.Core.GameFiles;
using Notes.Core.World;
using Notes.Tests.Fakes;
using Xunit;

namespace Notes.Tests.Brain;

/// <summary>План заданий: ближайший шаг первым, пачкой у одного NPC, задание с лимитом подряд, «само» без сдачи.</summary>
public class QuestPlannerTests
{
    private const uint Elder = 100, Guard = 200, Wolf = 300, Bear = 400, Far = 500;

    // NPC и мобы на линии x: старейшина в 100 м, стражник в 6 м, волки в 10 м, медведи в 110 м, дальний моб в 500 м
    private readonly GuidePoints _guide = new(new Dictionary<int, List<Position>>
    {
        [(int)Elder] = [new Position(100, 0, 0)],
        [(int)Guard] = [new Position(6, 0, 0)],
        [(int)Wolf] = [new Position(10, 0, 0)],
        [(int)Bear] = [new Position(110, 0, 0)],
        [(int)Far] = [new Position(500, 0, 0)],
    });

    private readonly Dictionary<int, QuestCard> _cards = [];

    private QuestInfo Kill(int id, string name, uint giver, uint award, uint mob, int done = 0, bool byNpc = true, int limit = 0)
    {
        var q = new QuestInfo(id, name, 0, QuestGoals.Kill, award, [new QuestTarget(mob, 5, done)], []) { GiverNpc = giver, TimeLimit = limit };
        _cards[id] = new QuestCard(q) { ByNpc = byNpc };
        return q;
    }

    private readonly FakeWorld _world = new();

    private QuestPlan Plan(IEnumerable<QuestInfo> taken, IEnumerable<QuestInfo> offers, ICollection<int>? reached = null)
        => QuestPlanner.Plan(_world.Snapshot(), taken, offers, id => _cards.TryGetValue(id, out var c) ? c : null,
            (card, at) => QuestPlaces.Of(card, _guide, MineSources.Empty, at), new Position(0, 0, 0), reached);

    private static string[] Steps(QuestPlan plan) => plan.Steps.Select(s => s.What).ToArray();

    [Fact]
    public void Nearest_first_and_same_npc_in_one_visit()
    {
        var wolves = Kill(1, "Волки", Elder, Elder, Wolf);
        var bears = Kill(2, "Медведи", Elder, Elder, Bear);
        var more = Kill(3, "Ещё волки", Elder, Elder, Wolf);

        var plan = Plan([wolves], [bears, more]);

        // Волки рядом → к старейшине: сдать и взять оба → медведи за ним, сдать по пути назад → к волкам → сдать
        Assert.Equal(["«Волки»: убить", "сдать «Волки»", "взять «Медведи»", "взять «Ещё волки»", "«Медведи»: убить", "сдать «Медведи»",
            "«Ещё волки»: убить", "сдать «Ещё волки»"], Steps(plan));
        Assert.Equal(10f, plan.Steps[0].Distance);
        Assert.Equal(0f, plan.Steps[3].Distance);
    }

    [Fact]
    public void Timed_quest_is_done_right_after_taking()
    {
        var timed = Kill(1, "На время", Guard, Guard, Far, limit: 300);
        var near = Kill(2, "Рядом", Guard, Guard, Wolf);

        var plan = Plan([], [timed, near]);

        var take = Steps(plan).ToList().IndexOf("взять «На время»");
        Assert.Equal(["взять «На время»", "«На время»: убить", "сдать «На время»"], Steps(plan).Skip(take).Take(3));
    }

    [Fact]
    public void Done_self_finishing_quest_has_no_steps_and_turned_in_goes_to_npc()
    {
        var self = Kill(1, "Само", Guard, 0, Wolf, done: 5, byNpc: false);
        var ready = Kill(2, "Готово", Guard, Elder, Wolf, done: 5);

        var plan = Plan([self, ready], []);

        Assert.Equal(["сдать «Готово»"], Steps(plan));
        Assert.Equal(100f, plan.Steps[0].Distance);
        Assert.Contains("«Само»: выполнено, засчитается само", plan.Notes);
    }

    [Fact]
    public void Unknown_places_go_last_with_a_note()
    {
        var lost = Kill(1, "Потерянное", Guard, Guard, 999);
        var wolves = Kill(2, "Волки", Guard, Guard, Wolf);

        var plan = Plan([lost, wolves], []);

        Assert.Equal("«Потерянное»: убить", plan.Steps.Last(s => s.Kind == QuestStepKind.Do).What);
        Assert.Null(plan.Steps.Single(s => s.What == "«Потерянное»: убить").Distance);
        Assert.Contains(plan.Notes, n => n.StartsWith("«Потерянное»: где убить", System.StringComparison.Ordinal));
    }

    [Fact]
    public void Reached_place_goes_to_turn_in()
    {
        var q = new QuestInfo(1, "Дойти", 0, QuestGoals.Reach, Elder, [], []);
        _cards[1] = new QuestCard(q) { Zones = [new QuestZone(new Position(40, 0, -5), new Position(50, 10, 5))] };

        Assert.Equal(["«Дойти»: дойти до места", "сдать «Дойти»"], Steps(Plan([q], [])));
        Assert.Equal(45f, Plan([q], []).Steps[0].Distance);
        Assert.Equal(["сдать «Дойти»"], Steps(Plan([q], [], reached: [1])));
    }

    [Fact]
    public void Wait_ends_by_time_since_taken()
    {
        var q = new QuestInfo(1, "Ждать", 0, QuestGoals.Instant, Elder, [], []) { TakenAt = _world.Time };
        _cards[1] = new QuestCard(q) { WaitSeconds = 60 };

        Assert.Equal(["«Ждать»: подождать 60 с", "сдать «Ждать»"], Steps(Plan([q], [])));
        _world.Wait(61);
        Assert.Equal(["сдать «Ждать»"], Steps(Plan([q], [])));
    }
}
