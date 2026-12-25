using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.Brain;
using Notes.Core.Brain.Develop;
using Notes.Core.Brain.Group;
using Notes.Core.Brain.Team;
using Notes.Core.GameFiles;
using Notes.Core.Logging;
using Notes.Core.Profiles;
using Notes.Core.Settings;
using Notes.Core.Travel;
using Notes.Core.World;
using Notes.Tests.Fakes;
using Xunit;

namespace Notes.Tests.Brain.Team;

/// <summary>
/// Группа учится у учителей вся вместе: три мозга на общем табло, классы разные. Между шагами — в один город, где научат наибольшему
/// числу участников; кому пора — у своего учителя, остальные ждут там же; застрявший, погибший или пропавший группу вечно не держит.
/// </summary>
public class LearnTripTests
{
    private const uint Elder = 2206, Moth = 1000;
    // Два города: в Восточном учат всех, в Западном — только третий класс, и на Дальнем — только второй
    private const float East = 1000, West = -3000, North = 8000;

    private readonly TeamBoard _team = new();
    private readonly GroupBoard _groups = new();
    private readonly List<Member> _members = [];
    private readonly List<string> _alerts = [];
    private readonly List<SkillTeacher> _teachers = [];
    private BotMode _mode = BotMode.LevelUp;
    private readonly List<TeleportMaster> _masters = [];
    private bool _anywhere;
    // Карты и двери; null — всё в мире
    private GameMaps? _maps;
    // Очередь группы: одна строка — «Мотыльки»
    private QuestQueues? _queues;

    private sealed class ListSink(List<LogEntry> entries) : ILogSink
    {
        public void Write(LogEntry entry) => entries.Add(entry);
    }

    private sealed class Member(FakeWorld world, FakeActions actions, FakeDriver driver, IBotRunner brain, List<LogEntry> log)
    {
        public FakeWorld World => world;
        public FakeActions Actions => actions;
        public FakeDriver Driver => driver;
        public IBotRunner Brain => brain;
        public string Log => string.Join("\n", log.Select(e => e.Message));
        public int Applied;
        // Не ходит (нет связи), не отвечает учитель, сервер каждый раз забирает деньги по дороге
        public bool Off, Silent;
        // Окно на «привет» не открывается сразу, а когда скажет тест (ответ сервера опоздал или окно открыл игрок)
        public Func<bool>? Late;
        // Грузит карту: сколько ещё ходов стоит и куда попадёт
        public int Loading;
        public MapTransfer? Door;
        // Сколько ходов у него грузится карта
        public int LoadRounds = 2;
        public string Note => brain.Part<DevelopBehavior>()?.SkillNote?.Text ?? "";
        public int[] Learned => actions.Calls.Where(c => c.StartsWith("learn-skill ")).Select(c => int.Parse(c.Substring(12))).ToArray();
        public bool In(float city) => Math.Abs(world.Position.X - city) <= LearnPlace.CityRadius;
    }

    public LearnTripTests() => Group("Альфа", "Бета", "Гамма");

    private void Group(params string[] nicks)
        => _groups.SetGroups([new GroupInfo { Id = 1, Server = "s", Members = nicks.ToList(), WaitMinutes = 10 }]);

    // Учитель класса: его скиллы — 10 × класс + 1, + 2
    private void Teacher(int cls, float x, int branch = 0, int map = 1)
        => _teachers.Add(new SkillTeacher(5000 + _teachers.Count, $"Учитель {cls}", new HashSet<int> { cls * 10 + 1, cls * 10 + 2 }, [(map, new Position(x, 0, 0))]) { Branch = branch });

