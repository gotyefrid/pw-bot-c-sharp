using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Notes.Core.Brain.Develop;
using Notes.Core.Profiles;
using Notes.Core.World;
using Xunit;

namespace Notes.Tests.Brain;

// Очки «под вещи»: требования вещей класса по уровням. Класс — лучник (6): луки — группа 13, лёгкая броня 140, тяжёлая 127 — чужая
public sealed class StatFloorTests
{
    private const int Archer = 6;
    private static readonly RewardGearData ClassGear = new()
    {
        HeavyArmor = [127], LightArmor = [140], HeavyClasses = [0], LightClasses = [Archer],
        ClassWeapons = new() { [0] = [1], [Archer] = [13] },
    };
    private uint _tid = 100;

    private GearInfo Bow(int level, int agility, int strength = 0, int vitality = 0, string? name = null)
        => new(_tid++, name ?? $"Лук {level}", GearKind.Weapon, 0)
            { Group = 13, Level = level, Classes = 0xFFF, Agility = agility, Strength = strength, Vitality = vitality };

    private GearInfo Armor(uint subType, int level, int strength, uint classes = 0xFFF)
        => new(_tid++, $"Броня {level}", GearKind.Armor, 3) { Group = subType, Level = level, Classes = classes, Strength = strength };

    // Луки по 3 ловкости и 1 силе за уровень — обычные требования вида
    private List<GearInfo> Bows(int from, int to) => Enumerable.Range(from, to - from + 1).Select(l => Bow(l, 3 * l, strength: l)).ToList();

    private static StatFloor Floor(IEnumerable<GearInfo> gear) => StatFloor.Make(gear, Archer, ClassGear);

    // Наибольшее среди вещей класса не выше уровня: чужое оружие, чужая броня, вещь не для класса и вещь выше уровня — не в счёт
    [Fact]
    public void MaxOfClassGear_UpToLevel()
    {
        var gear = Bows(1, 20);
        gear.Add(Armor(140, 10, 12));
        gear.Add(Armor(999, 10, 14));
        gear.Add(new GearInfo(_tid++, "Меч", GearKind.Weapon, 0) { Group = 1, Level = 5, Classes = 0xFFF, Strength = 90 });
        gear.Add(Armor(127, 5, 80));
        gear.Add(Armor(140, 6, 70, classes: 1));

        var floor = Floor(gear);

        Assert.Equal(new HostStats(5, 5, 14, 30), floor.Stats(10));
        Assert.Equal("Броня 10", floor.At(10).Single(n => n.Stat == Stat.Strength).Gear.Name);
        Assert.Equal(60, floor.Stats(20)!.Agility);
        Assert.Equal(60, floor.Stats(105)!.Agility);
    }

    // Лук с выносливостью: её почти ни одна вещь класса не требует — «под другую раскачку», не в счёт
    [Fact]
    public void OtherBuildStat_Skipped()
    {
        var gear = Bows(1, 20);
        var odd = Bow(10, 0, strength: 10, vitality: 60);
        gear.Add(odd);

        var floor = Floor(gear);

        Assert.Equal(5, floor.Stats(20)!.Vitality);
        Assert.Contains(odd, floor.Skipped);
    }

    // Лук 20-го с ловкостью 90 (обычно 60) — завышено, не в счёт, даже в нескольких заточках
    [Fact]
    public void Overrated_Skipped()
    {
        var gear = Bows(15, 25);
        var odd = Enumerable.Range(0, 5).Select(_ => Bow(20, 90, name: "★Лук")).ToList();
        gear.AddRange(odd);

        var floor = Floor(gear);

        Assert.Equal(60, floor.Stats(20)!.Agility);
        Assert.All(odd, g => Assert.Contains(g, floor.Skipped));
    }

    // Требование прыгает быстрее 5 очков за уровень — набираем заранее: на 20-м нужно 70, на 10-м было 30
    [Fact]
    public void Jump_RaisedAhead()
    {
        var floor = Floor([Bow(10, 30), Bow(20, 70)]);

        Assert.Equal(30, floor.Stats(10)!.Agility);
        Assert.Equal(30, floor.Stats(12)!.Agility);
        Assert.Equal(45, floor.Stats(15)!.Agility);
        Assert.Equal(70, floor.Stats(20)!.Agility);
        var ahead = floor.At(15).Single();
        Assert.Equal((20, 70), (ahead.Gear.Level, ahead.Required));
        Assert.Equal("ловкость до 45 (заранее: «Лук 20» 20-го ур. потребует 70)", StatFloor.Text([ahead], 15));
        Assert.Equal("ловкость до 70 («Лук 20» 20-го ур.)", StatFloor.Text(floor.At(20), 20));
    }

