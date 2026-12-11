using System.Collections.Generic;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.Session;
using Notes.Core.World;
using Notes.Tests.Fakes;
using Notes.Tests.World;
using Xunit;

namespace Notes.Tests.Session;

/// <summary>Сделки у торговца (как у агента): разговор, покупка, надеть, окно закрыть — на подставном мире.</summary>
public class ShopDealTests
{
    private readonly ShopReaderTests _shop = new();
    private readonly FakeWorld _world = new() { Level = 10, Class = 4, Stats = new HostStats(10, 5, 10, 10), Money = 1000 };
    private readonly List<string> _acted = [];
    private readonly Dictionary<uint, int> _prices = new() { [ShopReaderTests.SwordTid] = 85, [ShopReaderTests.ArmorTid] = 420 };

    // Игра понарошку: покупка кладёт в сумку и берёт деньги, «надеть» — из сумки на место
    private AgentResult Act(GameAction action)
    {
        _acted.Add(action.Name);
        switch (action)
        {
            case NpcBuyAction buy:
                foreach (var (tid, _, count) in buy.Goods)
                {
                    _world.Bag.Add(new InventoryItem(_world.Bag.Count + 10, tid, 0, count, null, null) { Name = $"tid {tid}" });
                    _world.Money -= _prices[tid] * count;
                }
                break;
            case EquipItemAction equip:
                _world.Bag.RemoveAll(i => i.Slot == equip.Item.Slot);
                _world.Equipment.RemoveAll(i => i.Slot == equip.EquipSlot);
                _world.Equipment.Add(equip.Item with { Slot = equip.EquipSlot });
                break;
        }
        return new AgentResult(true, action.Name + ": ✓");
    }

    private GearCatalog? _catalog;

    // Один справочник на все сделки, как у подключения: в нём и снятое ботом
    private ShopDeal Deal()
    {
        var shops = _shop.Reader();
        _catalog ??= new GearCatalog(shops.Gear, _ => [], tid => tid == ValuableTid ? 7 : 0);
        return new(Act, _world.Snapshot, shops, _catalog);
    }

    // tid вещи с цветным названием (как зелёный меч)
    private const uint ValuableTid = 14900;

    private NpcInfo Seller(float distance = 3)
    {
        var npc = new NpcInfo(0x80100001, 0x80100001, NpcKind.Npc, NpcState.Standing, 0, new Position(distance, 0, 0), "Швея", 0)
            { Shop = _shop.Reader().Goods(ShopReaderTests.NpcRecord) };
        _world.Npcs.Add(npc);
        return _world.Snapshot().Npcs.Single();
    }

    [Fact]
    public void UpgradeBuysAndWearsBetterGearOnly()
    {
        // Надет меч лучше лавочного — его не трогаем; место доспеха пустое — покупаем и надеваем
        _world.Equipment.Add(new InventoryItem(0, ShopReaderTests.SwordTid, 0, 1, null, null) { Name = "такой же меч" });

        var result = Deal().Upgrade(Seller(), buy: true);

        Assert.True(result.Ok, result.Text);
        Assert.Equal(["разговор с NPC", "купить «Броня-бригантина»", "надеть tid 133 (ячейка 10 → 4)", "закрыть окно NPC"], _acted);
        Assert.Contains(_world.Equipment, i => i.Slot == 4 && i.Tid == ShopReaderTests.ArmorTid);
        Assert.Equal(580, _world.Money);
    }

    [Fact]
    public void UpgradeWithoutBuyOnlyTells()
    {
        var result = Deal().Upgrade(Seller(), buy: false);

        Assert.True(result.Ok);
        Assert.StartsWith("купил бы:", result.Text);
        Assert.Empty(_acted);
    }

    [Fact]
    public void NothingBoughtWhenNotEnoughMoney()
    {
        _world.Money = 50;

        var result = Deal().Upgrade(Seller(), buy: true);

        Assert.Contains("ничего нет", result.Text);
        Assert.Empty(_acted);
    }

    [Fact]
    public void FarSellerIsRefused()
    {
        var result = Deal().Buy(Seller(distance: 20), ShopReaderTests.SwordTid, 1);

        Assert.False(result.Ok);
        Assert.Contains("approach", result.Text);
        Assert.Empty(_acted);
    }

    [Fact]
    public void BuyTalksBuysAndClosesDialog()
    {
        var result = Deal().Buy(Seller(), ShopReaderTests.SwordTid, 2);

        Assert.True(result.Ok, result.Text);
        Assert.Equal(["разговор с NPC", "купить 2 × Парные мечи", "закрыть окно NPC"], _acted);
        Assert.Contains("1000 → 830", result.Text);
    }

    [Fact]
    public void SellTalksSellsAndClosesDialog()
    {
        var item = new InventoryItem(5, 12515, 0, 1, null, null) { Name = "Шлем", Price = 55 };
        _world.Bag.Add(item);

        var result = Deal().Sell(Seller(), [(item, 1)]);

        Assert.True(result.Ok, result.Text);
        Assert.Equal("разговор с NPC", _acted[0]);
        Assert.StartsWith("продать", _acted[1]);
        Assert.Equal("закрыть окно NPC", _acted[2]);
    }
}