    private Member Add(string nick, int cls, int level = 25, int status = 0, float x = 0, bool quest = false)
    {
        var world = new FakeWorld
        {
            Name = nick, Wid = 0x100u + (uint)_members.Count, Class = cls, Level = level, Status = status, Position = new Position(x, 0, 0), BagSlots = 30,
            Money = 100_000, Spirit = 100_000, NpcDialogOpen = false, RunSpeed = 5, Quests = quest ? [Kill(3)] : [], AvailableQuests = [],
        };
        var actions = new FakeActions { Capabilities = _anywhere ? Capabilities.All : Capabilities.All.Without(Capability.LearnAnywhere, "только у учителя") };
        var settings = new BotSettings();
        settings.Target.KillMobs = false;
        settings.Pet.Enabled = false;
        (settings.Potions.UseHp, settings.Potions.UseMp) = (false, false);
        (settings.Develop.AutoSkills, settings.Develop.KeepMoney) = (true, 0);
        settings.Quests.AutoGather = false;
        if (_maps is not null)
            world.Map = new MapInfo(1, "world", "Мир");
        Show(world, 1);
        var log = new List<LogEntry>();
        var driver = new FakeDriver(actions, world) { Teleport = true };
        var brain = BotModes.Create(_mode, new ActionRunner(new GameControl(actions, driver: driver), NullLogger.Instance), new ClassSkills(), settings,
            new Logger { MinLevel = LogLevel.Debug }.AddSink(new ListSink(log)).For("мозг"), random: new Random(1), alert: _alerts.Add,
            quests: new QuestGuide(new GuidePoints(new() { [(int)Moth] = [new Position(50, 0, 0)], [(int)Elder] = [new Position(-30, 0, 0)] }))
                { Card = id => id == 1204 ? new QuestCard(Kill(0)) : null, Queue = _queues is null ? null : _ => new QuestQueue(), GroupQueue = _queues is null ? null : _queues.OfGroup },
            land: FakeLand.Flat(), skillNeed: (s, l) => l == 1 ? new SkillNeed(1, 10, 100, 0) : null,
            skillsOfClass: k => [new TeachSkill(k * 10 + 1, $"Первый {k}"), new TeachSkill(k * 10 + 2, $"Второй {k}")],
            teachers: _ => _teachers, masters: _ => nick == "Альфа" ? _masters : [], groups: _groups, team: _team, mapWay: _maps is null ? null : new MapWay(_maps));
        var member = new Member(world, actions, driver, brain, log);
        _members.Add(member);
        return member;
    }

    // Кто виден на карте
    private void Show(FakeWorld world, int map)
    {
        world.Npcs.Clear();
        foreach (var t in _teachers.Where(t => t.Places[0].Map == map))
            world.Npcs.Add(Npc((uint)t.Tid, t.Places[0].At.X));
        if (map == 1)
            world.Npcs.Add(Npc(Elder, -30));
    }

    // Встал в ящик двери — карта грузится (ходов нет), потом он на другой карте. true — грузит
    private bool Loads(Member m)
    {
        if (m.Door is null && _maps is not null)
            (m.Door, m.Loading) = (_doors.FirstOrDefault(d => d.From == m.World.Map!.Id && d.Center.HorizontalDistanceTo(m.World.Position) < 3), m.LoadRounds);
        if (m.Door is not { } door)
            return false;
        if (m.Loading-- > 0)
            return true;
        m.World.Map = door.To == 1 ? new MapInfo(1, "world", "Мир") : new MapInfo(121, "a21", "Земли небожителей");
        m.World.Position = door.Target;
        Show(m.World, door.To);
        m.Door = null;
        return false;
    }

    private static NpcInfo Npc(uint tid, float x) => new(tid, tid, NpcKind.Npc, NpcState.Standing, 0, new Position(x, 0, 0), $"NPC {tid}", 0) { Tid = (int)tid };

    private static QuestInfo Kill(int done) => new(1204, "Мотыльки", 0, QuestGoals.Kill, Elder, [new QuestTarget(Moth, 10, done)], []) { GiverNpc = Elder };

    // Ход всех, потом «сервер»: окна и учёба
    private void Round(int times = 1, double seconds = 0.5)
    {
        for (var i = 0; i < times; i++)
            foreach (var m in _members)
            {
                m.World.Wait(seconds);
                if (m.Off || Loads(m))
                    continue;
                if (m.Late?.Invoke() == true)
                    (m.World.NpcDialogOpen, m.Late) = (true, null);
                m.Brain.Tick(m.World.Snapshot());
                for (; m.Applied < m.Actions.Calls.Count; m.Applied++)
                    switch (m.Actions.Calls[m.Applied])
                    {
                        case "npc-hello" when !m.Silent && m.Late is null:
                            m.World.NpcDialogOpen = true;
                            break;
                        case "npc-back":
                            m.World.NpcDialogOpen = false;
                            break;
                        case var call when call.StartsWith("learn-skill ") && (_anywhere || m.World.NpcDialogOpen == true):
                            m.World.Skills.Add(new SkillInfo(int.Parse(call.Substring(12)), 1, 0, 0, 0, null));
                            m.World.Money -= 100;
                            break;
                    }
            }
    }

    private void Until(Func<bool> done, int rounds = 400)
    {
        for (var i = 0; i < rounds && !done(); i++)
            Round();
        Assert.True(done(), string.Join("\n---\n", _members.Select(m => $"{m.World.Name} x={m.World.Position.X} {m.Brain.Status} | {m.Note}\n{m.Log}")));
    }

    private LearnTrip? Trip => _team.Trip("1", _members[0].World.Time);

    private static int Trips(Member m) => m.Log.Split('\n').Count(l => l.StartsWith("Группа 1: учёба — город"));

