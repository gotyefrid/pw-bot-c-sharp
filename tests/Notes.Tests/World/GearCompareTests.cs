using System.Collections.Generic;
using System.Linq;
using Notes.Core.World;
using Notes.Tests.Fakes;
using Xunit;

namespace Notes.Tests.World;

/// <summary>
/// «Лучше ли надетого» для этого перса: что важно, зависит от класса; ни один важный показатель не ниже, хотя бы один выше; надеть
/// можно. Ценные вещи, сломанные, «спорно».
/// </summary>
public class GearCompareTests
{
    private const int Werewolf = 4, Druid = 3;

    private static GearInfo Weapon(uint tid, int low, int high, int level = 1, int strength = 0, uint classes = 0xFFF, int magic = 0)
        => new(tid, $"оружие {tid}", GearKind.Weapon, 0)
        {
            DamageLow = low, DamageHigh = high, MagicDamageLow = magic, MagicDamageHigh = magic, Level = level, Strength = strength,
            Classes = classes,
        };

    private static GearInfo Armor(uint tid, int slot, int defence, int magic = 0, int hp = 0)
        => new(tid, $"броня {tid}", GearKind.Armor, slot) { Defence = defence, MagicDefence = magic, Hp = hp, Classes = 0xFFF };

    private static FakeWorld Host(int cls = Werewolf) => new() { Level = 10, Class = cls, Stats = new HostStats(10, 5, 10, 7), Money = 5000 };

    private static ShopGood Good(GearInfo gear, int index, int price)
        => new(0, "вкладка", index, index, gear.Tid, gear.Name) { Gear = gear, Price = price };

    // Справочник: вещи по tid, свойства — из словаря «tid → тексты», цвета — «tid → номер»
    private static GearCatalog Catalog(IEnumerable<GearInfo> gear, Dictionary<uint, string[]>? addons = null, Dictionary<uint, int>? colors = null)
    {
        var byTid = gear.ToDictionary(g => g.Tid);
        return new GearCatalog(tid => byTid.TryGetValue(tid, out var g) ? g : null,
            item => addons is not null && addons.TryGetValue(item.Tid, out var a) ? a : [],
            tid => colors is not null && colors.TryGetValue(tid, out var c) ? c : 0);
    }

    private static GearCatalog Catalog(params GearInfo[] gear) => Catalog(gear, null);

    private static InventoryItem Worn(uint tid, int slot, string name = "надетое", int durability = 5000, int max = 5000)
        => new(slot, tid, 0, 1, null, null) { Name = name, Durability = durability, MaxDurability = max };

    [Fact]
    public void SamePairIsBetterForWerewolfAndWorseForDruid()
    {
        // Надет магический меч (физ. 10, маг. 50), в лавке секира (физ. 80, маг. 0): оборотню важна физ. атака, друиду — магическая
        var sword = Weapon(1, 10, 10, magic: 50);
        var axe = Weapon(2, 70, 90);
        foreach (var (cls, verdict) in new[] { (Werewolf, GearVerdict.Better), (Druid, GearVerdict.Worse) })
        {
            var world = Host(cls);
            world.Equipment.Add(Worn(1, 0, "Магический меч"));

            var offer = Assert.Single(GearCompare.Offers([Good(axe, 1, 100)], world.Snapshot(), Catalog(sword, axe)));

            Assert.Equal(verdict, offer.Verdict);
        }
    }

    [Fact]
    public void ImportantStatsDependOnClass()
    {
        Assert.Contains("атака", GearCompare.Important(Werewolf)!);
        Assert.Contains("сила", GearCompare.Important(0)!);
        Assert.Contains("ловкость", GearCompare.Important(6)!);
        Assert.Contains("маг. атака", GearCompare.Important(Druid)!);
        Assert.Contains("мана", GearCompare.Important(7)!);
        Assert.DoesNotContain("атака", GearCompare.Important(1)!);
        Assert.All(new[] { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9 }, c => Assert.Contains("здоровье", GearCompare.Important(c)!));
        Assert.Null(GearCompare.Important(null));
    }

