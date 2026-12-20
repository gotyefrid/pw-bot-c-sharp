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
}
