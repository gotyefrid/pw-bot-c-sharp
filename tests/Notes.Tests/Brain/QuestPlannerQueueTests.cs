using System.Collections.Generic;
using System.Linq;
using Notes.Core.Brain;
using Notes.Core.GameFiles;
using Notes.Core.World;
using Notes.Tests.Fakes;
using Xunit;

namespace Notes.Tests.Brain;

/// <summary>План по очереди игрока: главная строка, попутное с крюком до 100 м, 5 готовых — сдать все, вне очереди — не делать.</summary>
public class QuestPlannerQueueTests
{
    private const uint Near = 100, Far = 200, Side90 = 300, Side110 = 400, Npc = 500, Way = 600, Back = 700;

    // Цель главной строки — в 500 м по x; сбоку дороги — места с крюком 90 и 110 м; NPC сдачи — в 30 м; NPC на дороге — в 200 м
    private readonly GuidePoints _guide = new(new Dictionary<int, List<Position>>
    {
        [(int)Near] = [new Position(30, 0, 0)],
        [(int)Far] = [new Position(500, 0, 0)],
        [(int)Side90] = [new Position(250, 0, 156.6f)],
        [(int)Side110] = [new Position(250, 0, 174.7f)],
        [(int)Npc] = [new Position(30, 0, 0)],
        [(int)Way] = [new Position(200, 0, 0)],
        [(int)Back] = [new Position(-200, 0, 0)],
    });

    private readonly Dictionary<int, QuestCard> _cards = [];
    private readonly FakeWorld _world = new();

    private QuestInfo Kill(int id, uint mob, int done = 0, int limit = 0, uint giver = Npc, int frequency = 0, uint award = Npc)
    {
        var q = new QuestInfo(id, $"З{id}", 0, QuestGoals.Kill, award, [new QuestTarget(mob, 5, done)], []) { GiverNpc = giver, TimeLimit = limit };
        _cards[id] = new QuestCard(q) { ByNpc = true, Frequency = frequency };
        return q;
    }

    private string[] Steps(IEnumerable<QuestInfo> taken, IEnumerable<QuestInfo> offers, Dictionary<int, int> rank, ISet<int>? held = null)
        => QuestPlanner.Plan(_world.Snapshot(), taken, offers, id => _cards.TryGetValue(id, out var c) ? c : null,
                (card, at) => QuestPlaces.Of(card, _guide, MineSources.Empty, at), new Position(0, 0, 0),
                queue: new QueueOrder(q => rank.TryGetValue(q.Id, out var r) ? r : null, q => held?.Contains(q.Id) == true))
            .Steps.Select(s => s.What).ToArray();

    [Fact]
    public void Lower_row_on_the_way_with_90_m_detour_goes_first_110_m_does_not()
    {
        var main = Kill(1, Far);

        Assert.Equal("«З2»: убить", Steps([main, Kill(2, Side90)], [], new() { [1] = 0, [2] = 1 })[0]);
        Assert.Equal("«З1»: убить", Steps([main, Kill(2, Side110)], [], new() { [1] = 0, [2] = 1 })[0]);
    }

    [Fact]
    public void Top_row_is_main_even_when_lower_row_is_nearer_but_off_the_way()
    {
        // Ближнее (30 м) в обратную сторону от цели: крюк 60 м — по дороге; цель главной — в 500 м
        var main = Kill(1, Far);
        var near = Kill(2, Near);

        Assert.Equal(["«З2»: убить", "сдать «З2»", "«З1»: убить"], Steps([main, near], [], new() { [1] = 0, [2] = 1 }).Take(3));
        // Строки наоборот: ближнее — главное, дальнее не по дороге к нему
        Assert.Equal("«З2»: убить", Steps([main, near], [], new() { [1] = 1, [2] = 0 })[0]);
    }

