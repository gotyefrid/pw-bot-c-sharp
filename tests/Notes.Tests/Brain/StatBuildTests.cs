using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.Brain;
using Notes.Core.Brain.Develop;
using Notes.Core.GameFiles;
using Notes.Core.Logging;
using Notes.Core.Profiles;
using Notes.Core.Settings;
using Notes.Core.World;
using Notes.Tests.Fakes;
using Xunit;

namespace Notes.Tests.Brain;

// Сценарий очков: вшитый «Оборотень: танк» — ровно сетка оборотня (сила 5 + ⌊2,5·(L−1)⌋, ловкость 5 + ⌊(L−1)/2⌋, остальное в выносливость)
public sealed class StatBuildTests
{
    private static StatBuild Tank => StatBuilds.Load(null).Find("barbarian-tank")!;

    [Theory]
    [InlineData(1, 5, 5)]
    [InlineData(2, 7, 5)]
    [InlineData(12, 32, 10)]
    [InlineData(13, 35, 11)]
    [InlineData(20, 52, 14)]
    [InlineData(40, 102, 24)]
    [InlineData(100, 252, 54)]
    public void Targets_AsInGrid(int level, int strength, int agility)
    {
        var t = Tank.Targets(level);
        Assert.Equal((strength, agility, 5), (t[Stat.Strength], t[Stat.Agility], t[Stat.Energy]));
    }

    // «Вар стандарт»: на 105-м сила 300, ловкость 150, интеллект 5 (выносливость — остаток 85), по пути ровно
    [Theory]
    [InlineData(1, 5, 5)]
    [InlineData(10, 30, 17)]
    [InlineData(50, 143, 73)]
    [InlineData(100, 285, 143)]
    [InlineData(105, 300, 150)]
    public void WarriorStandard_Targets(int level, int strength, int agility)
    {
        var war = StatBuilds.Load(null).Find("warrior-standard")!;
        Assert.Equal(0, war.Class);
        var t = war.Targets(level);
        Assert.Equal((strength, agility, 5), (t[Stat.Strength], t[Stat.Agility], t[Stat.Energy]));
    }

    // «Танк стандарт» (оборотень): на 105-м сила 300, ловкость 50, интеллект 5 (выносливость — остаток 185)
    [Theory]
    [InlineData(1, 5, 5)]
    [InlineData(10, 30, 8)]
    [InlineData(50, 143, 26)]
    [InlineData(100, 285, 47)]
    [InlineData(105, 300, 50)]
    public void BarbarianStandard_Targets(int level, int strength, int agility)
    {
        var tank = StatBuilds.Load(null).Find("barbarian-standard")!;
        Assert.Equal(4, tank.Class);
        var t = tank.Targets(level);
        Assert.Equal((strength, agility, 5), (t[Stat.Strength], t[Stat.Agility], t[Stat.Energy]));
    }

    // «Маг стандарт» (маг, шаман, друид, жрец, мистик): на 105-м интеллект 300, сила 57, ловкость 5 (выносливость — остаток 178)
    [Theory]
    [InlineData("mage-standard", 1)]
    [InlineData("shaman-standard", 2)]
    [InlineData("druid-standard", 3)]
    [InlineData("priest-standard", 7)]
    [InlineData("mystic-standard", 9)]
    public void MageStandard_Targets(string id, int cls)
    {
        var mage = StatBuilds.Load(null).Find(id)!;
        Assert.Equal((cls, "Маг стандарт"), (mage.Class, mage.Name));
        foreach (var (level, energy, strength) in new[] { (1, 5, 5), (10, 30, 9), (50, 143, 29), (100, 285, 54), (105, 300, 57) })
        {
            var t = mage.Targets(level);
            Assert.Equal((energy, strength, 5), (t[Stat.Energy], t[Stat.Strength], t[Stat.Agility]));
        }
    }

