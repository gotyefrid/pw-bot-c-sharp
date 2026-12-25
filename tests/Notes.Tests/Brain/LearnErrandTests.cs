using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.Brain;
using Notes.Core.Brain.Develop;
using Notes.Core.Brain.Group;
using Notes.Core.GameFiles;
using Notes.Core.Logging;
using Notes.Core.Profiles;
using Notes.Core.Settings;
using Notes.Core.Travel;
using Notes.Core.World;
using Notes.Tests.Fakes;
using Xunit;

namespace Notes.Tests.Brain;

// Поход к учителю (сервер без учителя не учит): когда, к кому, что в разговоре, чем кончается — на настоящем наборе поведений режима
public sealed class LearnErrandTests
{
    private const int Roar = 1, Blade = 2, Armor = 3, Pet = 330, High = 634, MasterTid = 2240, TamerTid = 11535, FarTid = 4482, AngelTid = 9393;
    private static readonly TeachSkill[] Skills =
        [new(Roar, "Рык"), new(Blade, "Клинок"), new(Armor, "Броня"), new(Pet, "Питомец"), new(High, "Светлый рык"), new(999, "Пустышка")];

    private readonly FakeWorld _world = new()
    {
        BagSlots = 30, Class = 0, Level = 25, Money = 1_000_000, Spirit = 1_000_000, Status = 0, NpcDialogOpen = false, RunSpeed = 5, Quests = [],
    };
    private readonly FakeActions _actions = new() { Capabilities = Capabilities.All.Without(Capability.LearnAnywhere, "только у учителя") };
    private readonly List<LogEntry> _log = [];
    private readonly List<string> _alerts = [];
    private readonly BotSettings _settings = new();
    private readonly List<SkillTeacher> _teachers =
    [
        new(MasterTid, "Наставник", new HashSet<int> { Roar, Blade, Armor }, [(1, new Position(300, 0, 0))]),
        new(FarTid, "Дальний наставник", new HashSet<int> { Roar, Blade, Armor }, [(1, new Position(900, 0, 0))]),
    ];
    // Скилл → уровни: что нужно (уровень персонажа); дух и деньги — 10 и 100
    private readonly Dictionary<(int, int), SkillNeed> _needs = new()
    {
        [(Roar, 1)] = new(0, 10, 100, 0), [(Roar, 2)] = new(20, 10, 100, 0), [(Roar, 3)] = new(30, 10, 100, 0),
        [(Blade, 1)] = new(9, 10, 100, 0) { Previous = [(Roar, 2)] },
        [(Armor, 1)] = new(22, 10, 100, 0),
        [(999, 1)] = new(5, 10, 100, 0),
    };
    private readonly HashSet<int> _refuse = [], _passive = [];
    private readonly GroupBoard _groups = new();
    private readonly Notes.Core.Brain.Team.TeamBoard _team = new();
    private readonly List<TeleportMaster> _masters = [];
    private MapWay? _way;
    private BotMode _mode = BotMode.LevelUp;
    private bool _silent;
    private int _applied;
    private FakeDriver? _driver;
    private IBotRunner? _brain;

    private sealed class ListSink(List<LogEntry> entries) : ILogSink
    {
        public void Write(LogEntry entry) => entries.Add(entry);
    }

    public LearnErrandTests()
    {
        _settings.Target.KillMobs = false;
        _settings.Pet.Enabled = false;
        (_settings.Potions.UseHp, _settings.Potions.UseMp) = (false, false);
        _settings.Develop.AutoSkills = true;
        _settings.Develop.KeepMoney = 0;
        _settings.Quests.AutoGather = false;
        Show(MasterTid, 300);
        Show(FarTid, 900);
    }

    private void Show(int tid, float x)
        => _world.Npcs.Add(new NpcInfo((uint)tid, (uint)tid, NpcKind.Npc, NpcState.Standing, 0, new Position(x, 0, 0), $"NPC {tid}", 0) { Tid = tid });

    private IBotRunner Brain => _brain ??= BotModes.Create(_mode,
        new ActionRunner(new GameControl(_actions, driver: _driver = new FakeDriver(_actions, _world) { Teleport = true }), NullLogger.Instance), new ClassSkills(), _settings,
        new Logger { MinLevel = LogLevel.Debug }.AddSink(new ListSink(_log)).For("мозг"), random: new Random(1), alert: _alerts.Add,
        quests: _mode == BotMode.LevelUp ? new QuestGuide(GuidePoints.Empty) : null,
        land: FakeLand.Flat(), skillNeed: (s, l) => _needs.TryGetValue((s, l), out var n) ? n : null, skillsOfClass: _ => Skills, teachers: _ => _teachers,
        masters: _ => _masters, mapWay: _way, groups: _groups, team: _team);

