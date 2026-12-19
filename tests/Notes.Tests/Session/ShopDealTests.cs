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
    public void TakenOffByUpgradeIsNeverSold()
    {
        // Надет простой доспех хуже лавочного: замена, снятый остаётся в сумке — продать его бот не даёт
        _world.Equipment.Add(new InventoryItem(0, ShopReaderTests.SwordTid, 0, 1, null, null) { Name = "такой же меч" });
        _world.Equipment.Add(new InventoryItem(4, 999, 0, 1, null, null) { Name = "Старый доспех" });
        _catalog = new GearCatalog(tid => tid == 999 ? new GearInfo(999, "Старый доспех", GearKind.Armor, 4) { Defence = 1 } : _shop.Reader().Gear(tid),
            _ => [], _ => 0);

        var seller = Seller();
        var upgrade = Deal().Upgrade(seller, buy: true);
        Assert.True(upgrade.Ok, upgrade.Text);
        Assert.Contains(999u, _catalog.TakenOff);

        var old = new InventoryItem(11, 999, 0, 1, null, null) { Name = "Старый доспех", Price = 10 };
        _world.Bag.Add(old);
        _acted.Clear();
        var sell = Deal().Sell(seller, [(old, 1)]);

        Assert.False(sell.Ok);
        Assert.Contains("снята ботом", sell.Text);
        Assert.Empty(_acted);
    }

    [Fact]
    public void ValuableIsNeverSold()
    {
        // Цветное название, свойства, камни, создатель — каждое отдельно не даёт продать
        var items = new[]
        {
            new InventoryItem(5, ValuableTid, 0, 1, null, null) { Name = "Зелёный меч", Price = 500, Wearable = true },
            new InventoryItem(6, 777, 0, 1, null, null) { Name = "Шлем со свойством", Addons = [new(441, [3])] },
            new InventoryItem(7, 778, 0, 1, null, null) { Name = "Шлем с камнем", Sockets = [2001] },
            new InventoryItem(8, 779, 0, 1, null, null) { Name = "Сделанный шлем", Maker = "Мастер" },
        };
        _world.Bag.AddRange(items);
        var seller = Seller();

        foreach (var item in items)
        {
            var result = Deal().Sell(seller, [(item, 1)]);
            Assert.False(result.Ok);
            Assert.Contains("ценная", result.Text);
        }
        Assert.Empty(_acted);
    }

    [Fact]
    public void SellActionRefusesWhatToKeep()
    {
        // Последний рубеж — само действие: что нельзя продавать, не шлёт
        var item = new InventoryItem(5, ValuableTid, 0, 1, null, null) { Name = "Зелёный меч" };
        _world.Bag.Add(item);

        var action = new NpcSellAction([(item, 1)], i => i.Tid == ValuableTid ? "ценная" : null);

        Assert.Contains("не продаю «Зелёный меч»: ценная", action.Precondition(_world.Snapshot()));
        Assert.Null(new NpcSellAction([(item, 1)], _ => null).Precondition(_world.Snapshot()));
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

    // Окно не открылось (сервер не ответил на «привет») — «привет» ещё раз, покупку вслепую не шлём; так и нет — не вышло
    [Fact]
    public void WindowNotOpened_HelloAgain_NoBlindBuy()
    {
        _world.NpcDialogOpen = false;

        var result = Deal().Buy(Seller(), ShopReaderTests.SwordTid, 2);

        Assert.False(result.Ok);
        Assert.Contains("не открылось (3 раза)", result.Text);
        Assert.Equal(["разговор с NPC", "разговор с NPC", "разговор с NPC"], _acted);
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
