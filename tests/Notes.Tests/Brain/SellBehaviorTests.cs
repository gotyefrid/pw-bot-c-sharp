using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.Brain;
using Notes.Core.Brain.Quests;
using Notes.Core.GameFiles;
using Notes.Core.Logging;
using Notes.Core.Profiles;
using Notes.Core.Settings;
using Notes.Core.World;
using Notes.Tests.Fakes;
using Xunit;

namespace Notes.Tests.Brain;

public sealed class SellBehaviorTests
{
    private const uint OldArmor = 900, NewArmor = 901, WornArmor = 902;

    private readonly FakeWorld _world = new() { BagSlots = 12, Class = 0 };
    private readonly FakeActions _actions = new() { Capabilities = Capabilities.All.Without(Capability.RemoteSell, "тест") };
    private readonly List<LogEntry> _log = [];
    private readonly BotSettings _settings = new();
    private GearCatalog? _catalog = new(tid => tid switch
    {
        OldArmor => new GearInfo(OldArmor, "Ветхий доспех", GearKind.Armor, 4) { Defence = 1 },
        NewArmor => new GearInfo(NewArmor, "Крепкий доспех", GearKind.Armor, 4) { Defence = 50 },
        WornArmor => new GearInfo(WornArmor, "Надетый доспех", GearKind.Armor, 4) { Defence = 10 },
        _ => null,
    }, _ => [], _ => 0);
    private QuestGuide? _guide;
    private IBotRunner? _brain;
    private BotMode _mode = BotMode.LevelUp;

    private sealed class ListSink(List<LogEntry> entries) : ILogSink
    {
        public void Write(LogEntry entry) => entries.Add(entry);
    }

    public SellBehaviorTests()
    {
        _settings.Target.KillMobs = false;
        _settings.Pet.Enabled = false;
        _settings.Potions.MpPercent = 0;
        _settings.Loot.SellNames = ["Предметы ДК", "Броня"];
        _world.Equipment.Add(new InventoryItem(4, WornArmor, 0, 1, null, null) { Name = "Надетый доспех" });
    }

    private IBotRunner Brain => _brain ??= BotModes.Create(_mode,
        new ActionRunner(new GameControl(_actions), NullLogger.Instance), new ClassSkills(), _settings,
        new Logger { MinLevel = LogLevel.Debug }.AddSink(new ListSink(_log)).For("мозг"), random: new Random(1), catalog: () => _catalog,
        quests: _guide);

    private void Tick(double seconds = 0.25) => Brain.Tick(_world.Wait(seconds).Snapshot());

    private static InventoryItem Item(int slot, uint tid, string name, string? group = "Предметы ДК", int price = 10)
        => new(slot, tid, 8, 1, null, null) { Name = name, Group = group, Price = price, MaxCount = 1 };

    // Сумка почти полна (12 ячеек, занято 9 — свободно 3): хлам в ячейке 0, остальное — гравий не из списка
    private void FillBag(params InventoryItem[] items)
    {
        _world.Bag.AddRange(items);
        for (var slot = items.Length; _world.Bag.Count < 9; slot++)
            _world.Bag.Add(Item(slot, 805, "Гравий", group: null));
    }

    private NpcInfo Vendor(float distance)
    {
        var npc = new NpcInfo(0x5000, 0x5000, NpcKind.Npc, NpcState.Standing, 0, new Position(distance, 0, 0), "Торговец", 0) { Tid = 2192, Shop = [] };
        _world.Npcs.Add(npc);
        return npc;
    }

    private string? Sell => _actions.Calls.FirstOrDefault(a => a.StartsWith("sell"));

    [Fact]
    public void AlmostFullBag_SellsListedJunkToVendorNearby()
    {
        Vendor(2);
        FillBag(Item(0, 8137, "Мягкое сухожилие"));

        for (var i = 0; i < 6; i++)
            Tick(0.5);

        Assert.Contains("npc-hello", _actions.Calls);
        Assert.Equal("sell 0x1", Sell);

        _world.Bag.RemoveAt(0);
        Tick();
        Assert.Equal("npc-back", _actions.Calls.Last());
        Assert.Contains(_log, e => e.Message.Contains("Продал торговцу Торговец: «Мягкое сухожилие» ×1"));
    }