    // Лучник и убийца: на 105-м ловкость 300, сила 109, интеллект 5 (выносливость — остаток 126)
    [Theory]
    [InlineData("archer-standard", 6)]
    [InlineData("assassin-standard", 5)]
    public void AgilityStandard_Targets(string id, int cls)
    {
        var build = StatBuilds.Load(null).Find(id)!;
        Assert.Equal(cls, build.Class);
        foreach (var (level, agility, strength) in new[] { (1, 5, 5), (10, 30, 14), (50, 143, 54), (100, 285, 104), (105, 300, 109) })
        {
            var t = build.Targets(level);
            Assert.Equal((agility, strength, 5), (t[Stat.Agility], t[Stat.Strength], t[Stat.Energy]));
        }
    }

    // «Страж стандарт»: на 105-м сила 265, ловкость 150, интеллект 5 (выносливость — остаток 120)
    [Theory]
    [InlineData(1, 5, 5)]
    [InlineData(10, 27, 17)]
    [InlineData(50, 127, 73)]
    [InlineData(100, 252, 143)]
    [InlineData(105, 265, 150)]
    public void GuardianStandard_Targets(int level, int strength, int agility)
    {
        var guard = StatBuilds.Load(null).Find("guardian-standard")!;
        Assert.Equal(8, guard.Class);
        var t = guard.Targets(level);
        Assert.Equal((strength, agility, 5), (t[Stat.Strength], t[Stat.Agility], t[Stat.Energy]));
    }

    // У каждого класса 0…9 есть хотя бы один вшитый сценарий
    [Fact]
    public void EveryClass_HasEmbeddedBuild()
    {
        var builds = StatBuilds.Load(null);
        Assert.Equal(Enumerable.Range(0, 10), builds.All.Select(b => b.Class).Distinct().OrderBy(c => c));
    }

    // У каждого класса — ровно один стандарт («…-standard»): им бот вкладывает, когда сценарий не выбран
    [Fact]
    public void EveryClass_HasOneStandard()
    {
        var builds = StatBuilds.Load(null);
        foreach (var cls in Enumerable.Range(0, 10))
            Assert.Single(builds.All, b => b.Class == cls && b.Id.EndsWith("-standard", StringComparison.Ordinal));
        Assert.Equal("barbarian-standard", builds.Standard(4)?.Id);
    }

    [Fact]
    public void Embedded_ReadsWithoutProblems()
    {
        var builds = StatBuilds.Load(null);
        Assert.Null(builds.Problem);
        Assert.Equal(4, Tank.Class);
    }

    // Догон, строки сетки: 12-й ур. 19/7/45 — на 13-м ловкость +4, сила +1; на 14-м сила +5; на сетке — остаток в выносливость
    [Fact]
    public void Plan_CatchesUpInWriteOrder_ThenRest()
    {
        Assert.Equal(new HostStats(0, 0, 1, 4), Tank.Plan(13, new HostStats(45, 5, 19, 7), 5));
        Assert.Equal(new HostStats(0, 0, 5, 0), Tank.Plan(14, new HostStats(45, 5, 20, 11), 5));
        Assert.Equal(new HostStats(1, 0, 3, 1), Tank.Plan(21, new HostStats(45, 5, 52, 14), 5));
        Assert.Equal(new HostStats(3, 0, 2, 0), Tank.Plan(22, new HostStats(46, 5, 55, 15), 5));
        // Новый перс 2-го уровня: 5 очков — сила +2, остальное в выносливость
        Assert.Equal(new HostStats(3, 0, 2, 0), Tank.Plan(2, new HostStats(5, 5, 5, 5), 5));
    }

    // Следующий отрезок считает от набранного прошлым; без rest остаток не тратится
    [Fact]
    public void SeveralSteps_FromReached_NoRestKeepsPoints()
    {
        var builds = StatBuilds.Parse("""
            [ { "id": "t", "name": "Т", "class": 1, "steps": [
                { "fromLevel": 1, "everyLevels": 1, "energy": 5 },
                { "fromLevel": 11, "everyLevels": 1, "energy": 3, "strength": 2 } ] } ]
            """);
        var b = builds.Find("t")!;
        var t = b.Targets(15);
        Assert.Equal((5 + 50 + 12, 5 + 8), (t[Stat.Energy], t[Stat.Strength]));
        Assert.Equal(new HostStats(0, 3, 0, 0), b.Plan(15, new HostStats(5, 64, 13, 5), 10));
    }