    private GroupViewModel View => new(1, "s", 10, true, GroupTone.Ok, "", _members.Select(m => new GroupMemberView(m.World.Name, false, GroupTone.Ok, "", true, true, true)).ToList(),
        null, null, false);
    // Строка группы в окне
    private string Window => TeamView.Add(View, _team, _members[0].World.Time).Step ?? "";

    private (Member A, Member B, Member C) Three(int levelC = 23)
        => (Add("Альфа", 1), Add("Бета", 2), Add("Гамма", 3, level: levelC));

    // Двоим пора, третьему нет: идут все в один город, учатся двое, третий ждёт там же; потом учёба снята, второй раз не идут
    [Fact]
    public void AllGoTogether_DueLearn_OtherWaitsThere()
    {
        Teacher(1, East);
        Teacher(2, East + 100);
        Teacher(3, East + 150);
        var (a, b, c) = Three();
        Until(() => Trip is not null);
        Assert.Equal(["Альфа", "Бета"], Trip!.Learners);
        Until(() => Trip is null);
        Round(2);

        Assert.Equal([11, 12], a.Learned);
        Assert.Equal([21, 22], b.Learned);
        Assert.Empty(c.Learned);
        Assert.All(_members, m => Assert.True(m.In(East)));
        Assert.All(_members, m => Assert.False(m.World.NpcDialogOpen));
        Assert.Contains("выучил 2", a.Note);
        Assert.Empty(_alerts);
        Round(100);
        Assert.Null(Trip);
        Assert.Equal(1, a.Actions.Calls.Count(x => x == "npc-hello"));
    }

    // Общего города нет: сначала тот, где учат больше участников, потом следующий — и снова все вместе
    [Fact]
    public void NoCommonCity_NextOne_AllAgain()
    {
        Teacher(3, 300);
        Teacher(1, East);
        Teacher(2, East);
        var (a, b, c) = Three(levelC: 25);
        Until(() => Trip?.City is not null);
        Assert.Equal(East, Trip!.City!.At.X);
        Until(() => Trip?.City?.At.X == 300);
        Assert.Equal((2, 2, 0), (a.Learned.Length, b.Learned.Length, c.Learned.Length));
        Until(() => Trip is null);
        Assert.Equal([31, 32], c.Learned);
        Assert.All(_members, m => Assert.True(m.In(300)));
    }

    // Небожитель и демон: у каждого учителя своей ветви в разных городах — по очереди, оба раза всей группой
    [Fact]
    public void AngelAndDemon_OneAfterAnother()
    {
        Teacher(1, East, branch: 2);
        Teacher(1, West, branch: 3);
        var (a, b) = (Add("Альфа", 1, status: 22), Add("Бета", 1, status: 32));
        Group("Альфа", "Бета");
        var together = new HashSet<float>();
        for (var i = 0; i < 400 && (a.Learned.Length < 2 || b.Learned.Length < 2); i++)
        {
            Round();
            foreach (var city in new[] { East, West })
                if (a.In(city) && b.In(city))
                    together.Add(city);
        }
        Assert.Equal((2, 2), (a.Learned.Length, b.Learned.Length));
        Assert.Equal(2, together.Count);
    }

    private static readonly MapTransfer[] _doors =
        [new(121, 1, 0, new Position(50, 0, 0), new Position(3, 3, 3), new Position(500, 0, 0)), new(1, 121, 0, new Position(450, 0, 0), new Position(3, 3, 3), new Position(100, 0, 0))];

    // На другую карту за учителем двоих, потом обратно в мир за учителем третьего: идут все, карту грузят кто секунду, кто 7, кто 20 — поход
    // один, пустых нет
    [Fact]
    public void OtherMapAndBack_LoadsAtDifferentTimes()
    {
        _maps = new GameMaps(new Dictionary<int, (string, string)> { [1] = ("world", "Мир"), [121] = ("a21", "Земли небожителей") }, _doors);
        Teacher(1, 700, map: 121);
        Teacher(2, 750, map: 121);
        Teacher(3, East);
        var (a, b, c) = Three(levelC: 25);
        (a.LoadRounds, b.LoadRounds, c.LoadRounds) = (2, 14, 40);
        var heaven = new HashSet<string>();
        Until(() =>
        {
            heaven.UnionWith(_members.Where(m => m.World.Map!.Id == 121).Select(m => m.World.Name));
            return c.Learned.Length == 2;
        });
        Until(() => Trip is null);
        Round(40);

        Assert.Equal(3, heaven.Count);
        Assert.Equal((2, 2, 2), (a.Learned.Length, b.Learned.Length, c.Learned.Length));
        Assert.All(_members, m => Assert.Equal(1, m.World.Map!.Id));
        Assert.All(_members, m => Assert.True(m.In(East)));
        Assert.DoesNotContain("пустой", a.Log + b.Log + c.Log);
        Assert.All(_members, m => Assert.DoesNotContain("без толку", m.Note));
        Assert.All(_members, m => Assert.Equal(1, m.Log.Split('\n').Count(l => l.StartsWith("Скиллы: пора учиться"))));
        Assert.Empty(_alerts);
    }