    private DevelopNote? Note => Brain.Part<DevelopBehavior>()!.SkillNote;

    // Ход мозга, потом «сервер»: окно учителя и учёба — по одному уровню за команду
    private void Tick(int times = 1)
    {
        for (var i = 0; i < times; i++)
        {
            Brain.Tick(_world.Wait(0.5).Snapshot());
            for (; _applied < _actions.Calls.Count; _applied++)
                switch (_actions.Calls[_applied])
                {
                    case "npc-hello" when !_silent:
                        _world.NpcDialogOpen = true;
                        break;
                    case "npc-back":
                        _world.NpcDialogOpen = false;
                        break;
                    case var call when call.StartsWith("learn-skill ") && _world.NpcDialogOpen == true:
                        Learn(int.Parse(call.Substring(12)));
                        break;
                }
        }
    }

    private void Learn(int id)
    {
        if (_refuse.Contains(id))
            return;
        var list = _passive.Contains(id) ? _world.PassiveSkills : _world.Skills;
        var at = list.FindIndex(s => s.Id == id);
        if (at < 0)
            list.Add(new SkillInfo(id, 1, 0, 0, 0, null));
        else
            list[at] = list[at] with { Level = list[at].Level + 1 };
        _world.Money -= 100;
        _world.Spirit -= 10;
    }

    private int[] Learned => _actions.Calls.Where(c => c.StartsWith("learn-skill ")).Select(c => int.Parse(c.Substring(12))).ToArray();
    private int Trips => _log.Count(e => e.Message.StartsWith("Скиллы: пора учиться"));

    // Дорога → один разговор, всё подряд (и скилл, которому нужен выученный тут же) → окно закрыто; второй раз на этой ступени не идём
    [Fact]
    public void Due_OneTalk_LearnsAll_ClosesWindow_Once()
    {
        _passive.Add(Armor);
        Tick(60);

        Assert.Equal([Roar, Roar, Blade, Armor], Learned);
        Assert.Single(_actions.Calls, c => c == "npc-hello");
        Assert.False(_world.NpcDialogOpen);
        Assert.Null(((IMultiStepBehavior)Brain.Part<DevelopBehavior>()!).InMiddle);
        Assert.Contains(_log, e => e.Message == "Скиллы: выучил 4; потрачено: дух 40, деньги 400");
        Assert.Equal(new DevelopNote("Скиллы: выучил 4; следующая учёба на 30-м уровне", DevelopNoteKind.Idle), Note);
        // Новое по уровню 26-го — только на 30-м
        _needs[(Blade, 2)] = new(26, 10, 100, 0);
        _world.Level = 26;
        Tick(60);
        Assert.Equal(1, Trips);
        _world.Level = 30;
        Tick(60);
        Assert.Equal([Blade, Roar], Learned.Skip(4));
        Assert.Equal(2, Trips);
    }

    // «Старт» между ступенями: ждём 25-го, долг сразу не закрываем
    [Fact]
    public void StartBetweenSteps_WaitsForNext()
    {
        _world.Level = 23;
        Tick(60);
        Assert.Empty(Learned);
        Assert.Equal("Скиллы: следующая учёба на 25-м уровне", Note!.Text);
        _world.Level = 25;
        Tick(60);
        Assert.Equal(4, Learned.Length);
    }

    // Копили на 25-м, хватило на 26-м — учёба не потерялась
    [Fact]
    public void Saving_KeepsStudyDue_OnNextLevels()
    {
        _world.Money = 50;
        Tick(30);
        Assert.Empty(Learned);
        Assert.StartsWith("Скиллы: коплю на «Рык» ур. 1", Note!.Text);
        (_world.Level, _world.Money) = (26, 250);
        Tick(60);
        Assert.Equal([Roar, Roar], Learned);
        // Остальное — на следующей учёбе, хоть деньги и появились
        _world.Money = 1000;
        Tick(60);
        Assert.Equal(2, Learned.Length);
        Assert.Equal(1, Trips);
    }

    [Fact]
    public void InGroup_StaysWithReason()
    {
        _groups.SetGroups([new GroupInfo { Id = 1, Server = "s", Members = ["Перс", "Другой"], WaitMinutes = 60 }]);
        Tick(30);
        Assert.Equal(0, Trips);
        Assert.Contains("жду группу — пойдём учиться все вместе", Note!.Text);
    }

