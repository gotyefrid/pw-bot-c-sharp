using System.Collections.Generic;
using Notes.Core.Travel;
using Notes.Core.World;
using Xunit;

namespace Notes.Tests.Travel;

public class TeleportPlanTests
{
    private static readonly Position Here = new(0, 0, 0);
    private static readonly Position FarGoal = new(2000, 0, 0);

    // Мастер в 50 м; точки — у цели (в 100 м от неё) и в стороне
    private static TeleportMaster Master(int fee = 200) => new(1, "Мастер", new Position(50, 0, 0),
    [
        new TeleportPoint(0, 10, "У цели", new Position(1900, 0, 0), fee),
        new TeleportPoint(1, 11, "В стороне", new Position(-1500, 0, 0), fee),
    ]);

    [Fact]
    public void FarGoalWithPointNearItTeleports()
    {
        var choice = TeleportPlan.Choose(Here, FarGoal, [Master()], 13000, 5, new HashSet<int>(), out var why);

        Assert.NotNull(choice);
        Assert.Equal(10, choice!.Point.Id);
        Assert.StartsWith("телепорт:", why);
        Assert.True(choice.Seconds < choice.Walk - TeleportPlan.MinGain);
    }

    [Fact]
    public void PointOnOtherMap_NotTaken()
    {
        // Точка у цели — на другой карте (Морай: координаты свои, совпали с мировыми у цели): её не берём; карта перса неизвестна —
        // как раньше
        var master = new TeleportMaster(1, "Мастер", new Position(50, 0, 0),
        [
            new TeleportPoint(0, 10, "Ставка на другой карте", new Position(1900, 0, 0), 200, Map: 137),
            new TeleportPoint(1, 11, "В стороне", new Position(-1500, 0, 0), 200, Map: 1),
        ]);
        Assert.Null(TeleportPlan.Choose(Here, FarGoal, [master], 13000, 5, new HashSet<int>(), out var why, map: 1));
        Assert.StartsWith("пешком", why);
        Assert.Equal(10, TeleportPlan.Choose(Here, FarGoal, [master], 13000, 5, new HashSet<int>(), out _)!.Point.Id);

        // Пересадка у мастера, чья точка у цели — на другой карте: тоже нет
        var second = new TeleportMaster(2, "Второй", new Position(-1480, 0, 0),
            [new TeleportPoint(0, 12, "Ставка на другой карте", new Position(1950, 0, 0), 200, Map: 137)]);
        Assert.Null(TeleportPlan.Choose(Here, FarGoal, [master with { Points = [master.Points[1]] }, second], 13000, 5, new HashSet<int>(), out _, map: 1));
    }

    [Fact]
    public void NearGoalWalks()
    {
        // До цели 150 м: дойти быстрее, чем к мастеру и обратно от точки
        var choice = TeleportPlan.Choose(Here, new Position(150, 0, 0), [Master()], 13000, 5, new HashSet<int>(), out var why);

        Assert.Null(choice);
        Assert.StartsWith("пешком", why);
    }

    [Fact]
    public void DriverEstimateReplacesStraightLine()
    {
        // По прямой 2000 м пешком ~560 с — телепорт; водитель знает путь (лётом) за 60 с — телепорт (~57 с) не быстрее на 30 с
        var choice = TeleportPlan.Choose(Here, FarGoal, [Master()], 13000, 5, new HashSet<int>(), out var why, direct: 60);

        Assert.Null(choice);
        Assert.StartsWith("пешком: телепорт не быстрее заметно", why);
        Assert.Contains("~60 с своим ходом по карте", why);
    }

    [Fact]
    public void LongWayToMasterWalks()
    {
        // До мастера 50 м по прямой, а по оценке водителя — 600 с в обход: телепорт не быстрее
        var choice = TeleportPlan.Choose(Here, FarGoal, [Master()], 13000, 5, new HashSet<int>(), out var why,
            toMasters: new Dictionary<int, float> { [1] = 600 });

        Assert.Null(choice);
        Assert.StartsWith("пешком: телепорт не быстрее заметно", why);
    }

    [Fact]
    public void RefusedPointIsNotOfferedAgain()
    {
        // Точка у цели не открыта (мастер не перенёс) — другая дальше от цели, чем перс: пешком
        var choice = TeleportPlan.Choose(Here, FarGoal, [Master()], 13000, 5, new HashSet<int> { 10 }, out _);

        Assert.Null(choice);
    }