    // Начатый шаг группа доделывает, «сдать» — раньше учёбы
    [Fact]
    public void StartedStep_AndTurnIn_First()
    {
        Teacher(1, East);
        Teacher(2, East);
        var (a, b) = (Add("Альфа", 1, level: 23, quest: true), Add("Бета", 2, level: 23, quest: true));
        Group("Альфа", "Бета");
        Until(() => _team.Current("1") is not null);
        a.World.Level = 25;
        Round(60);
        Assert.Null(Trip);
        Assert.Contains("жду группу — пойдём учиться все вместе", a.Note);

        foreach (var m in _members)
            m.World.Quests = [Kill(10)];
        Round(4);
        Assert.Null(Trip);
        Assert.Equal(QuestStepKind.TurnIn, _team.Current("1")!.Step.Kind);

        foreach (var m in _members)
            m.World.Quests = [];
        Until(() => Trip is not null);
        Until(() => a.Learned.Length == 2);
        Assert.True(b.In(East));
    }

    // Учитель молчит: остальные доучились, ждём его недолго; второй раз — и до следующей ступени больше не ходим
    [Fact]
    public void SilentTeacher_TwoEmptyTrips_ThenNoMore()
    {
        Teacher(1, East);
        var (a, _, _) = Three();
        a.Silent = true;
        Until(() => Trip is not null);
        var start = a.World.Time;
        Until(() => Trip is null, 1200);
        Assert.InRange((a.World.Time - start).TotalMinutes, 4, 8);
        Round(1300);
        Until(() => Trip is null, 1200);
        Round(6000);
        Assert.Empty(a.Learned);
        Assert.Equal(2, Trips(a));
        Assert.Contains("следующая учёба на 30-м уровне", a.Note);
        Assert.DoesNotContain(_alerts, x => x.Contains("не верну"));
    }

    // Застрял по дороге: предел времени — группа идёт дальше с причиной в окне и логе, «не вернулся» и стопа нет
    [Fact]
    public void StuckMember_LimitEndsTrip_WithReason()
    {
        Teacher(1, East);
        Teacher(2, East);
        var (a, b, c) = Three();
        b.Driver.Teleport = false;
        Until(() => Trip is not null);
        Round((int)TeamBoard.LearnLimit.TotalSeconds * 2 - 60);
        Assert.Equal(["Бета"], Trip?.Learners);
        Assert.Equal("учёба — город, где Учитель 1; учатся: Бета", Window);
        Assert.Equal("learn", (string?)Notes.Core.Control.TeamJson.Build(View, _team, a.World.Time)["state"]);
        Round(120);
        Assert.Null(Trip);
        Assert.Equal(2, a.Learned.Length);
        foreach (var m in _members)
            Assert.Contains("Группа 1: учёба сорвалась — не уложились в 20 мин, не закончили: Бета", m.Log);
        Assert.Contains("учёба группы сорвалась", b.Note);
        Assert.Contains("; учёба сорвалась: не уложились", Window);
        Assert.All(_members, m => Assert.Null(_team.Stopped("1")));
        Assert.DoesNotContain(_alerts, x => x.Contains("не верну"));
    }

    // Погиб в пути: группа ждёт его там же, встал — доучился
    [Fact]
    public void DeathOnWay_GroupWaits_ThenLearns()
    {
        Teacher(1, East);
        Teacher(2, East);
        var (a, b, _) = Three();
        b.Driver.Teleport = false;
        Until(() => a.Learned.Length == 2);
        b.World.Hp = 0;
        Round(200);
        Assert.Equal(["Бета"], Trip!.Learners);
        Assert.Empty(_team.Lost("1").Where(l => !l.Waited(a.World.Time)));
        (b.World.Hp, b.Driver.Teleport) = (1000, true);
        b.World.Position = new Position(500, 0, 0);
        Until(() => b.Learned.Length == 2);
        Until(() => Trip is null);
    }

    // Очередь группы: погибший лежит дольше «Ждать вылетевшего» — пока идёт учёба, это не «не вернулся»; потом ждём его заново
    [Fact]
    public void Queue_DeadLongerThanWait_NoStop()
    {
        _queues = new QuestQueues();
        _queues.OfGroup("1").Add(1204, chain: false, row => [row.Id], n => $"задание {n}");
        Teacher(1, East);
        Teacher(2, East);
        var (a, b, _) = (Add("Альфа", 1, quest: true), Add("Бета", 2, quest: true), Add("Гамма", 3, level: 23, quest: true));
        b.Driver.Teleport = false;
        Until(() => a.Learned.Length == 2);
        b.World.Hp = 0;
        Round(60 * 2 * 15);
        Assert.Equal(["Бета"], Trip?.Learners);
        Round(60 * 2 * 8);
        Assert.Null(Trip);
        Assert.Null(_team.Stopped("1"));
        Assert.NotNull(_team.Hold("1"));
        Assert.Empty(_alerts);
    }

