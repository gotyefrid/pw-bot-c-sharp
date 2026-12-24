using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.Brain;
using Notes.Core.Logging;
using Notes.Core.Profiles;
using Notes.Core.Settings;
using Notes.Core.World;
using Notes.Tests.Fakes;
using Xunit;

namespace Notes.Tests.Brain;

/// <summary>«Надеть лучшее»: решение (<see cref="WearBest"/>) и поведение в мозге.</summary>
public sealed class WearBestTests
{
    private const uint Worn = 902, Strong = 901, Contested = 903, MageOnly = 904, HighLevel = 905, Ring = 301, Ring2 = 302, Necklace = 174;

    private static readonly Dictionary<uint, GearInfo> Gear = new()
    {
        [Worn] = Armor(Worn, 10, 10),
        [Strong] = Armor(Strong, 50, 10),
        [Contested] = Armor(Contested, 50, 0),
        [MageOnly] = Armor(MageOnly, 80, 80) with { Classes = 0x2 },
        [HighLevel] = Armor(HighLevel, 80, 80) with { Level = 30 },
        [Ring] = Jewel(Ring, 247, damage: 4, mask: 0x600),
        [Ring2] = Jewel(Ring2, 247, damage: 6, mask: 0x600),
        // Ожерелье только на уклонение — не «своё»
        [Necklace] = Jewel(Necklace, 171, dodge: 5, mask: 0x4),
    };

    private static readonly RewardGearData Data = new() { Ring = 247, HeavyClasses = [0, 4, 8] };

    private readonly FakeWorld _world = new() { Class = 0, Stats = new HostStats(5, 5, 5, 5), Level = 10 };
    private readonly GearCatalog _catalog = new(tid => Gear.TryGetValue(tid, out var g) && g.Kind is GearKind.Armor or GearKind.Weapon ? g : null,
        _ => [], _ => 0, tid => Gear.TryGetValue(tid, out var g) ? g : null);

    private static GearInfo Armor(uint tid, int defence, int magic)
        => new(tid, $"доспех {tid}", GearKind.Armor, 4) { Defence = defence, MagicDefence = magic, Classes = 0xFFF, Level = 1 };

    private static GearInfo Jewel(uint tid, uint type, uint mask, int damage = 0, int dodge = 0, int defence = 0)
        => new(tid, $"украшение {tid}", GearKind.Decoration, ShopReader.LowestSlot(mask))
        {
            Group = type, DamageLow = damage, DamageHigh = damage, Dodge = dodge, Defence = defence, Classes = 0xFFF, Level = 1, EquipSlots = mask,
        };

    private static InventoryItem Item(int slot, uint tid) => new(slot, tid, 0, 1, null, null) { Name = Gear[tid].Name, Wearable = true };

    private WearPick? Pick(List<(InventoryItem, string)>? skipped = null) => WearBest.Pick(_world.Snapshot(), _catalog, Data, skipped);

    public WearBestTests()
    {
        _settings.Loot.WearBetter = true;
        _world.Equipment.Add(Item(4, Worn));
    }

    // Нет записи — выключено; записанный выбор игрока остаётся
    [Theory]
    [InlineData("{}", false)]
    [InlineData("{ \"loot\": { \"wearBetter\": true } }", true)]
    public void OffByDefault_SavedChoiceStays(string json, bool on) => Assert.Equal(on, SettingsJson.Parse(json).Loot.WearBetter);

    [Fact]
    public void BetterInEverythingImportant_Wears()
    {
        _world.Bag.AddRange([Item(0, Contested), Item(1, Strong)]);

        var pick = Pick();

        Assert.Equal((Strong, 4, Worn), (pick!.Item.Tid, pick.Slot, pick.Worn!.Tid));
    }

    // Спорно (защита больше, маг. защита меньше) — не трогаем, но говорим почему; не для класса и мал уровень — не надеваем
    [Fact]
    public void ContestedForeignOrTooHighLevel_DoesNotWear()
    {
        _world.Bag.AddRange([Item(0, Contested), Item(1, MageOnly), Item(2, HighLevel)]);
        var skipped = new List<(InventoryItem, string)>();

        Assert.Null(Pick(skipped));
        Assert.Equal([Contested], skipped.Select(s => s.Item1.Tid));
    }

