using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.Brain;
using Notes.Core.Brain.Group;
using Notes.Core.Brain.Quests;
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
/// Бот заданий в группе: кладёт свои факты на табло, в заданиях двое и больше — делает общий шаг с табло: «нужен» — сам, остальные идут к
/// месту и ждут; «убить» — сбор у места, потом каждый своего моба (не того, кого бьёт свой) не дальше предела от места, помощник бьёт
/// мобов шага (у «зачёт лично» — нет), моба, который бьёт участника, — вместе. Один в заданиях — как одиночка.
/// </summary>
public partial class QuestBehaviorTeamTests
{
    private const uint Elder = 2206, Moth = 1000, MothA = 0x80200001, MothB = 0x80200002;
    private static readonly Position Spot = new(50, 0, 0);

    private readonly TeamBoard _team = new();
    private readonly GroupBoard _groups = new();
    private readonly List<Member> _members = [];
    private bool _personal;
    private List<TeleportMaster>? _masters;
    // Карты и двери справочника мест; null — не знаем (всё в мире)
    private GameMaps? _maps;
    // Цепочки заданий клиента; null — не читали
    private QuestChains? _chains;
    // Свои цепочки участника (у других таблица ещё грузится)
    private readonly Dictionary<string, Func<QuestChains?>> _chainsOf = [];
    // Карточки заданий вместо обычных; null — обычные
    private Func<int, QuestCard?>? _cardOf;
    // Водители персонажей (по нику) и ходят ли сами: true — перса двигает тест, false — сразу у цели
    private readonly Dictionary<string, FakeDriver> _drivers = [];
    private bool _walk;
    // Какая ступень культивации нужна «Мотылькам» (карточка); null — не нужна
    private int? _cultivation;
    // Ресурсы, дающие предметы заданий; null — не читали
    private MineSources? _mines;
    // Где в справочнике растёт куст (tid 3605); null — не знаем
    private Position? _bushPlace;
    // Ещё места справочника (tid → точки)
    private readonly Dictionary<int, List<Position>> _morePlaces = [];
    private Land _land = FakeLand.Flat();

    private sealed class ListSink(List<LogEntry> entries) : ILogSink
    {
        public void Write(LogEntry entry) => entries.Add(entry);
    }

    private sealed record Member(FakeWorld World, FakeActions Actions, IBotRunner Brain, List<LogEntry> Log)
    {
        public bool Selected(uint wid) => Actions.Calls.Contains($"select {wid:X}");
    }

    private static readonly string[] Roster = ["Альфа", "Бета", "Гамма"];
    // true — в группе все трое, даже кого нет (выпавший); false — только те, кто в заданиях (запущенные мозги и поддельные факты на табло):
    // незапущенного участника группа ждёт, как вылетевшего
    private bool _wholeGroup;
    private int _waitMinutes = 10;
    private TeamScope _scope = TeamScope.Any;
    private bool _autoGather;
    private QuestCategory? _category = new(103, "Основные");
    // Очередь группы (true — у ботов есть очереди, в группе действует очередь группы) и что ушло в Telegram
    private bool _queued;
    private readonly QuestQueues _queues = new(), _own = new();
    private readonly List<string> _alerts = [];
    // Чьи боты не ходят (вылетел, перезаходит)
    private readonly HashSet<string> _paused = [];

    public QuestBehaviorTeamTests() => Group(Roster);

    private void Group(IEnumerable<string> nicks)
        => _groups.SetGroups([new GroupInfo { Id = 1, Server = "comeback146", Members = nicks.ToList(), WaitMinutes = _waitMinutes, Scope = _scope, AutoGather = _autoGather }]);

    // Задание перед «Мотыльками» по цепочке
    private static QuestInfo Prologue() => new(1203, "Пролог", 0, QuestGoals.Kill, Elder, [new QuestTarget(Moth, 1, 0)], []) { GiverNpc = Elder };

    private static QuestInfo KillMoths(int done = 3) => new(1204, "Мотыльки", 0, QuestGoals.Kill, Elder, [new QuestTarget(Moth, 10, done)], []);

    private static NpcInfo Mob(uint wid, Position at, uint target = 0)
        => new(wid, wid, NpcKind.Mob, target != 0 ? NpcState.Attacking : NpcState.Standing, target, at, "Мотылёк", 0) { Tid = (int)Moth };

    private Member Add(string nick, uint wid, Position at, bool quest = true, Action<BotSettings>? setup = null,
        Func<WorldState, IReadOnlyList<Vendor>>? vendors = null)
    {
        var world = new FakeWorld { Name = nick, Wid = wid, Position = at, Quests = quest ? [KillMoths()] : [], AvailableQuests = [] };
        // Банки — у торговца (покупка из сумки не проверена)
        var actions = new FakeActions { Capabilities = Capabilities.All.Without(Capability.RemoteBuy, "тест") };
        var settings = new BotSettings();
        settings.Pet.Enabled = false;
        settings.Potions.MpPercent = 0;
        setup?.Invoke(settings);
        world.AddSkill(settings.Combat.AttackSkillId);
        world.Npcs.Add(new NpcInfo(0x80103F91, 0x80103F91, NpcKind.Npc, NpcState.Standing, 0, new Position(-30, 0, 0), "Старейшина", 0) { Tid = (int)Elder });
        var log = new List<LogEntry>();
        var points = new Dictionary<int, List<Position>> { [(int)Moth] = [Spot] };
        // Автосбор берёт задание, только если знает, где его NPC
        if (_queued)
            points[(int)Elder] = [new Position(-30, 0, 0)];
        if (_bushPlace is { } bush)
            points[3605] = [bush];
        foreach (var more in _morePlaces)
            points[more.Key] = more.Value;
        var guide = new QuestGuide(_maps is null ? new GuidePoints(points) : GuidePoints.OfMaps(new() { ["world"] = points }, _maps))
        {
            Card = id => _cardOf is not null ? _cardOf(id) : id == 1204 ? new QuestCard(KillMoths() with { GiverNpc = _queued ? Elder : 0 }) { Teamwork = _personal ? false : true, NeedPeriod = _cultivation, Category = _category }
                : id == Prologue().Id ? new QuestCard(Prologue()) : null,
            Chains = _chainsOf.TryGetValue(nick, out var own) ? own : _chains is null ? null : () => _chains,
            Queue = _queued ? _own.Of : null,
            GroupQueue = _queued ? _queues.OfGroup : null,
            Mines = _mines is null ? null : () => _mines,
        };
        var driver = _drivers[nick] = new FakeDriver(actions, world) { Teleport = !_walk };
        var member = new Member(world, actions,
            BotModes.Create(BotMode.LevelUp,
                new ActionRunner(new GameControl(actions, driver: driver), NullLogger.Instance), new ClassSkills(),
                settings, new Logger { MinLevel = LogLevel.Debug }.AddSink(new ListSink(log)).For("мозг"), random: new Random(1),
                quests: guide, groups: _groups, team: _team, land: _land, masters: _masters is null ? null : _ => _masters, vendors: vendors,
                alert: _alerts.Add), log);
        _members.Add(member);
        return member;
    }

    // Ход всех по очереди: время у всех одно. Выбрали цель — игра её ставит
    private void Round(double seconds = 0.25)
    {
        if (!_wholeGroup && _members.Count > 0)
        {
            var time = _members[0].World.Time + TimeSpan.FromSeconds(seconds);
            var running = _members.Select(m => m.World.Name).Concat(_team.Of(Roster, time).Select(f => f.Nick)).ToList();
            Group(Roster.Where(n => running.Contains(n)));
        }
        foreach (var m in _members)
        {
            m.World.Wait(seconds);
            if (_paused.Contains(m.World.Name))
                continue;
            m.Brain.Tick(m.World.Snapshot());
            if (m.Actions.Calls.LastOrDefault(c => c.StartsWith("select ")) is { } select)
                m.World.TargetWid = Convert.ToUInt32(select.Substring("select ".Length), 16);
        }
    }

    [Fact]
    public void Alone_InQuests_WalksLikeSolo()
    {
        var alpha = Add("Альфа", 0x100, new Position(0, 0, 0));
        alpha.World.Npcs.Add(Mob(MothA, new Position(10, 0, 0)));
        Round();
        Round();

        Assert.Equal([(QuestStepKind.Do, 1204)], _team.Of(["Альфа"], alpha.World.Time).Single().Steps.Select(s => (s.Kind, s.Quest)));
        Assert.True(alpha.Selected(MothA));
        Assert.DoesNotContain(alpha.Log, e => e.Message.StartsWith("Группа 1: шаг"));
        Assert.Null(_team.Current("1"));
    }

    // Вывели из группы или распустили её при работающих ботах: на свою старую очередь бот сам не переходит — встаёт, строки целы;
    // новый «Старт» — уже своя
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Left_group_stops_instead_of_own_queue(bool disbanded)
    {
        _queued = _wholeGroup = true;
        Group(["Альфа", "Бета"]);
        _queues.OfGroup("1").Add(1204, false, r => [r.Id], i => $"{i}");
        var own = _own.Of("Альфа");
        own.Add(1203, false, r => [r.Id], i => $"{i}");
        _cardOf = id => id == 1203 ? new QuestCard(Prologue()) : id == 1204 ? new QuestCard(KillMoths()) : null;
        var alpha = Add("Альфа", 0x100, Spot);
        var beta = Add("Бета", 0x200, Spot);
        string? stopped = null, betaStopped = null;
        alpha.Brain.StopRequested += reason => stopped ??= reason;
        beta.Brain.StopRequested += reason => betaStopped ??= reason;
        Round();
        Round();
        Assert.Null(stopped);

        if (disbanded)
            _groups.SetGroups([]);
        else
            Group(["Бета", "Гамма"]);
        alpha.Actions.Calls.Clear();
        Round();
        Round();

        Assert.StartsWith("Альфа больше не в группе 1", stopped);
        Assert.Contains("«Старт»", stopped);
        Assert.Equal(disbanded, betaStopped?.StartsWith("Бета больше не в группе 1") == true);
        Assert.DoesNotContain(alpha.Actions.Calls, c => c.StartsWith("drive") || c.StartsWith("npc-hello"));
        Assert.Equal([1203], own.State.Rows.Select(r => r.Id));

        _members.Clear();
        var again = Add("Альфа", 0x100, Spot, quest: false);
        stopped = null;
        again.Brain.StopRequested += reason => stopped ??= reason;
        Round();
        Round();
        Assert.Null(stopped);
        Assert.Contains(again.Actions.Calls, c => c.StartsWith("drive") || c.StartsWith("npc-hello"));
    }

    // Группа с разными уровнями: сильный моб — от младшего из тех, кому ресурс нужен; кому не нужен (помогает) — не в счёт
    [Theory]
    [InlineData(10, true, false)]
    [InlineData(11, true, true)]
    [InlineData(10, false, true)]
    public void GatherStep_StrongMobByLowestLevelOfNeeders(int betaLevel, bool betaNeeds, bool dug)
    {
        const uint herb = 3098, bush = 3605;
        var herbs = new QuestInfo(500, "Травы", 0, QuestGoals.Collect, Elder, [], [new QuestTarget(herb, 5, null)]);
        _cardOf = id => id == 500 ? new QuestCard(herbs) : null;
        _mines = new MineSources(new Dictionary<uint, List<uint>> { [herb] = [bush] }, new Dictionary<int, List<uint>>());
        var alpha = Add("Альфа", 0x100, Spot);
        var beta = Add("Бета", 0x200, new Position(52, 0, 0));
        (alpha.World.Level, beta.World.Level) = (30, betaLevel);
        foreach (var m in _members)
        {
            m.World.Quests = m == beta && !betaNeeds ? [] : [herbs];
            m.World.QuestItems = [];
        }
        alpha.World.Ground.Add(new GroundItem(1, 0xC0100001, bush, GroundItemKind.Resource, new Position(51, 0, 0), "Куст трав"));
        alpha.World.Npcs.Add(Mob(MothB, new Position(56, 0, 0)) with { Level = 16, Aggressive = true, AggroRadius = 8 });

        for (var i = 0; i < 8; i++)
            Round();

        Assert.Equal(TeamPhase.Work, _team.Current("1")!.Phase);
        Assert.Equal(dug, alpha.Actions.Calls.Contains("gather C0100001"));
    }

