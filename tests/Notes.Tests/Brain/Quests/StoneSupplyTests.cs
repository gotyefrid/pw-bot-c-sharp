using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Brain.Quests;
using Notes.Core.World;
using Xunit;

namespace Notes.Tests.Brain.Quests;

/// <summary>Расчёт добычи камней: что купить, что изготовить, монеты и ячейки — от того, что в сумке.</summary>
public class StoneSupplyTests
{
    private static PreparedQuest Jade => PreparedQuests.Embedded.For("comeback146").Single(q => q.Key == "jade");
    private static StoneCraft Craft => Jade.Craft!;

    private static List<InventoryItem> Bag(params (uint Tid, int Count)[] items)
        => items.Select((x, i) => new InventoryItem(i, x.Tid, 0, x.Count, null, null)).ToList();

    private static StonePlan PlanFor(int level, List<InventoryItem> bag)
    {
        var id = Jade.VariantAt(level)!.IdAt(level)!.Value;
        var items = Jade.VariantOf(id)!.Items.Select(t => new PreparedItem(t, bag.Where(b => b.Tid == t).Sum(b => b.Count), 1)).ToList();
        return StoneSupply.Plan(Craft, items, bag);
    }

    // С пустой сумки: 5/15/45/135 камней 1 ур., монеты по 530, крафтов 0/5/20/65, ячеек 5/6/7/7
    [Theory]
    [InlineData(35, 5, 0, 5)]
    [InlineData(50, 15, 5, 6)]
    [InlineData(70, 45, 20, 7)]
    [InlineData(90, 135, 65, 7)]
    public void EmptyBag_ByLevel(int level, int buy, int crafts, int slots)
    {
        var plan = PlanFor(level, []);

        Assert.Equal(buy, plan.BuyCount);
        Assert.Equal(5, plan.Buy.Count);
        Assert.Equal(buy * 530, plan.Coins);
        Assert.Equal(crafts, plan.Make.Sum(m => m.Count));
        Assert.Equal(slots, plan.Slots);
    }

    // Пример плана: 2 белых 3 ур. и 10 зелёных 1 ур. — белых купить 9, зелёных 17, остальных по 27; 107 штук, 56 710 монет, 6 ячеек
    [Fact]
    public void MixedBag_BuysOnlyDifference()
    {
        var plan = PlanFor(90, Bag((5294, 2), (5299, 10)));

        Assert.Equal(new Dictionary<uint, int> { [5292] = 9, [5299] = 17, [5306] = 27, [5313] = 27, [5320] = 27 }, plan.Buy.ToDictionary(b => b.Tid, b => b.Count));
        Assert.Equal(107, plan.BuyCount);
        Assert.Equal(56710, plan.Coins);
        Assert.Equal(6, plan.Slots);
        // Белая: 3 раза 671, 1 раз 672, 1 раз 673
        Assert.Equal(3, plan.Make.Single(m => m.Recipe == 671).Count);
        Assert.Equal(1, plan.Make.Single(m => m.Recipe == 672).Count);
        Assert.Equal(1, plan.Make.Single(m => m.Recipe == 673).Count);
    }

    // Уровни снизу вверх: все 1→2 раньше любых 2→3
    [Fact]
    public void Make_LevelsBottomUp()
    {
        var plan = PlanFor(90, []);
        var levels = plan.Make.Select(m => Craft.Find(m.To)!.Value.Level).ToList();
        Assert.Equal(levels.OrderBy(l => l), levels);
        Assert.Equal(15, plan.Make.Count);
    }

    // Лишние камни и камень старше нужного: нужный есть — готово; старше — не подходит и не разбирается
    [Fact]
    public void ExtraAndHigherStones()
    {
        var plan = PlanFor(50, Bag((5293, 3), (5300, 1), (5294, 1), (5309, 4), (5306, 7)));

        // Белая и зелёная 2 ур. есть; чёрная — из 7 своих 1 ур. (3 нужно), красная и жёлтая — купить по 3
        Assert.Equal(new Dictionary<uint, int> { [5313] = 3, [5320] = 3 }, plan.Buy.ToDictionary(b => b.Tid, b => b.Count));
        Assert.Equal([685, 692, 699], plan.Make.Select(m => m.Recipe));
        Assert.DoesNotContain(plan.Make, m => m.From == 5294 || m.From == 5309);
    }

    [Fact]
    public void AllThere_Ready()
    {
        var plan = PlanFor(50, Bag((5293, 1), (5300, 1), (5307, 1), (5314, 1), (5321, 1)));
        Assert.True(plan.Ready);
        Assert.Equal(0, plan.Coins);
    }

    // Рецепт с платой (1147–1151) того же результата не выбирается: только номера каталога
    [Fact]
    public void OnlyCatalogRecipes()
    {
        var recipes = PlanFor(90, []).Make.Select(m => m.Recipe).ToHashSet();
        Assert.DoesNotContain(1147, recipes);
        Assert.Subset(new HashSet<int>(Craft.Chains.SelectMany(c => c.Recipes)), recipes);
    }