    [Fact]
    public void BetterOnlyWhenNothingImportantIsLower()
    {
        var important = GearCompare.Important(Werewolf)!;
        var worn = new GearScore { Defence = 34, MagicDefence = 75 };

        Assert.Equal(GearVerdict.Better, GearCompare.Compare(new GearScore { Defence = 62, MagicDefence = 125 }, worn, important));
        // Защита выше, но маг. защита ниже — спорно
        Assert.Equal(GearVerdict.Contested, GearCompare.Compare(new GearScore { Defence = 40, MagicDefence = 50 }, worn, important));
        Assert.Equal(GearVerdict.Worse, GearCompare.Compare(new GearScore { Defence = 30, MagicDefence = 75 }, worn, important));
        Assert.Equal(GearVerdict.Same, GearCompare.Compare(worn, worn, important));
        // Мана оборотню не важна — «лучше» не делает
        Assert.Equal(GearVerdict.Same, GearCompare.Compare(worn with { Mp = 100 }, worn, important));
    }

    [Fact]
    public void AddonsCountIncludingStonesAndCombinedTexts()
    {
        // Секира с «Физическая атака +2», «Здоровье +30» и камнем; свойство из двух частей; стихия; отрицательное
        var axe = GearCompare.Score(Weapon(1, 35, 105), ["Здоровье +30", "Физическая атака +2", "Сила +1", "Защита +5, Физическая атака +3",
            "Защита от огня +7", "Сопротивляемость стихиям +2", "Мана -4", "Меткость +22"]);

        Assert.Equal(new[] { 75, 30, 1, 5, 17, -4 }, new[] { axe.Attack, axe.Hp, axe.Strength, axe.Defence, axe.MagicDefence, axe.Mp });

        // Магический меч владельца: своё свойство и два сапфира в ячейках — камни игра пишет в те же свойства
        var sword = GearCompare.Score(Weapon(2, 0, 0, magic: 100), ["Магическая атака +56", "Магическая атака +16", "Магическая атака +16"]);
        Assert.Equal(188, sword.MagicAttack);
        Assert.Empty(sword.Unknown);
    }

    [Fact]
    public void ContestedWhenSomethingBetterAndSomethingWorse()
    {
        // Новое оружие: атака выше на 12, но у надетого «Защита +30» — бот сам не меняет
        var world = Host();
        world.Equipment.Add(Worn(1, 0, "Секира"));
        var catalog = Catalog([Weapon(1, 60, 60), Weapon(2, 72, 72)], new() { [1] = ["Защита +30"] });

        var offer = Assert.Single(GearCompare.Offers([Good(Weapon(2, 72, 72), 1, 100)], world.Snapshot(), catalog));

        Assert.Equal(GearVerdict.Contested, offer.Verdict);
        Assert.False(offer.Better);
        Assert.Contains("атака +12, защита −30", offer.Why);
        Assert.Empty(GearCompare.Best([offer], money: 1000));
    }

    [Fact]
    public void BrokenWornGivesNothing()
    {
        // Надетая броня с прочностью 0 — любая рабочая в это место лучше, даже слабее по числам
        var world = Host();
        world.Equipment.Add(Worn(12517, 4, "Крепкий доспех", durability: 0));
        var catalog = Catalog(Armor(12517, 4, 300, 500, 100), Armor(133, 4, 20));

        var offer = Assert.Single(GearCompare.Offers([Good(Armor(133, 4, 20), 1, 100)], world.Snapshot(), catalog));

        Assert.True(offer.Better);
        Assert.Contains("сломанной", offer.Why);
    }

    [Fact]
    public void BrokenItemFromBagIsWorse()
    {
        var world = Host();
        world.Bag.Add(Worn(133, 7, "Сломанный доспех", durability: 0) with { Slot = 7 });

        var offer = Assert.Single(GearCompare.Bag(world.Snapshot(), Catalog(Armor(133, 4, 62))));

        Assert.Equal(GearVerdict.Worse, offer.Verdict);
        Assert.Contains("сломана", offer.Why);
    }

    [Fact]
    public void ValuableIsColoredOrHasAddonsSocketsOrMaker()
    {
        var catalog = Catalog([], colors: new() { [14900] = 7, [36] = 0, [37] = 6, [5300] = 7 });
        InventoryItem Item(uint tid) => new(0, tid, 0, 1, null, null) { Wearable = true };

        Assert.Equal("цвет названия", GearCompare.Valuable(Item(14900), catalog));
        // Цветная яшма — не вещь: цвет её ценной не делает
        Assert.Null(GearCompare.Valuable(Item(5300) with { Wearable = false }, catalog));
        Assert.Null(GearCompare.Valuable(Item(36), catalog));
        // Серый — не ценный
        Assert.Null(GearCompare.Valuable(Item(37), catalog));
        Assert.Equal("свойства", GearCompare.Valuable(Item(36) with { Addons = [new ItemAddon(441, [3])] }, catalog));
        Assert.Equal("камни", GearCompare.Valuable(Item(36) with { Sockets = [2001, 0] }, catalog));
        Assert.Equal("ячейки", GearCompare.Valuable(Item(36) with { Sockets = [0] }, catalog));
        Assert.Equal("создатель", GearCompare.Valuable(Item(36) with { Maker = "Мастер" }, catalog));
    }

