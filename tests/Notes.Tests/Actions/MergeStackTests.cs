using System.Linq;
using Notes.Core.Actions;
using Notes.Core.World;
using Notes.Tests.Fakes;
using Xunit;

namespace Notes.Tests.Actions;

/// <summary>Слить стопки одного предмета в сумке: какие пары находятся, что отправляется и когда считается сделанным.</summary>
public class MergeStackTests
{
    private readonly FakeWorld _world = new();
    private readonly FakeActions _calls = new();

    private static InventoryItem Item(int slot, uint tid, int count, int max) => new(slot, tid, 8, count, null, null) { MaxCount = max };

    [Fact]
    public void SmallStackGoesOntoFullerOne()
    {
        var merge = BagStacks.Next([Item(12, 7733, 9, 100), Item(15, 7733, 4, 100), Item(3, 7713, 5, 100)]);

        Assert.NotNull(merge);
        Assert.Equal((15, 12, 4), (merge.From.Slot, merge.To.Slot, merge.Count));
    }

    [Fact]
    public void MovesOnlyWhatFits()
    {
        var merge = BagStacks.Next([Item(13, 7732, 8, 10), Item(14, 7732, 3, 10)]);

        Assert.NotNull(merge);
        Assert.Equal((14, 13, 2), (merge.From.Slot, merge.To.Slot, merge.Count));
    }

    [Fact]
    public void FullStacksAndUnstackableAndUnknownAreLeftAlone()
    {
        Assert.Null(BagStacks.Next([Item(13, 7732, 10, 10), Item(14, 7732, 10, 10)]));
        Assert.Null(BagStacks.Next([Item(28, 13633, 1, 1), Item(29, 13633, 1, 1)]));
        Assert.Null(BagStacks.Next([Item(28, 13633, 1, 0), Item(29, 13633, 1, 0)]));
    }

    [Fact]
    public void PlanMergesThreeStacksIntoOne()
    {
        var plan = BagStacks.Plan([Item(1, 5, 3, 100), Item(2, 5, 2, 100), Item(3, 5, 1, 100)]);

        Assert.Equal([(3, 1, 1), (2, 1, 2)], plan.Select(m => (m.From.Slot, m.To.Slot, m.Count)));
    }

    [Fact]
    public void ActionSendsBagMoveAndIsDoneWhenTargetGrows()
    {
        _world.Bag.Add(Item(12, 7733, 9, 100));
        _world.Bag.Add(Item(15, 7733, 4, 100));
        var start = _world.Snapshot();
        var action = new MergeStackAction(BagStacks.Next(start.Inventory)!);

        Assert.Null(action.Precondition(start));
        Assert.True(action.Send(new GameControl(_calls), start).Ok);
        Assert.Equal(["bag-move 15 12 4"], _calls.Calls);
        Assert.Equal(Verdict.Pending, action.Check(start, _world.Snapshot()));

        _world.Bag.Clear();
        _world.Bag.Add(Item(12, 7733, 13, 100));
        Assert.Equal(Verdict.Confirmed(), action.Check(start, _world.Snapshot()));
    }

    [Fact]
    public void RefusedWhenTargetCellHoldsOtherItem()
    {
        _world.Bag.Add(Item(12, 7733, 9, 100));
        _world.Bag.Add(Item(15, 7733, 4, 100));
        var action = new MergeStackAction(BagStacks.Next(_world.Snapshot().Inventory)!);

        _world.Bag.RemoveAt(0);
        _world.Bag.Add(Item(12, 1, 1, 100));
        Assert.NotNull(action.Precondition(_world.Snapshot()));
    }
}