    // Группа с очередью собирает «Травы»; у куста Беты — сильный моб, других мест нет. Кусты Альфы — alphaDigs
    private (Member Alpha, Member Beta) HerbTeam(bool alphaDigs)
    {
        const uint herb = 3098, bush = 3605;
        var herbs = new QuestInfo(500, "Травы", 0, QuestGoals.Collect, Elder, [], [new QuestTarget(herb, 50, null)]);
        _cardOf = id => id == 500 ? new QuestCard(herbs) : null;
        _mines = new MineSources(new Dictionary<uint, List<uint>> { [herb] = [bush] }, new Dictionary<int, List<uint>>());
        GroupQueue(500);
        var (alpha, beta) = (Add("Альфа", 0x100, Spot), Add("Бета", 0x200, new Position(52, 0, 0)));
        foreach (var m in _members)
        {
            m.World.Quests = [herbs];
            m.World.QuestItems = [];
        }
        alpha.World.Gather = new GatherProgress(false, 0, 0);
        if (alphaDigs)
            Grow(alpha, 0);
        beta.World.Ground.Add(new GroundItem(9, 0xC0100F00, bush, GroundItemKind.Resource, new Position(80, 0, 0), "Куст трав"));
        beta.World.Npcs.Add(Mob(MothB, new Position(82, 0, 0)) with { Level = 40, Aggressive = true, AggroRadius = 8 });
        return (alpha, beta);
    }

    private static void Grow(Member m, int i)
    {
        m.World.Ground.Clear();
        m.World.Ground.Add(new GroundItem(1, 0xC0100001 + (uint)i, 3605, GroundItemKind.Resource, m.World.Position, "Куст трав"));
    }

    // Альфа выкапывает куст каждые 10 с
    private void Dig(Member alpha, int seconds)
    {
        for (var i = 1; i <= seconds; i++)
        {
            alpha.World.Gather = new GatherProgress(i % 10 > 2, 1000, 8000);
            if (i % 10 == 0)
            {
                alpha.World.QuestItems = [new InventoryItem(0, 3098, 0, i / 10, null, null)];
                Grow(alpha, i / 10);
            }
            Round(1);
        }
    }

    [Fact]
    public void Queue_Gather_OneSeesOnlyGuarded_OthersKeepDigging()
    {
        var (alpha, beta) = HerbTeam(alphaDigs: true);
        Dig(alpha, 300);

        Assert.True(alpha.Actions.Calls.Count(c => c.StartsWith("gather")) >= 28);
        Assert.DoesNotContain(_members.SelectMany(m => m.Log), e => e.Message.Contains("откладываю"));
        Assert.Contains("у ресурсов сильные мобы, копают другие", beta.Brain.Status);

        // Своё Альфа набрал — копать больше некому: Бета откладывает
        alpha.World.QuestItems = [new InventoryItem(0, 3098, 0, 50, null, null)];
        alpha.World.Ground.Clear();
        for (var i = 0; i < 10; i++)
            Round(1);
        Assert.Contains(beta.Log, e => e.Message == "Задание «Травы»: у ресурсов сильные мобы — откладываю на 5 мин");
    }

    [Fact]
    public void Queue_Gather_AllSeeOnlyGuarded_DeferredTogether_ResumedWhenMobLeaves()
    {
        var (alpha, beta) = HerbTeam(alphaDigs: false);
        alpha.World.Ground.AddRange(beta.World.Ground);
        alpha.World.Npcs.Add(beta.World.Npcs.Last());
        for (var i = 0; i < 80; i++)
            Round(1);

        Assert.Contains(_members.SelectMany(m => m.Log), e => e.Message == "Задание «Травы»: у ресурсов сильные мобы — откладываю на 5 мин");
        Assert.Null(_team.Current("1"));
        Assert.Contains("у ресурсов сильные мобы", _team.Blocked("1").Single().Why);

        // Свободный куст видит один — снимают отсрочку все
        alpha.World.Npcs.RemoveAll(n => n.Wid == MothB);
        for (var i = 0; i < 40; i++)
            Round(1);
        Assert.Contains(alpha.Actions.Calls, c => c.EndsWith("— Куст трав") || c.StartsWith("gather"));
        Assert.NotNull(_team.Current("1"));
    }

    // Один куст на двоих, у него сильный моб; куст — ресурс самого задания. Альфа своё собрал
    private (Member Alpha, Member Beta) OneBush(bool alphaDone)
    {
        _bushPlace = new Position(80, 0, 0);
        var (alpha, beta) = HerbTeam(alphaDigs: false);
        _mines = new MineSources(new Dictionary<uint, List<uint>>(), new Dictionary<int, List<uint>> { [500] = [3605] });
        alpha.World.Ground.AddRange(beta.World.Ground);
        alpha.World.Npcs.Add(beta.World.Npcs.Last());
        if (alphaDone)
            alpha.World.QuestItems = [new InventoryItem(0, 3098, 0, 50, null, null)];
        return (alpha, beta);
    }

    // Моб ушёл в любой миг ожидания: куст достаётся тому, кому он нужен, а не тому, кто своё собрал
    [Theory]
    [MemberData(nameof(LeaveMoments))]
    public void Queue_Gather_DoneMemberLeavesBushToNeeder(int moment)
    {
        var (alpha, beta) = OneBush(alphaDone: true);
        for (var i = 0; i < moment; i++)
            Round(1);
        foreach (var m in _members)
            m.World.Npcs.RemoveAll(n => n.Wid == MothB);
        for (var i = 0; i < 60; i++)
            Round(1);

        Assert.Contains("gather C0100F00", beta.Actions.Calls);
        Assert.DoesNotContain("gather C0100F00", alpha.Actions.Calls);
        Assert.Equal(0u, _team.Of(Roster, alpha.World.Time).Single(f => f.Nick == "Альфа").Digging);
    }

    public static TheoryData<int> LeaveMoments() => new(Enumerable.Range(0, 12).Select(i => 60 + i * 7));

    // Моб стоит у единственного места полчаса: шаг начинается снова и снова, но в зону не входит никто, и сбор у её края не ждёт GatherWait
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Queue_Gather_MobStays_NobodyEntersZone(bool alphaDone)
    {
        var (alpha, beta) = OneBush(alphaDone);
        var mob = beta.World.Npcs.Last();
        var (entered, gathering, longest) = (new List<string>(), 0, 0);
        for (var i = 0; i < 1800; i++)
        {
            Round(1);
            entered.AddRange(_members.Where(m => DangerZones.Inside(mob, m.World.Position, 5)).Select(m => $"{m.World.Name} {i}"));
            gathering = _team.Current("1")?.Phase == TeamPhase.Gather ? gathering + 1 : 0;
            longest = Math.Max(longest, gathering);
        }

        Assert.Empty(entered);
        Assert.InRange(longest, 0, 10);
        Assert.True(beta.Log.Count(e => e.Message.Contains("откладываю")) >= 4);
        Assert.DoesNotContain(_members.SelectMany(m => m.Actions.Calls), c => c.StartsWith("gather"));
        // Моб ушёл — группа копает
        foreach (var m in _members)
            m.World.Npcs.RemoveAll(n => n.Wid == MothB);
        for (var i = 0; i < 60; i++)
            Round(1);
        Assert.Contains("gather C0100F00", _members.SelectMany(m => m.Actions.Calls));
    }

    // Оба выбрали один куст в один миг — идёт старший по группе, второй уступает
    [Fact]
    public void Gather_SameBush_SeniorKeepsIt()
    {
        _walk = true;
        var (alpha, beta) = OneBush(alphaDone: false);
        foreach (var m in _members)
            m.World.Npcs.RemoveAll(n => n.Wid == MothB);
        for (var i = 0; i < 20; i++)
            Round(1);
        // Все у места: сбор кончился
        (alpha.World.Position, beta.World.Position) = (new Position(70, 0, 0), new Position(71, 0, 0));
        for (var i = 0; i < 20; i++)
            Round(1);

        var facts = _team.Of(Roster, alpha.World.Time);
        Assert.Equal(0xC0100F00, facts.Single(f => f.Nick == "Альфа").Digging);
        Assert.Equal(0u, facts.Single(f => f.Nick == "Бета").Digging);

        // Альфа своё набрал — куст за собой не держит
        alpha.World.QuestItems = [new InventoryItem(0, 3098, 0, 50, null, null)];
        for (var i = 0; i < 3; i++)
            Round(1);
        Assert.Equal(0xC0100F00, _team.Of(Roster, alpha.World.Time).Single(f => f.Nick == "Бета").Digging);
    }

    // Отойти некуда (зона шире поиска) — место ищем не каждый ход
    [Fact]
    public void Gather_NoWayOut_SearchedOncePerTwoSeconds()
    {
        var asked = 0;
        _land = new Land((_, _) => { asked++; return 0; }, [], null);
        var (alpha, beta) = OneBush(alphaDone: false);
        foreach (var m in _members)
            m.World.Npcs[m.World.Npcs.Count - 1] = m.World.Npcs.Last() with { AggroRadius = 200 };
        for (var i = 0; i < 40; i++)
            Round(1);
        // 10 с по 4 хода в секунду, двое: ходов с поиском (тысячи вопросов о земле; остальные — вода под ногами) — не больше 6 у каждого
        var searched = 0;
        for (var i = 0; i < 40; i++)
        {
            asked = 0;
            Round();
            searched += asked > 1000 ? 1 : 0;
        }

        Assert.InRange(searched, 1, 12);
    }

    [Fact]
    public void KillStep_GatherFirst_ThenEachOwnMob()
    {
        var alpha = Add("Альфа", 0x100, new Position(45, 0, 0));
        var beta = Add("Бета", 0x200, new Position(250, 0, 0));
        foreach (var m in _members)
            m.World.Npcs.AddRange([Mob(MothA, new Position(60, 0, 0)), Mob(MothB, new Position(64, 0, 0))]);
        // Бета уже на табло (её бот запущен раньше)
        _team.Publish(new QuestFacts("Бета", alpha.World.Time, 10, null, beta.World.Position, true,
            [new TeamStep(QuestStepKind.Do, 1204, "«Мотыльки»", 1204, Spot, false)], [1204], new Dictionary<int, uint>(), [], null));

        Round();
        var task = _team.Current("1")!;
        Assert.Equal(Spot, task.At);
        // Бета идёт к месту, Альфа у места ждёт и не бьёт
        Assert.Contains(beta.Actions.Calls, c => c.StartsWith($"drive {Spot}") && c.Contains("месту шага группы"));
        Assert.False(alpha.Selected(MothA) || alpha.Selected(MothB));
        Assert.Contains(alpha.Log, e => e.Message == "Группа 1: шаг — выполнить «Мотыльки» (общее), сбор; я — нужен");

        // Все у места — работа. Альфа уже смотрит на ближнего — Бета берёт другого
        alpha.World.TargetWid = MothA;
        Round();
        Assert.Equal(TeamPhase.Work, _team.Current("1")!.Phase);
        Round();
        Round();
        Assert.Contains(alpha.Log, e => e.Message.StartsWith($"Бой: Мотылёк 0x{MothA:X8}"));
        Assert.True(beta.Selected(MothB));
        Assert.False(beta.Selected(MothA));
    }

    [Fact]
    public void MobFarFromSpot_HuntedLikeSolo()
    {
        // Решение владельца: у места охоты предела нет — видит цель, идёт к ней
        Add("Альфа", 0x100, Spot);
        var beta = Add("Бета", 0x200, new Position(55, 0, 0));
        beta.World.Npcs.Add(Mob(MothB, new Position(100, 0, 0)));

        for (var i = 0; i < 4; i++)
            Round();

        Assert.Equal(TeamPhase.Work, _team.Current("1")!.Phase);
        Assert.True(beta.Selected(MothB));
    }

    [Fact]
    public void Helper_InWork_KeepsNearStepOwner()
    {
        var alpha = Add("Альфа", 0x100, Spot);
        var gamma = Add("Гамма", 0x300, new Position(52, 0, 0), quest: false);
        for (var i = 0; i < 3; i++)
            Round();
        Assert.Equal(TeamPhase.Work, _team.Current("1")!.Phase);

        // Альфа (его шаг) ушёл искать мотыльков — Гамма за ним, а не стоит у места
        alpha.World.Position = new Position(150, 0, 0);
        Round();
        Round();

        Assert.Contains(gamma.Actions.Calls, c => c.StartsWith("drive (150,0") && c.Contains("Альфа (выполнить «Мотыльки»)"));
    }

    // Телепорт решает автопуть, а не режим: помощник идёт к далёкому месту шага через мастера, как одиночка к своему
    [Fact]
    public void Helper_FarFromStepPlace_TeleportsLikeSolo()
    {
        _masters = [new TeleportMaster(4000, "Мастер", new Position(2010, 0, 0), [new TeleportPoint(2, 7, "У места", new Position(60, 0, 0), 200)])];
        Add("Альфа", 0x100, Spot);
        var gamma = Add("Гамма", 0x300, new Position(2000, 0, 0), quest: false);
        gamma.World.OpenWaypoints = [7];

        for (var i = 0; i < 3; i++)
            Round();

        // Первый поход — к мастеру, не к месту (дальше мастера в снимке нет — пешком, это уже не о выборе)
        Assert.Equal("drive (2010,0; 0,0; h 0,0) дальность 3 — Мастер", gamma.Actions.Calls.First(c => c.StartsWith("drive (")));
    }