    // Для страницы: монеты и ячейки на то, чего не хватает; отдал торговцу — камни больше не нужны
    [Fact]
    public void Text_ForPage()
    {
        var id = Jade.VariantAt(40)!.IdAt(40)!.Value;
        var give = new QuestInfo(id + 1, "Отдать", id, QuestGoals.Collect, 1, [], Jade.VariantOf(id)!.Items.Select(t => new QuestTarget(t, 1, null)).ToList());
        var world = new Notes.Tests.Fakes.FakeWorld { Level = 40, BagSlots = 30, Money = 3000, Quests = [] };
        string? Text(bool canMake = true) => StoneSupply.Text(Jade, [id], world.Snapshot(), canMake);

        Assert.Equal("купит сам: 2 650 монет, 5 свободных ячеек", Text(canMake: false));
        world.Money = 100;
        Assert.Equal("нужно 2 650 монет, есть 100", Text());
        world.Quests = [give];
        Assert.Equal("нужно 2 650 монет, есть 100", Text());
        world.Quests = [new QuestInfo(id + 2, "Награда", id, QuestGoals.Instant, 1, [], [])];
        Assert.Null(Text());
        var high = Jade.VariantAt(99)!.IdAt(99)!.Value;
        (world.Money, world.Quests) = (3000000, []);
        Assert.Equal("купит и изготовит сам: 71 550 монет, 7 свободных ячеек", StoneSupply.Text(Jade, [high], world.Snapshot(), true));
        Assert.StartsWith("изготовление камней", StoneSupply.Text(Jade, [high], world.Snapshot(), false));
    }

    // Денег меньше на 1 или ячеек меньше на 1 — не начинать, причина числами
    [Fact]
    public void Short_MoneyAndSlots()
    {
        var plan = PlanFor(90, []);
        Assert.Equal("нужно 71 550 монет, есть 71 549", StoneSupply.Short(plan, 71549, 20));
        Assert.Equal("нужно 7 свободных ячеек, есть 6", StoneSupply.Short(plan, 71550, 6));
        Assert.Null(StoneSupply.Short(plan, 71550, 7));
    }

    // Не из цепочек — добыть нельзя: кладёт игрок
    [Fact]
    public void UnknownItem()
    {
        var plan = StoneSupply.Plan(Craft, [new PreparedItem(1, 0, 1)], []);
        Assert.Equal([1u], plan.Unknown);
        Assert.False(plan.Ready);
    }

    [Theory]
    [InlineData("""{ "shops": [1], "makeService": 1, "take": 3, "price": 1, "chains": [ { "tids": [1, 2], "recipes": [] } ] }""", "рецептов")]
    [InlineData("""{ "shops": [], "take": 3, "price": 1, "chains": [ { "tids": [1], "recipes": [] } ] }""", "нужны shops")]
    [InlineData("""{ "shops": [1], "take": 3, "price": 1, "chains": [ { "tids": [1, 2], "recipes": [5] } ] }""", "нет makeService")]
    public void Parse_Broken(string json, string why)
        => Assert.Contains(why, Assert.Throws<FormatException>(() => StoneCraft.Parse(Newtonsoft.Json.Linq.JObject.Parse(json), "k")).Message);
}

/// <summary>Пара NPC за камнями: короткая дорога «я → торговец → алхимик → NPC квеста», кого нет на месте — мимо.</summary>
public class StoneRouteTests
{
    private static readonly Position Here = new(0, 0, 0);
    private static Vendor V(int tid, float x) => new(tid, $"Торговец {tid}", new Position(x, 0, 0), []);
    private static ServiceNpc M(int tid, float x) => new(tid, $"Алхимик {tid}", new Position(x, 0, 0));

    [Fact]
    public void ShortestWholeTrip_NotNearestVendor()
    {
        // Ближний торговец в 10 м позади, дальний — в 100 м по дороге к алхимику и NPC квеста
        var trip = StoneRoute.Pick(Here, [V(1, -10), V(2, 100)], [M(11, 300), M(12, 110)], [new Position(-900, 0, 0), new Position(120, 0, 0)], buy: true, make: true, []);

        Assert.Equal(2, trip!.Vendor!.Tid);
        Assert.Equal(12, trip.Maker!.Tid);
    }

    [Fact]
    public void Absent_NextPair()
    {
        var trip = StoneRoute.Pick(Here, [V(1, 10), V(2, 100)], [M(12, 110)], [], buy: true, make: true, [1]);
        Assert.Equal(2, trip!.Vendor!.Tid);
        Assert.Null(StoneRoute.Pick(Here, [V(1, 10)], [M(12, 110)], [], buy: true, make: true, [12]));
    }

    [Fact]
    public void OnlyWhatIsNeeded()
    {
        var buyOnly = StoneRoute.Pick(Here, [V(1, 10)], [], [], buy: true, make: false, []);
        Assert.Equal((1, (ServiceNpc?)null), (buyOnly!.Vendor!.Tid, buyOnly.Maker));
        var makeOnly = StoneRoute.Pick(Here, [], [M(12, 110)], [], buy: false, make: true, []);
        Assert.Equal(((Vendor?)null, 12), (makeOnly!.Vendor, makeOnly.Maker!.Tid));
    }
}
