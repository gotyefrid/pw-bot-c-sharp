using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.Brain;
using Notes.Core.Brain.Develop;
using Notes.Core.Logging;
using Notes.Core.Profiles;
using Notes.Core.Settings;
using Notes.Core.World;
using Notes.Tests.Fakes;
using Xunit;

namespace Notes.Tests.Brain;

// Скиллы по сценарию: какой учить (NextSkill) и как (окно «Умения» → выучить → закрыть)
public sealed class DevelopSkillsTests
{
    private const int Clarity = 113, Life = 18, Pet = 330, BookTid = 11525;

    // Сверху вниз: 113 до 3, 330 до 1 (нужна книга), 18 до 2 с 10-го уровня
    private static readonly SkillBuilds Builds = SkillBuilds.Parse("""
        [ { "id": "t", "name": "Жрец", "class": 7, "skills": [
            { "skill": 113, "name": "Молитва о ясности", "upTo": 3 },
            { "skill": 330, "name": "Исцеление питомца", "upTo": 1 },
            { "skill": 18, "name": "Молитва о жизни", "upTo": 2, "fromLevel": 10 } ] } ]
        """);
    private static readonly SkillBuild Build = Builds.Find("t")!;

    // Требования как в клиенте 1.4.6 (уровень перса, дух, деньги, книга)
    private static readonly Dictionary<(int, int), SkillNeed> Needs = new()
    {
        [(Clarity, 1)] = new(0, 0, 0, 0), [(Clarity, 2)] = new(5, 240, 30, 0), [(Clarity, 3)] = new(10, 960, 130, 0),
        [(Pet, 1)] = new(3, 40, 10, BookTid), [(Life, 1)] = new(19, 2300, 440, 0),
    };

    private readonly FakeWorld _world = new() { Class = 7, Level = 6, Spirit = 1655, Money = 1560, SkillDialogOpen = false };
    private readonly FakeActions _actions = new();
    private readonly List<LogEntry> _log = [];
    private readonly BotSettings _settings = new();
    private Func<int, int, SkillNeed?>? _needs = (skill, level) => Needs.TryGetValue((skill, level), out var n) ? n : null;
    private bool _serverRefuses, _windowStuck;
    private int _applied;
    private BotBrain? _brain;
    private DevelopBehavior Develop { get; set; } = null!;

    private sealed class ListSink(List<LogEntry> entries) : ILogSink
    {
        public void Write(LogEntry entry) => entries.Add(entry);
    }

    public DevelopSkillsTests()
    {
        _settings.Develop.SkillBuild = "t";
        _world.Skills.Add(new SkillInfo(Clarity, 1, 0, 0, 0, "Молитва о ясности"));
    }

    private BotBrain Brain
    {
        get
        {
            if (_brain is not null)
                return _brain;
            var context = new BrainContext(new ActionRunner(new GameControl(_actions), NullLogger.Instance), new ClassSkills(),
                new Logger { MinLevel = LogLevel.Debug }.AddSink(new ListSink(_log)).For("мозг"), new Random(1))
            { Settings = _settings, SkillNeed = (skill, level) => _needs?.Invoke(skill, level) };
            Develop = new DevelopBehavior(skillBuilds: () => Builds);
            return _brain = new BotBrain(context, [Develop], Develop);
        }
    }

    // Ход мозга, потом «игра»: окно «Умения» открывается и закрывается одной функцией, учёба поднимает уровень скилла
    private void Tick(int times = 1)
    {
        for (var i = 0; i < times; i++)
        {
            Brain.Tick(_world.Wait(0.5).Snapshot());
            for (; _applied < _actions.Calls.Count; _applied++)
            {
                var call = _actions.Calls[_applied];
                if (call == "skills-open" && !(_windowStuck && _world.SkillDialogOpen == true))
                    _world.SkillDialogOpen = !_world.SkillDialogOpen;
                else if (call.StartsWith("learn-skill ") && !_serverRefuses)
                    Learn(int.Parse(call.Substring("learn-skill ".Length)));
            }
        }
    }

    private void Learn(int id)
    {
        var at = _world.Skills.FindIndex(s => s.Id == id);
        if (at < 0)
            _world.Skills.Add(new SkillInfo(id, 1, 0, 0, 0, null));
        else
            _world.Skills[at] = _world.Skills[at] with { Level = _world.Skills[at].Level + 1 };
    }

    private static bool Never(int _) => false;