    // Очки — только под группы оружия statWeapons класса (воин: топоры, не мечи); надеть меч он по-прежнему может
    [Fact]
    public void StatWeapons_OnlyListedGroups()
    {
        var data = new RewardGearData { HeavyArmor = [127], HeavyClasses = [0], ClassWeapons = new() { [0] = [1, 9] }, StatWeapons = new() { [0] = [9] } };
        var sword = new GearInfo(_tid++, "Меч", GearKind.Weapon, 0) { Group = 1, Level = 10, Classes = 1, Strength = 20, Agility = 30 };
        var axe = new GearInfo(_tid++, "Топор", GearKind.Weapon, 0) { Group = 9, Level = 10, Classes = 1, Strength = 30, Agility = 10 };

        Assert.Equal(new HostStats(5, 5, 30, 10), StatFloor.Make([sword, axe], 0, data).Stats(10));
        Assert.Equal(new HostStats(5, 5, 30, 30), StatFloor.Make([sword, axe], 0, new RewardGearData
            { HeavyArmor = [127], HeavyClasses = [0], ClassWeapons = new() { [0] = [1, 9] } }).Stats(10));
        Assert.True(QuestRewards.Suits(sword, 0, data));
    }

    // Вещи будущего уровня: после лука 5-го 35 уровней без вещей, потом лук 40-го с большими требованиями сразу к двум характеристикам
    // (ловкость 150, сила 50 — почти все очки). Бот, вкладывая с 1-го по 5 очков за уровень, на каждом уровне держит пол, пол ни на одном
    // уровне не больше очков уровня, а к уровню вещи её требования набраны
    [Fact]
    public void FutureGear_ReachedByItsLevel_NeverOverPoints()
    {
        var floor = Floor([Bow(5, 15), Bow(40, 150, strength: 50)]);
        var own = new HostStats(5, 5, 5, 5);
        for (var level = 1; level <= StatFloor.MaxLevel; level++)
        {
            var need = floor.Stats(level)!;
            Assert.True(need.Strength + need.Agility + need.Vitality + need.Energy <= StatBuild.Total(level), $"{level}-й: пол больше очков");
            if (level > 1)
            {
                var add = StatBuild.Plan(own, StatBuild.PerLevel, need);
                own = new HostStats(own.Vitality + add.Vitality, own.Energy + add.Energy, own.Strength + add.Strength, own.Agility + add.Agility);
            }
            Assert.True(own.Strength >= need.Strength && own.Agility >= need.Agility, $"{level}-й: свои {own} ниже пола {need}");
        }
        Assert.Equal((50, 150), (floor.Stats(40)!.Strength, floor.Stats(40)!.Agility));
        Assert.True(floor.Stats(5)!.Agility >= 15);
        // Набирать начали заранее (очков впритык — уже с 5-го): на 39-м уже почти всё
        Assert.Equal(195, floor.Stats(39)!.Strength + floor.Stats(39)!.Agility);
    }

    // Что носит класс, не знаем (сервер без списков) — пола нет
    [Fact]
    public void ClassGearUnknown_None()
    {
        var floor = StatFloor.Make(Bows(1, 20), Archer, new RewardGearData());

        Assert.False(floor.Known);
        Assert.Null(floor.Stats(20));
        Assert.Same(StatFloor.None, StatFloor.For(null, Archer, ClassGear));
    }

    // Шесть вкладок: у каждой свой справочник, спрашивают по кругу и из разных потоков — пол каждой считается раз
    [Fact]
    public void For_EachTabGear_CountedOnce()
    {
        var tabs = Enumerable.Range(1, 6).Select(i => Bows(1, 10 + i)).ToList();
        var first = tabs.Select(gear => StatFloor.For(gear, Archer, ClassGear)).ToList();

        Parallel.For(0, 600, i => Assert.Same(first[i % 6], StatFloor.For(tabs[i % 6], Archer, ClassGear)));

        Assert.Equal(48, first[5].Stats(100)!.Agility);
        Assert.NotSame(first[0], StatFloor.For(tabs[0], 0, ClassGear));
    }

    // Вкладку закрыли — её справочник не держится запомненным полом
    [Fact]
    public void For_ClosedTabGear_Released()
    {
        var gear = Asked();

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        Assert.False(gear.IsAlive);

        [MethodImpl(MethodImplOptions.NoInlining)]
        WeakReference Asked()
        {
            var list = Bows(1, 20);
            Assert.True(StatFloor.For(list, Archer, ClassGear).Known);
            return new WeakReference(list);
        }
    }
}
