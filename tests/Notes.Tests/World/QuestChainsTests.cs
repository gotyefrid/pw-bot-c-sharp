using System.Collections.Generic;
using Notes.Core.World;
using Xunit;

namespace Notes.Tests.World;

/// <summary>Цепочки заданий по связям «следующее после сдачи» и «предыдущие».</summary>
public class QuestChainsTests
{
    private static readonly HashSet<int> None = [];

    private static QuestLink L(int id, int next = 0, int[]? previous = null, bool any = false, int[]? classes = null)
        => new(id, next, previous ?? [], any, classes ?? []);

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

        Assert.Equal([1, 2, 3], chains.Path(1, null, None).Links);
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
    public void Merge_needs_both_branches_before()
    {
        var chains = new QuestChains([L(1), L(2), L(3, previous: [1, 2])]);

        Assert.Equal([1, 2, 3], chains.Path(3, null, None).Links);
    }

    [Fact]
    public void Any_previous_takes_the_done_one_or_shows_choices_aside()
    {
        var chains = new QuestChains([L(1), L(2), L(3, previous: [1, 2], any: true)]);

        var open = chains.Path(3, null, None);
        Assert.Equal([3], open.Links);
        Assert.Equal([1, 2], open.Side);

        Assert.Equal([2, 3], chains.Path(3, null, new HashSet<int> { 2 }).Links);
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

    [Fact]
    public void Quest_without_links_is_alone()
    {
        var chains = new QuestChains([L(1)]);

        Assert.Equal([5], chains.Path(5, null, None).Links);
    }
}