    private IEnumerable<string> Calls => _actions.Calls.Where(c => c.StartsWith("skills-open") || c.StartsWith("learn-skill"));

    [Fact]
    public void Next_TopFirst_UpTo_FromLevel()
    {
        Assert.Equal((Clarity, 2, null), Pick(_world.Snapshot()));
        _world.Skills[0] = _world.Skills[0] with { Level = 3 };
        // 113 на upTo; 330 — нет книги; 18 — с 10-го уровня
        Assert.Null(DevelopBehavior.NextSkill(Build, _world.Snapshot(), _needs, Never));
    }

    [Fact]
    public void Next_LevelOrBookMissing_LooksLower()
    {
        _world.Skills[0] = _world.Skills[0] with { Level = 2 };
        _world.Bag.Add(new InventoryItem(0, BookTid, 0, 1, null, null));
        // 113 до 3 — нужен 10-й уровень: ниже — 330, книга в сумке
        Assert.Equal((Pet, 1, null), Pick(_world.Snapshot()));
    }

    [Fact]
    public void Next_NotEnoughSpiritOrMoney_SavesAndStops()
    {
        (_world.Spirit, _world.Money) = (200, 20);
        _world.Bag.Add(new InventoryItem(0, BookTid, 0, 1, null, null));
        var step = DevelopBehavior.NextSkill(Build, _world.Snapshot(), _needs, Never)!;
        Assert.Equal((Clarity, 2), (step.Goal.Skill, step.Level));
        Assert.Equal("коплю на «Молитва о ясности» до 2: дух 200 из 240, деньги 20 из 30", step.Saving);
    }

    [Fact]
    public void Next_UnknownNeeds_Attempt_RefusedSkipped()
    {
        _needs = null;
        Assert.Equal((Clarity, 2, null), Pick(_world.Snapshot()));
        // Отказал сервер — 113 пропускаем; 330 без чтения требований — попыткой (книгу не проверить)
        Assert.Equal((Pet, 1, null), Pick(_world.Snapshot(), refused: s => s == Clarity));
    }

    // upTo 12 у скилла с наибольшим уровнем 10: на 10-м — дальше по списку, за таблицей не читаем
    [Fact]
    public void Next_AboveMaxLevel_LooksLower()
    {
        var build = SkillBuilds.Parse("""
            [ { "id": "m", "class": 7, "skills": [ { "skill": 113, "upTo": 12 }, { "skill": 330, "upTo": 1 } ] } ]
            """).Find("m")!;
        _world.Skills[0] = _world.Skills[0] with { Level = 10 };
        _world.Bag.Add(new InventoryItem(0, BookTid, 0, 1, null, null));
        Func<int, int, SkillNeed?> needs = (skill, level) => skill == Clarity
            ? level > 10 ? new SkillNeed(null, null, null, null, 10) : new SkillNeed(45, 29200, 2580, 0, 10)
            : Needs.TryGetValue((skill, level), out var n) ? n : null;
        var step = DevelopBehavior.NextSkill(build, _world.Snapshot(), needs, Never)!;
        Assert.Equal((Pet, 1, null), (step.Goal.Skill, step.Level, step.Saving));
    }

    private (int, int, string?)? Pick(WorldState w, Func<int, bool>? refused = null)
        => DevelopBehavior.NextSkill(Build, w, _needs, refused ?? Never) is { } s ? (s.Goal.Skill, s.Level, s.Saving) : null;

    [Fact]
    public void Learns_WithSkillWindow_ClosedAfter()
    {
        Tick(4);
        Assert.Equal(["skills-open", $"learn-skill {Clarity}", "skills-open"], Calls);
        Assert.False(_world.SkillDialogOpen);
        Assert.Contains(_log, e => e.Message == "Выучил «Молитва о ясности» до 2: дух −240, деньги −30");
        // Следующий уровень — с 10-го уровня перса: больше ничего
        Tick(30);
        Assert.Equal(3, Calls.Count());
    }

    [Fact]
    public void WindowAlreadyOpen_LearnsAndCloses()
    {
        _world.SkillDialogOpen = true;
        Tick(4);
        Assert.Equal([$"learn-skill {Clarity}", "skills-open"], Calls);
        Assert.False(_world.SkillDialogOpen);
    }

