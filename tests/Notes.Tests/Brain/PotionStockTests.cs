using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.Brain;
using Notes.Core.Logging;
using Notes.Core.Profiles;
using Notes.Core.Settings;
using Notes.Core.Travel;
using Notes.Core.World;
using Notes.Tests.Fakes;
using Xunit;

namespace Notes.Tests.Brain;

public sealed class PotionStockTests
{
    private const uint SmallHp = 1796, BigHp = 1797, HighHp = 1798, SmallMp = 8647;

    private readonly FakeWorld _world = new() { BagSlots = 30, Class = 0, Money = 1000, Level = 10 };
    private readonly FakeActions _actions = new() { Capabilities = Capabilities.All.Without(Capability.RemoteBuy, "тест") };
    private readonly List<LogEntry> _log = [];
    private readonly List<string> _alerts = [];
    private readonly BotSettings _settings = new();
    private readonly List<Vendor> _vendors = [];
    private readonly List<TeleportMaster> _masters = [];
    private IBotRunner? _brain;

    private sealed class ListSink(List<LogEntry> entries) : ILogSink
    {
        public void Write(LogEntry entry) => entries.Add(entry);
    }

    public PotionStockTests()
    {
        _settings.Target.KillMobs = false;
        _settings.Pet.Enabled = false;
        _settings.Potions.MpPercent = 0;
        _settings.Potions.HpPercent = 0;
        _settings.Potions.UseMp = false;
        _settings.Potions.KeepHp = 20;
    }

    private IBotRunner Brain => _brain ??= Create(new FakeDriver(_actions, _world) { Teleport = true });

    private IBotRunner Create(FakeDriver driver) => BotModes.Create(BotMode.FarmMobs,
        new ActionRunner(new GameControl(_actions, driver: driver), NullLogger.Instance), new ClassSkills(), _settings,
        new Logger { MinLevel = LogLevel.Debug }.AddSink(new ListSink(_log)).For("мозг"), random: new Random(1), alert: _alerts.Add,
        land: FakeLand.Flat(), vendors: _ => _vendors, masters: _ => _masters);

    private void Tick(double seconds = 0.5) => Brain.Tick(_world.Wait(seconds).Snapshot());

    private static readonly IReadOnlyList<ShopGood> Goods =
    [
        new(0, null, 0, 0, SmallHp, "Малое целебное зелье") { Potion = new PotionInfo(1, 25, 10, 0, 0) },
        new(0, null, 1, 1, BigHp, "Целебное зелье") { Potion = new PotionInfo(5, 100, 10, 0, 0) },
        new(0, null, 2, 2, HighHp, "Большое целебное зелье") { Potion = new PotionInfo(30, 400, 10, 0, 0) },
        new(0, null, 3, 3, SmallMp, "Малая микстура бодрости") { Potion = new PotionInfo(1, 0, 0, 40, 10) },
        new(0, null, 4, 4, 805, "Гравий"),
    ];

    private void Vendor(float distance)
        => _world.Npcs.Add(new NpcInfo(0x5000, 0x5000, NpcKind.Npc, NpcState.Standing, 0, new Position(distance, 0, 0), "Торговец", 0)
            { Tid = 2192, Shop = Goods });

    private void Potions(uint tid, int count, int level = 1)
        => _world.Bag.Add(new InventoryItem(_world.Bag.Count, tid, 8, count, new PotionInfo(level, 25, 10, 0, 0), null) { Name = "Банка" });

    private string? Buy => _actions.Calls.FirstOrDefault(a => a.StartsWith("buy"));

    // «Авто» — самая сильная, которую перс может пить; выбранная — если её продают
    [Fact]
    public void Pick_ChosenIfSold_ElseStrongestByLevel()
    {
        Assert.Equal(BigHp, PotionStockBehavior.Pick(Goods, PotionKind.Hp, "", 10)!.Tid);
        Assert.Equal(HighHp, PotionStockBehavior.Pick(Goods, PotionKind.Hp, "", 30)!.Tid);
        Assert.Equal(SmallHp, PotionStockBehavior.Pick(Goods, PotionKind.Hp, "Малое целебное зелье", 10)!.Tid);
        Assert.Equal(BigHp, PotionStockBehavior.Pick(Goods, PotionKind.Hp, "Нет такой", 10)!.Tid);
        Assert.Equal(SmallMp, PotionStockBehavior.Pick(Goods, PotionKind.Mp, "", 10)!.Tid);
    }

    [Fact]
    public void BelowKeep_VendorNearby_BuysUpToKeep()
    {
        Potions(SmallHp, 15);
        Vendor(30);

        for (var i = 0; i < 6; i++)
            Tick();

        Assert.Equal($"buy {BigHp}@1x5", Buy);
        _world.Bag.Add(new InventoryItem(1, BigHp, 8, 5, new PotionInfo(5, 100, 10, 0, 0), null) { Name = "Целебное зелье" });
        _world.Money = 900;
        Tick();
        Tick();
        Assert.Contains(_log, e => e.Message.StartsWith("Купил у торговца Торговец: «Целебное зелье» ×5"));
        Assert.Equal("npc-back", _actions.Calls.Last());
    }

