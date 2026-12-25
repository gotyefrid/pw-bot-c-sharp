using System;
using System.Collections.Generic;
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

// Распределение очков: сначала требования вещей (пол), остальное — в выносливость
public sealed class StatBuildTests
{
    private static readonly HostStats Now = new(5, 5, 25, 15);

    [Fact]
    public void Plan_FloorFirst_RestVitality()
    {
        // Пол ловкость 20: все 5 в ловкость
        Assert.Equal(new HostStats(0, 0, 0, 5), StatBuild.Plan(Now, 5, new HostStats(5, 5, 5, 20)));
        // Пол ловкость 18: 3 в ловкость, остальное — в выносливость
        Assert.Equal(new HostStats(2, 0, 0, 3), StatBuild.Plan(Now, 5, new HostStats(5, 5, 5, 18)));
        // Пол набран — всё в выносливость
        Assert.Equal(new HostStats(5, 0, 0, 0), StatBuild.Plan(Now, 5, new HostStats(5, 5, 20, 10)));
        // Не хватает на весь пол — по порядку: сила, потом ловкость
        Assert.Equal(new HostStats(0, 0, 4, 1), StatBuild.Plan(Now, 5, new HostStats(5, 5, 29, 20)));
        Assert.Equal(new HostStats(0, 0, 0, 0), StatBuild.Plan(Now, 0, new HostStats(5, 5, 29, 20)));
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
    private GearCatalog? _catalog;
    // Всё оружие и броня справочника (для очков «под вещи»): топор 13-го — сила 20, ловкость 11; 21-го — 55 и 15
    private List<GearInfo> _gear = [Axe(1, 13, 20, 11), Axe(2, 21, 55, 15)];
    private static readonly RewardGearData ClassGear = new()
    {
        HeavyArmor = [127], HeavyClasses = [0, 4, 8], ClassWeapons = new() { [4] = [9, 5] },
    };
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
        _catalog = new(_ => null, item => Addons.TryGetValue(item.Tid, out var texts) ? texts : [], _ => 0, All: () => _gear);
        _settings.Target.KillMobs = false;
        _settings.Pet.Enabled = false;
        _settings.Potions.MpPercent = 0;
        _settings.Develop.AutoStats = true;
    }

    private static GearInfo Axe(uint tid, int level, int strength, int agility)
        => new(tid, "Топор", GearKind.Weapon, 0) { Group = 9, Level = level, Classes = 1u << 4, Strength = strength, Agility = agility };

    private IBotRunner Brain => _brain ??= BotModes.Create(BotMode.LevelUp,
        new ActionRunner(new GameControl(_actions), NullLogger.Instance), new ClassSkills(), _settings,
        new Logger { MinLevel = LogLevel.Debug }.AddSink(new ListSink(_log)).For("мозг"), random: new Random(1),
        quests: new QuestGuide(new GuidePoints(new Dictionary<int, List<Position>>())), catalog: () => _catalog,
        rewardGear: ClassGear);

    private void Tick(int times = 1)
    {
        for (var i = 0; i < times; i++)
            Brain.Tick(_world.Wait(0.5).Snapshot());
    }

    // Снимок держится дольше 3 с — бот решает
    private void Settle() => Tick(8);

    private IEnumerable<string> Stats => _actions.Calls.Where(c => c.StartsWith("stats"));

    [Fact]
    public void FreePoints_InvestedByGear_Once()
    {
        Tick(5);
        Assert.Empty(Stats);
        Tick(3);
        Assert.Equal(["stats 0 0 1 4"], Stats);
        Assert.Contains(_log, e => e.Message == "Вкладываю очки: сила +1, ловкость +4 — под вещи: сила до 20 («Топор» 13-го ур.), ловкость до 11 («Топор» 13-го ур.)");
        (_world.StatPoints, _world.Stats) = (0, new HostStats(44, 5, 20, 11));
        for (var i = 0; i < 4; i++)
            Tick();
        Assert.Single(Stats);
    }

    // Галочка выключена — очки не трогаем
    [Fact]
    public void AutoOff_NothingInvested()
    {
        _settings.Develop.AutoStats = false;
        Settle();
        Assert.Empty(Stats);
    }