    [Fact]
    public void Helper_HitsStepMobs_PersonalQuestNot()
    {
        Add("Альфа", 0x100, Spot);
        var gamma = Add("Гамма", 0x300, new Position(52, 0, 0), quest: false);
        gamma.World.Npcs.Add(Mob(MothA, new Position(60, 0, 0)));

        for (var i = 0; i < 3; i++)
            Round();

        Assert.Equal("помогает", _team.Current("1")!.RoleOf("Гамма")!.Text);
        Assert.True(gamma.Selected(MothA));
    }

    [Fact]
    public void Helper_PersonalQuest_OnlyWaits_ButHitsMobOnTeammate()
    {
        _personal = true;
        Add("Альфа", 0x100, Spot);
        var gamma = Add("Гамма", 0x300, new Position(52, 0, 0), quest: false);
        gamma.World.Npcs.Add(Mob(MothA, new Position(60, 0, 0)));

        for (var i = 0; i < 3; i++)
            Round();
        Assert.False(gamma.Selected(MothA));

        // Моб бьёт Альфу у места — Гамма бьёт его вместе
        gamma.World.Npcs.Add(Mob(MothB, new Position(56, 0, 0), target: 0x100));
        Round();
        Round();
        Assert.True(gamma.Selected(MothB));
    }

    [Fact]
    public void LaggingTeammate_FirstHisTake_OthersWaitAtNpc()
    {
        var alpha = Add("Альфа", 0x100, new Position(0, 0, 0));
        alpha.World.Npcs.Add(Mob(MothA, new Position(10, 0, 0)));
        var elder = new Position(-30, 0, 0);
        // Бета задание не взяла: её шаг — взять у Старейшины
        void Beta() => _team.Publish(new QuestFacts("Бета", alpha.World.Time, 10, null, new Position(200, 0, 0), true,
            [new TeamStep(QuestStepKind.Take, 1204, "«Мотыльки»", 1204, elder, false)], [], new Dictionary<int, uint>(), [], null));

        for (var i = 0; i < 3; i++)
        {
            Beta();
            Round();
        }

        Assert.Equal("взять «Мотыльки»", _team.Current("1")!.Step.What);
        Assert.Contains(alpha.Log, e => e.Message == "Группа 1: шаг — взять «Мотыльки» (нужно: Бета), работа; я — сделал");
        Assert.Contains(alpha.Actions.Calls, c => c.StartsWith($"drive {elder}"));
        Assert.False(alpha.Selected(MothA));
        Assert.DoesNotContain(alpha.Actions.Calls, c => c.StartsWith("npc-hello"));
    }

    // Решение владельца: задание не по уровню младшему группа не делает; кроме таких — ничего — стоп всей группы с причиной, а не «жду»
    [Fact]
    public void OnlyTooYoungLeft_GroupStops()
    {
        var alpha = Add("Альфа", 0x100, new Position(0, 0, 0), quest: false);
        // Бета взяла бы «Мотыльков», Гамме мал уровень (код 7)
        void Others()
        {
            _team.Publish(new QuestFacts("Бета", alpha.World.Time, 20, null, new Position(0, 0, 0), true,
                [new TeamStep(QuestStepKind.Take, 1204, "«Мотыльки»", 1204, new Position(-30, 0, 0), false)], [], new Dictionary<int, uint>(), [], null));
            _team.Publish(new QuestFacts("Гамма", alpha.World.Time, 5, null, new Position(0, 0, 0), true, [], [], new Dictionary<int, uint> { [1204] = 7 }, [], null));
        }

        for (var i = 0; i < 40; i++)
        {
            Others();
            Round(1);
        }

        Assert.Contains(alpha.Log, e => e.Message.Contains("«Мотыльки»: не по уровню для Гамма") && e.Message.Contains("бот остановлен"));
        Assert.Contains("младшим нужно подрасти", _team.Stopped("1"));
        Assert.DoesNotContain(alpha.Actions.Calls, c => c.StartsWith("npc-hello"));
    }

    // «Задания группы: только общие»: «Мотыльков» Гамма уже сдала — не общее, других нет: стоп всей группы через 30 с, а не «догоняем»
    [Fact]
    public void OnlyCommon_NothingCommon_GroupStops()
    {
        _scope = TeamScope.Common;
        Group(Roster);
        var alpha = Add("Альфа", 0x100, new Position(0, 0, 0), quest: false);
        void Others()
        {
            _team.Publish(new QuestFacts("Бета", alpha.World.Time, 20, null, new Position(0, 0, 0), true,
                [new TeamStep(QuestStepKind.Take, 1204, "«Мотыльки»", 1204, new Position(-30, 0, 0), false)], [], new Dictionary<int, uint>(), [], null));
            _team.Publish(new QuestFacts("Гамма", alpha.World.Time, 20, null, new Position(0, 0, 0), true, [], [], new Dictionary<int, uint> { [1204] = 6 }, [], null));
        }

        for (var i = 0; i < 40; i++)
        {
            Others();
            Round(1);
        }

        Assert.Contains(alpha.Log, e => e.Message.Contains("общих заданий нет: не общих 1") && e.Message.Contains("бот остановлен"));
        Assert.Single(alpha.Log, e => e.Message == "Группа 1: не общих заданий 1 — группа их не делает («Задания группы»: только общие)");
        Assert.Contains(alpha.Log, e => e.Message == "Группа 1: общего шага нет — не общие задания (1) группа не делает, в одиночку тоже");
        Assert.DoesNotContain(alpha.Actions.Calls, c => c.StartsWith("npc-hello"));
    }

    // Решение владельца 4: участника с остановленным ботом группа ждёт, как вылетевшего: новый шаг не начинает, «ждать вылетевшего» прошло —
    // дальше без него
    [Fact]
    public void StoppedTeammate_WaitedLikeLost_ThenGoOn()
    {
        (_wholeGroup, _waitMinutes) = (true, 1);
        Group(Roster);
        var alpha = Add("Альфа", 0x100, Spot);
        var beta = Add("Бета", 0x200, Spot);
        foreach (var m in _members)
            m.World.Npcs.AddRange([Mob(MothA, new Position(60, 0, 0)), Mob(MothB, new Position(64, 0, 0))]);

        // Гаммы в этом запуске не было — сперва «входит в задания» (шаг не начинаем), выпала — после паузы на старте (TeamBoard.StartGrace)
        for (var i = 0; i < 3; i++)
            Round(1);
        Assert.Null(_team.Current("1"));
        Assert.Contains(alpha.Log, e => e.Message == "Группа 1: жду, пока все войдут в задания: Гамма");
        Assert.DoesNotContain(alpha.Log, e => e.Message.Contains("жду выпавших"));
        for (var i = 0; i < 9; i++)
            Round(1);
        Assert.Null(_team.Current("1"));
        Assert.Contains(alpha.Log, e => e.Message.StartsWith("Группа 1: жду выпавших: Гамма (бот остановлен) — новый шаг не начинаю"));
        Assert.False(alpha.Selected(MothA) || alpha.Selected(MothB) || beta.Selected(MothA) || beta.Selected(MothB));

        for (var i = 0; i < 60; i++)
            Round(1);
        Assert.NotNull(_team.Current("1"));
        Assert.True(alpha.Selected(MothA) || alpha.Selected(MothB));
    }

    // Ушла за банками (своё дело): новый шаг без неё не начинают — ждут, как выпавшую; вернулась — дальше вместе
    [Fact]
    public void Errand_GroupWaitsLikeLost_ThenGoesOn()
    {
        (_wholeGroup, _waitMinutes) = (true, 1);
        Group(Roster);
        var alpha = Add("Альфа", 0x100, Spot);
        Add("Бета", 0x200, Spot);
        string? errand = PotionStockBehavior.Errand;
        void Gamma() => _team.Publish(new QuestFacts("Гамма", alpha.World.Time, 10, null, Spot, true,
            [new TeamStep(QuestStepKind.Do, 1204, "«Мотыльки»", 1204, Spot, false)], [1204], new Dictionary<int, uint>(), [], null) { Errand = errand });

        for (var i = 0; i < 12; i++)
        {
            Gamma();
            Round(1);
        }
        Assert.Null(_team.Current("1"));
        Assert.Contains(alpha.Log, e => e.Message.StartsWith("Группа 1: жду выпавших: Гамма (занят: иду за банками) — новый шаг не начинаю"));

        errand = null;
        Gamma();
        Round();
        Assert.Equal("выполнить «Мотыльки»", _team.Current("1")!.Step.What);
    }

    // Банок мало посреди шага: на табло «занят», но к торговцу — только когда шага нет (дела группы кончились)
    [Fact]
    public void PotionsLow_MidStep_GoesOnlyAfterStep()
    {
        var shop = new ShopGood(0, null, 0, 0, 1796, "Малое целебное зелье") { Potion = new PotionInfo(1, 25, 10, 0, 0) };
        var vendor = new Position(1000, 0, 0);
        var alpha = Add("Альфа", 0x100, Spot, setup: s => s.Potions.KeepHp = 20, vendors: _ => [new Vendor(2192, "Торговец", vendor, [shop])]);
        var beta = Add("Бета", 0x200, Spot);
        var gamma = Add("Гамма", 0x300, Spot);
        alpha.World.Bag.Add(new InventoryItem(0, 1796, 8, 20, new PotionInfo(1, 25, 10, 0, 0), null) { Name = "Малое целебное зелье" });
        Round();
        Round();
        Assert.NotNull(_team.Current("1"));

        alpha.World.Bag.Clear();
        for (var i = 0; i < 4; i++)
            Round();
        Assert.Contains(alpha.Log, e => e.Message.EndsWith("пойду к торговцу, когда группа закончит шаг"));
        Assert.DoesNotContain(alpha.Actions.Calls, c => c.StartsWith($"drive {vendor}"));
        Assert.Contains(_team.Lost("1"), l => l.Nick == "Альфа" && l.Why == PotionStockBehavior.Errand);

        // Шаг кончился (дел у группы нет) — пошёл
        foreach (var m in new[] { alpha, beta, gamma })
            m.World.Quests = [];
        for (var i = 0; i < 4; i++)
            Round();
        Assert.Contains(alpha.Actions.Calls, c => c.StartsWith($"drive {vendor}"));
    }

    // Ушла за банками посреди шага: начатый шаг двое доделывают (он не сбрасывается)
    [Fact]
    public void Errand_MidStep_StepGoesOn()
    {
        var alpha = Add("Альфа", 0x100, Spot);
        Add("Бета", 0x200, Spot);
        string? errand = null;
        void Gamma() => _team.Publish(new QuestFacts("Гамма", alpha.World.Time, 10, null, Spot, true,
            [new TeamStep(QuestStepKind.Do, 1204, "«Мотыльки»", 1204, Spot, false)], [1204], new Dictionary<int, uint>(), [], null) { Errand = errand });
        for (var i = 0; i < 3; i++)
        {
            Gamma();
            Round();
        }
        var step = _team.Current("1")!;

        errand = PotionStockBehavior.Errand;
        for (var i = 0; i < 3; i++)
        {
            Gamma();
            Round();
        }
        Assert.Equal((step.Step.What, step.Since), (_team.Current("1")!.Step.What, _team.Current("1")!.Since));
        Assert.Equal(("Гамма", PotionStockBehavior.Errand), _team.Lost("1").Select(l => (l.Nick, l.Why)).Single());
    }

    // Выпала (вылет, перезаход): нового шага нет — двое идут к последнему NPC группы (не дальше 300 м) и ждут
    [Fact]
    public void Lost_OthersGoToLastNpcAndWait()
    {
        (_wholeGroup, _waitMinutes) = (true, 1);
        Group(Roster);
        var alpha = Add("Альфа", 0x100, Spot);
        Add("Бета", 0x200, Spot);
        var elder = new Position(-30, 0, 0);
        // Гамма задание не взяла: шаг группы — взять у Старейшины
        void Gamma() => _team.Publish(new QuestFacts("Гамма", alpha.World.Time, 10, null, elder, true,
            [new TeamStep(QuestStepKind.Take, 1204, "«Мотыльки»", 1204, elder, false)], [], new Dictionary<int, uint>(), [], null));
        for (var i = 0; i < 3; i++)
        {
            Gamma();
            Round();
        }
        Assert.Equal("взять «Мотыльки»", _team.Current("1")!.Step.What);

        // Гамма пропала: нового шага нет
        for (var i = 0; i < 8; i++)
            Round(1);
        Assert.Null(_team.Current("1"));
        Assert.Contains(alpha.Log, e => e.Message.StartsWith("Группа 1: жду выпавших: Гамма (бот остановлен)"));

        // Альфа отошёл (бой, толчок) — возвращается к NPC и ждёт там
        alpha.World.Position = Spot;
        Round();
        Round();
        Assert.Equal(elder, alpha.World.Position);
        Assert.Contains(alpha.Actions.Calls, c => c.Contains("последнему NPC группы"));
    }

