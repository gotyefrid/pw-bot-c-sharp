using System.Collections.Generic;
using System.Linq;
using Notes.Core.World;
using Xunit;

namespace Notes.Tests.World;

/// <summary>Цепочки заданий по связям «следующее после сдачи» и «предыдущие».</summary>
public class QuestChainsTests
{
    private static readonly HashSet<int> None = [];

    private static QuestLink L(int id, int next = 0, int[]? previous = null, int least = 0, int[]? classes = null)
        => new(id, next, previous ?? [], least, classes ?? []);

    // От любого звена цепочки — тот же список
    private static void SameFromEveryLink(QuestChains chains, int from, int[] expected)
    {
        foreach (var link in expected.Prepend(from).Distinct())
            Assert.Equal(expected, chains.Path(link, null, None).Links);
    }

    [Fact]
    public void Linear_chain_from_middle_has_past_and_future()
    {
        var chains = new QuestChains([L(1, next: 2), L(2, next: 3), L(3)]);

        var chain = chains.Path(2, null, None);

        Assert.Equal([1, 2, 3], chain.Links);
        Assert.Equal(QuestChainEnd.End, chain.End);
        Assert.Empty(chain.Side);
    }

    [Fact]
    public void Only_previous_links_make_a_chain()
    {
        var chains = new QuestChains([L(1), L(2, previous: [1]), L(3, previous: [2])]);

        SameFromEveryLink(chains, 1, [1, 2, 3]);
    }

    [Fact]
    public void Only_next_links_make_a_chain()
    {
        var chains = new QuestChains([L(1, next: 2), L(2, next: 3), L(3)]);

        Assert.Equal([1, 2, 3], chains.Path(3, null, None).Links);
    }

    [Fact]
    public void Fork_with_one_living_branch_goes_on_and_dead_end_is_aside()
    {
        // 1 → 2 (дальше 4) и 3 (тупик)
        var chains = new QuestChains([L(1), L(2, previous: [1]), L(3, previous: [1]), L(4, previous: [2])]);

        var chain = chains.Path(1, null, None);

        Assert.Equal([1, 2, 4], chain.Links);
        Assert.Equal([3], chain.Side);
        Assert.Equal(QuestChainEnd.End, chain.End);
    }

    [Fact]
    public void Fork_with_two_living_branches_ends_with_choice()
    {
        var chains = new QuestChains([L(1), L(2, previous: [1]), L(3, previous: [1]), L(4, previous: [2]), L(5, previous: [3])]);

        var chain = chains.Path(1, null, None);

        Assert.Equal([1], chain.Links);
        Assert.Equal(QuestChainEnd.Fork, chain.End);
        Assert.Equal([2, 3], chain.Branches);
        // Ветку уже сдали — выбор сделан, цепочка идёт по ней
        Assert.Equal([1, 3, 5], chains.Path(1, null, new HashSet<int> { 1, 3 }).Links);
    }

    [Fact]
    public void Branches_that_meet_again_are_all_in_chain()
    {
        // После 1 — 2 и 3 (обе продолжаются), а 6 требует обе линии: это не выбор, а две части одной цепочки
        var chains = new QuestChains([L(1), L(2, previous: [1]), L(3, previous: [1]), L(4, previous: [2]), L(5, previous: [3]),
            L(6, previous: [4, 5]), L(7, previous: [6])]);

        SameFromEveryLink(chains, 1, [1, 2, 3, 4, 5, 6, 7]);
        Assert.Equal(QuestChainEnd.End, chains.Path(1, null, None).End);
    }

    [Fact]
    public void Later_link_that_also_needs_the_start_is_not_a_branch()
    {
        // Как 735 → 472 → 473/474 на клиенте: 474 требует и 1, и 2 — от 1 это не развилка «2 или 4», а 2, потом выбор 3 или 4
        var chains = new QuestChains([L(1), L(2, previous: [1]), L(3, previous: [2]), L(4, previous: [1, 2])]);

        var chain = chains.Path(1, null, None);

        Assert.Equal([1, 2], chain.Links);
        Assert.Equal(QuestChainEnd.Fork, chain.End);
        Assert.Equal([3, 4], chain.Branches);
        Assert.Equal([1, 2, 3], chains.Path(1, null, new HashSet<int> { 3 }).Links);
    }