    [Fact]
    public void ClosedPointIsNotOffered()
    {
        // У перса открыта только точка в стороне — к цели пешком
        var choice = TeleportPlan.Choose(Here, FarGoal, [Master()], 13000, 5, new HashSet<int>(), out _, open: new HashSet<int> { 11 });

        Assert.Null(choice);
    }

    [Fact]
    public void NotEnoughMoneyWalks()
    {
        var choice = TeleportPlan.Choose(Here, FarGoal, [Master(fee: 500)], 300, 5, new HashSet<int>(), out var why);

        Assert.Null(choice);
        Assert.Contains("денег", why);
    }

    [Fact]
    public void FarMasterIsIgnored()
    {
        var far = Master() with { At = new Position(-TeleportPlan.MaxToMaster - 10, 0, 0) };

        Assert.Null(TeleportPlan.Choose(Here, FarGoal, [far], 13000, 5, new HashSet<int>(), out var why));
        Assert.Contains("мастеров телепортации рядом нет", why);
    }

    [Fact]
    public void FlyingShouldersMakeTeleportWorthIt()
    {
        // Своим ходом по оценке водителя 80 с. Плечи бегом (50 и 100 м): ~57 с — не быстрее на 30 с; лётом (5,5 м/с и взлёт): ~45 с — телепорт
        var run = TeleportPlan.Choose(Here, FarGoal, [Master()], 13000, 5, new HashSet<int>(), out var runWhy, direct: 80);
        var fly = TeleportPlan.Choose(Here, FarGoal, [Master()], 13000, 5, new HashSet<int>(), out var flyWhy, direct: 80, flySpeed: 5.5f);

        Assert.Null(run);
        Assert.StartsWith("пешком: телепорт не быстрее заметно", runWhy);
        Assert.NotNull(fly);
        Assert.StartsWith("телепорт:", flyWhy);
        Assert.InRange(fly!.Seconds, 44f, 46f);
    }

    // Мастер рядом ведёт только в город на полпути; у города свой мастер — он ведёт к цели
    private static TeleportMaster[] Chain(int fee = 200) =>
    [
        new(1, "Мастер", new Position(50, 0, 0), [new TeleportPoint(0, 20, "Город", new Position(5000, 0, 0), fee)]),
        new(2, "Мастер города", new Position(5060, 0, 0), [new TeleportPoint(0, 21, "У цели", new Position(9900, 0, 0), fee)]),
    ];

    [Fact]
    public void ChainThroughSecondMaster()
    {
        var choice = TeleportPlan.Choose(Here, new Position(10000, 0, 0), Chain(), 13000, 5, new HashSet<int>(), out var why);

        Assert.Equal(20, choice!.Point.Id);
        Assert.Equal(21, choice.Then!.Id);
        Assert.Contains("с пересадкой «У цели»", why);
        Assert.Contains("цена 400", why);
        // 50 м + 60 м + 100 м бегом с обходами и два разговора
        Assert.InRange(choice.Seconds, 88f, 90f);
    }

    [Fact]
    public void ChainNeedsMoneyForBothAndSecondPointOpen()
    {
        var goal = new Position(10000, 0, 0);

        // Денег на один телепорт: только до города (оттуда всё равно ближе)
        Assert.Null(TeleportPlan.Choose(Here, goal, Chain(), 300, 5, new HashSet<int>(), out _)!.Then);
        // Вторая точка не открыта
        Assert.Null(TeleportPlan.Choose(Here, goal, Chain(), 13000, 5, new HashSet<int>(), out _, open: new HashSet<int> { 20 })!.Then);
    }

    [Fact]
    public void ShortShouldersStayOnFootEvenWhenFlying()
    {
        // Мастер в 20 м и точка в 20 м от цели — короче порога взлёта: время бегом, как без полёта
        var master = new TeleportMaster(1, "Мастер", new Position(20, 0, 0), [new TeleportPoint(0, 10, "У цели", new Position(1980, 0, 0), 200)]);

        var onFoot = TeleportPlan.Choose(Here, FarGoal, [master], 13000, 5, new HashSet<int>(), out _);
        var flying = TeleportPlan.Choose(Here, FarGoal, [master], 13000, 5, new HashSet<int>(), out _, flySpeed: 5.5f);

        Assert.Equal(onFoot!.Seconds, flying!.Seconds);
    }
}