    // Задание на время — раньше учёбы, и у того, кому не учиться
    [Fact]
    public void TimedQuest_First()
    {
        Teacher(1, East);
        var (a, b) = (Add("Альфа", 1), Add("Бета", 2, level: 23, quest: true));
        Group("Альфа", "Бета");
        b.World.Quests = [Kill(3) with { TimeLimit = 600, TakenAt = b.World.Time }];
        Round(60);
        Assert.Equal(0, Trips(a));
        Assert.Equal(TeamRow.Timed, _team.Current("1")!.Candidate.Row);
        b.World.Quests = [];
        Until(() => a.Learned.Length == 2);
    }

    // Убивают раз за разом: кончается поход, а не группа; на этой ступени больше не идём
    [Fact]
    public void KilledThreeTimes_TripEnds_GroupGoesOn()
    {
        Teacher(1, East);
        Teacher(2, East);
        var (a, b, _) = Three();
        b.Driver.Teleport = false;
        Until(() => a.Learned.Length == 2);
        for (var i = 0; i < 3; i++)
        {
            b.World.Hp = 0;
            Round(6);
            b.World.Hp = 1000;
            Round(6);
        }
        Assert.Null(Trip);
        Assert.Null(_team.Stopped("1"));
        Assert.Contains("погиб 3 раза", a.Log);
        b.Driver.Teleport = true;
        Round(3000);
        Assert.Empty(b.Learned);
        Assert.Contains("следующая учёба на 30-м", b.Note);
    }

    // Предел исчерпан, учителя починили: «Стоп» и «Старт» — счёт пустых с нуля, хоть группа и не останавливалась
    [Fact]
    public void Spent_StopStart_TriesAgain()
    {
        Teacher(1, East);
        var (a, _, _) = Three();
        a.Silent = true;
        Until(() => Trips(a) == 2, 6000);
        Until(() => Trip is null, 2000);
        a.Silent = false;
        Round(1500);
        Assert.Empty(a.Learned);
        a.Brain.Reset();
        Until(() => a.Learned.Length == 2);
    }

    // Дважды пропал дольше, чем его держат в походе: группа поход кончает, но пустыми ему они не считаются — вернулся и учится
    [Fact]
    public void GoneLong_Twice_NotEmpty()
    {
        Teacher(1, East);
        var (a, _, _) = Three();
        a.Driver.Teleport = false;
        for (var i = 0; i < 2; i++)
        {
            Until(() => Trip?.City is not null);
            Round(5);
            Assert.Contains("иду к Учитель", a.Brain.Status);
            a.Off = true;
            Until(() => _team.Trip("1", _members[1].World.Time) is null);
            (a.Off, a.Driver.Teleport) = (false, i == 1);
        }
        Until(() => a.Learned.Length == 2);
    }

    // Одного убивают раз за разом — ступень закрыта только ему: второй после паузы учится, и группа идёт с ним
    [Fact]
    public void KilledOne_OtherStillLearns()
    {
        Teacher(1, East);
        Teacher(2, East);
        var (a, b, _) = Three();
        (a.Driver.Teleport, b.Driver.Teleport) = (false, false);
        Until(() => a.Log.Contains("иду к Учитель"));
        var since = Trip!.Since;
        for (var i = 0; i < 3; i++)
        {
            b.World.Hp = 0;
            Round(6);
            b.World.Hp = 1000;
            Round(6);
        }
        Assert.Null(Trip);
        Assert.False(_team.TripEnded("1", since, "Альфа").Empty);
        (a.Driver.Teleport, b.Driver.Teleport) = (true, true);
        Until(() => a.Learned.Length == 2, 1500);
        Until(() => Trip is null);
        Assert.True(b.In(East));
        Assert.Empty(b.Learned);
    }

    // Пропал со связи: поход без него кончается, ждём его там же обычные «Ждать вылетевшего»; вернулся — снова в тот же город
    [Fact]
    public void LostMember_WaitedAfterTrip_ComesBackAndLearns()
    {
        Teacher(1, East);
        Teacher(2, East);
        var (a, b, c) = Three();
        b.Driver.Teleport = false;
        Until(() => a.Learned.Length > 0);
        b.Off = true;
        Until(() => Trip is null);
        Round(100);
        Assert.True(c.In(East));
        Assert.Equal(East, _team.Hold("1")!.At!.Value.X);
        (b.Off, b.Driver.Teleport) = (false, true);
        Until(() => b.Learned.Length == 2);
        Assert.DoesNotContain(_alerts, x => x.Contains("не верну"));
    }

