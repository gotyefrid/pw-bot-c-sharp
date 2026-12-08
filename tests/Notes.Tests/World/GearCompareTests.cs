using System.Linq;
using Notes.Core.World;
using Notes.Tests.Fakes;
using Xunit;

namespace Notes.Tests.World;

/// <summary>«Лучше ли надетого» для танка: ни один показатель не ниже, хотя бы один выше; надеть можно.</summary>
public class GearCompareTests
{
    private const int Werewolf = 4;

    private static GearInfo Weapon(uint tid, int low, int high, int level = 1, int strength = 0, uint classes = 0xFFF)
        => new(tid, $"оружие {tid}", GearKind.Weapon, 0) { DamageLow = low, DamageHigh = high, Level = level, Strength = strength, Classes = classes };

    private static GearInfo Armor(uint tid, int slot, int defence, int magic = 0, int hp = 0)
        => new(tid, $"броня {tid}", GearKind.Armor, slot) { Defence = defence, MagicDefence = magic, Hp = hp, Classes = 0xFFF };

    private static FakeWorld Host() => new() { Level = 10, Class = Werewolf, Stats = new HostStats(10, 5, 10, 7), Money = 5000 };

    private static ShopGood Good(GearInfo gear, int index, int price)
        => new(0, "вкладка", index, index, gear.Tid, gear.Name) { Gear = gear, Price = price };

    [Fact]
    public void BetterOnlyWhenNothingIsLower()
    {
        var worn = new GearScore(Attack: 0, Defence: 34, MagicDefence: 75, Hp: 0);

        Assert.True(GearCompare.Better(new GearScore(0, 62, 125, 0), worn));
        // Защита выше, но маг. защита ниже — не лучше
        Assert.False(GearCompare.Better(new GearScore(0, 40, 50, 0), worn));
        // То же самое — не лучше
        Assert.False(GearCompare.Better(worn, worn));
    }

    [Fact]
    public void AddonsOfWornItemCount()
    {
        // Надета секира 35–105 с «Физическая атака +2» и «Здоровье +30»: у товара без свойств атака выше, а здоровья нет — не лучше
        var worn = GearCompare.Score(Weapon(1, 35, 105), ["Здоровье +30", "Физическая атака +2", "Сила +1"]);

        Assert.Equal(new GearScore(72, 0, 0, 30), worn);
        Assert.False(GearCompare.Better(GearCompare.Score(Weapon(2, 60, 100)), worn));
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
        world.Equipment.Add(new InventoryItem(4, 12517, 0, 1, null, null) { Name = "Тяжелый железный доспех" });
        var worn = Armor(12517, 4, 34, 75);
        var goods = new[]
        {
            Good(Armor(133, 4, 62, 125), 1, 400),
            Good(Armor(142, 4, 27, 200), 9, 400),
            // На пустое место — любая, что что-то даёт
            Good(Armor(221, 7, 27, 50), 64, 140),
            // Сила 23 у перса нет
            Good(Weapon(39, 50, 118, strength: 23), 2, 3120),
        };

        var offers = GearCompare.Offers(goods, world.Snapshot(), tid => tid == 12517 ? worn : null, _ => []);

        Assert.Equal(new[] { true, false, true, false }, offers.Select(o => o.Better));
        Assert.Contains("защита 34 → 62", offers[0].Why);
        Assert.Contains("место пустое", offers[2].Why);
        Assert.Contains("сила 23", offers[3].CannotWear);
    }

    [Fact]
    public void WornThatIsNotGearIsNeverReplaced()
    {
        var world = Host();
        world.Equipment.Add(new InventoryItem(4, 999, 0, 1, null, null) { Name = "Наряд" });

        var offer = Assert.Single(GearCompare.Offers([Good(Armor(133, 4, 62, 125), 1, 400)], world.Snapshot(), _ => null, _ => []));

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
        var offers = GearCompare.Offers(goods, world.Snapshot(), _ => null, _ => []);

        var best = GearCompare.Best(offers, money: 1000);

        // Сапоги за 9000 не по карману — из остальных самые крепкие; доспех — на своё место
        Assert.Equal(new uint[] { 133, 222 }, best.Select(o => o.Good.Tid));
    }

    [Fact]
    public void PriceUnknownIsNotBought()
    {
        var good = Good(Armor(133, 4, 62, 125), 1, 400) with { Price = null };
        var offers = GearCompare.Offers([good], Host().Snapshot(), _ => null, _ => []);

        Assert.True(offers[0].Better);
        Assert.Empty(GearCompare.Best(offers, money: 1000));
    }
}