    [Fact]
    public void ValuableWornSwordIsReplacedOnlyByBetterInEverything()
    {
        // Друид в зелёном мече с двумя сапфирами и создателем: маг. атака 100 + 56 + 16 + 16 = 188
        var world = Host(Druid);
        world.Equipment.Add(Worn(14900, 0, "Меч Древних лесов") with { Sockets = [2001, 2001], Maker = "Мастер", Addons = [new(1, [56])] });
        var sword = Weapon(14900, 0, 0, magic: 100);
        var strongerBase = Weapon(500, 0, 0, magic: 150);
        var muchStronger = Weapon(501, 0, 0, magic: 200);
        var catalog = Catalog([sword, strongerBase, muchStronger],
            new() { [14900] = ["Магическая атака +56", "Магическая атака +16", "Магическая атака +16"] }, new() { [14900] = 7 });

        var offers = GearCompare.Offers([Good(strongerBase, 1, 100), Good(muchStronger, 2, 100)], world.Snapshot(), catalog);

        // Сам по себе сильнее меча без свойств, но с камнями и свойством надетый лучше — хуже; второй лучше по всему важному
        Assert.Equal(new[] { GearVerdict.Worse, GearVerdict.Better }, offers.Select(o => o.Verdict));
        Assert.Equal("цвет названия, свойства, камни, создатель", offers[0].CurrentValuable);
    }

    [Fact]
    public void UnknownAddonOfWornMakesContested()
    {
        // У надетой заточка (номер без текста) — её вклад не посчитать: замена только «спорно»
        var world = Host();
        world.Equipment.Add(Worn(1, 0, "Заточенная секира"));
        var catalog = Catalog([Weapon(1, 50, 50), Weapon(2, 90, 90)], new() { [1] = ["свойство 1820: 3/1"] });

        var offer = Assert.Single(GearCompare.Offers([Good(Weapon(2, 90, 90), 1, 100)], world.Snapshot(), catalog));

        Assert.Equal(GearVerdict.Contested, offer.Verdict);
        Assert.Contains("не посчитано", offer.Why);
    }

    [Fact]
    public void KeepValuableAndTakenOff()
    {
        var catalog = Catalog([], colors: new() { [14900] = 7 });
        var plain = new InventoryItem(3, 36, 0, 1, null, null) { Wearable = true };

        Assert.Null(GearCompare.Keep(plain, catalog));
        Assert.Contains("ценная", GearCompare.Keep(plain with { Tid = 14900 }, catalog));
        catalog.TakenOff.Add(36);
        Assert.Contains("снята", GearCompare.Keep(plain, catalog));
    }

    // Базовая атака украшения из записи — в счёт, как у оружия; у брони этих полей нет
    [Fact]
    public void DecorationBaseAttackCounts()
    {
        var ring = new GearInfo(1, "кольцо", GearKind.Decoration, 9) { DamageLow = 4, DamageHigh = 8, MagicDamageLow = 2, MagicDamageHigh = 6, Defence = 3 };

        Assert.Equal((6, 4, 3), (GearCompare.Score(ring).Attack, GearCompare.Score(ring).MagicAttack, GearCompare.Score(ring).Defence));
        Assert.Equal(0, GearCompare.Score(ring with { Kind = GearKind.Armor }).Attack);
    }

    [Fact]
    public void BagAndRewardsAreJudgedTheSameWay()
    {
        var world = Host();
        world.Equipment.Add(Worn(1, 0, "Секира"));
        // В сумке — секира сильнее со своим свойством; в награде — слабее
        world.Bag.Add(new InventoryItem(5, 2, 0, 1, null, null) { Name = "Секира из сумки", Addons = [new(1, [10])] });
        world.Quests = [new QuestInfo(10, "Испытание", 0, QuestGoals.Kill, 0, [], []) { RewardChoices = [[new RewardItem(3, 1)], [new RewardItem(8647, 5)]] }];
        var catalog = Catalog([Weapon(1, 50, 50), Weapon(2, 50, 50), Weapon(3, 40, 40)], new() { [2] = ["Физическая атака +10"] });

        var bag = Assert.Single(GearCompare.Bag(world.Snapshot(), catalog));
        var reward = Assert.Single(GearCompare.Rewards(world.Snapshot(), catalog));

        Assert.Equal(GearVerdict.Better, bag.Verdict);
        Assert.Equal(5, bag.Item!.Slot);
        Assert.Equal((10, 1, GearVerdict.Worse), (reward.Quest.Id, reward.Choice, reward.Offer.Verdict));
    }