    // «Стоп» посреди разговора: окно закрыто; «Старт» снова — доучивается в том же походе
    [Fact]
    public void StopInTalk_ClosesWindow_StartAgainLearns()
    {
        Teacher(1, East);
        Teacher(2, East);
        var (a, b, _) = Three();
        Until(() => a.Learned.Length == 1);
        a.Brain.Reset();
        Assert.Equal("npc-back", a.Actions.Calls.Last(x => x.StartsWith("npc-")));
        a.World.NpcDialogOpen = false;
        a.Applied = a.Actions.Calls.Count;
        a.Off = true;
        Round(30);
        a.Off = false;
        Until(() => a.Learned.Length == 2 && b.Learned.Length == 2);
        Until(() => Trip is null);
        Assert.False(a.World.NpcDialogOpen);
    }

    // Деньги ушли по дороге: два пустых похода — и всё, до следующей ступени
    [Fact]
    public void MoneyGoneOnWay_NoMoreThanTwoTrips()
    {
        Teacher(1, East);
        var (a, _, _) = Three();
        for (var i = 0; i < 6; i++)
        {
            // После пустого похода выходит, только накопив с запасом на дорогу
            a.World.Money = i == 0 ? 100_000 : 10_000_000;
            a.Driver.Teleport = false;
            a.World.Position = new Position(0, 0, 0);
            for (var r = 0; r < 300 && Trip?.City is null; r++)
                Round();
            Round(6);
            a.World.Money = 0;
            a.World.Position = new Position(East, 0, 0);
            a.Driver.Teleport = true;
            Round(20);
        }
        Assert.Empty(a.Learned);
        Assert.Equal(2, Trips(a));
        Assert.Null(Trip);
    }

    // Сервер учит где угодно: каждый на месте, группа никуда не идёт
    [Fact]
    public void LearnAnywhere_NoTrip()
    {
        _anywhere = true;
        Teacher(1, East);
        var (a, b, _) = Three();
        for (var i = 0; i < 200; i++)
        {
            Round();
            Assert.Null(Trip);
        }
        Assert.Equal((2, 2), (a.Learned.Length, b.Learned.Length));
        Assert.All(_members, m => Assert.Equal(0, m.World.Position.X));
    }

    // Кому пора, отошёл за банками — поход не кончается, ждём его
    [Fact]
    public void LearnerAway_TripHolds()
    {
        Teacher(1, East);
        var (a, b, _) = Three();
        a.Driver.Teleport = false;
        Until(() => Trip?.City is not null);
        a.Off = true;
        for (var i = 0; i < 60; i++)
        {
            Round();
            _team.Publish(_team.Last("Альфа")! with { Time = a.World.Time, Errand = "занят: иду за банками" });
        }
        Assert.Equal(["Альфа"], Trip?.Learners);
        Assert.True(b.In(East));
    }

    // Набрали скиллов лишь часть, а время вышло: что выучил — то выучил, ступень закрыта, второй раз не идём
    [Fact]
    public void LimitAfterSomeLearned_StepClosed()
    {
        Teacher(1, East);
        var (a, _, _) = Three();
        Until(() => a.Learned.Length == 1);
        a.World.NpcDialogOpen = false;
        a.Driver.Teleport = false;
        a.World.Position = new Position(0, 0, 0);
        Round((int)TeamBoard.LearnLimit.TotalSeconds * 2 + 60);
        Assert.Null(Trip);
        Assert.Contains("выучил 1; учёба группы сорвалась", a.Note);
        Round(2000);
        Assert.Equal(1, Trips(a));
    }

    [Fact]
    public void Cities_MostMembers_ThenMostSkills()
    {
        static LearnPlace At(float x, int count) => new("Учитель", 1, new Position(x, 0, 0), count);
        LearnNeed First = new(25, [At(0, 1), At(1000, 5)]), Second = new(25, [At(100, 1), At(5000, 9)]), Third = new(25, [At(5100, 1)]);
        Assert.Equal([5000f, 5100f], LearnTrip.Cities([First, Second, Third]).Select(p => p.At.X));
        Assert.Equal([100f], LearnTrip.Cities([new(25, [At(100, 1), At(5000, 9)]), new(25, [At(100, 1)])]).Select(p => p.At.X));
        Assert.Equal([1000f], LearnTrip.Cities([First]).Select(p => p.At.X));
        Assert.Empty(LearnTrip.Cities([]));
    }