    [Theory]
    [InlineData("""[ { "id": "x", "class": 4, "steps": [ { "fromLevel": 1, "everyLevels": 2, "luck": 1 } ] } ]""")]
    [InlineData("""[ { "id": "x", "class": 4, "steps": [ { "fromLevel": 1, "everyLevels": 0, "strength": 1 } ] } ]""")]
    [InlineData("""[ { "id": "x", "class": 12, "steps": [ { "strength": 1 } ] } ]""")]
    [InlineData("""[ { "id": "x", "class": 4, "steps": [ ] } ]""")]
    [InlineData("""[ { "id": "x", "class": 4, "steps": [ { "strength": 1 } ] }, { "id": "x", "class": 4, "steps": [ { "strength": 1 } ] } ]""")]
    [InlineData("не json")]
    [InlineData("""[ { "id": "x", "class": {}, "steps": [ { "strength": 1 } ] } ]""")]
    [InlineData("""[ { "id": "x", "class": 4, "steps": [ { "strength": [5] } ] } ]""")]
    [InlineData("""[ { "id": "x", "class": 4, "steps": [ { "strength": 99999999999 } ] } ]""")]
    [InlineData("""[ { "id": [], "class": 4, "steps": [ { "strength": 1, "rest": {} } ] } ]""")]
    public void Broken_NoBuilds_WithProblem(string json)
    {
        var builds = StatBuilds.Parse(json);
        Assert.Empty(builds.All);
        Assert.NotNull(builds.Problem);
    }