    [Fact]
    public void Given_after_any_of_several_takes_only_the_one_in_chain()
    {
        // Как 5988…5991 → 6037: C выдаётся после A или после B, своих предыдущих у C нет
        var chains = new QuestChains([L(1, next: 3), L(2, next: 3), L(3)]);

        var fromA = chains.Path(1, null, None);
        Assert.Equal([1, 3], fromA.Links);
        Assert.Equal([2], fromA.Side);
        // От самого C: выбирает игрок — оба сбоку; сдан B — цепочка через B
        Assert.Equal([3], chains.Path(3, null, None).Links);
        Assert.Equal([1, 2], chains.Path(3, null, None).Side);
        Assert.Equal([2, 3], chains.Path(3, null, new HashSet<int> { 2 }).Links);
    }

    [Fact]
    public void Branches_meeting_only_through_next_are_a_fork()
    {
        // Как 14925 → 15774 / 15780 → 14643: обе ветки выдают 14643 «следующим» — нужна одна, выбирает игрок
        var chains = new QuestChains([L(1), L(2, previous: [1], next: 4), L(3, previous: [1], next: 4), L(4)]);

        var chain = chains.Path(1, null, None);

        Assert.Equal(QuestChainEnd.Fork, chain.End);
        Assert.Equal([2, 3], chain.Branches);
    }

    [Fact]
    public void Merge_needs_both_branches_before()
    {
        var chains = new QuestChains([L(1), L(2), L(3, previous: [1, 2])]);

        Assert.Equal([1, 2, 3], chains.Path(3, null, None).Links);
    }

    [Fact]
    public void Merge_met_going_forward_brings_other_previous_in()
    {
        // 1 → 5, а 5 требует все четыре; у 6 после 5 ещё один предыдущий — 7
        var chains = new QuestChains([L(1, next: 5), L(2), L(3), L(4), L(5, previous: [1, 2, 3, 4]), L(6, previous: [5, 7]), L(7)]);

        SameFromEveryLink(chains, 1, [1, 2, 3, 4, 5, 7, 6]);
    }

    [Fact]
    public void Diamond_keeps_previous_before_next()
    {
        // 1 → 2 → 3 → 4, и 4 требует ещё 1 напрямую: 1 — раньше всех, с какого звена ни открой
        var chains = new QuestChains([L(1), L(2, previous: [1]), L(3, previous: [2]), L(4, previous: [3, 1])]);

        SameFromEveryLink(chains, 4, [1, 2, 3, 4]);
    }

    [Fact]
    public void Least_previous_takes_the_done_ones_or_shows_choices_aside()
    {
        var chains = new QuestChains([L(1), L(2), L(3, previous: [1, 2], least: 1)]);

        var open = chains.Path(3, null, None);
        Assert.Equal([3], open.Links);
        Assert.Equal([1, 2], open.Side);

        Assert.Equal([2, 3], chains.Path(3, null, new HashSet<int> { 2 }).Links);
    }

    [Fact]
    public void Least_previous_equal_to_count_needs_all()
    {
        // «Сдать минимум 2 из 2» — нужны все, как у 34051 (4 из 4)
        var chains = new QuestChains([L(1), L(2), L(3, previous: [1, 2], least: 2)]);

        Assert.Equal([1, 2, 3], chains.Path(3, null, None).Links);
        Assert.Empty(chains.Path(3, null, None).Side);
    }

    [Fact]
    public void Ring_with_continuation_goes_on()
    {
        // 1 → 2, 2 → 1 (кольцо), после 2 ещё 3
        var chains = new QuestChains([L(1, next: 2), L(2, next: 1), L(3, previous: [2])]);

        SameFromEveryLink(chains, 1, [1, 2, 3]);
        Assert.Equal(QuestChainEnd.End, chains.Path(1, null, None).End);
    }