    // Загрузка карты у того, кто идёт учиться: ходов нет 6 с. Два раза за поход
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void LearnerLoadsMap_StillLearns(int loads)
    {
        Teacher(1, East);
        var (a, _, _) = Three();
        a.Driver.Teleport = false;
        Until(() => a.Log.Contains("иду к Учитель"));
        for (var i = 0; i < loads; i++)
        {
            a.Off = true;
            Round(13);
            a.Off = false;
            Round(40);
        }
        a.Driver.Teleport = true;
        // Поход заданий «к учителям», начатый до того, дошёл
        a.World.Position = new Position(East, 0, 0);
        a.Driver.Finish(Notes.Core.Travel.DriveStatus.Arrived, "");
        Round(400);
        Assert.True(a.Learned.Length == 2, $"ИТОГ1 загрузок {loads}, выучил {a.Learned.Length}, походов {Trips(a)}; {a.Note}; занято: {a.Log.Split('\n').Count(l => l.Contains("занято"))}");
    }

    // Альфа на 25-м сходил впустую дважды; Гамма дорос до 25-го позже
    [Fact]
    public void SpentByOne_OtherReachesStageLater()
    {
        Teacher(1, East);
        Teacher(3, East);
        var (a, _, c) = Three();
        a.Silent = true;
        Until(() => Trips(a) == 2, 6000);
        Until(() => Trip is null, 2000);
        Round(1500);
        c.World.Level = 25;
        Round(600);
        Assert.True(c.Learned.Length == 2, $"ИТОГ2 {c.Note}");
    }

    // Один в группе остался в заданиях (второй выключен, ждать не ждут): идёт время
    [Fact]
    public void Alone_TimedFirst()
    {
        Teacher(1, East);
        var a = Add("Альфа", 1);
        _groups.SetGroups([new GroupInfo { Id = 1, Server = "s", Members = ["Альфа", "Бета"], WaitMinutes = 0 }]);
        a.World.Quests = [Kill(3) with { TimeLimit = 600, TakenAt = a.World.Time }];
        Round(60);
        Assert.True(a.Learned.Length == 0, $"ИТОГ3 выучил {a.Learned.Length}, походов {Trips(a)}");
    }

    // Все грузят карту разом
    [Fact]
    public void AllLoad_LimitKept()
    {
        Teacher(1, East);
        var (a, _, _) = Three();
        a.Driver.Teleport = false;
        Until(() => Trip?.City is not null);
        var since = Trip!.Since;
        foreach (var m in _members) m.Off = true;
        Round(13);
        foreach (var m in _members) m.Off = false;
        Round(60);
        Assert.True(Trip?.Since == since, $"ИТОГ4 {since:T} -> {Trip?.Since:T}");
    }

    // Застрявший навсегда: сколько походов до следующей ступени, за 5 часов
    [Fact]
    public void StuckForever_Bounded()
    {
        Teacher(1, East);
        Teacher(2, East);
        var (a, b, _) = Three();
        b.Driver.Teleport = false;
        Round(36000);
        Assert.True(Trips(a) <= 3 && Trip is null, $"ИТОГ5 {Trips(a)}");
    }

    // Очередь: после учёбы та же строка и тот же шаг
    [Fact]
    public void Queue_ContinuesAfter()
    {
        _queues = new QuestQueues();
        _queues.OfGroup("1").Add(1204, chain: false, row => [row.Id], n => $"задание {n}");
        Teacher(1, East);
        var (a, b, _) = (Add("Альфа", 1, quest: true), Add("Бета", 2, level: 23, quest: true), Add("Гамма", 3, level: 23, quest: true));
        Until(() => a.Learned.Length == 2);
        Until(() => Trip is null);
        Until(() => _team.Current("1") is { Step.Root: 1204 });
        Round(200);
        Assert.Single(_queues.OfGroup("1").State.Rows);
        Assert.Equal(1, Trips(a));
        Assert.Empty(_alerts);
    }

    // Игрок держит открытым чужое окно у того, кому учиться
    [Fact]
    public void WindowOpen_LimitWorks()
    {
        Teacher(1, East);
        var (a, _, _) = Three();
        a.Driver.Teleport = false;
        Until(() => a.Log.Contains("иду к Учитель"));
        a.World.NpcDialogOpen = true;
        a.Applied = a.Actions.Calls.Count;
        for (var i = 0; i < 2600; i++) { a.World.NpcDialogOpen = true; Round(); }
        Assert.True(Trip is null, $"ИТОГ7 {Trip?.Text}");
    }