    [Fact]
    public void FileInBuildsFolder_WinsOverEmbedded()
    {
        var dir = Path.Combine(Path.GetTempPath(), "notes-builds-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, StatBuilds.FileName), """[ { "id": "mine", "class": 1, "steps": [ { "energy": 5 } ] } ]""");
            Assert.Equal(["mine"], StatBuilds.Load(dir).All.Select(b => b.Id));
            Assert.NotNull(StatBuilds.Load(Path.Combine(dir, "нет")).Find("barbarian-tank"));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}

public sealed class DevelopBehaviorTests
{
    // Свои и свободные сходятся с уровнем: 44 + 5 + 19 + 7 + 5 = 80 = 4·5 + 5·12
    private readonly FakeWorld _world = new() { Class = 4, Level = 13, StatPoints = 5, Stats = new HostStats(44, 5, 19, 7) };
    private const uint RingTid = 700, AgilityRing = 701, StrengthRing = 702;
    private static readonly Dictionary<uint, string[]> Addons = new()
    {
        [RingTid] = ["Сила +5", "Ловкость +2"], [AgilityRing] = ["Ловкость +2"], [StrengthRing] = ["Сила +2"],
    };
    private GearCatalog? _catalog = new(_ => null, item => Addons.TryGetValue(item.Tid, out var texts) ? texts : [], _ => 0);
    private readonly FakeActions _actions = new();
    private readonly List<LogEntry> _log = [];
    private readonly BotSettings _settings = new();
    private IBotRunner? _brain;

    private sealed class ListSink(List<LogEntry> entries) : ILogSink
    {
        public void Write(LogEntry entry) => entries.Add(entry);
    }

    public DevelopBehaviorTests()
    {
        _settings.Target.KillMobs = false;
        _settings.Pet.Enabled = false;
        _settings.Potions.MpPercent = 0;
        _settings.Develop.AutoStats = true;
        _settings.Develop.StatBuild = "barbarian-tank";
    }

    private IBotRunner Brain => _brain ??= BotModes.Create(BotMode.LevelUp,
        new ActionRunner(new GameControl(_actions), NullLogger.Instance), new ClassSkills(), _settings,
        new Logger { MinLevel = LogLevel.Debug }.AddSink(new ListSink(_log)).For("мозг"), random: new Random(1),
        quests: new QuestGuide(new GuidePoints(new Dictionary<int, List<Position>>())), catalog: () => _catalog);

    private void Tick(int times = 1)
    {
        for (var i = 0; i < times; i++)
            Brain.Tick(_world.Wait(0.5).Snapshot());
    }

    // Снимок держится дольше 3 с — бот решает
    private void Settle() => Tick(8);

    private IEnumerable<string> Stats => _actions.Calls.Where(c => c.StartsWith("stats"));

    [Fact]
    public void FreePoints_InvestedByBuild_Once()
    {
        Tick(5);
        Assert.Empty(Stats);
        Tick(3);
        Assert.Equal(["stats 0 0 1 4"], Stats);
        Assert.Contains(_log, e => e.Message == "Вкладываю очки по сценарию «Оборотень: танк, тяжёлая броня»: сила +1, ловкость +4");
        (_world.StatPoints, _world.Stats) = (0, new HostStats(44, 5, 20, 11));
        for (var i = 0; i < 4; i++)
            Tick();
        Assert.Single(Stats);
    }

    // Галочка выключена — очки не трогаем, даже со сценарием
    [Fact]
    public void AutoOff_NothingInvested()
    {
        _settings.Develop.AutoStats = false;
        Settle();
        Assert.Empty(Stats);
    }

    // Сценарий не выбран — стандарт класса
    [Fact]
    public void NoBuild_StandardOfClass()
    {
        _settings.Develop.StatBuild = "";
        Settle();
        Assert.Single(Stats);
        Assert.Contains(_log, e => e.Message.StartsWith("Вкладываю очки по сценарию «Танк стандарт»"));
    }

    [Fact]
    public void OtherClass_NothingInvested_Logged()
    {
        _world.Class = 3;
        Settle();
        Assert.Empty(Stats);
        Assert.Contains(_log, e => e.Message.Contains("для другого класса"));
    }

    // 21-й уровень, свои 52/14 (сетка 20-го); кольцо «Сила +5, Ловкость +2» — игра показывает 57/16. По сетке 21-го — сила +3,
    // ловкость +1, выносливость +1, а не всё в выносливость
    [Fact]
    public void GearBonus_NotCountedAsOwn()
    {
        WearRing();
        (_world.Level, _world.Stats) = (21, new HostStats(44, 5, 57, 16));
        Settle();
        Assert.Equal(["stats 1 0 3 1"], Stats);
    }

    [Fact]
    public void BrokenGear_GivesNothing()
    {
        WearRing(broken: true);
        (_world.Level, _world.Stats) = (21, new HostStats(44, 5, 52, 14));
        Settle();
        Assert.Equal(["stats 1 0 3 1"], Stats);
    }

    // Очки нового уровня пришли, уровень ещё старый: сумма не сходится — ждём; уровень пришёл — вкладываем по нему
    [Fact]
    public void PointsBeforeLevel_Waits()
    {
        (_world.Level, _world.Stats) = (20, new HostStats(44, 5, 52, 14));
        Settle();
        Assert.Empty(Stats);
        Assert.Contains(_log, e => e.Message.Contains("не сходятся с уровнем 20"));
        _world.Level = 21;
        Settle();
        Assert.Equal(["stats 1 0 3 1"], Stats);
    }

    [Fact]
    public void GearAddonsUnknown_NothingInvested()
    {
        WearRing();
        _catalog = null;
        (_world.Level, _world.Stats) = (21, new HostStats(44, 5, 57, 16));
        Settle();
        Assert.Empty(Stats);
        Assert.Contains(_log, e => e.Message.Contains("свойства надетых вещей не прочитать"));
    }

    [Fact]
    public void ClassUnknown_NothingInvested_Logged()
    {
        _world.Class = null;
        Settle();
        Assert.Empty(Stats);
        Assert.Contains(_log, e => e.Message == "Очки не вкладываю: класс персонажа неизвестен");
    }

    // Сменил кольцо «Ловкость +2» на «Сила +2»: надетое уже новое, характеристики от сервера ещё старые (52/16). Сумма та же —
    // предохранитель пропустил бы, и вышло бы «сила +5» вместо «сила +3, ловкость +1, выносливость +1». Ждём, пока снимок устоится
    [Fact]
    public void GearSwapped_StatsLate_WaitsForSteadySnapshot()
    {
        WearRing(tid: AgilityRing);
        (_world.Level, _world.Stats) = (21, new HostStats(44, 5, 52, 16));
        Tick(4);
        _world.Equipment.Clear();
        WearRing(tid: StrengthRing);
        Tick(4);
        Assert.Empty(Stats);
        _world.Stats = new HostStats(44, 5, 54, 14);
        Settle();
        Assert.Equal(["stats 1 0 3 1"], Stats);
    }

    private void WearRing(bool broken = false, uint tid = RingTid)
        => _world.Equipment.Add(new InventoryItem(20, tid, 0, 1, null, null)
            { Addons = [new ItemAddon(441, [5])], MaxDurability = 100, Durability = broken ? 0 : 100 });

    [Fact]
    public void NpcDialogOpen_Waits()
    {
        _world.NpcDialogOpen = true;
        Tick();
        Assert.Empty(Stats);
        _world.NpcDialogOpen = false;
        Settle();
        Assert.Single(Stats);
    }

    private DevelopNote? Note => Brain.Part<DevelopBehavior>()!.Note;

    // Строка для окна: сначала ждёт, пока снимок устоится, потом — что вкладывает; вложил — очков нет
    [Fact]
    public void Note_WaitsSteady_ThenInvests()
    {
        Tick();
        Assert.Equal(new DevelopNote("Не вкладываю: жду, пока характеристики устоятся (3 с после смены вещей, уровня или очков)",
            DevelopNoteKind.Waiting), Note);
        Settle();
        Assert.Equal(new DevelopNote("Вкладываю: сила +1, ловкость +4", DevelopNoteKind.Doing), Note);
        (_world.StatPoints, _world.Stats) = (0, new HostStats(44, 5, 20, 11));
        Tick(2);
        Assert.Equal(new DevelopNote("Свободных очков нет", DevelopNoteKind.Idle), Note);
    }

    [Fact]
    public void Note_AutoOff()
    {
        _settings.Develop.AutoStats = false;
        Tick();
        Assert.Equal(DevelopNoteKind.Idle, Note!.Kind);
        Assert.Equal("Очки не трогаю — распределяете сами", Note.Text);
    }

    [Fact]
    public void Note_NpcDialog()
    {
        _world.NpcDialogOpen = true;
        Settle();
        Assert.Equal("Не вкладываю: открыт разговор с NPC", Note!.Text);
    }

    // Бой: ход занимает бой (до развития не доходит) — причину ставит наблюдатель
    [Fact]
    public void Note_Fight()
    {
        _world.AddMob(0x80000001, "Волк", 3, FakeWorld.HostWid, NpcState.Attacking);
        Settle();
        Assert.Empty(Stats);
        Assert.Equal("Не вкладываю: бой — вложу, когда закончится", Note!.Text);
    }

    [Fact]
    public void Note_SumMismatch_IsProblem()
    {
        (_world.Level, _world.Stats) = (20, new HostStats(44, 5, 52, 14));
        Settle();
        Assert.Equal(DevelopNoteKind.Problem, Note!.Kind);
        Assert.Contains("не сходятся с уровнем 20", Note.Text);
    }

    [Fact]
    public void Note_OtherClass_IsProblem()
    {
        _world.Class = 3;
        Settle();
        Assert.Equal(new DevelopNote("Не вкладываю: сценарий «Оборотень: танк, тяжёлая броня» для другого класса", DevelopNoteKind.Problem), Note);
    }
}