    // До требований вещей класса, остальное — в выносливость
    [Fact]
    public void ByGear_ThenVitality()
    {
        // Топор 13-го — сила 30, ловкость 8: на 13-м свои 19/7 — 5 очков все в силу (по порядку: сила, ловкость, выносливость, интеллект)
        _gear = [new GearInfo(1, "Топор", GearKind.Weapon, 0) { Group = 9, Level = 13, Classes = 1u << 4, Strength = 30, Agility = 8 }];
        Settle();
        Assert.Equal(["stats 0 0 5 0"], Stats);
        Assert.Contains(_log, e => e.Message == "Вкладываю очки: сила +5 — под вещи: сила до 30 («Топор» 13-го ур.)");
        (_world.StatPoints, _world.Stats) = (0, new HostStats(44, 5, 24, 7));
        Tick(2);
        // Требования набраны — остальное в выносливость
        (_world.Level, _world.StatPoints, _world.Stats) = (14, 5, new HostStats(37, 5, 30, 8));
        Settle();
        Assert.Equal(["stats 0 0 5 0", "stats 5 0 0 0"], Stats);
    }

    // Требований вещей нет (справочник не прочитан, сервер без списков) — не вкладываем
    [Fact]
    public void GearUnknown_NothingInvested()
    {
        _gear = [];
        Settle();
        Assert.Empty(Stats);
        Assert.Contains(_log, e => e.Message.Contains("требования вещей класса ещё не прочитаны"));
    }

    // Что носит класс, не знаем (его нет в списках сервера) — не вкладываем
    [Fact]
    public void ClassGearUnknown_NothingInvested()
    {
        _world.Class = 3;
        Settle();
        Assert.Empty(Stats);
        Assert.Contains(_log, e => e.Message.Contains("требования вещей класса ещё не прочитаны"));
    }

    // 21-й уровень, свои 52/14; кольцо «Сила +5, Ловкость +2» — игра показывает 57/16. Под топор 21-го (55/15) — сила +3,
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
        Assert.Equal(new DevelopNote("Вкладываю: сила +1, ловкость +4 — под вещи: сила до 20 («Топор» 13-го ур.), ловкость до 11 («Топор» 13-го ур.)",
            DevelopNoteKind.Doing), Note);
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

    // ---- своя раскачка ----

    // Свои 44/5/19/7 и 5 свободных на 13-м; цель к 23-му: сила 39, ловкость 17 — по 2 и 1 за уровень
    private void OwnPlan(params StatGoal[] goals)
    {
        _settings.Develop.OwnPlan = true;
        _settings.Develop.StatGoals = [.. goals];
        KeepStart();
    }

    private void KeepStart()
    {
        StatPlan.KeepStart(_settings.Develop, StatPlan.Now(_world.Snapshot(), _catalog!.Addons), "сервер");
        Brain.UpdateSettings(_settings);
    }

    private static StatGoal Goal(int level, int strength, int agility, int vitality = 5, int energy = 5)
        => new() { Level = level, Strength = strength, Agility = agility, Vitality = vitality, Energy = energy };

    // Свободные очки на старте ждут; уровень пришёл — по прямой; класс и вещи не нужны
    [Fact]
    public void OwnPlan_StartWaits_ThenByLine()
    {
        (_world.Class, _gear) = (null, []);
        OwnPlan(Goal(23, 39, 17));
        // Вкладывать нечего — видно сразу, без «жду, пока характеристики устоятся»
        Tick();
        Assert.Equal(new DevelopNote("Сейчас вкладывать нечего: по своей раскачке для 13-го уровня всё вложено, свободные (5) ждут следующих. "
            + "На 14-м вложу: сила +2, ловкость +1", DevelopNoteKind.Waiting), Note);
        Settle();
        Assert.Empty(Stats);

        (_world.Level, _world.StatPoints) = (14, 10);
        Settle();
        Assert.Equal(["stats 0 0 2 1"], Stats);
        Assert.Contains(_log, e => e.Message == "Вкладываю очки: сила +2, ловкость +1 — своя раскачка");
        (_world.StatPoints, _world.Stats) = (7, new HostStats(44, 5, 21, 8));
        Settle();
        Assert.Single(Stats);
    }

    // Цели сменились, а начало прямой ещё от старых — ждём, пока окно запомнит новое
    [Fact]
    public void OwnPlan_GoalsChanged_WaitsForNewStart()
    {
        OwnPlan(Goal(23, 39, 17));
        (_world.Level, _world.StatPoints) = (14, 10);
        _settings.Develop.StatGoals = [Goal(24, 59, 7)];
        Brain.UpdateSettings(_settings);
        Settle();
        Assert.Empty(Stats);
        KeepStart();
        Settle();
        Assert.Empty(Stats);
        (_world.Level, _world.StatPoints) = (15, 15);
        Settle();
        Assert.Equal(["stats 0 0 4 0"], Stats);
    }

