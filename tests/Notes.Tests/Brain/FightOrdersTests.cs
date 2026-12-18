using System.Linq;
using Notes.Core.Brain;
using Xunit;

namespace Notes.Tests.Brain;

/// <summary>Доска заявок на бой: одна заявка на хозяина, снять можно только свою, порядок по важности.</summary>
public class FightOrdersTests
{
    private sealed class Owner(string name) : IBehavior
    {
        public string Name => name;
        public string? Status => null;
        public bool Tick(BrainContext c) => false;
        public void OnOutcome(BrainContext c, Notes.Core.Actions.ActionOutcome outcome) { }
        public void Reset() { }
    }

    private readonly Owner _a = new("а"), _b = new("б");
    private readonly FightOrders _orders = new();

    private uint[] Wids(uint current = 0) => _orders.ByImportance(current).Select(o => o.Wid).ToArray();

    [Fact]
    public void Empty_NothingAsked()
    {
        Assert.False(_orders.Any);
        Assert.Empty(Wids());
        Assert.Null(_orders.Of(_a));
    }

    [Fact]
    public void OneOrderPerOwner_SecondReplacesFirst()
    {
        _orders.Ask(new FightOrder(_a, 1, FightRank.Own));
        _orders.Ask(new FightOrder(_a, 2, FightRank.Own));

        Assert.Equal([2u], Wids());
        Assert.Equal(2u, _orders.Of(_a)!.Wid);
    }

    [Fact]
    public void Withdraw_RemovesOnlyOwn()
    {
        _orders.Ask(new FightOrder(_a, 1, FightRank.Own));
        _orders.Ask(new FightOrder(_b, 2, FightRank.Together));

        _orders.Withdraw(_a);

        Assert.Equal([2u], Wids());
        Assert.Null(_orders.Of(_a));
        Assert.NotNull(_orders.Of(_b));
    }

    [Fact]
    public void Order_TogetherBeforeOwn()
    {
        _orders.Ask(new FightOrder(_a, 1, FightRank.Own));
        _orders.Ask(new FightOrder(_b, 2, FightRank.Together));

        Assert.Equal([2u, 1u], Wids());
    }

    [Fact]
    public void SameRank_EarlierOrderFirst_AndRepeatedAskKeepsPlace()
    {
        _orders.Ask(new FightOrder(_a, 1, FightRank.Own));
        _orders.Ask(new FightOrder(_b, 2, FightRank.Own));
        // Проситель повторяет ту же просьбу каждый ход — место в очереди не теряет
        _orders.Ask(new FightOrder(_a, 1, FightRank.Own));

        Assert.Equal([1u, 2u], Wids());

        // Другой моб — новая заявка, встаёт в конец
        _orders.Ask(new FightOrder(_a, 3, FightRank.Own));
        Assert.Equal([2u, 3u], Wids());
    }

    [Fact]
    public void SameRank_MobAlreadyFoughtFirst()
    {
        _orders.Ask(new FightOrder(_a, 1, FightRank.Own));
        _orders.Ask(new FightOrder(_b, 2, FightRank.Own));

        Assert.Equal([2u, 1u], Wids(current: 2));
    }

    [Fact]
    public void Leads_NoForeignOrderMoreImportant()
    {
        Assert.True(_orders.Leads(_a, FightRank.Own));

        _orders.Ask(new FightOrder(_b, 2, FightRank.Own));
        Assert.True(_orders.Leads(_a, FightRank.Own));

        _orders.Ask(new FightOrder(_b, 2, FightRank.Together));
        Assert.False(_orders.Leads(_a, FightRank.Own));
        Assert.True(_orders.Leads(_b, FightRank.Together));
    }

    [Fact]
    public void Clear_EmptiesBoard()
    {
        _orders.Ask(new FightOrder(_a, 1, FightRank.Own));
        _orders.Clear();

        Assert.False(_orders.Any);
    }
}
