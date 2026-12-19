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
    private readonly FakeWorld _world = new() { Class = 4, Level = 13, StatPoints = 5, Stats = new HostStats(45, 5, 19, 7) };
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
        _settings.Develop.StatBuild = "barbarian-tank";
    }

    private IBotRunner Brain => _brain ??= BotModes.Create(BotMode.LevelUp,
        new ActionRunner(new GameControl(_actions), NullLogger.Instance), new ClassSkills(), _settings,
        new Logger { MinLevel = LogLevel.Debug }.AddSink(new ListSink(_log)).For("мозг"), random: new Random(1),
        quests: new QuestGuide(new GuidePoints(new Dictionary<int, List<Position>>())));

    private void Tick() => Brain.Tick(_world.Wait(0.5).Snapshot());

    private IEnumerable<string> Stats => _actions.Calls.Where(c => c.StartsWith("stats"));

    [Fact]
    public void FreePoints_InvestedByBuild_Once()
    {
        Tick();
        Assert.Equal(["stats 0 0 1 4"], Stats);
        Assert.Contains(_log, e => e.Message == "Вкладываю очки по сценарию «Оборотень: танк, тяжёлая броня»: сила +1, ловкость +4");
        (_world.StatPoints, _world.Stats) = (0, new HostStats(45, 5, 20, 11));
        for (var i = 0; i < 4; i++)
            Tick();
        Assert.Single(Stats);
    }

    [Fact]
    public void NoBuild_NothingInvested()
    {
        _settings.Develop.StatBuild = "";
        for (var i = 0; i < 4; i++)
            Tick();
        Assert.Empty(Stats);
    }

    [Fact]
    public void OtherClass_NothingInvested_Logged()
    {
        _world.Class = 3;
        for (var i = 0; i < 4; i++)
            Tick();
        Assert.Empty(Stats);
        Assert.Contains(_log, e => e.Message.Contains("для другого класса"));
    }

    [Fact]
    public void NpcDialogOpen_Waits()
    {
        _world.NpcDialogOpen = true;
        Tick();
        Assert.Empty(Stats);
        _world.NpcDialogOpen = false;
        Tick();
        Assert.Single(Stats);
    }
}