    [Fact]
    public void OwnPlan_NotEnoughForOneGoal_NothingInvested()
    {
        OwnPlan(Goal(23, 39, 17), Goal(30, 300, 17));
        (_world.Level, _world.StatPoints) = (14, 10);
        Settle();
        Assert.Empty(Stats);
        Assert.Equal(DevelopNoteKind.Problem, Note!.Kind);
        Assert.Contains("цель «к 30-му»: не хватает очков: ", Note.Text);
    }

    [Fact]
    public void OwnPlan_NoGoals_NothingInvested()
    {
        OwnPlan();
        Settle();
        Assert.Empty(Stats);
        Assert.Contains("нет ни одной цели", Note!.Text);
    }

    [Fact]
    public void OwnPlan_AllPassed_SaidOnce()
    {
        OwnPlan(Goal(14, 20, 7));
        (_world.Level, _world.StatPoints) = (14, 10);
        Settle();
        Assert.Equal(["stats 0 0 1 0"], Stats);
        (_world.StatPoints, _world.Stats) = (9, new HostStats(44, 5, 20, 7));
        Settle();
        (_world.Level, _world.StatPoints) = (15, 14);
        Settle();
        Settle();
        Assert.Single(Stats);
        Assert.Equal("Своя раскачка: все цели пройдены — очки больше не вкладываю", Note!.Text);
        Assert.Single(_log, e => e.Message == Note.Text);
    }

    // Прибавка вещей — не свои: сумма не сходится — не вкладываем, как и под вещи
    [Fact]
    public void OwnPlan_SumMismatch_NothingInvested()
    {
        OwnPlan(Goal(23, 39, 17));
        (_world.Level, _world.StatPoints) = (14, 9);
        Settle();
        Assert.Empty(Stats);
        Assert.Contains("не сходятся с уровнем 14", Note!.Text);
    }

    // Файл настроек скопировали от другого персонажа: начало чужое — ждём, пока окно поставит своё
    [Fact]
    public void OwnPlan_StartOfOtherCharacter_NotUsed()
    {
        OwnPlan(Goal(23, 39, 17));
        _settings.Develop.StatStart!.Nick = "Помощник";
        Brain.UpdateSettings(_settings);
        (_world.Level, _world.StatPoints) = (18, 30);
        Settle();
        Assert.Empty(Stats);
        KeepStart();
        Settle();
        Assert.Empty(Stats);
        Assert.Equal(18, _settings.Develop.StatStart!.Level);
    }

    // Переключили на «Фулл-кон» или включили галочку: накопленное уйдёт сразу — вопрос с числом и куда
    [Fact]
    public void SpendQuestion()
    {
        string? Ask(bool own, bool connected = true, bool running = true, bool counted = true)
        {
            var world = connected ? _world.Snapshot() : null;
            var now = counted ? StatPlan.Now(world, _catalog!.Addons) : null;
            var sheet = StatSheet.Make(_settings.Develop, world, _catalog!.Addons, running, null, _gear, ClassGear);
            return StatQuestions.Spend(_settings.Develop, own, world, now, sheet, "сервер", running);
        }

        OwnPlan(Goal(23, 39, 17));
        (_world.Level, _world.StatPoints) = (14, 10);
        var gear = Ask(own: false);
        Assert.StartsWith("Бот сразу вложит все свободные очки: 10.", gear);
        Assert.Contains("Куда: " + StatSheet.Make(_settings.Develop, _world.Snapshot(), _catalog!.Addons, true, null, _gear, ClassGear).Next, gear);
        Assert.Contains("Вернуть их будет нельзя", gear);
        Assert.StartsWith("После «Старт»", Ask(own: false, running: false));
        Assert.StartsWith("Бот сразу вложит все свободные очки.", Ask(own: false, connected: false));

        // Своя: отстал от прямой — уйдёт отставание; цели новые — сразу ничего
        Assert.Contains("вложит очки по своей раскачке: 3.\n\nКуда: сила +2, ловкость +1.", Ask(own: true));
        // Свои пока не посчитать или персонажа нет, а начало уже есть — без числа
        foreach (var unknown in new[] { Ask(own: true, counted: false), Ask(own: true, connected: false) })
            Assert.StartsWith("Бот сразу вложит очки по своей раскачке.\n\nКуда: к целям своей раскачки.", unknown);
        _settings.Develop.StatGoals = [Goal(24, 39, 17)];
        Assert.Null(Ask(own: true));
        var start = _settings.Develop.StatStart;
        _settings.Develop.StatStart = null;
        Assert.Null(Ask(own: true, counted: false));
        _settings.Develop.StatStart = start;

        (_world.StatPoints, _world.Stats) = (0, new HostStats(44, 5, 29, 7));
        Assert.Null(Ask(own: false));
        Assert.Null(Ask(own: true));
        Assert.Null(Ask(own: true, counted: false));
    }
}
