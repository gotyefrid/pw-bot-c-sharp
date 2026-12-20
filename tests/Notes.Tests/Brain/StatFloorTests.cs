using System.Collections.Generic;
using System.Linq;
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

    // Что носит класс, не знаем (сервер без списков) — пола нет
    [Fact]
    public void ClassGearUnknown_None()
    {
        var floor = StatFloor.Make(Bows(1, 20), Archer, new RewardGearData());

        Assert.False(floor.Known);
        Assert.Null(floor.Stats(20));
        Assert.Same(StatFloor.None, StatFloor.For(null, Archer, ClassGear));
    }

    // Цель — наибольшее из сценария и пола; очков не хватает — сначала пол, потом сценарий, остаток — в rest
    [Fact]
    public void Plan_FloorFirst_ThenBuild_ThenRest()
    {
        var build = StatBuilds.Parse("""
            [ { "id": "a", "class": 6, "steps": [ { "fromLevel": 1, "everyLevels": 1, "strength": 2, "agility": 1, "rest": "vitality" } ] } ]
            """).Find("a")!;
        var now = new HostStats(5, 5, 25, 15);

        // 11-й: по сценарию сила 25, ловкость 15 — набраны; пол ловкость 20 — все 5 в ловкость
        Assert.Equal(new HostStats(0, 0, 0, 5), build.Plan(11, now, 5, new HostStats(5, 5, 5, 20)));
        // Пол ловкость 18: 3 в ловкость, оставшиеся 2 — в силу по сценарию (до 27 на 12-м)
        Assert.Equal(new HostStats(0, 0, 2, 3), build.Plan(12, now, 5, new HostStats(5, 5, 5, 18)));
        // Без пола — как раньше: сила +2, ловкость +1, остаток — в выносливость
        Assert.Equal(new HostStats(2, 0, 2, 1), build.Plan(12, now, 5));
        // Только «под вещи»: пол, остальное — выносливость
        var gearOnly = StatBuilds.Load(null).Standard(Archer)!;
        Assert.Equal(new HostStats(2, 0, 0, 3), gearOnly.Plan(12, now, 5, new HostStats(5, 5, 5, 18)));
    }
}