    [Fact]
    public void EnoughOrKeepZero_BuysNothing()
    {
        Potions(SmallHp, 20);
        Vendor(5);
        for (var i = 0; i < 6; i++)
            Tick();
        Assert.Null(Buy);

        _world.Bag.Clear();
        _settings.Potions.KeepHp = 0;
        _brain = null;
        for (var i = 0; i < 6; i++)
            Tick();
        Assert.Null(Buy);
    }

    // Торговец дальше 60 м, банок не меньше десятой части — не идём (купим попутно)
    [Fact]
    public void VendorFar_NotUrgent_DoesNotGo()
    {
        Potions(SmallHp, 5);
        Vendor(100);
        _vendors.Add(new Vendor(2192, "Торговец", new Position(100, 0, 0), Goods));
        for (var i = 0; i < 6; i++)
            Tick();
        Assert.DoesNotContain(_actions.Calls, c => c.StartsWith("drive") || c.StartsWith("buy"));
    }

    // Торговец далеко, к нему — телепортом: окно мастера открыл сам поход, он его не прерывает
    // Мастер отвечает сразу или когда бот уже ждёт перед новой попыткой
    [Theory]
    [InlineData(0)]
    [InlineData(15)]
    public void Urgent_TeleportOnTheWay_Buys(double masterLate)
    {
        Potions(SmallHp, 1);
        _world.NpcDialogOpen = false;
        _world.OpenWaypoints = [7];
        _masters.Add(new TeleportMaster(4000, "Мастер", new Position(10, 0, 0), [new TeleportPoint(1, 7, "Город", new Position(2900, 0, 0), 200)]));
        _world.Npcs.Add(new NpcInfo(0x6000, 0x6000, NpcKind.Npc, NpcState.Standing, 0, new Position(10, 0, 0), "Мастер", 0) { Tid = 4000 });
        _vendors.Add(new Vendor(2192, "Торговец", new Position(3000, 0, 0), Goods));
        Vendor(3000);

        DateTime? opensAt = null;
        for (var (i, seen) = (0, 0); i < 120 && Buy is null; i++)
        {
            Tick();
            for (; seen < _actions.Calls.Count; seen++)
                if (_actions.Calls[seen] == "npc-hello" && masterLate > 0 && _world.Position.X < 100)
                    opensAt ??= _world.Time.AddSeconds(masterLate);
                else if (_actions.Calls[seen] is "npc-hello" or "npc-back")
                    _world.NpcDialogOpen = _actions.Calls[seen] == "npc-hello";
                else if (_actions.Calls[seen] == "teleport 1")
                    _world.Position = new Position(2900, 0, 0);
            if (opensAt <= _world.Time)
                (_world.NpcDialogOpen, opensAt) = (true, null);
        }

        Assert.Contains("teleport 1", _actions.Calls);
        Assert.NotNull(Buy);
    }

    // Полёт отказал, а пешком ещё пойдём — торговца не бросаем
    [Fact]
    public void Urgent_FlightRefused_KeepsVendor()
    {
        Potions(SmallHp, 1);
        _world.Flying = true;
        _vendors.Add(new Vendor(2193, "Торговец", new Position(400, 0, 0), Goods));
        var driver = new FakeDriver(_actions, _world);
        _brain = Create(driver);
        for (var i = 0; i < 40 && driver.State.Status != DriveStatus.Walking; i++)
            Tick();
        driver.Finish(DriveStatus.Failed, "не долететь");
        Tick();
        Tick();
        Assert.Contains(_log, e => e.Message.Contains("сяду и пойду пешком"));
        Assert.DoesNotContain(_log, e => e.Message.Contains("не дойти до торговца"));
    }

    // Не взлетел — дальше пешком к тому же торговцу
    [Fact]
    public void Urgent_TakeOffFailed_KeepsVendor()
    {
        Potions(SmallHp, 1);
        (_settings.Walk.UseFlight, _settings.Walk.FlyFrom, _world.HasFlyer) = (true, 50, true);
        _vendors.Add(new Vendor(2193, "Торговец", new Position(400, 0, 0), Goods));
        var driver = new FakeDriver(_actions, _world) { Estimates = (_, _) => (60, 40) };
        _brain = Create(driver);
        for (var i = 0; i < 40 && !(driver.State.Status == DriveStatus.Walking && driver.Options?.Air is not null); i++)
            Tick();
        driver.Finish(DriveStatus.Failed, "не взлетел за 3 раза");
        Tick();
        Tick();
        Assert.Contains(_log, e => e.Message.Contains("хожу пешком"));
        Assert.DoesNotContain(_log, e => e.Message.Contains("не дойти до торговца"));
    }