    [Fact]
    public void TimedQuest_First()
    {
        _world.Quests = [new QuestInfo(7, "Срочное", 0, QuestGoals.Talk, 1, [], []) { TimeLimit = 60, TakenAt = _world.Time }];
        Tick(20);
        Assert.Equal(0, Trips);
        Assert.Contains("после задания на время «Срочное»", Note!.Text);
        Tick(160);
        Assert.Equal(1, Trips);
    }

    // Один скилл не дался (три просьбы) — остальные учим, отказанный больше не просим
    [Fact]
    public void OneRefused_OthersLearned()
    {
        _refuse.Add(Roar);
        Tick(200);
        Assert.Equal(3, Learned.Count(s => s == Roar));
        Assert.Contains(Armor, Learned);
        Assert.False(_world.NpcDialogOpen);
    }

    // Ответ опоздал на 5 с: просьба не повторена — скилл не поднялся лишний раз
    [Fact]
    public void LateAnswer_NotAskedTwice()
    {
        _needs.Remove((Roar, 2));
        _teachers[0] = _teachers[0] with { Skills = new HashSet<int> { Roar } };
        _teachers.RemoveAt(1);
        _refuse.Add(Roar);
        for (var i = 0; i < 60 && Learned.Length == 0; i++)
            Tick();
        Tick(9);
        _refuse.Clear();
        Learn(Roar);
        Tick(60);
        Assert.Equal([Roar], Learned);
        Assert.Equal(1, _world.Skills.Single(s => s.Id == Roar).Level);
    }

    // Учитель рядом молчит — лаг: здороваемся снова, другого не ищем; ответил — учимся
    [Fact]
    public void SilentTeacher_KeepsTrying_SameTeacher()
    {
        _silent = true;
        Tick(400);
        Assert.Empty(Learned);
        Assert.Equal(1, Trips);
        Assert.True(_actions.Calls.Count(c => c == "npc-hello") > 6);
        Assert.Empty(_alerts);
        _silent = false;
        Tick(60);
        Assert.Equal(4, Learned.Length);
    }

    // Молчит дольше срока — письмо, пауза, потом снова: учёба не потеряна
    [Fact]
    public void SilentTooLong_AlarmAndLater()
    {
        _silent = true;
        Tick((int)LearnErrand.SilentLimit.TotalSeconds * 2 + 120);
        Assert.Single(_alerts);
        Assert.Contains("учитель не отвечает, снова через", Note!.Text);
        _silent = false;
        Tick((int)LearnErrand.SilentPause.TotalSeconds * 2 + 60);
        Assert.Equal(4, Learned.Length);
    }

    // На месте никого — к другому; кончились — причина в окне, до следующей ступени
    [Fact]
    public void TeacherGone_OtherPlace_ThenReason()
    {
        _world.Npcs.RemoveAll(n => n.Tid == MasterTid);
        Tick(100);
        Assert.Equal(4, Learned.Length);
        Assert.Contains(_log, e => e.Message.Contains("Наставник — на месте нет"));

        _world.Npcs.Clear();
        _world.Level = 30;
        Tick(100);
        Assert.Equal(new DevelopNote("Скиллы: ни до одного учителя не дойти (на месте нет); следующая учёба на 35-м уровне", DevelopNoteKind.Problem), Note);
    }

    // Остались скиллы, которым учит другой, — к нему в том же походе (книга в сумке)
    [Fact]
    public void SecondTeacher_SameStudy()
    {
        _teachers.Add(new SkillTeacher(TamerTid, "Дрессировщик", new HashSet<int> { Pet }, [(1, new Position(400, 0, 0))]));
        Show(TamerTid, 400);
        _needs[(Pet, 1)] = new(3, 10, 0, 11525);
        _world.Bag.Add(new InventoryItem(0, 11525, 0, 1, null, null));
        Tick(100);
        Assert.Equal([Roar, Roar, Blade, Armor, Pet], Learned);
        Assert.Contains(_log, e => e.Message.StartsWith("Скиллы: выучил 5"));
    }

    [Fact]
    public void Attacked_InTalk_ComesBack()
    {
        for (var i = 0; i < 60 && Learned.Length == 0; i++)
            Tick();
        var wolf = _world.AddMob(0x80001111, "Волк", 302, FakeWorld.HostWid, hp: 100, maxHp: 100);
        Tick(3);
        Assert.False(_world.NpcDialogOpen);
        _world.Npcs.Remove(wolf);
        Tick(100);
        Assert.False(_world.NpcDialogOpen);
        Assert.Equal(1, Trips);
        Assert.Equal([(Roar, 2), (Blade, 1), (Armor, 1)], _world.Skills.Select(s => (s.Id, s.Level)));
    }