    // Решение владельца 3: погиб в группе — встаёт в ближнем городе (бот не останавливается), группа ждёт его, как вылетевшего
    [Fact]
    public void Dead_RevivesInTown_GroupWaits_ThenCatchesUp()
    {
        Add("Альфа", 0x100, Spot);
        var beta = Add("Бета", 0x200, Spot);
        var gamma = Add("Гамма", 0x300, Spot);
        Round();
        Round();

        // Погибла посреди «убить»: начатый шаг двое доделывают без неё, она — выпавшая «погиб»
        gamma.World.Hp = 0;
        for (var i = 0; i < 16; i++)
            Round();
        Assert.Contains("revive-town", gamma.Actions.Calls);
        Assert.Equal(("Гамма", "погиб"), _team.Lost("1").Select(l => (l.Nick, l.Why)).Single());
        Assert.Equal(QuestStepKind.Do, _team.Current("1")!.Step.Kind);
        Assert.Contains(beta.Log, e => e.Message == "Группа 1: шаг — выполнить «Мотыльки» (общее), работа; я — нужен");

        // Встала в городе — дальше её ведут задания: снова участник
        gamma.World.Hp = gamma.World.MaxHp;
        gamma.World.Position = new Position(-500, 0, 0);
        for (var i = 0; i < 20; i++)
            Round();
        Assert.Contains(gamma.Log, e => e.Message == "Встал — дальше ведут задания: догоняю группу");
        Assert.DoesNotContain(gamma.Log, e => e.Message.Contains("бот остановлен"));
        Assert.Null(_team.Hold("1"));
        Assert.Empty(_team.Lost("1"));
    }

    // Убивают раз за разом (DeathLimit смертей за DeathWindow): стоит вся группа — и погибшая, пока лежит, а не встаёт и идёт туда же одна
    [Fact]
    public void RepeatedDeaths_WholeGroupStops()
    {
        var alpha = Add("Альфа", 0x100, Spot);
        var beta = Add("Бета", 0x200, Spot);
        var gamma = Add("Гамма", 0x300, Spot);
        Round();
        Round();

        for (var death = 1; death <= TeamBoard.DeathLimit; death++)
        {
            gamma.World.Hp = 0;
            for (var i = 0; i < 4; i++)
                Round();
            if (death == TeamBoard.DeathLimit)
                break;
            gamma.World.Hp = gamma.World.MaxHp;
            for (var i = 0; i < 4; i++)
                Round();
        }

        foreach (var m in new[] { alpha, beta, gamma })
            Assert.Contains(m.Log, e => e.Message.Contains("Гамма погиб 3 раза за 15 мин") && e.Message.Contains("бот остановлен"));
        Assert.Contains("Гамма погиб", _team.Stopped("1"));
    }

    // Что делает участник — на табло (для страницы группы): не пусто, хотя статус в начале хода сбрасывается
    [Fact]
    public void Facts_HaveWhatMemberDoes()
    {
        var alpha = Add("Альфа", 0x100, Spot);
        Add("Бета", 0x200, Spot);
        Add("Гамма", 0x300, Spot);
        for (var i = 0; i < 4; i++)
            Round();

        Assert.All(_team.Of(Roster, alpha.World.Time), f => Assert.False(string.IsNullOrEmpty(f.Doing)));

        // Бот вышел из заданий (сброс) — давнее «что делает» на табло не тянется
        alpha.Brain.Reset();
        Round();
        Assert.Null(_team.Of(["Альфа"], alpha.World.Time).Single().Doing);
    }

    [Fact]
    public void GroupWaitsForTeammate_NotTurnedInAlone()
    {
        var beta = Add("Бета", 0x200, new Position(0, 0, 0));
        beta.World.Quests = [KillMoths(done: 10)];
        // Альфа то же задание не добил: отложено на 5 минут
        var held = new QuestHold(1204, "«Мотыльки»", "на месте не засчитали", beta.World.Time.AddMinutes(5));
        void Alpha() => _team.Publish(new QuestFacts("Альфа", beta.World.Time, 10, null, new Position(0, 0, 0), true,
            [new TeamStep(QuestStepKind.Do, 1204, "«Мотыльки»", 1204, Spot, false) { Ready = false }], [1204], new Dictionary<int, uint>(), [held], null)
            { Wid = 0x100 });

        for (var i = 0; i < 6; i++)
        {
            Alpha();
            Round();
        }

        Assert.Null(_team.Current("1"));
        Assert.DoesNotContain(beta.Actions.Calls, c => c.StartsWith("npc-hello") || c.StartsWith("drive"));
        Assert.Contains(beta.Log, e => e.Message == "Группа 1: общего шага нет — задание ждёт, пока его смогут все; его в одиночку не делаю");
        Assert.DoesNotContain(beta.Log, e => e.Message.Contains("останавливаюсь"));

        // Альфа не в заданиях (факты протухли) — Бета одна и сдаёт сама
        for (var i = 0; i < 30; i++)
            Round();
        Assert.Contains(beta.Actions.Calls, c => c.StartsWith("drive") || c.StartsWith("npc-hello"));
    }

    // Ход шага в логе: выполнивший — кого ждём и у кого держится; отстающий — сколько осталось и кто ведёт; добили — «выполнено у всех»
    [Fact]
    public void KillProgress_Logged_ThenDoneByAll()
    {
        var alpha = Add("Альфа", 0x100, Spot);
        alpha.World.Quests = [KillMoths(done: 10)];
        var beta = Add("Бета", 0x200, Spot);
        foreach (var m in _members)
            m.World.Npcs.Add(Mob(MothA, new Position(200, 0, 0)));
        for (var i = 0; i < 4; i++)
            Round();

        Assert.Equal(TeamPhase.Work, _team.Current("1")!.Phase);
        Assert.Contains(alpha.Log, e => e.Message == "Группа 1: «Мотыльки» — я выполнил; ждём: Бета — Мотылёк 3/10. Помогаю рядом с ведущим: Бета");
        Assert.Contains(beta.Log, e => e.Message == "Группа 1: «Мотыльки» — мне осталось Мотылёк 3/10; ведущий — я, ищу место");
        Assert.Contains(beta.Log, e => e.Message == "Группа 1: шаг — выполнить «Мотыльки» (нужно: Бета), работа; я — нужен");

        // Счётчик растёт — строку не повторяем
        beta.World.Quests = [KillMoths(done: 5)];
        Round();
        Assert.Single(alpha.Log, e => e.Message.Contains("я выполнил"));

        beta.World.Quests = [KillMoths(done: 10)];
        Round();
        Round();
        Assert.Contains(alpha.Log, e => e.Message == "Группа 1: «Мотыльки» выполнено у всех — идём сдавать");
    }

    // План 66: место ищет только ведущий охоты (владелец шага); другой «нужный» без цели в виду — к нему, а не по своим местам
    [Fact]
    public void Needer_NotLead_NoMobInSight_GoesToLead()
    {
        var alpha = Add("Альфа", 0x100, Spot);
        var beta = Add("Бета", 0x200, new Position(52, 0, 0));
        for (var i = 0; i < 3; i++)
            Round();
        Assert.Equal(TeamPhase.Work, _team.Current("1")!.Phase);
        Assert.Equal("Альфа", _team.Current("1")!.Candidate.Owner);

        alpha.World.Position = new Position(150, 0, 0);
        beta.Actions.Calls.Clear();
        Round();
        Round();

        Assert.Contains(beta.Actions.Calls, c => c.StartsWith("drive (150,0") && c.Contains("Альфа (выполнить «Мотыльки»)"));
        Assert.DoesNotContain(beta.Actions.Calls, c => c.Contains("где водятся"));
    }

    // Ведущий охоты уже в подземелье, помощник в мире — к нему через вход (автопуть), а не к его координатам на карте мира
    [Fact]
    public void Lead_on_other_map_follower_goes_through_door()
    {
        _maps = Notes.Tests.GameFiles.GameMapsTests.Sample();
        var alpha = Add("Альфа", 0x100, Spot);
        var beta = Add("Бета", 0x200, new Position(52, 0, 0));
        foreach (var m in _members)
            m.World.Map = new MapInfo(1, "world", "Большой мир");
        for (var i = 0; i < 3; i++)
            Round();
        Assert.Equal(TeamPhase.Work, _team.Current("1")!.Phase);
        Assert.Equal("Альфа", _team.Current("1")!.Candidate.Owner);

        alpha.World.Map = new MapInfo(106, "a06", "Волчья нора");
        alpha.World.Position = new Position(-200, 330, 250);
        beta.Actions.Calls.Clear();
        Round();
        Round();

        Assert.Contains(beta.Actions.Calls, c => c.StartsWith("drive (-303,4; 708,2; h 310,9)") && c.Contains("входу в Волчья нора"));
        Assert.DoesNotContain(beta.Actions.Calls, c => c.StartsWith("drive (-200,0"));
    }

    // Моб цели дальше 60 м от ведущего — не беру; напал на меня — беру
    [Fact]
    public void MobFarFromLead_NotTaken_UnlessHitsMe()
    {
        Add("Альфа", 0x100, Spot);
        var beta = Add("Бета", 0x200, new Position(80, 0, 0));
        beta.World.Npcs.Add(Mob(MothB, new Position(125, 0, 0)));
        for (var i = 0; i < 4; i++)
            Round();
        Assert.Equal(TeamPhase.Work, _team.Current("1")!.Phase);
        Assert.False(beta.Selected(MothB));

        beta.World.Replace(beta.World.Npcs.Single(n => n.Wid == MothB), m => m with { State = NpcState.Attacking, TargetWid = 0x200 });
        Round();
        Round();
        Assert.True(beta.Selected(MothB));
    }

    // Отстающим не хватает разных мобов — помощник бьёт мобов любого, а не только ведущего
    [Fact]
    public void Helper_HitsMobsOfEveryLaggard()
    {
        const uint Wolf = 1001, WolfA = 0x80200011;
        QuestInfo Both(int moths, int wolves) => new(1204, "Мотыльки", 0, QuestGoals.Kill, Elder, [new QuestTarget(Moth, 10, moths), new QuestTarget(Wolf, 10, wolves)], []);
        var alpha = Add("Альфа", 0x100, Spot);
        alpha.World.Quests = [Both(3, 10)];
        var beta = Add("Бета", 0x200, Spot);
        beta.World.Quests = [Both(10, 2)];
        var gamma = Add("Гамма", 0x300, new Position(52, 0, 0), quest: false);
        gamma.World.Npcs.Add(new NpcInfo(WolfA, WolfA, NpcKind.Mob, NpcState.Standing, 0, new Position(60, 0, 0), "Волк", 0) { Tid = (int)Wolf });

        for (var i = 0; i < 4; i++)
            Round();

        Assert.Equal("Альфа", _team.Current("1")!.Candidate.Owner);
        Assert.True(gamma.Selected(WolfA));
    }

    // Ведущему искать дальше, а свой в бою — стоит, пока тот дерётся, но не дольше 30 с
    [Fact]
    public void Lead_WaitsWhileMateFights_Max30s()
    {
        var alpha = Add("Альфа", 0x100, Spot);
        void Beta(bool fighting) => _team.Publish(new QuestFacts("Бета", alpha.World.Time, 10, null, Spot, true, [], [], new Dictionary<int, uint>(), [], null)
            { Wid = 0x200, Fighting = fighting });
        for (var i = 0; i < 3; i++)
        {
            Beta(false);
            Round();
        }
        Assert.Equal(TeamPhase.Work, _team.Current("1")!.Phase);

        alpha.World.Position = new Position(120, 0, 0);
        alpha.Actions.Calls.Clear();
        Beta(true);
        Round();
        Assert.Contains("жду: Бета в бою", alpha.Brain.Status);
        Assert.DoesNotContain(alpha.Actions.Calls, c => c.StartsWith("drive"));

        for (var i = 0; i < 4; i++)
        {
            Beta(true);
            Round(10);
        }
        Assert.DoesNotContain("жду: Бета в бою", alpha.Brain.Status);
        Assert.Contains(alpha.Actions.Calls, c => c.StartsWith("drive"));
    }