    // В списке, но бережём: ценное, снятое ботом, лучше надетого, банка, корм, выбранное в банк — продаётся только хлам
    [Fact]
    public void NeverSellsValuableTakenOffBetterPotionFoodOrStashed()
    {
        _settings.Loot.StashNames = ["Карта жизни"];
        _settings.Loot.SellNames = ["Предметы ДК", "Броня", "Банки", "Корм пета", "Карта жизни"];
        _catalog!.TakenOff.Add(7001);
        Vendor(2);
        FillBag(
            Item(0, 8137, "Мягкое сухожилие"),
            Item(1, 8138, "Сухожилие с создателем") with { Maker = "Мастер" },
            Item(2, 7001, "Снятый пояс"),
            Item(3, NewArmor, "Крепкий доспех", "Броня"),
            Item(4, OldArmor, "Ветхий доспех", "Броня"),
            new InventoryItem(5, 3044, 8, 1, new PotionInfo(1, 100, 0, 0, 0), null) { Name = "Банка", Group = "Банки", Price = 5 },
            new InventoryItem(6, 3045, 8, 1, null, 10) { Name = "Корм", Group = "Корм пета", Price = 5 },
            Item(7, 36309, "Карта жизни", group: null));

        for (var i = 0; i < 6; i++)
            Tick(0.5);

        Assert.Equal("sell 0x1 4x1", Sell);
    }

    // Предмет нужен взятому заданию — не продаём, даже если он в списке
    [Fact]
    public void QuestItem_NeverSold()
    {
        _world.Quests = [new QuestInfo(1204, "Сухожилия", 0, QuestGoals.Collect, 0, [], [new QuestTarget(8137, 5, 1)])];
        Vendor(2);
        FillBag(Item(0, 8137, "Мягкое сухожилие"), Item(1, 8138, "Твёрдое сухожилие"));

        for (var i = 0; i < 6; i++)
            Tick(0.5);

        Assert.Equal("sell 1x1", Sell);
    }

    [Fact]
    public void PlentyOfRoom_DoesNotSell()
    {
        Vendor(2);
        _world.Bag.Add(Item(0, 8137, "Мягкое сухожилие"));

        for (var i = 0; i < 6; i++)
            Tick(0.5);

        Assert.Null(Sell);
        Assert.DoesNotContain("npc-hello", _actions.Calls);
    }

    [Fact]
    public void VendorFarAway_DoesNotGo()
    {
        Vendor(SellBehavior.VendorRange + 5);
        FillBag(Item(0, 8137, "Мягкое сухожилие"));

        for (var i = 0; i < 4; i++)
            Tick(0.5);

        Assert.Empty(_actions.Calls);
        Assert.Contains(_log, e => e.Message.Contains("торговца ближе 60 м нет"));
    }

    // Справочника вещей нет — не знаем, что ценное: не продаём ничего
    [Fact]
    public void WithoutCatalog_DoesNotSell()
    {
        _catalog = null;
        Vendor(2);
        FillBag(Item(0, 8137, "Мягкое сухожилие"));

        for (var i = 0; i < 6; i++)
            Tick(0.5);

        Assert.Empty(_actions.Calls);
    }

    [Fact]
    public void Attacked_DropsTheSaleAndClosesNpcWindow()
    {
        Vendor(2);
        FillBag(Item(0, 8137, "Мягкое сухожилие"));
        Tick();
        Assert.Contains("npc-hello", _actions.Calls);
        _world.NpcDialogOpen = true;

        _world.AddMob(0x80000001, "Волк", 3, targetWid: FakeWorld.HostWid, hp: 100);
        Tick();

        Assert.Null(Sell);
        Assert.Contains("npc-back", _actions.Calls);
        Assert.Contains(_log, e => e.Message.Contains("Напали — продажу бросаю"));
    }

    // Сервер покупает из сумки (проверено и включено в профиле): лавка сумки на месте — продать — закрыть, к торговцу не идёт
    [Fact]
    public void RemoteSell_SellsFromBagWithoutVendor()
    {
        _actions.Capabilities = Capabilities.All;
        FillBag(Item(0, 8137, "Мягкое сухожилие"));

        Tick();
        Assert.Equal("shop", _actions.Calls.Last());
        Tick(1);
        Assert.Equal("sell 0x1", _actions.Calls.Last());

        _world.Bag.RemoveAt(0);
        Tick();
        Tick();
        Assert.Equal("shop-close", _actions.Calls.Last());
        Assert.Contains(_log, e => e.Message.Contains("Продал из сумки: «Мягкое сухожилие» ×1"));
    }