    [Fact]
    public void Ring_stops()
    {
        var chains = new QuestChains([L(1, next: 2), L(2, next: 3), L(3, next: 1)]);

        var chain = chains.Path(1, null, None);

        Assert.Equal(QuestChainEnd.Ring, chain.End);
        Assert.Equal(3, chain.Links.Count);
    }

    [Fact]
    public void Other_class_links_are_skipped()
    {
        // После 1 — 2 для класса 3 и 4 для класса 7: у каждого класса своя линия
        var chains = new QuestChains([L(1), L(2, previous: [1], classes: [3]), L(4, previous: [1], classes: [7])]);

        Assert.Equal([1, 2], chains.Path(1, 3, None).Links);
        Assert.Equal([1, 4], chains.Path(1, 7, None).Links);
        Assert.Equal(QuestChainEnd.Fork, chains.Path(1, null, None).End);
    }

    // Из игры: «Рейс» (2) открыт всем классам, но нужен сданный полёт своей расы (1) — чужому классу он недоступен никогда
    [Fact]
    public void Link_after_other_class_quest_is_never_reached()
    {
        var chains = new QuestChains([L(1, classes: [3]), L(2, previous: [1]), L(3, previous: [2]),
            L(4, next: 6, classes: [3]), L(5, next: 6, classes: [7]), L(6), L(7, next: 8), L(8, next: 7)]);

        Assert.All([1, 2, 3], id => Assert.True(chains.CanReach(id, 3, None)));
        Assert.All([1, 2, 3], id => Assert.False(chains.CanReach(id, 7, None)));
        Assert.True(chains.CanReach(3, 7, new HashSet<int> { 2 }));
        // Выдаётся после любого из двух — хватит своего; кольцо не зависает; класс не знаем — подходит
        Assert.True(chains.CanReach(6, 7, None));
        Assert.True(chains.CanReach(7, 7, None));
        Assert.True(chains.CanReach(2, null, None));
    }

    // Из игры: «Рейс» (2) за деньги снова даёт то, что уже дало задание о полёте (1), — цепочку не продолжает
    [Fact]
    public void Repurchase_does_not_continue_chain()
    {
        var again = L(2, previous: [1]) with { Repurchase = true };
        var chains = new QuestChains([L(1), again]);
        Assert.Equal([1], chains.Path(1, null, None).Links);
        // И взятое не возвращается в строку; само от себя — с предыдущим: отставшего ведут через него
        Assert.Equal([1], chains.Path(1, null, new HashSet<int> { 1, 2 }).Links);
        Assert.Equal([1, 2], chains.Path(2, null, None).Links);
        Assert.True(chains.Repurchase(2));
        Assert.False(chains.Repurchase(1));

        // Рядом с настоящим продолжением — не развилка
        var fork = new QuestChains([L(1), again, L(3, previous: [1])]).Path(1, null, None);
        Assert.Equal([1, 3], fork.Links);
        Assert.Equal(QuestChainEnd.End, fork.End);
    }

    [Fact]
    public void Quest_without_links_is_alone()
    {
        var chains = new QuestChains([L(1)]);

        Assert.Equal([5], chains.Path(5, null, None).Links);
    }

    [Fact]
    public void Choice_names_branches_of_unchosen_fork_only()
    {
        // После 1 — 2 → 4 и 3 → 5; 6 — после 2 без развилки
        var chains = new QuestChains([L(1), L(2, previous: [1]), L(3, previous: [1]), L(4, previous: [2]), L(5, previous: [3]), L(6, previous: [4])]);

        Assert.Equal([2, 3], chains.Choice(2, null, new HashSet<int> { 1 }));
        Assert.Null(chains.Choice(2, null, new HashSet<int> { 1, 3 }));
        Assert.Null(chains.Choice(6, null, new HashSet<int> { 1 }));
    }
}