    // Предмет с моба падает не каждый раз: 200 убийств впустую (больше 25 мин) — группа бьёт дальше, не откладывает, не встаёт и не пишет в
    // Telegram; Бета свой предмет уже подобрал и помогает. На 201-м выпал и Альфе — идут сдавать. С очередью и без
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ItemNotDropping200Kills_GroupKeepsKilling_ThenTurnsIn(bool queued)
    {
        const uint wand = 11531;
        var quest = new QuestInfo(1204, "Мотыльки", 0, QuestGoals.Kill, Elder, [new QuestTarget(Moth, 0, 0) { DropItem = wand, DropNeed = 1 }], []);
        _cardOf = id => id == quest.Id ? new QuestCard(quest) { Teamwork = true } : null;
        var queue = queued ? GroupQueue(quest.Id) : null;
        var alpha = Add("Альфа", 0x100, Spot, setup: s => s.Loot.Enabled = false);
        var beta = Add("Бета", 0x200, Spot, setup: s => s.Loot.Enabled = false);
        foreach (var m in _members)
            (m.World.Quests, m.World.QuestItems) = ([quest], []);
        for (var i = 0; i < 3; i++)
            Round();
        void Drop(Member m) => m.World.QuestItems = [new InventoryItem(0, (int)wand, 0, 1, null, null)];
        Drop(beta);

        var start = alpha.World.Time;
        for (uint k = 0; k <= 200; k++)
        {
            var mob = Mob(0x80200100 + k, new Position(55, 0, 0));
            foreach (var m in _members)
                m.World.Npcs.Add(mob);
            for (var i = 0; i < 4; i++)
                Round(2);
            foreach (var m in _members)
                Assert.True(m.Selected(mob.Wid), $"{m.World.Name}: убийство {k + 1}");
            foreach (var m in _members)
                m.World.Replace(mob, n => n with { State = NpcState.Dead });
            if (k == 200)
                Drop(alpha);
            Round();
            foreach (var m in _members)
                m.World.Npcs.RemoveAll(n => n.Wid == mob.Wid);
        }

        Assert.True(alpha.World.Time - start > TeamBoard.StallLimit + TeamBoard.DeferFor + TeamBoard.StallLimit);
        Assert.Null(_team.Stopped("1"));
        Assert.Empty(_alerts);
        Assert.DoesNotContain(_members.SelectMany(m => m.Log), e => e.Message.Contains("откладыва") || e.Message.Contains("застряло"));
        Assert.True(queue is null || queue.Stuck.Count == 0);

        for (var i = 0; i < 4; i++)
            Round();
        Assert.Equal(QuestStepKind.TurnIn, _team.Current("1")!.Step.Kind);
        for (var i = 0; i < 12; i++)
            Round();
        Assert.All(_members, m => Assert.Contains("return-task 1204", m.Actions.Calls));
    }

    // «Травы», мест два, кустов нет: ходят между ними
    private (Member Alpha, Member Beta) NoHerbs()
    {
        const uint herb = 3098, bush = 3605;
        var herbs = new QuestInfo(500, "Травы", 0, QuestGoals.Collect, Elder, [], [new QuestTarget(herb, 5, null)]);
        _cardOf = id => id == 500 ? new QuestCard(herbs) : null;
        _mines = new MineSources(new Dictionary<uint, List<uint>> { [herb] = [bush] }, new Dictionary<int, List<uint>>());
        _morePlaces[(int)bush] = [Spot, new Position(250, 0, 0)];
        var (alpha, beta) = (Add("Альфа", 0x100, Spot), Add("Бета", 0x200, Spot));
        foreach (var m in _members)
            (m.World.Quests, m.World.QuestItems) = ([herbs], []);
        return (alpha, beta);
    }

    // Копаем ресурс (он предмет даёт всегда), а счётчики стоят 10 мин — решает табло: задание откладывает вся группа на 5 мин (ни у кого его
    // нет в шаге); второй раз — стоп
    [Fact]
    public void NoDigging10Min_WholeGroupDefers_ThenGroupStops()
    {
        var (alpha, beta) = NoHerbs();
        for (var i = 0; i < 3; i++)
            Round();
        Assert.Equal(TeamPhase.Work, _team.Current("1")!.Phase);

        const string Deferred = "Группа 1: «Травы» — у группы счётчик не растёт 10 мин, группа откладывает его на 5 мин";
        for (var i = 0; i < 125 && !alpha.Log.Any(e => e.Message == Deferred); i++)
            Round(5);
        Round();
        foreach (var m in new[] { alpha, beta })
            Assert.Single(m.Log, e => e.Message == Deferred);
        Assert.Null(_team.Stopped("1"));
        var deferredAt = alpha.World.Time;

        // Пока отложено — шага с ним у группы нет, одиночкой его тоже не делают
        for (var i = 0; i < 50 && alpha.World.Time - deferredAt < TimeSpan.FromMinutes(4.5); i++)
        {
            Round(5);
            Assert.NotEqual(500, _team.Current("1")?.Step.Quest);
        }

        for (var i = 0; i < 200 && _team.Stopped("1") is null; i++)
            Round(5);
        Assert.Contains("«Травы»: счётчик снова не растёт 10 мин", _team.Stopped("1"));
        Assert.True(alpha.World.Time - deferredAt < TimeSpan.FromMinutes(17));
    }

    [Fact]
    public void PartyCredit_Logged()
    {
        var alpha = Add("Альфа", 0x100, Spot);
        // Моб — только для имени: дальше, чем видно
        alpha.World.Npcs.Add(Mob(MothA, new Position(200, 0, 0)));
        Add("Бета", 0x200, Spot);
        Round();
        Round();

        // Счётчик вырос, а Альфа никого не бил — зачёт за убийство другого
        alpha.World.Quests = [KillMoths(done: 4)];
        Round();

        Assert.Contains(alpha.Log, e => e.Message == "Группа 1: «Мотыльки» — Мотылёк 4/10: засчитано без моего удара (зачёт пати)");
    }

    // Очередь группы: строка игрока — общий шаг группы «очередь, строка 1»
    private QuestQueue GroupQueue(params int[] ids)
    {
        _queued = true;
        var queue = _queues.OfGroup("1");
        foreach (var id in ids)
            queue.Add(id, chain: false, row => [row.Id], n => $"задание {n}");
        return queue;
    }

    private static void Done(Member m, int id)
    {
        m.World.Quests = [];
        m.World.QuestsDone = [new QuestDone(id, false)];
    }

    // Список заданий у Альфы прочитан не весь (заданий сервера в нём ещё нет): строка на месте, в лог — один раз, остальные в работе, и Бета
    // со своим полным списком её не закрывает, хоть сама и сделала; дочитался — строка снова в работе
    [Fact]
    public void Queue_Group_QuestNotInList_RowStaysUntilListIsWhole()
    {
        const int late = 1203;
        var whole = new QuestChains([new QuestLink(1204, 0, [], 0, []), new QuestLink(late, 0, [], 0, [])]);
        var read = false;
        _cardOf = id => id == 1204 ? new QuestCard(KillMoths()) : id == late && read ? new QuestCard(Prologue()) : null;
        _chains = new QuestChains([new QuestLink(1204, 0, [], 0, [])]);
        _chainsOf["Бета"] = () => whole;
        var queue = GroupQueue(late, 1204);
        var alpha = Add("Альфа", 0x100, Spot);
        var beta = Add("Бета", 0x200, Spot);
        beta.World.QuestsDone = [new QuestDone(late, false)];
        for (var i = 0; i < 20; i++)
            Round();

        Assert.Equal([late, 1204], queue.State.Rows.Select(r => r.Id));
        Assert.Equal(1204, _team.Current("1")!.Step.Quest);
        Assert.Single(alpha.Log, e => e.Message.Contains($"задания {late} в игре нет"));

        (read, _chains) = (true, whole);
        alpha.World.Quests = [KillMoths(), Prologue()];
        for (var i = 0; i < 4; i++)
            Round();

        Assert.Equal([late, 1204], queue.State.Rows.Select(r => r.Id));
        Assert.Contains(_team.Of(["Альфа"], alpha.World.Time).Single().Steps, step => step.Quest == late);
    }

    // Строка закрывается, когда в ней никому больше нечего делать: сдал один — строка ждёт второго
    // «Рейс» (1310) — повторная покупка: строка всей цепочкой закрывается после самого задания, «Рейс» не берут, хотя игра его предлагает
    [Fact]
    public void Queue_Group_Repurchase_RowClosesWithoutIt()
    {
        var again = new QuestInfo(1310, "Рейс", 0, QuestGoals.Instant, 0, [], []) { GiverNpc = Elder };
        _chains = new QuestChains([new QuestLink(1204, 0, [], 0, []), new QuestLink(1310, 0, [1204], 0, []) { Repurchase = true }]);
        var queue = GroupQueue();
        queue.Add(1204, chain: true, QuestQueue.LinksOf(_chains, null, new HashSet<int>()), n => $"задание {n}");
        Add("Альфа", 0x100, Spot);
        Add("Бета", 0x200, Spot);
        foreach (var m in _members)
            m.World.QuestsDone = [];
        Round();
        Assert.Single(queue.State.Rows);

        foreach (var m in _members)
        {
            Done(m, 1204);
            m.World.AvailableQuests = [again];
        }
        for (var i = 0; i < 6; i++)
            Round();

        Assert.Empty(queue.State.Rows);
        Assert.Equal(1, queue.DoneCount);
        Assert.All(_members, m => Assert.DoesNotContain(m.Actions.Calls, c => c.Contains("1310")));
    }

    // «Рейс» отдельной строкой: каждый покупает один раз, чем бы ни было видно взятие (деньги или журнал); неясно — строка застряла у всех
    [Theory]
    [InlineData("деньги")]
    [InlineData("журнал")]
    [InlineData("неясно")]
    public void Queue_Group_PaidInstant_AskedOnceByEach(string sign)
    {
        var trip = new QuestInfo(1310, "Рейс", 0, QuestGoals.Instant, 0, [], []) { GiverNpc = Elder };
        _cardOf = id => id == 1310 ? new QuestCard(trip) { ByNpc = false, CanRedo = true, RecordsDone = false, WaitSeconds = 0, NeedMoney = 20000 } : null;
        var queue = GroupQueue();
        queue.Add(1310, chain: false, QuestQueue.LinksOf(null, null, new HashSet<int>()), n => $"задание {n}");
        Add("Альфа", 0x100, new Position(-28, 0, 0), quest: false);
        Add("Бета", 0x200, new Position(-28, 0, 0), quest: false);
        foreach (var m in _members)
            (m.World.Money, m.World.QuestsDone) = (100000, []);
        int Asked(Member m) => m.Actions.Calls.Count(c => c == "accept-task 1310");
        var seen = new Dictionary<Member, int>();
        for (var i = 0; i < 300; i++)
        {
            Round(0.5);
            foreach (var m in _members)
            {
                m.World.Quests = [];
                if (Asked(m) == (seen.TryGetValue(m, out var was) ? was : 0))
                    continue;
                seen[m] = Asked(m);
                if (sign == "деньги")
                    m.World.Money -= 20000;
                if (sign == "журнал")
                    m.World.Quests = [trip];
            }
        }

        if (sign == "неясно")
        {
            Assert.All(_members, m => Assert.InRange(Asked(m), 0, 1));
            Assert.Contains(_members, m => Asked(m) == 1);
            Assert.Null(queue.Stuck[1310].Until);
            Assert.Single(queue.State.Rows);
            return;
        }
        Assert.All(_members, m => Assert.Equal(1, Asked(m)));
        Assert.Empty(queue.State.Rows);
        Assert.Equal(1, queue.DoneCount);
    }

    // Цепочка другого класса: первое звено — не Беты, второе (без ограничения класса) даётся только после него — Бета помогает, а не держит
    // (кончается развилкой — выбирать ветку тоже не ему)
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Queue_Group_OtherClassChain_HelperDoesNotHoldRow(bool fork)
    {
        _chains = new QuestChains([new QuestLink(1204, 0, [], 0, [4]), new QuestLink(1310, 0, [1204], 0, []), .. fork ? [new QuestLink(1311, 0, [1204], 0, [])] : Array.Empty<QuestLink>()]);
        var queue = GroupQueue();
        queue.Add(1204, chain: true, QuestQueue.LinksOf(_chains, 4, new HashSet<int>()), n => $"задание {n}");
        var alpha = Add("Альфа", 0x100, Spot);
        var beta = Add("Бета", 0x200, Spot, quest: false);
        (alpha.World.Class, beta.World.Class) = (4, 3);
        (alpha.World.QuestsDone, beta.World.QuestsDone) = ([], []);
        for (var i = 0; i < 4; i++)
            Round();

        var facts = _team.Of(["Альфа", "Бета"], alpha.World.Time).ToDictionary(f => f.Nick);
        Assert.Equal([1204], facts["Альфа"].Rows);
        Assert.Empty(facts["Бета"].Rows);
        Assert.Empty(facts["Бета"].Links!);
        Assert.Empty(facts["Бета"].Choices);
        Assert.Equal(1204, _team.Current("1")!.Step.Quest);
    }

    // Участник перезашёл, цепочки его клиента ещё не прочитаны: само задание строки он сдал, но строку держит — без него не закроют
    [Fact]
    public void Queue_Group_ChainsNotRead_HoldsRow()
    {
        _chains = new QuestChains([new QuestLink(1204, 0, [], 0, []), new QuestLink(1310, 0, [1204], 0, [])]);
        var queue = GroupQueue();
        queue.Add(1204, chain: true, QuestQueue.LinksOf(_chains, null, new HashSet<int>()), n => $"задание {n}");
        var alpha = Add("Альфа", 0x100, Spot);
        _chains = null;
        Done(alpha, 1204);
        for (var i = 0; i < 3; i++)
            Round();

        Assert.Equal([1204], Assert.Single(_team.Of(["Альфа"], alpha.World.Time)).Rows);
    }