    // «Бить мобов»: выучил — вернулся к центру фарма
    [Fact]
    public void FarmMobs_ReturnsHome()
    {
        _mode = BotMode.FarmMobs;
        _settings.Target.ReturnToCenter = false;
        Tick(100);
        Assert.Equal(4, Learned.Length);
        Assert.Equal(0, _world.Position.X, 1f);
    }

    private static GameMaps Heaven => new(new Dictionary<int, (string, string)> { [1] = ("world", "Мир"), [121] = ("a21", "Земли небожителей") },
        [new MapTransfer(121, 1, 0, new Position(50, 0, 0), new Position(3, 3, 3), default)]);

    private void OnlyInHeaven()
    {
        _way = new MapWay(Heaven);
        _world.Map = new MapInfo(1, "world", "Мир");
        _teachers.Clear();
        _teachers.Add(new SkillTeacher(AngelTid, "Бессмертный", new HashSet<int> { High }, [(121, new Position(700, 0, 0))]));
        _needs[(High, 1)] = new(20, 10, 100, 9707) { Status = 0 };
        _world.Bag.Add(new InventoryItem(0, 9707, 0, 1, null, null));
    }

    // Учитель на другой карте: «Выполнение квестов» идёт через дверь и учится там
    [Fact]
    public void OtherMap_QuestsGoThroughDoor()
    {
        OnlyInHeaven();
        for (var i = 0; i < 20 && _world.Position.X < 45; i++)
            Tick();
        Assert.Contains(_actions.Calls, c => c.StartsWith("drive (50,0") && c.Contains("входу в Земли небожителей"));
        _world.Map = new MapInfo(121, "a21", "Земли небожителей");
        Show(AngelTid, 700);
        Tick(60);
        Assert.Equal([High], Learned);
    }

    // «Бить мобов» дороги обратно с другой карты не знает — не уходим, причина в окне
    [Fact]
    public void OtherMap_FarmMobsStays()
    {
        OnlyInHeaven();
        _mode = BotMode.FarmMobs;
        Tick(60);
        Assert.Empty(Learned);
        Assert.DoesNotContain(_actions.Calls, c => c.StartsWith("drive"));
        Assert.Contains("на карте «Земли небожителей», а в этом режиме бот оттуда не вернётся", Note!.Text);
    }

    [Fact]
    public void Dungeon_WaitsOutside()
    {
        _way = new MapWay(Heaven);
        _world.Map = new MapInfo(106, "a06", "Нора");
        Tick(30);
        Assert.Equal(0, Trips);
        Assert.Contains("когда выйду из подземелья", Note!.Text);
        _world.Map = new MapInfo(1, "world", "Мир");
        Tick(60);
        Assert.Equal(4, Learned.Length);
    }

    // Банок меньше «держать», но не почти пусто (за такими не ходят) — учёбе не мешают; почти пусто — сначала банки
    [Fact]
    public void Potions_OnlyUrgentHolds()
    {
        _actions.Capabilities = _actions.Capabilities.Without(Capability.RemoteBuy, "тест");
        (_settings.Potions.UseHp, _settings.Potions.KeepHp) = (true, 20);
        Tick(30);
        Assert.Equal(0, Trips);
        _world.AddPotion(5, 1796, 10, hp: 25);
        Tick(60);
        Assert.Equal(4, Learned.Length);
    }

    private void LearnOnly(int skill, int max)
    {
        _needs.Clear();
        for (var l = 1; l <= max + 4; l++)
            _needs[(skill, l)] = new(1, 10, 100, 0);
        _settings.Develop.SkillLimits.Add(new SkillLimit { Skill = skill, MaxLevel = max });
        _teachers.RemoveAt(1);
    }

    private string Log => string.Join("\n", _log.Select(e => e.Message));

