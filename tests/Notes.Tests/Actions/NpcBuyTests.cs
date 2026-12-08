using Notes.Core.Actions;
using Notes.Core.World;
using Notes.Tests.Fakes;
using Xunit;

namespace Notes.Tests.Actions;

/// <summary>Купить у NPC: когда покупка считается сделанной.</summary>
public class NpcBuyTests
{
    private readonly FakeWorld _world = new() { Money = 1000 };

    [Fact]
    public void Bought_when_item_appeared_and_money_went_down()
    {
        var buy = new NpcBuyAction([(47u, 8, 1)]);
        var start = _world.Snapshot();
        Assert.Equal(VerdictKind.Pending, buy.Check(start, _world.Snapshot()).Kind);

        _world.Bag.Add(new InventoryItem(2, 47, 0, 1, null, null));
        _world.Money = 830;
        var verdict = buy.Check(start, _world.Snapshot());

        Assert.Equal(VerdictKind.Confirmed, verdict.Kind);
        Assert.Equal("деньги 1000 → 830", verdict.Details);
    }

    [Fact]
    public void Stack_must_grow_by_all_bought()
    {
        // Стрелы ложатся на ту же стопку: ждём, пока прибавятся все
        _world.Bag.Add(new InventoryItem(3, 410, 0, 100, null, null));
        var buy = new NpcBuyAction([(410u, 192, 50)]);
        var start = _world.Snapshot();

        _world.Bag[0] = _world.Bag[0] with { Count = 120 };
        _world.Money = 900;
        Assert.Equal(VerdictKind.Pending, buy.Check(start, _world.Snapshot()).Kind);

        _world.Bag[0] = _world.Bag[0] with { Count = 150 };
        Assert.Equal(VerdictKind.Confirmed, buy.Check(start, _world.Snapshot()).Kind);
    }

    [Fact]
    public void Money_unchanged_is_not_bought_yet()
    {
        var buy = new NpcBuyAction([(47u, 8, 1)]);
        var start = _world.Snapshot();

        _world.Bag.Add(new InventoryItem(2, 47, 0, 1, null, null));

        Assert.Equal(VerdictKind.Pending, buy.Check(start, _world.Snapshot()).Kind);
    }
}
