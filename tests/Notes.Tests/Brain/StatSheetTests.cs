using System.Collections.Generic;
using System.Linq;
using Notes.Core.Brain.Develop;
using Notes.Core.Profiles;
using Notes.Core.Settings;
using Notes.Core.World;
using Notes.Tests.Fakes;
using Xunit;

namespace Notes.Tests.Brain;

// Окно «Развитие»: тот же расчёт, что у бота. Пример — воин 47-го с 5 свободными (свои 132/67/41/5); его мечи: 47-го — сила 135,
// ловкость 69; 105-го — 300 и 150
public sealed class StatSheetTests
{
    private const uint RingTid = 700;
    private static readonly RewardGearData ClassGear = new() { HeavyArmor = [127], HeavyClasses = [0], ClassWeapons = new() { [0] = [1] } };
    private static readonly List<GearInfo> Gear = [Sword(1, 47, 135, 69), Sword(2, 105, 300, 150)];
    private readonly FakeWorld _world = new() { Class = 0, Level = 47, StatPoints = 5, Stats = new HostStats(41, 5, 132, 67) };
    private readonly DevelopSettings _settings = new() { AutoStats = true };
    private Dictionary<uint, string[]> _addons = new() { [RingTid] = ["Сила +5"] };

    private static GearInfo Sword(uint tid, int level, int strength, int agility)
        => new(tid, "Меч", GearKind.Weapon, 0) { Group = 1, Level = level, Classes = 1, Strength = strength, Agility = agility };

    private StatSheet Sheet(bool world = true, bool running = true, DevelopNote? note = null, bool catalog = true, bool gear = true)
        => StatSheet.Make(_settings, world ? _world.Snapshot() : null,
            catalog ? item => _addons.TryGetValue(item.Tid, out var texts) ? texts : [] : null, running, note, gear ? Gear : null, ClassGear);

    private static int?[] Column(StatSheet sheet, System.Func<StatLine, int?> pick) => sheet.Lines.Select(pick).ToArray();

    private const string Next47 = "сила +3, ловкость +2 — под вещи: сила до 135 («Меч» 47-го ур.), ловкость до 69 («Меч» 47-го ур.)";

    [Fact]
    public void Warrior47_OwnTargetAddFinal()
    {
        var sheet = Sheet();

        Assert.Null(sheet.Problem);
        Assert.Equal(["Сила", "Ловкость", "Выносливость", "Интеллект"], sheet.Lines.Select(l => l.Name));
        Assert.Equal([132, 67, 41, 5], Column(sheet, l => l.Own));
        Assert.Equal([135, 69, 41, 5], Column(sheet, l => l.Target));
        Assert.Equal([3, 2, 0, 0], Column(sheet, l => l.Add));
        Assert.Equal([300, 150, 85, 5], Column(sheet, l => l.Final));
        Assert.Equal(Next47, sheet.Next);
        Assert.Equal("выносливость +5", sheet.PerLevel);
        Assert.Equal((47, 5), (sheet.Level, sheet.Free));
    }

    [Fact]
    public void Levels_EveryTenAndCurrentAnd105()
    {
        var sheet = Sheet();

        Assert.Equal([1, 10, 20, 30, 40, 47, 50, 60, 70, 80, 90, 100, 105], sheet.Levels.Select(l => l.Level));
        Assert.Equal(47, Assert.Single(sheet.Levels, l => l.Current).Level);
        var last = sheet.Levels.Last();
        Assert.Equal((300, 150, 85, 5, 540), (last.Strength, last.Agility, last.Vitality, last.Energy, last.Total));
        Assert.Equal((5, 5, 5, 5), (sheet.Levels[0].Strength, sheet.Levels[0].Agility, sheet.Levels[0].Vitality, sheet.Levels[0].Energy));
        Assert.All(sheet.Levels, l => Assert.Equal(StatBuild.Total(l.Level), l.Total));
    }

    // Кольцо «Сила +5»: в игре 137, свои 132 — вкладывает от своих
    [Fact]
    public void GearBonus_GameVsOwn()
    {
        _world.Stats = new HostStats(41, 5, 137, 67);
        _world.Equipment.Add(new InventoryItem(20, RingTid, 0, 1, null, null) { Addons = [new ItemAddon(441, [5])], MaxDurability = 100, Durability = 100 });

        var sheet = Sheet();

        Assert.Equal([137, 67, 41, 5], Column(sheet, l => l.Game));
        Assert.Equal([132, 67, 41, 5], Column(sheet, l => l.Own));
        Assert.Equal(Next47, sheet.Next);
    }

    // Свойства вещей ещё не прочитать — своих не знаем, «вложу» не показываем
    [Fact]
    public void GearAddonsUnknown_NoOwnNoAdd()
    {
        _world.Equipment.Add(new InventoryItem(20, RingTid, 0, 1, null, null) { Addons = [new ItemAddon(441, [5])], MaxDurability = 100, Durability = 100 });

        var sheet = Sheet(catalog: false);

        Assert.True(sheet.OwnUnknown);
        Assert.All(sheet.Lines, l => Assert.Null(l.Add));
        Assert.Null(sheet.Next);
        Assert.Equal([135, 69, 41, 5], Column(sheet, l => l.Target));
    }

    // До подключения класса не знаем — считать не по чему
    [Fact]
    public void NoCharacter_Problem()
    {
        var sheet = Sheet(world: false);

        Assert.Contains("когда подключится персонаж", sheet.Problem);
        Assert.False(sheet.Floor.Known);
        Assert.Empty(sheet.Lines);
        Assert.Empty(sheet.Levels);
    }

    // Строка «почему»: галочка выключена → бот стоит → в режиме нет развития → строка поведения
    [Fact]
    public void Note_ByAutoRunningMode()
    {
        var doing = new DevelopNote("Вкладываю: сила +3, ловкость +2", DevelopNoteKind.Doing);

        Assert.Equal(doing, Sheet(note: doing).Note);
        Assert.StartsWith("В этом режиме", Sheet(note: null).Note.Text);
        Assert.StartsWith("Бот стоит", Sheet(running: false, note: doing).Note.Text);
        _settings.AutoStats = false;
        Assert.Equal(new DevelopNote("Очки не трогаю — распределяете сами", DevelopNoteKind.Idle), Sheet(note: doing).Note);
    }

    // Требований вещей нет — вкладывать не по чему: так и пишем, «вложу» не показываем
    [Fact]
    public void NoGear_Problem()
    {
        var sheet = Sheet(gear: false);

        Assert.Equal(StatSheet.GearUnknown, sheet.Problem);
        Assert.Null(sheet.Next);
    }
}