    // Сервер завис посреди учёбы: разговор кончился молчанием, начат новый — и тут пришёл старый ответ. Второй просьбы (уровень выше
    // «Ограничений») нет
    [Fact]
    public void LateAnswer_AfterSilentDeal_NotAskedTwice()
    {
        LearnOnly(Roar, 1);
        _refuse.Add(Roar);
        for (var i = 0; i < 60 && Learned.Length == 0; i++)
            Tick();
        _silent = true;
        for (var i = 0; i < 400 && !Log.Contains("окно NPC не открылось"); i++)
            Tick();
        Tick(60);
        var hellos = _actions.Calls.Count(c => c == "npc-hello");
        for (var i = 0; i < 60 && _actions.Calls.Count(c => c == "npc-hello") == hellos; i++)
            Tick();
        _refuse.Clear();
        _silent = false;
        Learn(Roar);
        _world.NpcDialogOpen = true;
        Tick(60);
        Assert.Equal((1, 1), (_world.Skills.Single(x => x.Id == Roar).Level, Learned.Length));
    }

    // Полёт отказал, а пешком ещё пойдём — учителя не бросаем
    [Fact]
    public void FlightRefused_KeepsTeacher()
    {
        _world.Flying = true;
        _ = Brain;
        _driver!.Teleport = false;
        for (var i = 0; i < 40 && _driver.State.Status != DriveStatus.Walking; i++)
            Tick();
        _driver.Finish(DriveStatus.Failed, "не долететь");
        Tick(4);
        Assert.Contains("сяду и пойду пешком", Log);
        Assert.DoesNotContain("ищу другого учителя", Log);
    }

    // Деньги ушли по дороге: ступень не закрыта — появились, и учимся
    [Fact]
    public void MoneySpentOnWay_StudyStaysDue()
    {
        _world.Money = 100;
        _ = Brain;
        _driver!.Teleport = false;
        for (var i = 0; i < 40 && Trips == 0; i++)
            Tick();
        _world.Money = 60;
        _driver.Teleport = true;
        _world.Position = new Position(295, 0, 0);
        Tick(30);
        Assert.Empty(Learned);
        Assert.StartsWith("Скиллы: коплю на", Note!.Text);
        _world.Money = 5000;
        Tick(60);
        Assert.NotEmpty(Learned);
    }

    // «Ограничения»: 0 — за скиллом не ходим; N — в разговоре не просим выше
    [Fact]
    public void Limits_NoEmptyTrip()
    {
        foreach (var s in new[] { Roar, Blade, Armor })
            _settings.Develop.SkillLimits.Add(new SkillLimit { Skill = s, MaxLevel = 0 });
        Tick(60);
        Assert.Equal(0, Trips);
    }

    [Fact]
    public void Limits_InTalk_StopsAtLimit()
    {
        LearnOnly(Roar, 2);
        Tick(60);
        Assert.Equal([Roar, Roar], Learned);
    }

    [Theory]
    [InlineData(BotMode.LevelUp)]
    [InlineData(BotMode.FarmMobs)]
    public void InGroup_NoTrip_AnyMode(BotMode mode)
    {
        _mode = mode;
        _groups.SetGroups([new GroupInfo { Id = 1, Server = "s", Members = [_world.Name, "Другой"], WaitMinutes = 60 }]);
        Tick(30);
        Assert.Equal(0, Trips);
        Assert.Contains(mode == BotMode.LevelUp ? "жду группу — пойдём учиться все вместе" : "в группе к учителю не хожу", Note!.Text);
    }

    // Взяли в группу по дороге — встаёт, причина в окне; убрали из группы — идёт снова
    [Fact]
    public void GroupMadeOnTheWay_StopsAndResumes()
    {
        _ = Brain;
        _driver!.Teleport = false;
        for (var i = 0; i < 40 && Trips == 0; i++)
            Tick();
        _groups.SetGroups([new GroupInfo { Id = 1, Server = "s", Members = [_world.Name, "Другой"], WaitMinutes = 60 }]);
        Tick(10);
        Assert.DoesNotContain("иду к", Brain.Status);
        Assert.Contains("жду группу — пойдём учиться все вместе", Note!.Text);
        _groups.SetGroups([]);
        _driver.Teleport = true;
        Tick(100);
        Assert.Equal(4, Learned.Length);
    }

    [Fact]
    public void GroupMadeInTalk_ClosesWindow()
    {
        for (var i = 0; i < 60 && Learned.Length == 0; i++)
            Tick();
        _groups.SetGroups([new GroupInfo { Id = 1, Server = "s", Members = [_world.Name, "Другой"], WaitMinutes = 60 }]);
        Tick(10);
        Assert.False(_world.NpcDialogOpen);
        Assert.Contains("жду группу — пойдём учиться все вместе", Note!.Text);
    }

