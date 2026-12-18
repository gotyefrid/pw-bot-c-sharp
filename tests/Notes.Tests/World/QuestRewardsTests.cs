using System.Collections.Generic;
using System.Linq;
using Notes.Core.Profiles;
using Notes.Core.World;
using Xunit;

namespace Notes.Tests.World;

/// <summary>
/// Награда задания на выбор по классу: своя броня и оружие, кольцо на свой урон, бижа на нужную защиту (нет — уклонение), чужое хуже
/// не-вещей; класса нет — первая. Таблица — из профиля Comeback 1.4.6.
/// </summary>
public class QuestRewardsTests
{
    private const int Warrior = 0, Mage = 1, Druid = 3, Archer = 6;
    private const uint HeavyChest = 127, Robe = 153, Cape = 370, Swords = 1, MagicWeapons = 292, Necklace = 171, Ring = 247;

    private static readonly RewardGearData Data = new ProfileCatalog().Load("comeback146").Data.RewardGear;

    private static GearInfo Armor(uint tid, uint subType, int defence, int magic = 0)
        => new(tid, $"броня {tid}", GearKind.Armor, 4) { Group = subType, Defence = defence, MagicDefence = magic, Classes = 0xFFF };

    private static GearInfo Weapon(uint tid, uint group, int damage, int magic = 0)
        => new(tid, $"оружие {tid}", GearKind.Weapon, 0)
        {
            Group = group, DamageLow = damage, DamageHigh = damage, MagicDamageLow = magic, MagicDamageHigh = magic, Classes = 0xFFF,
        };

    private static GearInfo Jewel(uint tid, uint type, int damage = 0, int magicDamage = 0, int defence = 0, int magic = 0, int dodge = 0)
        => new(tid, $"украшение {tid}", GearKind.Decoration, -1)
        {
            Group = type, DamageLow = damage, DamageHigh = damage, MagicDamageLow = magicDamage, MagicDamageHigh = magicDamage,
            Defence = defence, MagicDefence = magic, Dodge = dodge, Classes = 0xFFF,
        };

    // Знак атаки: прибавка — в атаку своего типа
    private static GearInfo Rune(uint tid, bool magic, int bonus)
        => new(tid, $"знак {tid}", GearKind.Rune, -1)
        {
            Classes = uint.MaxValue, DamageLow = magic ? 0 : bonus, DamageHigh = magic ? 0 : bonus,
            MagicDamageLow = magic ? bonus : 0, MagicDamageHigh = magic ? bonus : 0,
        };

    // Камень души: подтип — как в профиле (1956 рубиновый, 1957 сапфировый, 1959 янтарный, 1960 изумрудный)
    private const uint Ruby = 1956, Sapphire = 1957, Amber = 1959, Emerald = 1960;
    private static GearInfo Stone(uint tid, uint subType) => new(tid, $"камень {tid}", GearKind.Stone, -1) { Group = subType, Classes = uint.MaxValue };

    // Варианты по одной вещи; 0 — не вещь (банки, амулеты)
    private static int Pick(int? cls, params GearInfo?[] variants) => PickWhy(cls, null, variants).Choice;

    private static (int Choice, string Why) PickWhy(int? cls, string[]? stones, params GearInfo?[] variants)
    {
        var byTid = variants.OfType<GearInfo>().ToDictionary(g => g.Tid);
        var choices = variants.Select((g, i) => (IReadOnlyList<RewardItem>)[new RewardItem(g?.Tid ?? (uint)(9000 + i), 1)]).ToList();
        return QuestRewards.Pick(choices, cls, tid => byTid.TryGetValue(tid, out var g) ? g : null, Data, stones);
    }

    [Fact]
    public void MageTakesRobeWarriorTakesHeavy()
    {
        var heavy = Armor(1, HeavyChest, 34, 15);
        var robe = Armor(2, Robe, 7, 66);

        Assert.Equal(1, Pick(Mage, heavy, robe));
        Assert.Equal(1, Pick(Druid, heavy, robe));
        Assert.Equal(0, Pick(Warrior, heavy, robe));
        // Лучник носит лёгкую: ни то ни другое не его — первая
        Assert.Equal(0, Pick(Archer, heavy, robe));
    }

    [Fact]
    public void ForeignArmorIsWorseThanNotGear()
    {
        Assert.Equal(1, Pick(Mage, Armor(1, HeavyChest, 34), null));
    }

    [Fact]
    public void CapeIsForEveryoneAndStrongerWins()
    {
        Assert.Equal(1, Pick(Warrior, Armor(1, Cape, 5), Armor(2, Cape, 9)));
        Assert.Equal(0, Pick(Mage, Armor(1, Cape, 5), Armor(2, HeavyChest, 40)));
    }

    [Fact]
    public void ArmorNotForClassByMaskIsForeign()
    {
        var special = Armor(1, Robe, 50) with { Classes = 1u << Warrior };

        Assert.Equal(1, Pick(Mage, special, Armor(2, Robe, 10)));
    }

    [Fact]
    public void WeaponOfClassByItsAttack()
    {
        var sword = Weapon(1, Swords, 40);
        var staff = Weapon(2, MagicWeapons, 5, magic: 30);
        var strongStaff = Weapon(3, MagicWeapons, 5, magic: 45);

        Assert.Equal(0, Pick(Warrior, sword, staff));
        Assert.Equal(1, Pick(Druid, sword, staff));
        Assert.Equal(2, Pick(Mage, sword, staff, strongStaff));
    }

    [Fact]
    public void RingForOwnDamage()
    {
        var physical = Jewel(1, Ring, damage: 19);
        var magical = Jewel(2, Ring, magicDamage: 2);

        Assert.Equal(1, Pick(Mage, physical, magical));
        Assert.Equal(0, Pick(Archer, physical, magical));
    }