    [Fact]
    public void Five_ready_turn_ins_are_all_handed_in_first()
    {
        var main = Kill(1, Way);
        var ready = Enumerable.Range(10, 5).Select(id => Kill(id, Far, done: 5, award: Back)).ToList();

        var rank = new Dictionary<int, int> { [1] = 0, [10] = 1, [11] = 2, [12] = 3, [13] = 4, [14] = 5 };
        var steps = Steps(ready.Prepend(main), [], rank);

        Assert.All(steps.Take(5), s => Assert.StartsWith("сдать", s));
        // Четыре готовых — сначала главное (сдавать их — в обратную сторону)
        Assert.Equal("«З1»: убить", Steps(ready.Take(4).Prepend(main), [], rank)[0]);
    }

    [Fact]
    public void Held_turn_in_is_not_counted_in_five()
    {
        var main = Kill(1, Way);
        var ready = Enumerable.Range(10, 5).Select(id => Kill(id, Far, done: 5, award: Back)).ToList();

        Assert.Equal("«З1»: убить", Steps(ready.Prepend(main), [], new() { [1] = 0 }, held: new HashSet<int> { 12 })[0]);
    }

    [Fact]
    public void Taken_timed_quest_from_queue_goes_first()
    {
        var main = Kill(1, Near);
        var timed = Kill(2, Far, limit: 300);

        Assert.Equal("«З2»: убить", Steps([main, timed], [], new() { [1] = 0, [2] = 1 })[0]);
    }

    [Fact]
    public void Daily_and_timed_are_not_taken_along_the_way()
    {
        var main = Kill(1, Far);

        // Обычное у NPC на дороге — берётся по пути
        Assert.Equal("взять «З2»", Steps([main], [Kill(2, Far, giver: Way)], new() { [1] = 0, [2] = 1 })[0]);
        Assert.Equal("«З1»: убить", Steps([main], [Kill(3, Far, giver: Way, frequency: 1)], new() { [1] = 0, [3] = 1 })[0]);
        Assert.Equal("«З1»: убить", Steps([main], [Kill(4, Far, giver: Way, limit: 300)], new() { [1] = 0, [4] = 1 })[0]);
    }

    [Fact]
    // Решение владельца (22.12): не из очереди бот не делает и не сдаёт — даже готовое
    public void Taken_quest_out_of_queue_is_neither_done_nor_handed_in()
    {
        var main = Kill(1, Far);

        Assert.DoesNotContain("«З2»: убить", Steps([main, Kill(2, Near)], [], new() { [1] = 0 }));
        Assert.DoesNotContain("сдать «З3»", Steps([main, Kill(3, Near, done: 5)], [], new() { [1] = 0 }));
        // Пять готовых не из очереди — не «5 готовых»: сдавать не идёт
        Assert.Equal(["«З1»: убить"], Steps(Enumerable.Range(10, 5).Select(id => Kill(id, Near, done: 5)).Prepend(main), [], new() { [1] = 0 }).Take(1));
    }

    // Пять готовых: первой сдаётся верхняя строка очереди (хоть она и дальше)
    [Fact]
    public void Flush_hands_in_top_row_first()
    {
        var top = Kill(1, Far, done: 5, award: Way);
        var others = Enumerable.Range(10, 4).Select(id => Kill(id, Far, done: 5)).ToList();

        var steps = Steps(others.Prepend(top), [], new() { [1] = 0, [10] = 1, [11] = 2, [12] = 3, [13] = 4 });

        Assert.Equal("сдать «З1»", steps[0]);
        Assert.All(steps.Skip(1).Take(4), s => Assert.StartsWith("сдать", s));
    }

    // Пять готовых: после верхней строки — ближайшие, а не по номерам строк (иначе гоняет через карту)
    [Fact]
    public void Flush_after_top_row_goes_nearest_not_by_row()
    {
        var top = Kill(1, Far, done: 5, award: Way);
        var far = Kill(2, Far, done: 5, award: Back);
        var near = Kill(3, Far, done: 5);
        var more = Enumerable.Range(10, 2).Select(id => Kill(id, Far, done: 5, award: Back)).ToList();

        var steps = Steps(more.Prepend(near).Prepend(far).Prepend(top), [], new() { [1] = 0, [2] = 1, [3] = 2, [10] = 3, [11] = 4 });

        Assert.Equal(["сдать «З1»", "сдать «З3»"], steps.Take(2));
    }
}
