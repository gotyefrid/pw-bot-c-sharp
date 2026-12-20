using System.Collections.Generic;
using System.Linq;
using Notes.Core.Brain.Develop;
using Notes.Core.Settings;
using Notes.Core.World;
using Notes.Tests.Fakes;
using Xunit;

namespace Notes.Tests.Brain;

// Окно «Развитие»: тот же расчёт, что у бота. Пример — воин со сценарием «Вар стандарт» прежних чисел (на 105-м 300/150/85/5, ровно по
// уровням) 47-го с 5 свободными (свои — сетка 46-го: 132/67/41/5)
public sealed class StatSheetTests
{
    private static readonly StatBuilds Builds = StatBuilds.Parse("""
        [ { "id": "warrior-standard", "name": "Вар стандарт", "class": 0,
            "steps": [ { "fromLevel": 1, "everyLevels": 104, "strength": 295, "agility": 145, "rest": "vitality" } ] },
          { "id": "barbarian-tank", "name": "Оборотень: танк, тяжёлая броня", "class": 4,
            "steps": [ { "fromLevel": 1, "everyLevels": 2, "agility": 1, "strength": 5, "rest": "vitality" } ] } ]
        """);
    private const uint RingTid = 700;
    private readonly FakeWorld _world = new() { Class = 0, Level = 47, StatPoints = 5, Stats = new HostStats(41, 5, 132, 67) };
    private readonly DevelopSettings _settings = new() { AutoStats = true };
    private Dictionary<uint, string[]> _addons = new() { [RingTid] = ["Сила +5"] };

    private StatSheet Sheet(bool world = true, bool running = true, DevelopNote? note = null, bool catalog = true)
        => StatSheet.Make(Builds, _settings, world ? _world.Snapshot() : null,
            catalog ? item => _addons.TryGetValue(item.Tid, out var texts) ? texts : [] : null, running, note);

    private static int?[] Column(StatSheet sheet, System.Func<StatLine, int?> pick) => sheet.Lines.Select(pick).ToArray();

    [Fact]
    public void Warrior47_OwnTargetAddFinal()
    {
        var sheet = Sheet();

        Assert.Equal("«Вар стандарт» — стандарт класса", sheet.Title);
        Assert.Equal(["Сила", "Ловкость", "Выносливость", "Интеллект"], sheet.Lines.Select(l => l.Name));
        Assert.Equal([132, 67, 41, 5], Column(sheet, l => l.Own));
        Assert.Equal([135, 69, 41, 5], Column(sheet, l => l.Target));
        Assert.Equal([3, 2, 0, 0], Column(sheet, l => l.Add));
        Assert.Equal([300, 150, 85, 5], Column(sheet, l => l.Final));
        Assert.Equal("сила +3, ловкость +2", sheet.Next);
        Assert.Equal("сила +3, ловкость +1, выносливость +1", sheet.PerLevel);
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
        Assert.Equal("сила +3, ловкость +2", sheet.Next);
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

    // До подключения: выбранный сценарий — итог и таблица, без «сейчас»; не выбран — класса не знаем, сценария нет
    [Fact]
    public void NoCharacter_OnlyBuildAndTable()
    {
        _settings.StatBuild = "warrior-standard";
        var sheet = Sheet(world: false);

        Assert.Equal("«Вар стандарт»", sheet.Title);
        Assert.Null(sheet.Level);
        Assert.All(sheet.Lines, l => Assert.Null(l.Target));
        Assert.Equal([300, 150, 85, 5], Column(sheet, l => l.Final));
        Assert.Equal(12, sheet.Levels.Count);
        Assert.DoesNotContain(sheet.Levels, l => l.Current);

        _settings.StatBuild = "";
        var none = Sheet(world: false);
        Assert.Null(none.Build);
        Assert.Contains("когда подключится персонаж", none.Problem);
    }

    [Fact]
    public void OtherClassBuild_ShownWithProblem()
    {
        _settings.StatBuild = "barbarian-tank";
        var sheet = Sheet();

        Assert.Equal("сценарий «Оборотень: танк, тяжёлая броня» для другого класса — не вкладываю", sheet.Problem);
        Assert.All(sheet.Lines, l => Assert.Null(l.Add));
        Assert.Null(sheet.Next);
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

    // «По сценарию» — тот же Plan с нуля: у танка оборотня совпадает с целями Targets
    [Fact]
    public void Expected_MatchesTargets()
    {
        var tank = StatBuilds.Load(null).Find("barbarian-tank")!;
        foreach (var level in new[] { 2, 13, 21, 60, 105 })
        {
            var expected = StatSheet.Expected(tank, level);
            var targets = tank.Targets(level);
            Assert.Equal((targets[Stat.Strength], targets[Stat.Agility]), (expected.Strength, expected.Agility));
            Assert.Equal(StatBuild.Total(level), expected.Strength + expected.Agility + expected.Vitality + expected.Energy);
        }
    }

    // Меч 47-го требует ловкость 80 — выше сценария (69): цель и «вложу» — под вещь, строка — почему
    [Fact]
    public void GearAboveBuild_TargetAndNextByGear()
    {
        var sword = new GearInfo(1, "Меч", GearKind.Weapon, 0) { Group = 1, Level = 47, Classes = 1, Strength = 100, Agility = 80 };
        var classGear = new Notes.Core.Profiles.RewardGearData { HeavyArmor = [127], HeavyClasses = [0], ClassWeapons = new() { [0] = [1] } };

        var sheet = StatSheet.Make(Builds, _settings, _world.Snapshot(), item => [], true, null, [sword], classGear);

        Assert.Equal([135, 80, 30, 5], Column(sheet, l => l.Target));
        Assert.Equal([0, 5, 0, 0], Column(sheet, l => l.Add));
        Assert.Equal("ловкость +5 — под вещи: ловкость до 80 («Меч» 47-го ур.)", sheet.Next);
    }

    // Стандарт «под вещи» без требований вещей — вкладывать не по чему: так и пишем, «вложу» не показываем
    [Fact]
    public void GearOnlyStandard_NoGear_Problem()
    {
        var sheet = StatSheet.Make(StatBuilds.Load(null), _settings, _world.Snapshot(), item => [], true, null);

        Assert.Equal(StatSheet.GearUnknown, sheet.Problem);
        Assert.Null(sheet.Next);
    }
}
