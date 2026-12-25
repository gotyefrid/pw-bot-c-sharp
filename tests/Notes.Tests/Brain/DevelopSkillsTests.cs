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

// Скиллы класса: какой учить (NextSkill — всё доступное, кроме ограничений) и как (окно «Умения» → выучить → закрыть)
public sealed class DevelopSkillsTests
{
    private const int Clarity = 113, Life = 18, Pet = 330, Innate = 226, BookTid = 11525;

    private static readonly TeachSkill[] Skills =
        [new(Life, "Молитва о жизни"), new(Clarity, "Молитва о ясности"), new(Pet, "Исцеление питомца"), new(Innate, "Вспышка ци")];

    // Требования как в клиенте 1.4.6 (уровень перса, дух, деньги, книга); 226 — без требований (не у учителя)
    private static readonly Dictionary<(int, int), SkillNeed> Needs = new()
    {
        [(Clarity, 1)] = new(0, 0, 0, 0), [(Clarity, 2)] = new(5, 240, 30, 0), [(Clarity, 3)] = new(10, 960, 130, 0),
        [(Pet, 1)] = new(3, 40, 10, BookTid), [(Life, 1)] = new(19, 2300, 440, 0), [(Innate, 1)] = new(0, 0, 0, 0, 1),
    };

    private readonly FakeWorld _world = new() { Class = 7, Level = 6, Spirit = 1655, Money = 1560, SkillDialogOpen = false };
    private readonly FakeActions _actions = new();
    private readonly List<LogEntry> _log = [];
    private readonly BotSettings _settings = new();
    private Func<int, int, SkillNeed?>? _needs = (skill, level) => Needs.TryGetValue((skill, level), out var n) ? n : null;
    private readonly List<SkillLimit> _limits = [];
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
        _settings.Develop.AutoSkills = true;
        // Ступени учёбы — в LearnErrandTests; здесь учёба на каждом уровне
        _settings.Develop.LearnEvery = 1;
        // Запас денег — в своих тестах; здесь не мешает
        _settings.Develop.KeepMoney = 0;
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
            { Settings = _settings, SkillNeed = (skill, level) => _needs?.Invoke(skill, level), SkillsOfClass = cls => cls == 7 ? Skills : [] };
            Develop = new DevelopBehavior();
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

    private (int, int, string?)? Pick(Func<int, bool>? refused = null, int keep = 0)
        => DevelopBehavior.NextSkill(Skills, _limits, _world.Snapshot(), _needs, refused ?? Never, keep) is { } s ? (s.Goal.Id, s.Level, s.Saving) : null;

    // Запас на ремонт и банки: после покупки должно остаться не меньше
    [Fact]
    public void Next_KeepMoney()
    {
        Assert.Equal((Clarity, 2, null), Pick(keep: 1530));
        Assert.Equal((Clarity, 2, "коплю на «Молитва о ясности» ур. 2: деньги 1560 из 1570 (запас 1540)"), Pick(keep: 1540));
    }

    // Запас не задан — по уровню: 20·L²
    [Fact]
    public void KeepMoneyByLevel_Saves()
    {
        Assert.Equal(720, DevelopBehavior.AutoKeepMoney(6));
        _settings.Develop.KeepMoney = null;
        _world.Money = 740;
        Tick(3);
        Assert.Empty(Calls);
        Assert.Equal("коплю на «Молитва о ясности» ур. 2: деньги 740 из 750 (запас 720)", Brain.Status);
        _world.Money = 750;
        Tick(30);
        Assert.Equal(3, Calls.Count());
    }

    // Доступно сейчас: 113 до 2 (с 5-го); 330 — нет книги, 18 — с 19-го, 226 — не у учителя
    [Fact]
    public void Next_OnlyAvailable()
    {
        Assert.Equal((Clarity, 2, null), Pick());
        _world.Skills[0] = _world.Skills[0] with { Level = 2 };
        Assert.Null(Pick());
    }