    // Ценная надетая (с именем создателя) и спорная в сумке — не меняем
    [Fact]
    public void ValuableWorn_NotSwappedForContested()
    {
        _world.Equipment[0] = Item(4, Worn) with { Maker = "Мастер" };
        _world.Bag.Add(Item(0, Contested));

        Assert.Null(Pick());
    }

    // Кольцо на свой урон — в пустое место (первое занято — во второе); ожерелье на уклонение — не своё
    [Fact]
    public void Decoration_OwnIntoEmptySlot()
    {
        _world.Bag.AddRange([Item(0, Necklace), Item(1, Ring2)]);
        _world.Equipment.Add(Item(9, Ring));

        Assert.Equal((Ring2, 10), (Pick()!.Item.Tid, Pick()!.Slot));
    }

    // Перевязь лучше надетой (защита больше, атака та же) — надевает на её место
    [Fact]
    public void Decoration_BetterThanWorn_WearsOnItsSlot()
    {
        Gear[311] = Jewel(311, 250, mask: 0x20, defence: 17);
        Gear[312] = Jewel(312, 250, mask: 0x20, defence: 39);
        _world.Equipment.Add(Item(5, 311));
        _world.Bag.Add(Item(0, 312));

        var pick = Pick();

        Assert.Equal((312u, 5, 311u), (pick!.Item.Tid, pick.Slot, pick.Worn!.Tid));
    }

    // Два кольца надеты: лучше только одного — меняет его; лучше обоих — меняет более слабое (меньше защита)
    [Fact]
    public void Ring_ReplacesTheWeakerWorn()
    {
        Gear[321] = Jewel(321, 247, mask: 0x600, damage: 6, defence: 5);
        Gear[322] = Jewel(322, 247, mask: 0x600, damage: 4, defence: 5);
        Gear[323] = Jewel(323, 247, mask: 0x600, damage: 5, defence: 5);
        _world.Equipment.AddRange([Item(9, 321), Item(10, 322)]);
        _world.Bag.Add(Item(0, 323));

        Assert.Equal((323u, 10, 322u), (Pick()!.Item.Tid, Pick()!.Slot, Pick()!.Worn!.Tid));

        Gear[324] = Jewel(324, 247, mask: 0x600, damage: 6, defence: 2);
        Gear[325] = Jewel(325, 247, mask: 0x600, damage: 9, defence: 6);
        _world.Equipment.Clear();
        _world.Equipment.AddRange([Item(9, 321), Item(10, 324)]);
        _world.Bag[0] = Item(0, 325);

        Assert.Equal((325u, 10), (Pick()!.Item.Tid, Pick()!.Slot));
    }

    // Украшение спорно (атака больше, защита меньше) — не надевает, причина в лог
    [Fact]
    public void Decoration_Contested_Skipped()
    {
        Gear[331] = Jewel(331, 250, mask: 0x20, damage: 1, defence: 20);
        Gear[332] = Jewel(332, 250, mask: 0x20, damage: 9, defence: 10);
        _world.Equipment.Add(Item(5, 331));
        _world.Bag.Add(Item(0, 332));
        var skipped = new List<(InventoryItem, string)>();

        Assert.Null(Pick(skipped));
        var (item, why) = Assert.Single(skipped);
        Assert.Equal(332u, item.Tid);
        Assert.StartsWith("спорно", why);
    }

    // Надет лук: арбалет «лучше» не надевает (другие снаряды), лук лучше — надевает; руки пустые — любое оружие
    [Fact]
    public void Weapon_OnlySameSubType()
    {
        var bow = new GearInfo(212, "лук", GearKind.Weapon, 0) { SubType = 96, DamageLow = 10, DamageHigh = 10, Classes = 0xFFF, Level = 1 };
        var strongBow = bow with { Tid = 220, Name = "сильный лук", DamageLow = 30, DamageHigh = 30 };
        var crossbow = bow with { Tid = 255, Name = "арбалет", SubType = 209, DamageLow = 50, DamageHigh = 50 };
        foreach (var g in new[] { bow, strongBow, crossbow })
            Gear[g.Tid] = g;
        _world.Equipment.Add(Item(0, 212));
        _world.Bag.Add(Item(0, 255));
        Assert.Null(Pick());

        _world.Bag.Add(Item(1, 220));
        Assert.Equal(220u, Pick()!.Item.Tid);

        _world.Equipment.RemoveAll(e => e.Slot == 0);
        Assert.Equal(255u, Pick()!.Item.Tid);
    }