    // Повторяемое задание «только это» когда-то сдано; карточка в первые ходы не читается (таблица грузится)
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Queue_Group_Repeatable_CardLate_HoldsRow(bool late)
    {
        var ready = !late;
        _cardOf = id => ready && id == 1204 ? new QuestCard(KillMoths() with { GiverNpc = Elder }) { RecordsDone = true, CanRedo = true } : null;
        _chains = new QuestChains([new QuestLink(1204, 0, [], 0, [])]);
        var queue = GroupQueue();
        queue.Add(1204, chain: false, r => [r.Id], n => $"задание {n}");
        var full = _chains;
        var alpha = Add("Альфа", 0x100, Spot, quest: false);
        var beta = Add("Бета", 0x200, Spot);
        beta.World.QuestsDone = [];
        alpha.World.QuestsDone = [new QuestDone(1204, false)];
        if (late) _chains = null;
        for (var i = 0; i < 6; i++) Round();
        ready = true;
        _chains = full;
        for (var i = 0; i < 40; i++) Round();
        Assert.Contains(1204, _team.Of(["Альфа"], alpha.World.Time).Single().Rows);
    }

    // Цепочки читаются дольше 5 с: группа не должна встать
    [Fact]
    public void Queue_Group_LongLoad_NoStop()
    {
        _chains = new QuestChains([new QuestLink(1204, 0, [], 0, []), new QuestLink(1310, 0, [1204], 0, [])]);
        var queue = GroupQueue();
        queue.Add(1204, chain: true, QuestQueue.LinksOf(_chains, null, new HashSet<int>()), n => $"задание {n}");
        var alpha = Add("Альфа", 0x100, Spot);
        _chains = null;
        Done(alpha, 1204);
        for (var i = 0; i < 10; i++) Round(1);
        Assert.True(_team.Stopped("1") is null, _team.Stopped("1") + " | " + string.Join(" / ", _alerts));
    }

    // Не готов никогда: без вечного ожидания — стоп с этой причиной, а не с «делать нечего»
    [Fact]
    public void Queue_Group_NeverLoaded_StopsWithReason()
    {
        var alpha = Unread("Альфа");
        for (var i = 0; i < 130; i++)
            Round(1);

        Assert.Contains("список заданий игры не готов", _team.Stopped("1"));
        Assert.Single(_alerts);
    }

    // У одного список не готов — для остальных он выпавший с этой причиной: ждут «Ждать вылетевшего», потом стоп; готов — делают дальше
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Queue_Group_OneNotLoaded_IsWaitedLikeLost(bool loads)
    {
        _waitMinutes = 1;
        var alpha = Unread("Альфа");
        var full = _chainsWas;
        // У Беты своя готовая таблица
        _chainsOf["Бета"] = () => full;
        var beta = Add("Бета", 0x200, Spot);
        Done(beta, 1204);
        for (var i = 0; i < 30; i++)
            Round(1);

        Assert.Null(_team.Stopped("1"));
        Assert.Contains(beta.Log, e => e.Message.Contains("жду выпавших: Альфа (жду список заданий игры)"));
        Assert.Single(_queues.OfGroup("1").State.Rows);

        if (loads)
            _chains = full;
        for (var i = 0; i < 45 && _team.Stopped("1") is null; i++)
            Round(1);
        if (loads)
            Assert.DoesNotContain("список заданий", _team.Stopped("1") ?? "");
        else
            Assert.Contains("Альфа: жду список заданий игры", _team.Stopped("1"));
    }

    // Сдавший 1204 участник, таблица заданий его клиента ещё грузится; строка — цепочка 1204 → 1310
    private QuestChains? _chainsWas;
    private Member Unread(string nick)
    {
        _chains = _chainsWas = new QuestChains([new QuestLink(1204, 0, [], 0, []), new QuestLink(1310, 0, [1204], 0, [])]);
        GroupQueue().Add(1204, chain: true, QuestQueue.LinksOf(_chains, null, new HashSet<int>()), n => $"задание {n}");
        var member = Add(nick, 0x100, Spot);
        _chains = null;
        Done(member, 1204);
        return member;
    }

    [Fact]
    public void Queue_Group_RowClosesWhenNobodyHolds()
    {
        var queue = GroupQueue(1204);
        var alpha = Add("Альфа", 0x100, Spot);
        var beta = Add("Бета", 0x200, Spot);
        foreach (var m in _members)
            m.World.QuestsDone = [];
        for (var i = 0; i < 3; i++)
            Round();
        Assert.Contains(alpha.Log, e => e.Message == "Группа 1: шаг — выполнить «Мотыльки» (очередь, строка 1), работа; я — нужен");

        Done(alpha, 1204);
        for (var i = 0; i < 4; i++)
            Round();
        Assert.Single(queue.State.Rows);
        Assert.Equal(["Бета"], _team.Current("1")!.Candidate.Needers);

        Done(beta, 1204);
        for (var i = 0; i < 4; i++)
            Round();
        Assert.Empty(queue.State.Rows);
        Assert.Equal(1, queue.DoneCount);
    }

    // Очередь группы кончилась — стоп всей группы, в Telegram одно сообщение на группу
    [Fact]
    public void Queue_Group_End_WholeGroupStops_OneTelegram()
    {
        GroupQueue(1204);
        var alpha = Add("Альфа", 0x100, Spot);
        var beta = Add("Бета", 0x200, Spot);
        foreach (var m in _members)
            m.World.QuestsDone = [];
        for (var i = 0; i < 3; i++)
            Round();
        Done(alpha, 1204);
        Done(beta, 1204);
        for (var i = 0; i < 12; i++)
            Round(1);

        Assert.Equal("Очередь пройдена: сделано строк 1", _team.Stopped("1"));
        Assert.Equal(["Группа 1: Очередь пройдена: сделано строк 1"], _alerts);
        foreach (var m in new[] { alpha, beta })
            Assert.Contains(m.Log, e => e.Message.Contains("Группа 1: Очередь пройдена") && e.Message.Contains("бот остановлен"));
    }

    // Пустая очередь группы: задания не из очереди группа не делает — сдать готовое и встать, без Telegram
    [Fact]
    public void Queue_Group_Empty_StopsWithoutTelegram()
    {
        GroupQueue();
        Add("Альфа", 0x100, Spot);
        Add("Бета", 0x200, Spot);
        for (var i = 0; i < 12; i++)
            Round(1);

        Assert.Null(_team.Current("1"));
        Assert.StartsWith("Очередь пуста", _team.Stopped("1"));
        Assert.Empty(_alerts);
    }

    // Копка: счётчики у группы встали второй раз — строка застряла, а не стоп группы
    [Fact]
    public void Queue_Group_NoProgressTwice_RowStuck_NotGroupStop()
    {
        var queue = GroupQueue(500);
        var (alpha, _) = NoHerbs();
        for (var i = 0; i < 3; i++)
            Round();

        for (var i = 0; i < 400 && !queue.IsStuck(500, alpha.World.Time); i++)
            Round(5);

        Assert.True(queue.IsStuck(500, alpha.World.Time));
        Assert.Equal(1, queue.Stuck[500].Tries);
        Assert.Null(_team.Stopped("1"));
        Assert.Contains(_members.SelectMany(m => m.Log), e => e.Message.StartsWith("Очередь: «Травы» застряло — у группы счётчик снова не растёт 10 мин"));
    }

    // Очередь группы кончилась, галка группы стоит: каждый кладёт свой сбор, первый дождавшийся собирает общую — группа идёт дальше
    [Fact]
    public void Queue_Group_AutoGather_FromMembersFills()
    {
        var queue = GroupQueue();
        _autoGather = true;
        Group(Roster);
        foreach (var m in new[] { Add("Альфа", 0x100, Spot, quest: false), Add("Бета", 0x200, Spot, quest: false) })
        {
            m.World.QuestsDone = [];
            m.World.AvailableQuests = [KillMoths() with { GiverNpc = Elder }];
        }
        for (var i = 0; i < 10; i++)
            Round(1);

        Assert.Equal([1204], queue.State.Rows.Select(r => r.Id));
        Assert.Equal(1, queue.Gathered!.Added);
        Assert.Null(_team.Stopped("1"));
        Assert.Contains(_members.SelectMany(m => m.Log), e => e.Message == "Группа 1: Собрано строк: 1 (сборы: Альфа, Бета)");
    }

    // Перед общим заданием у Беты несданное ежедневное: сама группа строку не ставит; игрок поставил — дотягивают через него, как раньше
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Queue_Group_AutoGather_LaggardBehindOtherSection(bool byPlayer)
    {
        _chains = new QuestChains([new QuestLink(1203, 0, [], 0, []), new QuestLink(1204, 0, [1203], 0, [])]);
        _cardOf = id => id == 1204 ? new QuestCard(KillMoths() with { GiverNpc = Elder }) { Category = _category }
            : id == 1203 ? new QuestCard(Prologue()) { Category = new(100, "Ежедневные") } : null;
        var queue = byPlayer ? GroupQueue(1204) : GroupQueue();
        _autoGather = !byPlayer;
        Group(Roster);
        var alpha = Add("Альфа", 0x100, Spot, quest: false);
        var beta = Add("Бета", 0x200, Spot, quest: false);
        (alpha.World.QuestsDone, alpha.World.AvailableQuests) = ([new QuestDone(1203, false)], [KillMoths() with { GiverNpc = Elder }]);
        (beta.World.QuestsDone, beta.World.AvailableQuests) = ([], [Prologue()]);
        beta.Actions.QuestCheckAnswers[1204] = 15;
        for (var i = 0; i < 12; i++)
            Round(byPlayer ? 0.25 : 1);

        if (byPlayer)
        {
            Assert.Equal((QuestStepKind.Take, 1203), (_team.Current("1")!.Step.Kind, _team.Current("1")!.Step.Quest));
            return;
        }
        Assert.Empty(queue.State.Rows);
        Assert.Contains(queue.Gathered!.Skipped, s => s.Id == 1204 && s.Why == "раньше другой раздел: Бета — «Пролог», раздел «Ежедневные» — добавьте сами");
        Assert.StartsWith("Очередь пуста. Собрать нечего", _team.Stopped("1"));
    }

    // Ежедневное не ставит и группа — даже взятое: собрать нечего, стоп с названием категории
    [Fact]
    public void Queue_Group_AutoGather_OtherCategory_IsNotGathered()
    {
        var queue = GroupQueue();
        (_autoGather, _category) = (true, new(100, "Ежедневные"));
        Group(Roster);
        Add("Альфа", 0x100, Spot);
        Add("Бета", 0x200, Spot, quest: false);
        foreach (var m in _members)
            (m.World.QuestsDone, m.World.AvailableQuests) = ([], [KillMoths() with { GiverNpc = Elder }]);
        for (var i = 0; i < 12; i++)
            Round(1);

        Assert.Empty(queue.State.Rows);
        Assert.Equal("Очередь пуста. Собрать нечего; не взяты: другие разделы (добавьте сами): «Ежедневные» — 1", _team.Stopped("1"));
    }

    // Повторяемое, которое выполняется при взятии, автосбор группы не ставит — покупали бы по кругу
    [Fact]
    public void Queue_Group_AutoGather_DoesNotBuyPaidInstant()
    {
        var trip = new QuestInfo(1310, "Рейс", 0, QuestGoals.Instant, 0, [], []) { GiverNpc = Elder };
        _cardOf = id => id == 1310 ? new QuestCard(trip) { ByNpc = false, CanRedo = true, RecordsDone = false, WaitSeconds = 0, NeedMoney = 20000, Category = _category } : null;
        var queue = GroupQueue();
        _autoGather = true;
        Group(Roster);
        Add("Альфа", 0x100, new Position(-28, 0, 0), quest: false);
        Add("Бета", 0x200, new Position(-28, 0, 0), quest: false);
        foreach (var m in _members)
            (m.World.Money, m.World.QuestsDone, m.World.AvailableQuests) = (1000000, [], [trip]);
        for (var i = 0; i < 60; i++)
            Round(1);

        Assert.All(_members, m => Assert.DoesNotContain("accept-task 1310", m.Actions.Calls));
        Assert.Equal("засчитывается само, повторяемое — добавьте сами", Assert.Single(queue.Gathered!.Skipped).Why);
        Assert.StartsWith("Очередь пуста. Собрать нечего", _team.Stopped("1"));
    }

    // «Только общие»: задание есть у одного — не берём; собрать нечего — стоп группы с причиной
    [Fact]
    public void Queue_Group_AutoGather_ScopeCommon_NothingCommon_Stops()
    {
        GroupQueue();
        (_autoGather, _scope) = (true, TeamScope.Common);
        Group(Roster);
        var alpha = Add("Альфа", 0x100, Spot, quest: false);
        Add("Бета", 0x200, Spot, quest: false);
        foreach (var m in _members)
            (m.World.QuestsDone, m.World.AvailableQuests) = ([], []);
        alpha.World.AvailableQuests = [KillMoths() with { GiverNpc = Elder }];
        for (var i = 0; i < 12; i++)
            Round(1);

        Assert.Equal("Очередь пуста. Собрать нечего; не взяты: не общее — 1", _team.Stopped("1"));
    }