    // Обычный поход, дорога долгая: пока задания ведут «к учителям», развитие свой поход начать не может
    [Fact]
    public void QuestDriveBlocksErrand()
    {
        Teacher(1, East);
        Teacher(2, East + 200);
        var (a, b, _) = Three();
        foreach (var m in _members) m.Driver.Teleport = false;
        Until(() => Trip?.City is not null);
        Round(60);
        Assert.True(!(a.Log + b.Log).Contains("занято"), "ИТОГ8\n" + a.Log + "\n---\n" + b.Log);
    }

    // Альфа провожает двоих и говорит с мастером телепортации; те доучились, и следующий город — уже его: окно мастера не держит
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CityChangesWhileTalkingToMaster(bool master)
    {
        Teacher(1, West);
        Teacher(2, 3000);
        Teacher(3, 3000);
        if (master)
            _masters.Add(new TeleportMaster(4000, "Мастер", new Position(10, 0, 0), [new TeleportPoint(1, 7, "Город", new Position(2900, 0, 0), 200)]));
        var (a, b, c) = Three(levelC: 25);
        a.World.Npcs.Add(Npc(4000, 10));
        Until(() => b.Learned.Length == 2 && c.Learned.Length == 2);
        Assert.Equal(master, a.World.NpcDialogOpen == true);
        Until(() => a.Learned.Length == 2);
    }

    // Группу остановили посреди учёбы — окно и страница «учёба» больше не пишут
    [Fact]
    public void StoppedGroup_NotShownLearning()
    {
        Teacher(1, East);
        var (a, _, _) = Three();
        a.Driver.Teleport = false;
        Until(() => Trip?.City is not null);
        Assert.Contains("учёба", Window);
        foreach (var m in _members)
        {
            m.Brain.Reset();
            m.Off = true;
        }
        Round(20);
        Assert.DoesNotContain("учёба", Window);
        Assert.NotEqual("learn", (string?)Notes.Core.Control.TeamJson.Build(View, _team, a.World.Time)["state"]);
    }

    // Альфа поздоровался с мастером, а поход к нему бросили раньше, чем открылось окно
    private Member CancelledRide()
    {
        Teacher(1, West);
        Teacher(2, 3000);
        Teacher(3, 3000);
        _masters.Add(new TeleportMaster(4000, "Мастер", new Position(10, 0, 0), [new TeleportPoint(1, 7, "Город", new Position(2900, 0, 0), 200)]));
        var (a, _, _) = Three(levelC: 25);
        a.World.Npcs.Add(Npc(4000, 10));
        a.Late = () => false;
        Until(() => a.Log.Contains("поход больше не нужен"));
        Assert.Contains("npc-hello", a.Actions.Calls);
        return a;
    }

    private static int Closed(Member m) => m.Actions.Calls.Count(c => c == "npc-back");

    // Окно мастера открылось после отмены (мастер отвечал и через 17 с) — оно наше: закрываем и идём учиться
    [Theory]
    [InlineData(0)]
    [InlineData(15)]
    public void WindowOpensAfterCancel_Closed(int seconds)
    {
        var a = CancelledRide();
        // Окно позже — Альфа тем временем уже в пути к учителю, пешком
        a.Driver.Teleport = seconds == 0;
        var open = a.World.Time.AddSeconds(seconds);
        a.Late = () => a.World.Time >= open;
        Until(() => a.Late is null);
        Until(() => a.World.NpcDialogOpen == false, 10);
        if (seconds == 0)
            Until(() => a.Learned.Length == 2);
    }

    // Окно у того же мастера открыл игрок (мастер у него в цели): сколько бы ни прошло после отмены, не закрываем — ни сами, ни по «Стоп»; закрыл игрок — учимся
    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    [InlineData(10)]
    [InlineData(25)]
    [InlineData(60)]
    public void PlayerWindowAfterCancel_Kept(int seconds)
    {
        var a = CancelledRide();
        // До учителя пока не дойти: иначе Альфа доучился бы раньше
        a.Driver.Teleport = false;
        a.World.TargetWid = 4000;
        var open = a.World.Time.AddSeconds(seconds);
        a.Late = () => a.World.Time >= open;
        Until(() => a.Late is null);
        var closed = Closed(a);
        Round(240);
        Assert.True(a.World.NpcDialogOpen);
        Assert.Equal(closed, Closed(a));

        a.Brain.Reset();
        Assert.Equal(closed, Closed(a));

        (a.World.NpcDialogOpen, a.Driver.Teleport) = (false, true);
        Until(() => a.Learned.Length == 2);
    }

    // Окно игрок открыл до всякого разговора бота
    [Fact]
    public void PlayerWindow_NeverClosed()
    {
        Teacher(1, East);
        var (a, _, _) = Three();
        a.World.NpcDialogOpen = true;
        Round(400);
        Assert.True(a.World.NpcDialogOpen);
        Assert.Equal(0, Closed(a));
    }
}