    [Fact]
    public void Stop_InTalk_ClosesWindow()
    {
        for (var i = 0; i < 60 && Learned.Length == 0; i++)
            Tick();
        Assert.True(_world.NpcDialogOpen);
        Brain.Reset();
        Assert.Equal("npc-back", _actions.Calls.Last());
    }

    // Дверь на карту учителя не пускает — не стоим у неё вечно: причина в окне, до следующей ступени
    [Fact]
    public void DoorDoesNotLetIn_Reason()
    {
        OnlyInHeaven();
        Tick(200);
        Assert.Contains("вход в «Земли небожителей» не пускает", Note!.Text);
        Assert.Contains("следующая учёба", Note.Text);
        Assert.Single(_alerts);
        Assert.Equal(1, Trips);
    }

    // Учителя обеих ветвей учат одному и тому же: идём к своей, хоть дверь к чужой ближе
    [Theory]
    [InlineData(20, "Земли небожителей")]
    [InlineData(30, "Земли магов и демонов")]
    public void OwnBranchTeacher(int status, string map)
    {
        OnlyInHeaven();
        _way = new MapWay(new GameMaps(new Dictionary<int, (string, string)>
            {
                [1] = ("world", "Мир"), [121] = ("a21", "Земли небожителей"), [122] = ("a22", "Земли магов и демонов"),
            },
            [
                new MapTransfer(121, 1, 0, new Position(status == 20 ? 90 : 50, 0, 0), new Position(3, 3, 3), default),
                new MapTransfer(122, 1, 0, new Position(status == 20 ? 50 : 90, 0, 0), new Position(3, 3, 3), default),
            ]));
        _teachers[0] = _teachers[0] with { Branch = 2 };
        _teachers.Add(new SkillTeacher(10347, "Демон", new HashSet<int> { High }, [(122, new Position(700, 0, 0))]) { Branch = 3 });
        _world.Status = status;
        Tick(20);
        Assert.Contains($"на карту «{map}»", _log.First(e => e.Message.StartsWith("Скиллы: пора учиться")).Message);
    }

    // Учитель пропал из снимка после просьбы — не отказ: вернулся, доучиваем
    [Fact]
    public void TeacherOutOfSight_NotRefusal()
    {
        LearnOnly(Roar, 1);
        _refuse.Add(Roar);
        for (var i = 0; i < 60 && Learned.Length == 0; i++)
            Tick();
        var npc = _world.Npcs.Single(n => n.Tid == MasterTid);
        _world.Npcs.Remove(npc);
        for (var i = 0; i < 40 && !_actions.Calls.Contains("npc-back"); i++)
            Tick();
        Tick(2);
        _world.Npcs.Add(npc);
        _refuse.Clear();
        Tick(100);
        Assert.DoesNotContain("до нового уровня не прошу", Log);
        Assert.Equal(1, _world.Skills.Single(s => s.Id == Roar).Level);
    }

    [Fact]
    public void Digging_NotInterrupted()
    {
        _world.Gather = new GatherProgress(true, 1000, 60000);
        Tick(30);
        Assert.Equal(0, Trips);
        _world.Gather = null;
        Tick(60);
        Assert.Equal(4, Learned.Length);
    }

    // Не взлетел — дальше пешком к тому же учителю
    [Fact]
    public void TakeOffFailed_WalksToSameTeacher()
    {
        (_settings.Walk.UseFlight, _settings.Walk.FlyFrom, _world.HasFlyer) = (true, 50, true);
        _ = Brain;
        _driver!.Teleport = false;
        _driver.Estimates = (_, _) => (60, 40);
        for (var i = 0; i < 40 && !(_driver.State.Status == DriveStatus.Walking && _driver.Options?.Air is not null); i++)
            Tick();
        _driver.Finish(DriveStatus.Failed, "не взлетел за 3 раза");
        Tick(4);
        Assert.Contains("хожу пешком", Log);
        Assert.DoesNotContain("ищу другого учителя", Log);
        Assert.Null(_driver.Options!.Air);
        // И пешком не дойти — тогда другой
        _driver.Finish(DriveStatus.Failed, "пути нет");
        Tick(4);
        Assert.Contains("ищу другого учителя", Log);
    }

    // Сервер не даёт скилл, на остальные не хватает: один поход, на новых уровнях за тем же не ходим
    [Fact]
    public void RefusedAndSaving_OneTripPerStep()
    {
        _needs.Clear();
        _needs[(Roar, 1)] = new(1, 10, 100, 0);
        _needs[(Armor, 1)] = new(1, 10, 99_000_000, 0);
        _refuse.Add(Roar);
        for (var level = 25; level < 30; level++)
        {
            _world.Level = level;
            Tick(200);
        }
        Assert.Equal(1, Trips);
        Assert.Contains("учитель отказал", Note!.Text);
        _world.Level = 30;
        Tick(200);
        Assert.Equal(2, Trips);
    }