    [Fact]
    public void CannotWearForClassLevelOrStats()
    {
        var host = Host().Snapshot().Host;

        Assert.Null(GearCompare.CannotWear(Weapon(1, 1, 2, level: 10, strength: 10), host));
        Assert.Contains("оборотень", GearCompare.CannotWear(Weapon(1, 1, 2, classes: 0xFFF & ~(1u << Werewolf)), host));
        Assert.Contains("уровень 11", GearCompare.CannotWear(Weapon(1, 1, 2, level: 11), host));
        Assert.Contains("сила 11 (у перса 10)", GearCompare.CannotWear(Weapon(1, 1, 2, strength: 11), host));
    }

    [Fact]
    public void UnknownClassOrStatsMeanCannotWear()
    {
        var world = Host();
        world.Class = null;
        Assert.NotNull(GearCompare.CannotWear(Weapon(1, 1, 2), world.Snapshot().Host));

        world = Host();
        world.Stats = null;
        Assert.NotNull(GearCompare.CannotWear(Weapon(1, 1, 2), world.Snapshot().Host));
    }

    [Fact]
    public void OffersCompareWithWornInSameSlot()
    {
        var world = Host();
        world.Equipment.Add(Worn(12517, 4, "Тяжелый железный доспех"));
        var goods = new[]
        {
            Good(Armor(133, 4, 62, 125), 1, 400),
            Good(Armor(142, 4, 27, 200), 9, 400),
            // На пустое место — любая, что что-то даёт
            Good(Armor(221, 7, 27, 50), 64, 140),
            // Сила 23 у перса нет
            Good(Weapon(39, 50, 118, strength: 23), 2, 3120),
        };

        var offers = GearCompare.Offers(goods, world.Snapshot(), Catalog(Armor(12517, 4, 34, 75)));

        Assert.Equal(new[] { true, false, true, false }, offers.Select(o => o.Better));
        Assert.Contains("защита +28", offers[0].Why);
        Assert.Contains("место пустое", offers[2].Why);
        Assert.Contains("сила 23", offers[3].CannotWear);
    }

    [Fact]
    public void WornThatIsNotGearIsNeverReplaced()
    {
        var world = Host();
        world.Equipment.Add(new InventoryItem(4, 999, 0, 1, null, null) { Name = "Наряд" });

        var offer = Assert.Single(GearCompare.Offers([Good(Armor(133, 4, 62, 125), 1, 400)], world.Snapshot(), Catalog()));

        Assert.False(offer.Better);
        Assert.Contains("не сравнить", offer.Why);
    }

    [Fact]
    public void BestPerSlotIsStrongestAffordable()
    {
        var world = Host();
        var goods = new[]
        {
            Good(Armor(221, 7, 27, 50), 64, 140),
            Good(Armor(222, 7, 75, 150), 65, 680),
            Good(Armor(223, 7, 120, 200), 66, 9000),
            Good(Armor(133, 4, 62, 125), 1, 400),
        };
        var offers = GearCompare.Offers(goods, world.Snapshot(), Catalog());

        var best = GearCompare.Best(offers, money: 1000);

        // Сапоги за 9000 не по карману — из остальных самые крепкие; доспех — на своё место
        Assert.Equal(new uint[] { 133, 222 }, best.Select(o => o.Good.Tid));
    }

    [Fact]
    public void BestWeaponForCasterIsByMagicAttack()
    {
        var goods = new[] { Good(Weapon(1, 90, 90, magic: 10), 1, 100), Good(Weapon(2, 10, 10, magic: 40), 2, 100) };

        var best = GearCompare.Best(GearCompare.Offers(goods, Host(Druid).Snapshot(), Catalog()), money: 1000);

        Assert.Equal(2u, Assert.Single(best).Good.Tid);
    }

    [Fact]
    public void PriceUnknownIsNotBought()
    {
        var good = Good(Armor(133, 4, 62, 125), 1, 400) with { Price = null };
        var offers = GearCompare.Offers([good], Host().Snapshot(), Catalog());

        Assert.True(offers[0].Better);
        Assert.Empty(GearCompare.Best(offers, money: 1000));
    }
}