    // Книга в сумке: 330 (с 3-го) раньше 113 до 2 (с 5-го)
    [Fact]
    public void Next_EarlierByLevelFirst()
    {
        _world.Bag.Add(new InventoryItem(0, BookTid, 0, 1, null, null));
        Assert.Equal((Pet, 1, null), Pick());
    }

    // Ограничения: 0 — не учить; уровень — не выше
    [Fact]
    public void Next_Limits()
    {
        _limits.Add(new SkillLimit { Skill = Clarity, MaxLevel = 1 });
        Assert.Null(Pick());
        _limits[0].MaxLevel = 2;
        Assert.Equal((Clarity, 2, null), Pick());
        _world.Bag.Add(new InventoryItem(0, BookTid, 0, 1, null, null));
        _limits.Add(new SkillLimit { Skill = Pet, MaxLevel = 0 });
        Assert.Equal((Clarity, 2, null), Pick());
    }

    // «Добавить все»: изученный — с нынешним уровнем (и пассивный), остальные — 0, стоящая строка не тронута; повтор ничего не добавляет
    [Fact]
    public void AddAll_CurrentLevels_KeepsExisting()
    {
        _limits.Add(new SkillLimit { Skill = Pet, MaxLevel = 5 });
        var world = _world.Snapshot() with { PassiveSkills = [new SkillInfo(Life, 3, 0, 0, 0, null)] };
        _limits.AddRange(DevelopBehavior.MissingLimits(Skills, _limits, world));
        Assert.Equal([(Pet, 5), (Innate, 0), (Life, 3), (Clarity, 1)], _limits.Select(l => (l.Skill, l.MaxLevel)));
        Assert.Empty(DevelopBehavior.MissingLimits(Skills, _limits, world));
    }

    // После «Добавить все» (и перезапуска) бот не учит ничего; поднял предел одному — учится только он и только до предела
    [Fact]
    public void AddAll_NothingLearned_UntilOneRaised()
    {
        _world.Level = 30;
        (_world.Spirit, _world.Money) = (1_000_000, 1_000_000);
        _world.Bag.Add(new InventoryItem(0, BookTid, 0, 1, null, null));
        _settings.Develop.SkillLimits.AddRange(DevelopBehavior.MissingLimits(Skills, _settings.Develop.SkillLimits, _world.Snapshot()));
        var saved = SettingsJson.Parse(SettingsJson.Serialize(_settings));
        Assert.Equal(3, saved.Develop.SkillLimits.Count(l => l.MaxLevel == 0));
        Brain.UpdateSettings(saved);
        Tick(60);
        Assert.Empty(Calls);
        Assert.Equal("Скиллы: держат «Ограничения» — поднимите уровень у нужного скилла; следующая учёба на 31-м уровне", Develop.SkillNote!.Text);

        saved.Develop.SkillLimits.Single(l => l.Skill == Clarity).MaxLevel = 2;
        Brain.UpdateSettings(saved);
        Tick(60);
        Assert.Equal([$"learn-skill {Clarity}"], Calls.Where(c => c.StartsWith("learn-skill")));

        saved.Develop.SkillLimits.Single(l => l.Skill == Pet).MaxLevel = 1;
        Brain.UpdateSettings(saved);
        Tick(60);
        Assert.Equal([$"learn-skill {Clarity}", $"learn-skill {Pet}"], Calls.Where(c => c.StartsWith("learn-skill")));
    }

    // На ранний не хватает духа — учим тот, на который хватает
    [Fact]
    public void Next_NotEnoughForFirst_LearnsAffordable()
    {
        _world.Bag.Add(new InventoryItem(0, BookTid, 0, 1, null, null));
        _world.Spirit = 250;
        _needs = (skill, level) => skill == Pet && level == 1 ? new SkillNeed(3, 300, 10, BookTid)
            : Needs.TryGetValue((skill, level), out var n) ? n : null;
        Assert.Equal((Clarity, 2, null), Pick());
    }