    // Вылетевший, которого группа ждёт, держит строку по последним фактам; вернулся — догоняет её
    private (Member Alpha, Member Beta, QuestQueue Queue) TwoWithRow()
    {
        var queue = GroupQueue(1204);
        _wholeGroup = true;
        Group(["Альфа", "Бета"]);
        var alpha = Add("Альфа", 0x100, Spot);
        var beta = Add("Бета", 0x200, Spot);
        foreach (var m in _members)
        {
            m.World.QuestsDone = [];
            _groups.Report(m.World.Name, true);
        }
        for (var i = 0; i < 3; i++)
            Round();
        return (alpha, beta, queue);
    }

    [Fact]
    public void Queue_Group_LostMemberHoldsRow_BackCatchesUp()
    {
        var (alpha, beta, queue) = TwoWithRow();
        _paused.Add("Бета");
        Done(alpha, 1204);
        for (var i = 0; i < 12; i++)
            Round(1);
        Assert.Single(queue.State.Rows);
        Assert.Null(_team.Stopped("1"));

        _paused.Clear();
        for (var i = 0; i < 4; i++)
            Round();
        Assert.Equal(["Бета"], _team.Current("1")!.Candidate.Needers);
        Done(beta, 1204);
        for (var i = 0; i < 4; i++)
            Round();
        Assert.Empty(queue.State.Rows);
    }

    // Решение владельца (22.12): не вернулся за «Ждать вылетевшего», а дело по очереди у него есть — встаёт вся группа, одно сообщение
    // в Telegram; его строку не закрывают, вперёд никто не идёт
    [Fact]
    public void Queue_Group_LostMemberWaitOver_WholeGroupStops_RowKept()
    {
        _waitMinutes = 1;
        var (alpha, _, queue) = TwoWithRow();
        _paused.Add("Бета");
        Done(alpha, 1204);
        for (var i = 0; i < 30 && _team.Stopped("1") is null; i++)
            Round(5);

        Assert.Equal("Бета не вернулся за 1 мин, группа стоит", _team.Stopped("1"));
        // Письмо одно, хотя сторож пати заметил его первым: кто, что группа стоит и что нажать
        Assert.Equal("Группа 1: Бета не вернулся за 1 мин, группа стоит. Вернётся — нажмите «Старт группы» в меню персонажа", Assert.Single(_alerts));
        Assert.Equal([1204], queue.State.Rows.Select(r => r.Id));
        Assert.Null(_team.Current("1"));
    }

    // Решение владельца (22.12): бот остановлен игроком — ждём его, как вылетевшего. Строку держит (Альфа сдала — строка не
    // закрывается), ожидание вышло — встаёт вся группа, письмо одно и правдивое
    [Fact]
    public void Queue_Group_StoppedByPlayer_HoldsRow_ThenGroupStops()
    {
        _waitMinutes = 1;
        var (alpha, _, queue) = TwoWithRow();
        _paused.Add("Бета");
        _groups.Report("Бета", false);
        Done(alpha, 1204);
        for (var i = 0; i < 6; i++)
            Round(1);
        Assert.Equal([1204], queue.State.Rows.Select(r => r.Id));
        Assert.Null(_team.Stopped("1"));

        for (var i = 0; i < 30 && _team.Stopped("1") is null; i++)
            Round(5);
        Assert.Equal("Бета: бот остановлен, группа стоит", _team.Stopped("1"));
        Assert.Equal("Группа 1: Бета: бот остановлен, группа стоит. Запустите его или уберите из группы, потом нажмите «Старт группы» в меню персонажа",
            Assert.Single(_alerts));
        Assert.Equal([1204], queue.State.Rows.Select(r => r.Id));
    }

    // Запустили его раньше, чем вышло ожидание, — группа продолжает сама: его дотягивают
    [Fact]
    public void Queue_Group_StoppedByPlayer_StartedAgain_GroupGoesOn()
    {
        var (alpha, beta, queue) = TwoWithRow();
        _paused.Add("Бета");
        _groups.Report("Бета", false);
        Done(alpha, 1204);
        for (var i = 0; i < 6; i++)
            Round(1);

        _paused.Clear();
        _groups.Report("Бета", true);
        for (var i = 0; i < 4; i++)
            Round();
        Assert.Equal(["Бета"], _team.Current("1")!.Candidate.Needers);
        Done(beta, 1204);
        for (var i = 0; i < 4; i++)
            Round();
        Assert.Empty(queue.State.Rows);
        Assert.DoesNotContain(_alerts, a => a.Contains("группа стоит"));
    }

    // Убрали его из группы — строку не держит: строка закрывается без него, группа не встаёт
    [Fact]
    public void Queue_Group_StoppedAndRemoved_DoesNotHoldRow()
    {
        var (alpha, _, queue) = TwoWithRow();
        _paused.Add("Бета");
        _groups.Report("Бета", false);
        Group(["Альфа"]);
        Done(alpha, 1204);
        for (var i = 0; i < 6; i++)
            Round(1);

        Assert.Empty(queue.State.Rows);
        Assert.DoesNotContain(_alerts, a => a.Contains("группа стоит"));
    }

    // Игрок остановил всю группу — письма нет
    [Fact]
    public void Queue_Group_WholeGroupStoppedByPlayer_NoLetter()
    {
        _waitMinutes = 1;
        TwoWithRow();
        foreach (var nick in new[] { "Альфа", "Бета" })
        {
            _paused.Add(nick);
            _groups.Report(nick, false);
        }
        for (var i = 0; i < 30; i++)
            Round(5);

        Assert.Empty(_alerts);
        Assert.Null(_team.Stopped("1"));
    }

    // Автосбор группы ждёт сборы всех, у кого бот запущен, до 30 с; не дождался — собирает из тех, что есть, и пишет, кого не дождался
    private QuestQueue AutoGatherTwo(bool betaLate)
    {
        var queue = GroupQueue();
        (_autoGather, _waitMinutes, _wholeGroup) = (true, 0, true);
        Group(["Альфа", "Бета"]);
        foreach (var m in new[] { Add("Альфа", 0x100, Spot, quest: false), Add("Бета", 0x200, Spot, quest: false) })
        {
            m.World.QuestsDone = [];
            m.World.AvailableQuests = [KillMoths() with { GiverNpc = Elder }];
            _groups.Report(m.World.Name, true);
        }
        // Бот Беты успел положить факты (строк нет), потом замолчал: без фактов совсем он держал бы все строки и группа встала бы
        _team.Publish(TeamPlannerTests.M("Бета", at: _members[0].World.Time));
        if (betaLate)
            _paused.Add("Бета");
        return queue;
    }

    [Fact]
    public void Queue_Group_AutoGather_WaitsForRunningMembers_ThenSaysWhoIsLate()
    {
        var queue = AutoGatherTwo(betaLate: true);
        for (var i = 0; i < 20; i++)
            Round(1);
        Assert.Empty(queue.State.Rows);

        // Вход в задания (10 с), «смотрю, что дальше» (5 с) и ожидание сборов (30 с)
        for (var i = 0; i < 40 && queue.State.Rows.Count == 0; i++)
            Round(1);
        Assert.Equal([1204], queue.State.Rows.Select(r => r.Id));
        Assert.Equal(["Бета"], queue.Gathered!.Late);
        Assert.Equal("Собрано строк: 1; не дождался сборов: Бета", QuestAutoFill.Text(queue.Gathered));
    }

    // Сбора Беты нет (не ответил или бот стоит), а перед общим заданием — ежедневное: группа взяла бы его ради Беты
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Queue_Group_AutoGather_NoFill_RowBehindOtherSectionIsNotGathered(bool started)
    {
        _chains = new QuestChains([new QuestLink(1203, 0, [], 0, []), new QuestLink(1204, 0, [1203], 0, [])]);
        _cardOf = id => id == 1204 ? new QuestCard(KillMoths() with { GiverNpc = Elder }) { Category = _category }
            : id == 1203 ? new QuestCard(Prologue()) { Category = new(100, "Ежедневные") } : null;
        var queue = AutoGatherTwo(betaLate: true);
        _members[0].World.QuestsDone = [new QuestDone(1203, false)];
        _groups.Report("Бета", started);
        for (var i = 0; i < 60 && queue.Gathered is null; i++)
            Round(1);

        Assert.Empty(queue.State.Rows);
        Assert.Contains(queue.Gathered!.Skipped, s => s.Id == 1204 && s.Why == "раньше другой раздел: Бета (не проверен) — «Пролог», раздел «Ежедневные» — добавьте сами");
    }

    [Fact]
    public void Queue_Group_AutoGather_LateMemberWaitedFor()
    {
        var queue = AutoGatherTwo(betaLate: true);
        for (var i = 0; i < 15; i++)
            Round(1);
        Assert.Empty(queue.State.Rows);
        _paused.Clear();
        for (var i = 0; i < 10 && queue.State.Rows.Count == 0; i++)
            Round(1);

        Assert.Equal([1204], queue.State.Rows.Select(r => r.Id));
        Assert.Empty(queue.Gathered!.Late);
    }

    // Решение владельца (22.12): провалил, а взять снова нельзя, — «никогда»: строка не застревает, он помогает, группа делает
    // (на странице у него — «провалено»)
    [Fact]
    public void Queue_Group_OneFailed_HeHelps_GroupDoes()
    {
        var queue = GroupQueue(1204);
        var alpha = Add("Альфа", 0x100, Spot);
        var beta = Add("Бета", 0x200, Spot, quest: false);
        alpha.World.QuestsDone = [];
        beta.World.QuestsDone = [new QuestDone(1204, true)];
        for (var i = 0; i < 6; i++)
            Round();

        Assert.False(queue.IsStuck(1204, alpha.World.Time));
        var task = _team.Current("1")!;
        Assert.Equal(1204, task.Step.Quest);
        Assert.Equal(TeamRoleKind.Help, task.RoleOf("Бета")!.Kind);
    }

    // Провалил, но игра даёт взять снова — не застряло: он берёт, остальные ждут
    [Fact]
    public void Queue_Group_FailedButTakeable_HeTakesOthersWait()
    {
        var queue = GroupQueue(1204);
        var alpha = Add("Альфа", 0x100, Spot);
        var beta = Add("Бета", 0x200, Spot, quest: false);
        alpha.World.QuestsDone = [];
        beta.World.QuestsDone = [new QuestDone(1204, true)];
        beta.World.AvailableQuests = [KillMoths() with { GiverNpc = Elder }];
        for (var i = 0; i < 6; i++)
            Round();

        Assert.False(queue.IsStuck(1204, alpha.World.Time));
        var task = _team.Current("1")!;
        Assert.Equal((QuestStepKind.Take, 1204), (task.Step.Kind, task.Step.Quest));
        Assert.Equal(["Бета"], task.Candidate.Needers);
    }

    // Строка «только это», а у Беты не сдано прошлое задание (игра: «не сданы предыдущие») — группа дотягивает его через прошлое:
    // шаг — Бете взять «Пролог», Альфа своё задание строки пока не делает и не сдаёт
    [Fact]
    public void Queue_Group_OnlyThis_PullsThroughPrevious()
    {
        _chains = new QuestChains([new QuestLink(1203, 1204, [], 0, []), new QuestLink(1204, 0, [1203], 0, [])]);
        var queue = GroupQueue(1204);
        var alpha = Add("Альфа", 0x100, Spot);
        var beta = Add("Бета", 0x200, Spot, quest: false);
        alpha.World.QuestsDone = [new QuestDone(1203, false)];
        beta.World.QuestsDone = [];
        beta.World.AvailableQuests = [Prologue()];
        beta.Actions.QuestCheckAnswers[1204] = 15;
        for (var i = 0; i < 6; i++)
            Round();

        var task = _team.Current("1")!;
        Assert.Equal((QuestStepKind.Take, 1203), (task.Step.Kind, task.Step.Quest));
        Assert.Equal(TeamRoleKind.Need, task.RoleOf("Бета")!.Kind);
        Assert.False(queue.IsStuck(1204, alpha.World.Time));
    }

    // Развилка: 1203 → 1204 → 1206 или 1203 → 1205 → 1207 (обе ветки живые — выбирает игрок)
    private QuestQueue ForkQueue()
    {
        _chains = new QuestChains([new QuestLink(1203, 0, [], 0, []), new QuestLink(1204, 1206, [1203], 0, []), new QuestLink(1205, 1207, [1203], 0, []),
            new QuestLink(1206, 0, [1204], 0, []), new QuestLink(1207, 0, [1205], 0, [])]);
        var queue = GroupQueue();
        queue.Add(1203, chain: true, QuestQueue.LinksOf(_chains, null, new HashSet<int>()), n => $"задание {n}");
        return queue;
    }