    // Меньше десятой части — автопутём к ближайшему торговцу карты, там купить
    [Fact]
    public void Urgent_GoesToNearestVendorOfMap()
    {
        Potions(SmallHp, 1);
        _vendors.Add(new Vendor(2192, "Дальний торговец", new Position(900, 0, 0), Goods));
        _vendors.Add(new Vendor(2193, "Торговец", new Position(400, 0, 0), Goods));

        for (var i = 0; i < 4; i++)
            Tick();

        Assert.Contains(_actions.Calls, c => c.StartsWith("drive (400"));
        Assert.Contains(_log, e => e.Message.StartsWith("Банок мало (Hp: 1) — иду к торговцу Торговец (400 м)"));
    }

    [Fact]
    public void Urgent_NoVendorKnown_AlarmOnce()
    {
        Potions(SmallHp, 1);
        for (var i = 0; i < 10; i++)
            Tick();
        Assert.Single(_alerts);
        Assert.Contains("не знаю торговца с подходящими банками", _alerts[0]);
    }

    [Fact]
    public void Urgent_NoMoney_AlarmNoTrip()
    {
        _world.Money = 0;
        _vendors.Add(new Vendor(2193, "Торговец", new Position(400, 0, 0), Goods));
        for (var i = 0; i < 6; i++)
            Tick();
        Assert.Single(_alerts);
        Assert.Contains("нет денег", _alerts[0]);
        Assert.DoesNotContain(_actions.Calls, c => c.StartsWith("drive"));
    }

    // Торговец не продал (цену не знаем — денег или места мало): просит вдвое меньше до 1, потом раз в Telegram; с теми же деньгами и
    // местом снова не идёт (и через 10 мин), денег стало больше — пробует снова, Telegram второй раз не шлёт
    [Fact]
    public void VendorRefuses_HalvesThenWaitsForMoreMoney()
    {
        Vendor(3);
        for (var i = 0; i < 120; i++)
            Tick();
        Assert.Equal([$"buy {BigHp}@1x20", $"buy {BigHp}@1x10", $"buy {BigHp}@1x5", $"buy {BigHp}@1x2", $"buy {BigHp}@1x1"],
            _actions.Calls.Where(c => c.StartsWith("buy")));
        Assert.Single(_alerts);
        Assert.Contains("NPC не продал банки — не хватает денег или места в сумке", _alerts[0]);

        Tick(11 * 60);
        for (var i = 0; i < 20; i++)
            Tick();
        Assert.Equal(5, _actions.Calls.Count(c => c.StartsWith("buy")));

        _world.Money = 1100;
        for (var i = 0; i < 20; i++)
            Tick();
        Assert.Equal($"buy {BigHp}@1x20", _actions.Calls.Where(c => c.StartsWith("buy")).ElementAt(5));
        for (var i = 0; i < 120; i++)
            Tick();
        Assert.Single(_alerts);
    }

    // Окно торговца не открылось (ответ на «привет» запоздал) — «привет» ещё раз; это не отказ: просьба вдвое меньше и Telegram не идут
    [Fact]
    public void VendorWindowNotOpened_HelloAgain_NotRefusal()
    {
        Vendor(3);
        _world.NpcDialogOpen = false;
        for (var i = 0; i < 12; i++)
            Tick();

        Assert.Null(Buy);
        Assert.True(_actions.Calls.Count(c => c == "npc-hello") >= 2);
        Assert.Contains(_log, e => e.Message.EndsWith("окно NPC не открылось — «привет» ещё раз"));

        _world.NpcDialogOpen = true;
        for (var i = 0; i < 12 && Buy is null; i++)
            Tick();
        Assert.Equal($"buy {BigHp}@1x20", Buy);
        Assert.Empty(_alerts);
    }

    // Отказал за 20 — купил 10 (и подобрал ещё); выпил всё — снова просит сколько нужно (20), а не урезанные 10
    [Fact]
    public void VendorRefusesMany_BuysWhatHeSells()
    {
        Vendor(3);
        for (var i = 0; i < 60 && _actions.Calls.Count(c => c.StartsWith("buy")) < 2; i++)
            Tick();
        Assert.Equal($"buy {BigHp}@1x10", _actions.Calls.Last(c => c.StartsWith("buy")));
        // Пришло 10 и ещё 10 подобрал — банок хватает
        Potions(BigHp, 20, 5);
        _world.Money = 500;
        for (var i = 0; i < 6; i++)
            Tick();
        Assert.Contains(_log, e => e.Message.StartsWith("Купил у торговца Торговец: «Целебное зелье» ×10"));
        _world.Bag.Clear();
        for (var i = 0; i < 12; i++)
            Tick();
        Assert.Equal($"buy {BigHp}@1x20", _actions.Calls.Where(c => c.StartsWith("buy")).ElementAt(2));
    }

    // Напали посреди разговора — бросает, окно закрывает
    [Fact]
    public void Attacked_DropsDeal()
    {
        Potions(SmallHp, 15);
        Vendor(30);
        Tick();
        Tick();
        _world.Npcs.Add(new NpcInfo(0x7000, 0x7000, NpcKind.Mob, NpcState.Attacking, _world.Wid, new Position(2, 0, 0), "Волк", 0) { Tid = 77 });
        Tick();
        Assert.Contains(_log, e => e.Message == "Напали — покупку банок бросаю");
        Assert.Null(Buy);
    }
}