    // Ни на что не хватает — копим на самый дешёвый
    [Fact]
    public void Next_NothingAffordable_SavesCheapest()
    {
        (_world.Spirit, _world.Money) = (30, 5);
        _world.Bag.Add(new InventoryItem(0, BookTid, 0, 1, null, null));
        Assert.Equal((Pet, 1, "коплю на «Исцеление питомца» ур. 1: дух 30 из 40, деньги 5 из 10"), Pick());
    }

    // Статус перса ниже нужного или другая ветка — не учим (как клиент и сервер); общий 0–9 — любая ветка
    [Fact]
    public void Next_StatusTooLowOrOtherBranch_Skipped()
    {
        _world.Status = 3;
        _needs = (skill, level) => skill == Clarity && level == 2 ? new SkillNeed(5, 240, 30, 0, Status: 4) : null;
        Assert.Null(Pick());
        _world.Status = 4;
        Assert.Equal((Clarity, 2, null), Pick());
        Assert.True(SkillNeed.StatusFits(20, 22));
        Assert.False(SkillNeed.StatusFits(20, 30));
        Assert.True(SkillNeed.StatusFits(9, 30));
        Assert.False(SkillNeed.StatusFits(22, 20));
    }

    // Требований не знаем — не учим; отказ сервера и выше наибольшего уровня — пропуск
    [Fact]
    public void Next_UnknownRefusedAboveMax_Skipped()
    {
        _needs = null;
        Assert.Null(Pick());
        _needs = (skill, level) => Needs.TryGetValue((skill, level), out var n) ? n : null;
        Assert.Null(Pick(refused: s => s == Clarity));
        _needs = (skill, level) => skill == Clarity ? new SkillNeed(null, null, null, null, 1) : null;
        Assert.Null(Pick());
    }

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
        Assert.Equal("коплю на «Молитва о ясности» ур. 2: дух 100 из 240", Brain.Status);
        Assert.Equal(new DevelopNote("Скиллы: коплю на «Молитва о ясности» ур. 2: дух 100 из 240", DevelopNoteKind.Waiting), Develop.SkillNote);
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

    // Сервер учит только у учителя, а кто учит, не найдено: не учим, причина — в окне
    [Fact]
    public void TeachersNotInProfile_NothingWithReason()
    {
        _actions.Capabilities = Capabilities.All.Without(Capability.LearnAnywhere, "только у учителя").Without(Capability.LearnAtTeacher, "кто учит, не найдено");
        Tick(30);
        Assert.Empty(Calls);
        Assert.Equal(new DevelopNote("Скиллы не учу: кто учит, не найдено", DevelopNoteKind.Problem), Develop.SkillNote);
    }

    [Fact]
    public void AutoOff_Nothing()
    {
        _settings.Develop.AutoSkills = false;
        Tick(30);
        Assert.Empty(Calls);
        Assert.Equal(DevelopNoteKind.Idle, Develop.SkillNote!.Kind);
    }

    [Fact]
    public void Learning_NoteShown_ThenAllDone()
    {
        Tick(2);
        Assert.Equal(new DevelopNote("Скиллы: учу «Молитва о ясности» ур. 2", DevelopNoteKind.Doing), Develop.SkillNote);
        Tick(30);
        Assert.Equal("Скиллы: всё доступное выучено; следующая учёба на 7-м уровне", Develop.SkillNote!.Text);
    }

    // Ограничения есть, но держат не они: 113 до 3 — с 10-го уровня персонажа
    [Fact]
    public void LimitsNotTheReason_NoteWaitsForLevel()
    {
        _settings.Develop.SkillLimits.Add(new SkillLimit { Skill = Clarity, MaxLevel = 2 });
        Tick(30);
        Assert.Equal(2, _world.Skills[0].Level);
        Assert.Equal("Скиллы: всё доступное выучено; следующая учёба на 7-м уровне", Develop.SkillNote!.Text);
    }

    // Список скиллов класса не прочитан (другой класс в подделке) — не учим, причина в окне
    [Fact]
    public void NoClassSkills_NothingWithReason()
    {
        _world.Class = 3;
        Tick(30);
        Assert.Empty(Calls);
        Assert.Equal(DevelopNoteKind.Problem, Develop.SkillNote!.Kind);
    }
}