    // Альфа прошёл ветку 1204 целиком, Бета на развилке ещё не выбирал: строка не закрывается — Бета её держит, у строки — чей выбор ждём
    [Fact]
    public void Queue_Group_ForkNotChosenByOne_RowStaysOpen()
    {
        var queue = ForkQueue();
        var alpha = Add("Альфа", 0x100, Spot, quest: false);
        var beta = Add("Бета", 0x200, Spot, quest: false);
        alpha.World.QuestsDone = [new QuestDone(1203, false), new QuestDone(1204, false), new QuestDone(1206, false)];
        beta.World.QuestsDone = [new QuestDone(1203, false)];
        for (var i = 0; i < 6; i++)
            Round();

        Assert.Equal([1203], queue.State.Rows.Select(r => r.Id));
        Assert.Equal("ждёт выбора игрока: Бета — «Мотыльки» или задание 1205", queue.Notes[1203]);
    }

    // Альфа взял ветку 1204, Бета не выбирал: ветку Альфа один не делает — строка отложена у всей группы, пока Бета не выберет
    [Fact]
    public void Queue_Group_ForkNotChosenByOne_GroupDoesNotGoAhead()
    {
        var queue = ForkQueue();
        var alpha = Add("Альфа", 0x100, Spot);
        var beta = Add("Бета", 0x200, Spot, quest: false);
        alpha.World.QuestsDone = [new QuestDone(1203, false)];
        beta.World.QuestsDone = [new QuestDone(1203, false)];
        for (var i = 0; i < 6; i++)
            Round();

        Assert.Null(_team.Current("1"));
        Assert.Equal([1203], queue.State.Rows.Select(r => r.Id));
        Assert.Contains("ждёт выбора игрока: Бета — «Мотыльки» или задание 1205", queue.Notes[1203]);

        // Других дел нет — группа не встаёт, а ждёт выбора: одно сообщение на всех
        for (var i = 0; i < 300; i++)
            Round(1);
        Assert.Null(_team.Stopped("1"));
        Assert.Contains("жду вашего выбора на странице заданий", Assert.Single(_alerts));
        Assert.Contains("Бета — «Мотыльки» или задание 1205", _alerts[0]);
        Assert.All(_members, m => Assert.Contains("жду вашего выбора", m.Brain.Status));
    }

    // Бете задание «мал уровень» (игра: код 7) — он подрастёт, значит строку держит, и группа её откладывает, а не делает без него
    [Fact]
    public void Queue_Group_OneTooYoung_RowDeferredForAll()
    {
        var queue = GroupQueue(1204);
        var alpha = Add("Альфа", 0x100, Spot);
        var beta = Add("Бета", 0x200, Spot, quest: false);
        beta.Actions.QuestCheckAnswers[1204] = 7;
        for (var i = 0; i < 6; i++)
            Round();

        Assert.Null(_team.Current("1"));
        Assert.Contains("Бета: мал уровень", queue.Notes[1204]);
        // И в лог — один раз, при появлении
        Assert.Single(alpha.Log, e => e.Message.StartsWith("Группа 1: «Мотыльки»: отложено у всей группы — Бета: мал уровень"));
    }

    // Культивация (код 14): ступень ниже нужной — подрастёт, строку откладывают все; не ниже (другая ветка) — никогда, он помогает
    [Theory]
    [InlineData(0, false)]
    [InlineData(2, true)]
    public void Queue_Group_Cultivation_LowerWaits_HigherHelps(int status, bool helps)
    {
        _cultivation = 1;
        var queue = GroupQueue(1204);
        var alpha = Add("Альфа", 0x100, Spot);
        var beta = Add("Бета", 0x200, Spot, quest: false);
        beta.World.Status = status;
        beta.Actions.QuestCheckAnswers[1204] = 14;
        for (var i = 0; i < 6; i++)
            Round();

        Assert.Equal(helps, _team.Current("1") is { Step.Quest: 1204 });
        if (!helps)
            Assert.Contains("Бета: не та ступень культивации", queue.Notes[1204]);
    }

    // Группа без очереди: о не вернувшемся пишет сторож пати, как раньше; группа не встаёт
    [Fact]
    public void NoQueue_LostMember_KeeperLetterAsBefore()
    {
        _waitMinutes = 1;
        Add("Альфа", 0x100, Spot);
        Add("Бета", 0x200, Spot);
        foreach (var m in _members)
            _groups.Report(m.World.Name, true);
        for (var i = 0; i < 3; i++)
            Round();
        _paused.Add("Бета");
        for (var i = 0; i < 30 && _alerts.Count == 0; i++)
            Round(5);

        Assert.Equal("Группа 1: Бета не вернулся за 1 мин", Assert.Single(_alerts));
        Assert.Null(_team.Stopped("1"));
    }

    // Бета в группе, но её бот в этом окне ни разу не запускался (фактов нет): держит все строки, как остановленный. Альфа одна
    // строку не делает; ожидание вышло — встаёт вся группа, письмо одно
    private Member AlphaWithSilentBeta()
    {
        _waitMinutes = 1;
        GroupQueue(1204);
        _wholeGroup = true;
        Group(["Альфа", "Бета"]);
        var alpha = Add("Альфа", 0x100, Spot);
        alpha.World.QuestsDone = [];
        _groups.Report("Альфа", true);
        return alpha;
    }

    [Fact]
    public void Queue_Group_MateNeverStarted_NoSoloThenGroupStops()
    {
        var alpha = AlphaWithSilentBeta();
        for (var i = 0; i < 40 && _team.Stopped("1") is null; i++)
            Round(5);

        Assert.DoesNotContain(alpha.Log, e => e.Message.Contains("дальше сам") || e.Message.StartsWith("Задания: «Мотыльки»"));
        Assert.Equal("Бета: бот остановлен, группа стоит", _team.Stopped("1"));
        Assert.Equal("Группа 1: Бета: бот остановлен, группа стоит. Запустите его или уберите из группы, потом нажмите «Старт группы» в меню персонажа",
            Assert.Single(_alerts));
    }

    // Бету запустили раньше, чем вышло ожидание, — идут вместе
    [Fact]
    public void Queue_Group_MateNeverStarted_StartedInTime_GoTogether()
    {
        AlphaWithSilentBeta();
        for (var i = 0; i < 4; i++)
            Round(5);
        var beta = Add("Бета", 0x200, Spot);
        beta.World.QuestsDone = [];
        _groups.Report("Бета", true);
        for (var i = 0; i < 4; i++)
            Round();

        Assert.Equal(["Альфа", "Бета"], _team.Current("1")!.Candidate.Needers);
        Assert.Null(_team.Stopped("1"));
    }

    // Бету убрали из группы — Альфа идёт одна
    [Fact]
    public void Queue_Group_MateNeverStarted_Removed_AlphaGoes()
    {
        var alpha = AlphaWithSilentBeta();
        Group(["Альфа"]);
        for (var i = 0; i < 8; i++)
            Round(1);

        Assert.Contains(alpha.Log, e => e.Message.StartsWith("Задания: «Мотыльки»"));
        Assert.Null(_team.Stopped("1"));
    }

    // Сдача у группы — одна строка всеми, потом следующая (лог 23.12: шестеро, две готовые строки у разных NPC). Сдал один — табло не
    // уводит остальных к другой строке: у троих окно NPC открывается не сразу («привет» ещё раз), они сдают первую строку позже
    private const uint Keeper = 2300;

    private static QuestInfo Strength() => new(1310, "Сила", 0, QuestGoals.Kill, Keeper, [new QuestTarget(Moth, 1, 1)], []);

    [Fact]
    public void Queue_Group_TurnIn_AllHandFirstRow_ThenSecond_NoTurnAround()
    {
        var queue = GroupQueue(1204, 1310);
        string[] six = ["Альфа", "Бета", "Гамма", "Дельта", "Эпсилон", "Дзета"];
        _wholeGroup = true;
        Group(six);
        for (var i = 0; i < six.Length; i++)
        {
            var m = Add(six[i], (uint)(0x100 * (i + 1)), new Position(-30 + 40 * i, 0, 20 * i));
            m.World.Quests = [KillMoths(done: 10), Strength()];
            m.World.QuestsDone = [];
            m.World.NpcDialogOpen = i < 3;
            m.World.Npcs.Add(new NpcInfo(0x80103F92, 0x80103F92, NpcKind.Npc, NpcState.Standing, 0, new Position(300, 0, 0), "Хранитель", 0) { Tid = (int)Keeper });
            _groups.Report(six[i], true);
        }

        // Кто что сдал (по порядку) и шаг табло, пока у кого-то первая строка ещё не сдана
        var handed = new List<(string Nick, int Quest)>();
        var steps = new List<int>();
        var start = _members[0].World.Time;
        for (var round = 0; round < 240 && handed.Count < 12; round++)
        {
            foreach (var m in _members)
            {
                m.World.Wait(0.25);
                // Окно NPC у последних троих отвечает через 6 с
                if (m.World.Time - start >= TimeSpan.FromSeconds(6))
                    m.World.NpcDialogOpen = true;
                m.Brain.Tick(m.World.Snapshot());
                // Сервер принял сдачу: задания нет в журнале, оно в сданных, «можно взять» — уже сдано
                foreach (var call in m.Actions.Calls.Where(c => c.StartsWith("return-task ")).Distinct().ToList())
                {
                    var id = int.Parse(call.Split(' ')[1]);
                    if (handed.Contains((m.World.Name, id)))
                        continue;
                    handed.Add((m.World.Name, id));
                    m.World.Quests = m.World.Quests!.Where(q => q.Id != id).ToList();
                    m.World.QuestsDone = [.. m.World.QuestsDone!, new QuestDone(id, false)];
                    m.Actions.QuestCheckAnswers[id] = 6;
                }
            }
            if (_members.Any(m => m.World.Quests!.Any(q => q.Id == 1204)) && _team.Current("1") is { } task)
                steps.Add(task.Step.Quest);
        }

        // Первую строку сдали все, и только потом кто-то — вторую; табло не уходило ко второй, пока первая сдана не у всех
        Assert.All(six, n => Assert.Contains((n, 1204), handed));
        Assert.All(six, n => Assert.Contains((n, 1310), handed));
        Assert.True(handed.FindLastIndex(h => h.Quest == 1204) < handed.FindIndex(h => h.Quest == 1310),
            string.Join(", ", handed.Select(h => $"{h.Nick} {h.Quest}")) + "\n" + string.Join("\n", _members.SelectMany(m => m.Log.Select(e => $"{e.Time:ss.fff} {m.World.Name} {e.Message}")).Where(l => l.Contains("Группа") || l.Contains("Сдал") || l.Contains("Задания:")).OrderBy(l => l)));
        Assert.All(steps, q => Assert.Equal(1204, q));
        Assert.DoesNotContain(_members.SelectMany(m => m.Log), e => e.Message.Contains("отложено у всей группы"));
        for (var i = 0; i < 4; i++)
            Round();
        Assert.Empty(queue.State.Rows);
    }
    // То же у «взять»: взял один — остальные берут ту же строку, а не уходят к другой (вторую до того не берёт никто)
    [Fact]
    public void Queue_Group_Take_AllTakeFirstRow_ThenSecond()
    {
        GroupQueue(1204, 1310);
        string[] six = ["Альфа", "Бета", "Гамма", "Дельта", "Эпсилон", "Дзета"];
        _wholeGroup = true;
        Group(six);
        for (var i = 0; i < six.Length; i++)
        {
            var m = Add(six[i], (uint)(0x100 * (i + 1)), new Position(-30 + 40 * i, 0, 20 * i), quest: false);
            m.World.AvailableQuests = [KillMoths(done: 10) with { GiverNpc = Elder }, Strength() with { GiverNpc = Keeper }];
            m.World.QuestsDone = [];
            m.World.NpcDialogOpen = i < 3;
            m.World.Npcs.Add(new NpcInfo(0x80103F92, 0x80103F92, NpcKind.Npc, NpcState.Standing, 0, new Position(300, 0, 0), "Хранитель", 0) { Tid = (int)Keeper });
            _groups.Report(six[i], true);
        }

        var taken = new List<(string Nick, int Quest)>();
        var start = _members[0].World.Time;
        for (var round = 0; round < 240 && taken.Count(t => t.Quest == 1204) < 6; round++)
            foreach (var m in _members)
            {
                m.World.Wait(0.25);
                if (m.World.Time - start >= TimeSpan.FromSeconds(6))
                    m.World.NpcDialogOpen = true;
                m.Brain.Tick(m.World.Snapshot());
                foreach (var call in m.Actions.Calls.Where(c => c.StartsWith("accept-task ")).Distinct().ToList())
                {
                    var id = int.Parse(call.Split(' ')[1]);
                    if (taken.Contains((m.World.Name, id)))
                        continue;
                    taken.Add((m.World.Name, id));
                    var quest = m.World.AvailableQuests!.First(q => q.Id == id);
                    m.World.Quests = [.. m.World.Quests!, quest];
                    m.World.AvailableQuests = m.World.AvailableQuests!.Where(q => q.Id != id).ToList();
                }
            }

        Assert.All(six, n => Assert.Contains((n, 1204), taken));
        Assert.DoesNotContain(taken, t => t.Quest == 1310);
    }
}