    // Не вышло — с той же сумкой не пробует снова (иначе держал бы ход без конца)
    [Fact]
    public void Failed_DoesNotRetryWithSameBag()
    {
        Vendor(2);
        FillBag(Item(0, 8137, "Мягкое сухожилие"));

        // Торговец не покупает: вещь остаётся — три попытки, потом бросает
        for (var i = 0; i < 60; i++)
            Tick(0.5);
        var sells = _actions.Calls.Count(a => a.StartsWith("sell"));
        Assert.Equal(3, sells);

        for (var i = 0; i < 20; i++)
            Tick(1);
        Assert.Equal(sells, _actions.Calls.Count(a => a.StartsWith("sell")));
    }

    // По умолчанию не продаём ничего: список выбирает игрок
    [Fact]
    public void ByDefault_SellsNothing()
        => Assert.Empty(new BotSettings().Loot.SellNames);

    [Theory]
    [InlineData("Мягкое сухожилие", "Предметы ДК", true)]
    [InlineData("Гравий", null, false)]
    [InlineData("Карта жизни", null, false)]
    public void LootFilter_Sells_ByListExceptStashed(string name, string? group, bool sells)
    {
        var loot = new LootSettings { SellNames = ["Предметы ДК", "Карта жизни"], StashNames = ["Карта жизни"] };
        Assert.Equal(sells, LootFilter.Sells(loot, Item(0, 1, name, group)));
    }

    // Камни «Яшмы»: в очереди (своей или группы) или взята — не продаём, в любом режиме; иначе — обычный хлам. В «Бить мобов»
    // журнала в снимке нет — читаем отдельно; не прочитался — бережём
    [Theory]
    [InlineData("own", false)]
    [InlineData("group", false)]
    [InlineData("taken", false)]
    [InlineData("journal-unread", false)]
    [InlineData("read-taken", false)]
    [InlineData("read-none", true)]
    [InlineData("none", true)]
    public void PreparedStones_KeptWhileQuestWanted(string why, bool sold)
    {
        _mode = BotMode.FarmMobs;
        var jade = PreparedQuests.Embedded.For("comeback146").Single(q => q.Key == "jade");
        var (own, group) = (new QuestQueue(), new QuestQueue());
        if (why is "own" or "group")
            (why == "own" ? own : group).Add(jade.Ids.Last(), false, r => [r.Id], i => $"{i}");
        List<QuestInfo> taken = [new(jade.Ids.First(), "Камень", 0, QuestGoals.Parts, 0, [], [])];
        _world.Quests = why is "journal-unread" or "read-taken" or "read-none" ? null : why == "taken" ? taken : [];
        _guide = new QuestGuide(GuidePoints.Empty)
        {
            Prepared = [jade], Queue = _ => own, GroupQueue = _ => group,
            Journal = () => why == "read-taken" ? taken : why == "read-none" ? [] : null,
        };
        var stone = Item(0, jade.Stones.First(), "Белая яшма", "Предметы ДК");

        Assert.Equal(!sold, _guide.Kept(_world.Snapshot(), why == "group" ? "1" : "", [stone.Tid]).Contains(stone.Tid));
        if (why == "group")
            return;
        Vendor(2);
        FillBag(stone);
        for (var i = 0; i < 6; i++)
            Tick(0.5);
        Assert.Equal(sold, Sell is not null);
    }

    // Камни включённого подготовленного квеста не продаём и не убираем в банк, даже если они в списках
    [Fact]
    public void LootFilter_KeepsPreparedStones()
    {
        var loot = new LootSettings { SellNames = ["Яшма"], StashNames = [], StashToBank = true };
        var stone = Item(0, 1, "Белая яшма", "Яшма");
        Assert.True(LootFilter.Sells(loot, stone));
        Assert.False(LootFilter.Sells(loot, stone, [stone.Tid]));

        loot = new LootSettings { StashNames = ["Яшма"], StashToBank = true };
        Assert.True(LootFilter.Stashes(loot, stone));
        Assert.False(LootFilter.Stashes(loot, stone, [stone.Tid]));
    }
}