    // Час фарма впритык: в городе уходит (банки) столько, сколько на фарме приходит. Не ходит по кругу; накопил с запасом — выучил,
    // запас игрока цел
    [Fact]
    public void MoneyGoesInTown_NoCircles_ThenLearns()
    {
        _mode = BotMode.FarmMobs;
        _settings.Target.ReturnToCenter = false;
        _settings.Develop.KeepMoney = 500;
        _needs.Clear();
        _needs[(Roar, 1)] = new(1, 10, 100, 0);
        _world.Money = 600;
        var inTown = false;
        void Farm(int ticks)
        {
            for (var i = 0; i < ticks; i++)
            {
                Tick();
                if (inTown == (inTown = _world.Position.X > 200))
                    continue;
                _world.Money += inTown ? -10 : 10;
            }
        }
        Farm(7200);
        Assert.Equal((1, 0), (Trips, Learned.Length));
        Assert.Contains("деньги ушли по дороге", Note!.Text);
        _world.Money = 619;
        Farm(100);
        Assert.Equal(1, Trips);
        _world.Money = 620;
        Farm(100);
        Assert.Equal((2, 1), (Trips, Learned.Length));
        Assert.True(_world.Money >= 500);
    }

    // И с запасом не хватило — до следующей ступени больше не ходим
    [Fact]
    public void TwoEmptyTrips_CloseStep()
    {
        _mode = BotMode.FarmMobs;
        _settings.Target.ReturnToCenter = false;
        for (var i = 0; i < 2000; i++)
        {
            _world.Money = _world.Position.X > 200 ? 0 : Trips == 0 ? 1_000 : 1_000_000;
            Tick();
        }
        Assert.Equal(LearnErrand.MaxEmpty, Trips);
        Assert.Empty(Learned);
        Assert.EndsWith("следующая учёба на 30-м уровне", Note!.Text);
        Assert.Single(_alerts);
    }

    // Учитель молчит и во второй раз — тоже до следующей ступени
    [Fact]
    public void SilentTwice_CloseStep()
    {
        _silent = true;
        Tick((int)(LearnErrand.SilentLimit + LearnErrand.SilentLimit + LearnErrand.SilentPause + LearnErrand.SilentPause).TotalSeconds * 2 + 600);
        Assert.Equal(LearnErrand.MaxEmpty, Trips);
        Assert.Contains("так и не ответил; следующая учёба на 30-м", Note!.Text);
    }

    // Прервали посреди разговора с мастером телепортации (группа или снятая галочка) — его окно закрыто, бот свободен
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void StoppedWhileTalkingToMaster_ClosesWindow(bool group)
    {
        _teachers.Clear();
        _teachers.Add(new(MasterTid, "Наставник", new HashSet<int> { Roar }, [(1, new Position(3000, 0, 0))]));
        _masters.Add(new TeleportMaster(4000, "Мастер", new Position(10, 0, 0), [new TeleportPoint(1, 7, "Город", new Position(2900, 0, 0), 200)]));
        Show(4000, 10);
        for (var i = 0; i < 80 && _world.NpcDialogOpen != true; i++)
            Tick();
        Assert.True(_world.NpcDialogOpen);
        if (group)
            _groups.SetGroups([new GroupInfo { Id = 1, Server = "s", Members = [_world.Name, "Другой"], WaitMinutes = 60 }]);
        else
        {
            _settings.Develop.AutoSkills = false;
            Brain.UpdateSettings(_settings);
        }
        Tick(20);
        Assert.False(_world.NpcDialogOpen);
        Assert.Null(Brain.Busy);
    }

    // Стоим у двери по 4 с в каждом походе — это не «не пускает»
    [Fact]
    public void DoorTime_NotSummedAcrossTrips()
    {
        OnlyInHeaven();
        for (var trip = 1; trip <= 8; trip++)
        {
            _needs[(High, trip)] = new(20, 10, 100, 9707) { Status = 0 };
            _world.Level = 20 + trip * 5;
            _world.Map = new MapInfo(1, "world", "Мир");
            _world.Position = new Position(0, 0, 0);
            for (var i = 0; i < 40 && _world.Position.X < 45; i++)
                Tick();
            Tick(8);
            _world.Map = new MapInfo(121, "a21", "Земли небожителей");
            if (trip == 1)
                Show(AngelTid, 700);
            Tick(80);
        }
        Assert.Equal(8, Learned.Length);
        Assert.DoesNotContain("не пускает", Log);
    }