    [Fact]
    public void JewelForWantedDefenceThenDodge()
    {
        var physical = Jewel(1, Necklace, defence: 12);
        var magical = Jewel(2, Necklace, magic: 255);
        var dodge = Jewel(3, Necklace, dodge: 21);

        // Магам и лёгким — физ. защита, тяжам — маг.
        Assert.Equal(0, Pick(Mage, physical, magical, dodge));
        Assert.Equal(0, Pick(Archer, physical, magical, dodge));
        Assert.Equal(1, Pick(Warrior, physical, magical, dodge));
        // Нужной защиты нет — уклонение, а не защита не того типа
        Assert.Equal(1, Pick(Mage, magical, dodge));
        Assert.Equal(1, Pick(Warrior, physical, dodge));
    }

    [Fact]
    public void UnknownClassTakesFirst()
    {
        Assert.Equal(0, Pick(null, Armor(1, HeavyChest, 34), Armor(2, Robe, 66)));
    }

    [Fact]
    public void WhyNamesTheItem()
    {
        var robe = Armor(2, Robe, 7, 66);
        var (choice, why) = QuestRewards.Pick([[new RewardItem(1, 1)], [new RewardItem(2, 1)]], Mage,
            tid => tid == 2 ? robe : null, Data);

        Assert.Equal(1, choice);
        Assert.Contains("броня 2", why);
    }

    [Fact]
    public void RuneOfOwnDamageTypeByClass()
    {
        var physical = Rune(1, magic: false, 10);
        var magical = Rune(2, magic: true, 12);

        // Набор задания 400: два знака и два не-вещи
        Assert.Equal(1, Pick(Druid, physical, magical, null, null));
        Assert.Equal(1, Pick(Mage, physical, magical, null, null));
        Assert.Equal(0, Pick(Warrior, physical, magical, null, null));
        Assert.Equal(0, Pick(Archer, physical, magical, null, null));
    }

    [Fact]
    public void ForeignRuneIsWorseEvenIfFirst()
    {
        Assert.Equal(1, Pick(Warrior, Rune(1, magic: true, 12), Rune(2, magic: false, 10)));
        // Чужой знак хуже даже не-вещи
        Assert.Equal(1, Pick(Warrior, Rune(1, magic: true, 12), null));
    }

    [Fact]
    public void StrongerRuneOfOwnTypeWins()
    {
        Assert.Equal(1, Pick(Mage, Rune(1, magic: true, 12), Rune(2, magic: true, 30)));
    }

    [Fact]
    public void RuneWhyNamesItAndDamageType()
    {
        var (choice, why) = PickWhy(Mage, null, Rune(1, magic: false, 10), Rune(2, magic: true, 12));

        Assert.Equal(1, choice);
        Assert.Contains("знак 2", why);
        Assert.Contains("маг. атаку +12", why);
    }

    [Fact]
    public void UnratedVariantsTakeFirstAndSayThat()
    {
        var (choice, why) = PickWhy(Mage, null, null, null, null);

        Assert.Equal(0, choice);
        Assert.Contains("оценить нечем", why);
        Assert.Contains("первая", why);
        Assert.DoesNotContain("своего нет", why);
    }

    [Fact]
    public void StoneFromSettingsWins()
    {
        var stones = new[] { "Янтарный камень" };

        var (choice, why) = PickWhy(Mage, stones, Stone(1, Ruby), Stone(2, Sapphire), Stone(3, Amber), Stone(4, Emerald));

        Assert.Equal(2, choice);
        Assert.Contains("камень 3", why);
        Assert.Contains("Янтарный камень", why);
        // Класс не важен: настройка у каждого перса своя
        Assert.Equal(2, PickWhy(Warrior, stones, Stone(1, Ruby), Stone(2, Sapphire), Stone(3, Amber), Stone(4, Emerald)).Choice);
    }

    [Fact]
    public void NoChosenStoneTakesFirstAndSaysWhy()
    {
        var (choice, why) = PickWhy(Mage, ["Янтарный камень"], Stone(1, Ruby), Stone(2, Sapphire), Stone(4, Emerald));

        Assert.Equal(0, choice);
        Assert.Contains("нет среди выбранных", why);
        Assert.Contains("первая", why);
    }

    [Fact]
    public void EmptyStoneListTakesFirst()
    {
        Assert.Equal(0, PickWhy(Mage, [], Stone(1, Ruby), Stone(3, Amber)).Choice);
        Assert.Equal(0, PickWhy(Mage, null, Stone(1, Ruby), Stone(3, Amber)).Choice);
    }

    [Fact]
    public void TwoChosenStonesTakeTheOneHigherInSettings()
    {
        var variants = new[] { Stone(1, Ruby), Stone(2, Amber), Stone(3, Emerald), Stone(4, Sapphire) };

        Assert.Equal(1, PickWhy(Mage, ["Янтарный камень", "Изумрудный камень"], variants).Choice);
        Assert.Equal(2, PickWhy(Mage, ["Изумрудный камень", "Янтарный камень"], variants).Choice);
        // Регистр и пробелы по краям в файле настроек не важны
        Assert.Equal(2, PickWhy(Mage, [" изумрудный камень "], variants).Choice);
    }

    [Fact]
    public void StonesInSettingsAreKnownToProfile()
    {
        foreach (var name in Notes.Core.Settings.QuestSettings.StoneChoices)
            Assert.True(Data.Stones.ContainsKey(name), name);
        Assert.Equal(["Янтарный камень"], new Notes.Core.Settings.QuestSettings().StoneNames);
    }
}