    // Привязывается при надевании — сам не надевает, говорит почему (лучше надетого и украшение в пустое место — тоже)
    [Fact]
    public void BindsOnEquip_Skipped()
    {
        Gear[906] = Armor(906, 90, 90) with { BindsOnEquip = true };
        Gear[307] = Jewel(307, 247, damage: 9, mask: 0x600) with { BindsOnEquip = true };
        _world.Bag.AddRange([Item(0, 906), Item(1, 307)]);
        var skipped = new List<(InventoryItem, string)>();

        Assert.Null(Pick(skipped));
        Assert.Equal([906u, 307u], skipped.Select(s => s.Item1.Tid));
        Assert.All(skipped, s => Assert.Contains("привязывается при надевании", s.Item2));
    }

    // ── Поведение ────────────────────────────────────────────────────────────

    private readonly FakeActions _actions = new();
    private readonly List<LogEntry> _log = [];
    private readonly BotSettings _settings = new();
    private IBotRunner? _brain;

    private sealed class ListSink(List<LogEntry> entries) : ILogSink
    {
        public void Write(LogEntry entry) => entries.Add(entry);
    }

    private IBotRunner Brain => _brain ??= Create();

    private IBotRunner Create()
    {
        _settings.Target.KillMobs = false;
        _settings.Pet.Enabled = false;
        _settings.Potions.MpPercent = 0;
        _settings.Loot.SellNames = [];
        return BotModes.Create(BotMode.FarmMobs, new ActionRunner(new GameControl(_actions), NullLogger.Instance), new ClassSkills(), _settings,
            new Logger { MinLevel = LogLevel.Debug }.AddSink(new ListSink(_log)).For("мозг"), random: new Random(1),
            catalog: () => _catalog, rewardGear: Data);
    }

    private void Tick(double seconds = 0.25) => Brain.Tick(_world.Wait(seconds).Snapshot());

    [Fact]
    public void Brain_WearsBetter_MarksTakenOff_OnceForSameBag()
    {
        _world.Bag.Add(Item(3, Strong));

        Tick();
        Assert.Equal(["equip 3 4"], _actions.Calls);

        // Игра поменяла местами: новое надето, старое в той же ячейке сумки
        _world.Equipment[0] = Item(4, Strong);
        _world.Bag[0] = Item(3, Worn);
        Tick();
        Tick();

        Assert.Equal(["equip 3 4"], _actions.Calls);
        Assert.Contains(Worn, _catalog.TakenOff);
        Assert.Contains(_log, e => e.Message.StartsWith($"Надел «доспех {Strong}» вместо «доспех {Worn}»"));
    }

    [Fact]
    public void Brain_Off_OrAttacked_DoesNotWear()
    {
        _world.Bag.Add(Item(3, Strong));
        _settings.Loot.WearBetter = false;
        Tick();
        Assert.Empty(_actions.Calls);

        var on = _settings.Clone();
        on.Loot.WearBetter = true;
        Brain.UpdateSettings(on);
        _world.AddMob(0x80000001, "Волк", 3, targetWid: FakeWorld.HostWid, hp: 100);
        Tick();
        Assert.DoesNotContain(_actions.Calls, c => c.StartsWith("equip"));
    }

    // Игра не надела — с той же сумкой не пробует снова
    [Fact]
    public void Brain_EquipRejected_DoesNotRetry()
    {
        _world.Bag.Add(Item(3, Strong));

        for (var i = 0; i < 10; i++)
            Tick(1);

        Assert.Single(_actions.Calls, c => c == "equip 3 4");
        Assert.Contains(_log, e => e.Message.Contains("больше не пробую"));
    }
}