    [Fact]
    public void ServerRefused_WindowClosed_NotRetriedUntilNewLevel()
    {
        _serverRefuses = true;
        Tick(12);
        Assert.Equal(["skills-open", $"learn-skill {Clarity}", "skills-open"], Calls);
        Assert.False(_world.SkillDialogOpen);
        Assert.Contains(_log, e => e.Message.StartsWith("Сервер не дал выучить «Молитва о ясности» до 2"));
        Tick(30);
        Assert.Equal(3, Calls.Count());
        (_world.Level, _serverRefuses) = (7, false);
        Tick(30);
        Assert.Equal(6, Calls.Count());
        Assert.Equal(2, _world.Skills[0].Level);
    }

    [Fact]
    public void Saving_StatusShown_NothingLearned()
    {
        _world.Spirit = 100;
        Tick(3);
        Assert.Empty(Calls);
        Assert.Equal("коплю на «Молитва о ясности» до 2: дух 100 из 240", Brain.Status);
    }

    [Fact]
    public void NpcDialogOpen_NotLearning()
    {
        _world.NpcDialogOpen = true;
        Tick(30);
        Assert.Empty(Calls);
        _world.NpcDialogOpen = false;
        Tick(25);
        Assert.Equal(3, Calls.Count());
    }

    // Банки важнее: пока их меньше «держать», скиллы не учим (деньги — сначала на банки)
    [Fact]
    public void PotionsBelowKeep_SkillsWait()
    {
        _settings.Potions.KeepHp = 10;
        Tick(30);
        Assert.Empty(Calls);
        Assert.Equal("скиллы — после банок: их меньше, чем «держать»", Brain.Status);
        _settings.Potions.KeepHp = 0;
        Tick(25);
        Assert.Equal(3, Calls.Count());
    }

    // Признак окна не меняется (неверно читается): три попытки закрыть — и бросаем, задания не стоят; до нового уровня не учим
    [Fact]
    public void WindowNotClosing_GivesUp_UntilNewLevel()
    {
        _windowStuck = true;
        Tick(40);
        Assert.Equal(["skills-open", $"learn-skill {Clarity}", "skills-open", "skills-open", "skills-open"], Calls);
        Assert.Contains(_log, e => e.Message.StartsWith("Окно «Умения» не закрылось за 3 попытки"));
        Assert.Null(((IMultiStepBehavior)Develop).InMiddle);
        Tick(30);
        Assert.Equal(5, Calls.Count());
        // Новый уровень: 113 до 3 (нужен 10-й)
        (_world.Level, _windowStuck, _world.SkillDialogOpen) = (10, false, false);
        Tick(30);
        Assert.Equal(3, _world.Skills[0].Level);
    }

    // «Стоп» посреди учёбы: окно открыто — бот его закрывает
    [Fact]
    public void StopMidLearning_ClosesWindow()
    {
        Tick(2);
        Assert.True(_world.SkillDialogOpen);
        Brain.Reset();
        Assert.Equal(["skills-open", "skills-open"], Calls);
    }

    [Fact]
    public void NoBuild_Nothing()
    {
        _settings.Develop.SkillBuild = "";
        Tick(30);
        Assert.Empty(Calls);
    }
}

public sealed class SkillBuildsTests
{
    [Fact]
    public void Embedded_Reads()
    {
        var builds = SkillBuilds.Load(null);
        Assert.Null(builds.Problem);
    }

    [Fact]
    public void Parsed_DefaultsFilled()
    {
        var b = SkillBuilds.Parse("""[ { "id": "x", "class": 3, "skills": [ { "skill": 5, "upTo": 2 } ] } ]""").Find("x")!;
        Assert.Equal(new SkillGoal(5, "скилл 5", 2, 1), b.Skills[0]);
        Assert.Equal("x", b.Name);
    }

    [Theory]
    [InlineData("""[ { "id": "x", "class": 3, "skills": [ { "skill": 0, "upTo": 2 } ] } ]""")]
    [InlineData("""[ { "id": "x", "class": 3, "skills": [ { "skill": 5 } ] } ]""")]
    [InlineData("""[ { "id": "x", "class": 3 } ]""")]
    [InlineData("""[ { "id": "x", "class": {}, "skills": [] } ]""")]
    [InlineData("""[ { "id": "x", "class": 3, "skills": [ { "skill": [5], "upTo": 2 } ] } ]""")]
    [InlineData("""[ { "id": "x", "class": 3, "skills": [] }, { "id": "x", "class": 3, "skills": [] } ]""")]
    [InlineData("не json")]
    public void Broken_NoBuilds_WithProblem(string json)
    {
        var builds = SkillBuilds.Parse(json);
        Assert.Empty(builds.All);
        Assert.NotNull(builds.Problem);
    }
}