    // Есть только учитель чужой ветви — не идём
    [Fact]
    public void ForeignBranchTeacher_NoTrip()
    {
        OnlyInHeaven();
        _teachers[0] = _teachers[0] with { Branch = 2 };
        _world.Status = 30;
        Tick(60);
        Assert.Equal(0, Trips);
        Assert.Empty(_alerts);
        Assert.Contains("только учителя другой ветви", Note!.Text);
    }

    // За поход разово ушло много — на новой ступени это уже не в счёт
    [Fact]
    public void BigSpendOnWay_NewStepStartsClean()
    {
        _mode = BotMode.FarmMobs;
        _settings.Target.ReturnToCenter = false;
        _world.Money = 1_000_000;
        for (var i = 0; i < 60 && _world.Position.X < 200; i++)
            Tick();
        _world.Money = 0;
        Tick(60);
        (_world.Level, _world.Money) = (26, 500_000);
        Tick(200);
        Assert.Empty(Learned);
        _world.Level = 30;
        Tick(200);
        Assert.NotEmpty(Learned);
    }

    // Стоит на карте чужой ветви, свой учитель в мире — идёт к нему, это не подземелье
    [Fact]
    public void OnForeignBranchMap_GoesToOwnTeacher()
    {
        OnlyInHeaven();
        _teachers[0] = _teachers[0] with { Branch = 2 };
        _teachers.Add(new(MasterTid, "Наставник", new HashSet<int> { Roar }, [(1, new Position(300, 0, 0))]));
        _way = new MapWay(new GameMaps(new Dictionary<int, (string, string)> { [1] = ("world", "Мир"), [121] = ("a21", "Земли небожителей") },
            [new MapTransfer(1, 121, 0, new Position(50, 0, 0), new Position(3, 3, 3), default)]));
        _world.Status = 30;
        _world.Map = new MapInfo(121, "a21", "Земли небожителей");
        Tick(30);
        Assert.Equal(1, Trips);
    }

    // Умер и потерял уровень: учёба 25-го второй раз не наступит — в окне 30-й
    [Fact]
    public void LevelLost_NoteTellsRealNext()
    {
        Tick(60);
        _world.Level = 24;
        Tick(20);
        Assert.EndsWith("следующая учёба на 30-м уровне", Note!.Text);
    }

    // Три смерти за поход — хватит до следующей ступени
    [Fact]
    public void ThreeDeaths_GiveUp()
    {
        _mode = BotMode.FarmMobs;
        _ = Brain;
        _driver!.Teleport = false;
        for (var i = 0; i < 40 && Trips == 0; i++)
            Tick();
        for (var death = 0; death < LearnErrand.MaxDeaths; death++)
        {
            _world.Hp = 0;
            Tick(4);
            _world.Hp = 400;
            Tick(death + 1 < LearnErrand.MaxDeaths ? 4 : 60);
        }
        Assert.Contains("погиб 3 раза по дороге к учителю; следующая учёба на 30-м", Note!.Text);
        Assert.Empty(Learned);
    }

    [Theory]
    [InlineData(23, 5, false, 25)]
    [InlineData(25, 5, true, 30)]
    [InlineData(4, 5, false, 5)]
    [InlineData(33, 11, true, 44)]
    [InlineData(7, 1, true, 8)]
    public void Schedule_AtStart(int level, int every, bool due, int next)
    {
        var schedule = new LearnSchedule();
        schedule.Look(level, every);
        Assert.Equal(due, schedule.Due);
        Assert.Equal(next, LearnSchedule.Next(level, every));
    }

    [Fact]
    public void Schedule_JumpOverStep_HeldUntilDone_NewRules()
    {
        var schedule = new LearnSchedule();
        schedule.Look(24, 5);
        schedule.Look(26, 5);
        Assert.True(schedule.Due);
        schedule.Look(27, 5);
        Assert.True(schedule.Due);
        schedule.Done();
        schedule.Look(27, 5, "другие");
        Assert.False(schedule.Due);
        schedule.Look(30, 5, "другие");
        schedule.Done();
        schedule.Look(30, 5, "третьи");
        Assert.True(schedule.Due);
        schedule.Look(30, 7, "третьи");
        Assert.False(schedule.Due);
    }
}
