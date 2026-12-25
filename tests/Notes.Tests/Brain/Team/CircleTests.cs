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
/// «Гео» строкой очереди: один и группа. Каталог настоящий, у каждого персонажа своя поддельная игра — отдал том, получил следующий по
/// броску, знак раз в жизни, круг раз в день. В группе начинают и сдают награду вместе, тома каждый носит сам.
/// </summary>
public class CircleTests
{
    private const int Elder = 2222, Host = 14090, Second = 12974, After = 1201, Timed = 1301, FarTid = 5000;
    private const uint Token = 14067, Brooch = 14066, House = 14125;
    private static readonly PreparedQuest Geo = PreparedQuests.Embedded.For("comeback146").Single(q => q.Key == "geo");
    private static ItemChain Chain => Geo.Chain!;
    private static uint Tome(int n) => 14030 + (uint)n;
    private static int TomeNpc(int n) => 20000 + n;

    private readonly TeamBoard _team = new();
    private readonly GroupBoard _groups = new();
    private readonly QuestQueue _queue = new();
    private readonly List<Hero> _heroes = [];
    private readonly List<string> _alerts = [], _calls = [];
    // 1.4.6 от 90 уровня: награда на выбор, сдаётся отдельно
    private bool _choice;
    private Func<WorldState, IReadOnlyList<Vendor>>? _vendors;
    // Второе место Ли Мэнбая
    private float? _secondHost;

    private static readonly Dictionary<int, float> Places = Enumerable.Range(1, 30).ToDictionary(TomeNpc, n => 100f + 30 * n)
        .Concat(new Dictionary<int, float> { [Elder] = 20, [Host] = 50, [Second] = 80, [FarTid] = -300 }).ToDictionary(p => p.Key, p => p.Value);

    private static QuestInfo Talk(int id) => new(id, $"Поговорить {id}", 0, QuestGoals.Talk, FarTid, [], []) { GiverNpc = FarTid, TimeLimit = id == Timed ? 3600 : 0 };

    private static uint GiverOf(int id) => (uint)(id == 8396 ? Elder : id == 8398 ? Second : id is >= 8348 and < 8378 ? TomeNpc(id - 8347) : Host);

    private QuestCard? Card(int id)
    {
        if (id is After or Timed)
            return new QuestCard(Talk(id)) { ByNpc = true };
        if (!Geo.Has(id))
            return null;
        var pick = _choice && id >= 8390 && Chain.IsFinal(id);
        return new QuestCard(new QuestInfo(id, $"Гео {id}", 0, QuestGoals.Instant, pick ? (uint)Host : 0u, [], [])
            { GiverNpc = GiverOf(id), RewardChoices = pick ? [[new(1, 1), new(47435, 1)], [new(1, 1), new(47443, 1)]] : null })
            { ByNpc = pick, MinLevel = 70, Frequency = id == 8397 ? 1 : 0, RecordsDone = id == 8396 };
    }

    private sealed class Hero(FakeWorld world, FakeActions actions, List<string> calls, Func<int, QuestCard?> card)
    {
        public FakeWorld World { get; } = world;
        public FakeActions Actions { get; } = actions;
        public IBotRunner Brain { get; set; } = null!;
        public BotSettings Settings { get; set; } = null!;
        public HashSet<int> Done { get; } = [];
        public string? Stopped { get; set; }
        public bool Offline { get; set; }
        // Водитель никуда не доводит
        public bool NoWay { get; set; }
        public FakeDriver Driver { get; set; } = null!;
        // Сумка заданий после входа ещё не прочитана
        public bool Unread { get; set; }
        // Предмет отдан, а следующий игра не положила
        public bool Lost { get; set; }
        // Задания, которые NPC не выполняет
        public HashSet<int> Refused { get; } = [];
        // Шаги вперёд по порядку (потом — на один); каждый бросок не дальше тома 30
        public Queue<int> Rolls { get; init; } = new();
        public List<string> Log { get; } = [];
        private int _seen;

        public uint Item
        {
            get => World.QuestItems!.Select(i => i.Tid).FirstOrDefault();
            set => World.QuestItems = value == 0 ? [] : [new InventoryItem(0, value, 0, 1, null, null)];
        }

        public void Server()
        {
            for (; _seen < Actions.Calls.Count; _seen++)
            {
                var call = Actions.Calls[_seen].Split(' ');
                if (call[0] is "accept-task" or "return-task")
                    calls.Add($"{World.Name} {string.Join(" ", call.Take(4))}");
                switch (call[0])
                {
                    case "npc-hello": World.NpcDialogOpen = true; break;
                    case "revive-town": World.Hp = 400; World.Position = new Position(0, 0, 0); break;
                    case "npc-back": World.NpcDialogOpen = false; break;
                    case "accept-task" when int.Parse(call[1]) is var id && !Refused.Contains(id): Accept(id); break;
                    case "return-task" when int.Parse(call[1]) is var id:
                        World.Quests = World.Quests!.Where(q => q.Id != id).ToList();
                        if (Chain.IsFinal(id))
                            Item = Token;
                        break;
                }
            }
            Rules();
        }

        private void Accept(int id)
        {
            Assert.Equal(0u, Actions.QuestCheckAnswers[id]);
            if (id is After or Timed)
                World.Quests = [.. World.Quests!, Talk(id)];
            else if (Chain.IsFinal(id) && card(id)!.ByNpc == true)
                (World.Quests, Item) = ([.. World.Quests!, card(id)!.Quest], 0);
            else if (Lost)
                Item = 0;
            else if (id is >= 8348 and < 8378)
                Item = id == 8377 ? House : Tome(Math.Min(30, id - 8347 + (Rolls.Count > 0 ? Rolls.Dequeue() : 1)));
            else
                Item = id == 8397 ? Brooch : id == 8398 ? Tome(1) : Token;
            if (id is 8396 or 8397 or After or Timed)
                Done.Add(id);
        }

        // «Можно взять»: взято — 3, уже сдано — 6, сегодня было — 21, не тот уровень — 7 и 8, нет предмета — 5
        private void Rules()
        {
            Actions.QuestCheckAnswers.Clear();
            uint Item(uint need) => this.Item == need ? 0u : 5u;
            foreach (var id in Geo.Ids)
                Actions.QuestCheckAnswers[id] = id == 8396 ? World.Level < 70 ? 7u : Done.Contains(id) ? 6u : 0u
                    : id == 8397 ? World.Level < 70 ? 7u : Done.Contains(id) ? 21u : Item(Token)
                    : id == 8398 ? Item(Brooch)
                    : id < 8378 ? Item(Tome(id - 8347))
                    : id < Chain.FinalOf(World.Level) ? 8u : id >= Chain.FinalOf(World.Level) + 6 ? 7u : Item(Chain.Prizes[(id - 8378) % 6]);
            foreach (var id in new[] { After, Timed })
                Actions.QuestCheckAnswers[id] = World.Quests!.Any(q => q.Id == id) ? 3u : Done.Contains(id) ? 6u : 0u;
            World.AvailableQuests = [.. new[] { After, Timed }.Where(id => Actions.QuestCheckAnswers[id] == 0).Select(Talk)];
        }
    }

    private sealed class ListSink(List<string> entries) : ILogSink
    {
        public void Write(LogEntry entry) => entries.Add(entry.Message);
    }

    private Hero Add(string nick, int level = 75, uint item = Token, params int[] rolls)
    {
        var world = new FakeWorld { Name = nick, Wid = 0x100u * (uint)(_heroes.Count + 1), Level = level, BagSlots = 30, Money = 1000000, Quests = [], NpcDialogOpen = false };
        foreach (var (place, n) in Places.Select((p, n) => (p, (uint)n << 16)))
            world.Npcs.Add(new(n + 0x5000, n + 0x5000, NpcKind.Npc, NpcState.Standing, 0, new Position(place.Value, 0, 0), $"NPC {place.Key}", 0) { Tid = place.Key });
        var actions = new FakeActions { Capabilities = Capabilities.All.Without(Capability.RemoteBuy, "тест") };
        var settings = new BotSettings();
        settings.Pet.Enabled = false;
        (settings.Potions.MpPercent, settings.Potions.HpPercent) = (0, 0);
        world.AddSkill(settings.Combat.AttackSkillId);
        var hero = new Hero(world, actions, _calls, Card) { Item = item, Settings = settings, Rolls = new(rolls) };
        if (item != 0)
            hero.Done.Add(8396);
        _heroes.Add(hero);
        Start(hero);
        return hero;
    }

    // Бот персонажа заново — перезапуск программы; память игры прежняя
    private void Start(Hero hero)
    {
        hero.Stopped = null;
        hero.Brain = BotModes.Create(BotMode.LevelUp,
            new ActionRunner(new GameControl(hero.Actions, requests: new WorldRequests(), driver: hero.Driver = new FakeDriver(hero.Actions, hero.World) { Teleport = !hero.NoWay }), NullLogger.Instance),
            new ClassSkills(), hero.Settings, new Logger().AddSink(new ListSink(hero.Log)).For("мозг"), random: new Random(1),
            quests: new QuestGuide(new GuidePoints(Places.ToDictionary(p => p.Key, p => new[] { p.Value, p.Key == Host ? _secondHost : null }
                .OfType<float>().Select(x => new Position(x, 0, 0)).ToList())))
            {
                Chains = () => new QuestChains([]), Card = Card, Queue = _ => _queue, GroupQueue = _ => _queue, Prepared = [Geo], ItemName = t => t == 47435 ? "Амулет" : t == 47443 ? "Идол" : null,
            }, groups: _groups, team: _team, land: FakeLand.Flat(), alert: _alerts.Add, vendors: _vendors);
        hero.Brain.StopRequested += reason => hero.Stopped ??= reason;
    }

    private void Group() => _groups.SetGroups([new GroupInfo { Id = 1, Server = "comeback146", Members = _heroes.Select(h => h.World.Name).ToList(), WaitMinutes = 10 }]);

    private void Row(int id) => _queue.Add(id, false, r => [r.Id], i => $"{i}");

    private void Run(Func<bool>? until = null, int ticks = 6000)
    {
        for (var i = 0; i < ticks && _heroes.Any(h => h.Stopped is null) && until?.Invoke() != true; i++)
            foreach (var h in _heroes)
            {
                h.Server();
                h.World.Wait(0.5);
                if (h.NoWay && h.Driver.State.Status == DriveStatus.Walking)
                    h.Driver.Finish(DriveStatus.Failed, "не дойти");
                if (h.Offline || h.Stopped is not null)
                    continue;
                var bag = h.World.QuestItems;
                if (h.Unread)
                    h.World.QuestItems = null;
                h.Brain.Tick(h.World.Snapshot());
                h.World.QuestItems = bag;
            }
        foreach (var h in _heroes)
            h.Server();
    }

    private int At(string call) => _calls.IndexOf(call) is var i and >= 0 ? i
        : throw new Xunit.Sdk.XunitException($"нет «{call}»: {string.Join(", ", _calls)}; {string.Join(" | ", _heroes.Select(h => $"{h.World.Name}: {h.Brain.Status} {h.Stopped}"))}; {string.Join(" / ", _queue.Notes.Values)}");
    private bool Did(string start) => _calls.Any(c => c.StartsWith(start));
    private int[] Tomes(string nick) => _calls.Where(c => c.StartsWith($"{nick} accept-task ")).Select(c => int.Parse(c.Split(' ')[2]) - 8347).Where(n => n is > 0 and <= 30).ToArray();

    // Знака ещё нет: знак, брошь, том 1, свои тома, награда по уровню; строка закрыта, каждый обмен просили один раз
    [Fact]
    public void Alone_WholeCircle_RowClosed()
    {
        Add("Альфа", 75, 0, 3, 3, 3, 3, 3, 3, 3, 3, 3, 1, 1);
        Row(8397);

        Run();

        Assert.Equal([1, 4, 7, 10, 13, 16, 19, 22, 25, 28, 29, 30], Tomes("Альфа"));
        Assert.Equal(_calls.Distinct().Count(), _calls.Count);
        Assert.Equal((0, 1, 2), (At("Альфа accept-task 8396"), At("Альфа accept-task 8397"), At("Альфа accept-task 8398")));
        Assert.Equal(_calls.Count - 1, At("Альфа accept-task 8378"));
        Assert.Empty(_queue.State.Rows);
        Assert.Equal(1, _queue.DoneCount);
        Assert.Equal([1, 4, 7, 10, 13, 16, 19, 22, 25, 28, 29, 30], _queue.CircleOf("Альфа").Tomes);
        Assert.Contains("Очередь пройдена", _heroes[0].Stopped);
    }

    // Сегодня круг уже начат (на руках том) — доделываем; потом «сегодня уже» закрывает строку, нового не берём
    [Fact]
    public void Alone_RestartInTheMiddle_GoesOnFromBag()
    {
        var alpha = Add("Альфа", 75, Token);
        Row(8397);
        Run(() => alpha.Item == Tome(5));

        Start(alpha);
        Run();

        Assert.Equal(Enumerable.Range(1, 30), Tomes("Альфа"));
        Assert.Single(_calls, c => c.EndsWith(" 8397"));
        Assert.Empty(_queue.State.Rows);
    }

    // Вчерашний круг не доделан, сегодняшний ещё не брали: доделать и сразу начать сегодняшний
    [Fact]
    public void Alone_YesterdayCircle_ThenTodays()
    {
        Add("Альфа", 75, Tome(29));
        Row(8397);

        Run();

        Assert.Equal([29, 30, .. Enumerable.Range(1, 30)], Tomes("Альфа"));
        Assert.Equal(2, _calls.Count(c => c.EndsWith(" 8378")));
        Assert.Empty(_queue.State.Rows);
    }

    // Стал 80-м перед наградой — награда уже за 80; сдано всё — закрыта без нового круга
    [Fact]
    public void Alone_LevelUpBeforeReward()
    {
        var alpha = Add("Альфа", 79, Tome(30));
        alpha.Done.Add(8397);
        Row(8397);
        Run(() => alpha.Item == House);
        alpha.World.Level = 80;

        Run();

        At("Альфа accept-task 8384");
        Assert.False(Did("Альфа accept-task 8378"));
        Assert.Empty(_queue.State.Rows);
    }

    // Сегодня уже прошёл — сразу закрыта; мал уровень — ждёт; перерос — закрыта: награды уже нет
    [Theory]
    [InlineData(75, true, true, "сегодня уже пройдено")]
    [InlineData(60, false, false, "нужен 70")]
    [InlineData(106, false, true, "уровень выше 105")]
    public void Alone_CannotToday(int level, bool today, bool closed, string why)
    {
        if (Add("Альфа", level) is var alpha && today)
            alpha.Done.Add(8397);
        Row(8397);
        string? note = null;

        Run(() =>
        {
            note = _queue.Notes.TryGetValue(8397, out var n) ? n : note;
            return false;
        }, 1000);

        Assert.Empty(_calls);
        Assert.Equal(closed ? 0 : 1, _queue.State.Rows.Count);
        Assert.Equal(0, _queue.DoneCount);
        Assert.Contains(why, $"{note} {alpha.Stopped} {string.Join(" ", alpha.Log)}");
    }

    // Знак сдан один раз, а его нет: 30 с ищем, потом застряла до «Повторить»
    [Fact]
    public void Alone_TokenLost_Stuck()
    {
        Add("Альфа", 75, 0).Done.Add(8396);
        Row(8397);

        Run(ticks: 1000);

        Assert.Empty(_calls);
        Assert.Contains("знак пропал", _queue.Stuck[8397].Why);
        Assert.Null(_queue.Stuck[8397].Until);
    }

    // Сумка заданий не прочитана — стоим, ничего не берём и строку не закрываем
    [Fact]
    public void Alone_BagUnread_Waits()
    {
        var alpha = Add("Альфа", 75, Tome(3));
        alpha.Unread = true;
        Row(8397);

        Run(ticks: 100);
        Assert.Empty(_calls);
        Assert.Single(_queue.State.Rows);
        Assert.Null(alpha.Stopped);
        alpha.Unread = false;
        Run(() => Did("Альфа accept-task"));

        At("Альфа accept-task 8350");
    }

    // Том отдан, а нового нет: одного исчезновения мало — ни «сделано», ни просьбы второго знака
    [Fact]
    public void Alone_ItemOnlyDisappeared_NotDone()
    {
        var alpha = Add("Альфа", 75, Tome(3));
        alpha.Lost = true;
        Row(8397);

        Run(ticks: 1000);

        Assert.Equal(["Альфа accept-task 8350"], _calls.Distinct());
        Assert.Single(_queue.State.Rows);
        Assert.Single(_queue.Stuck);
    }

    // NPC не меняет том: строка застряла с номером тома, другая строка идёт; «Повторить» — с того же тома
    [Fact]
    public void Alone_NpcRefuses_StuckThenRetry()
    {
        var alpha = Add("Альфа", 75, Tome(28));
        alpha.Refused.Add(8347 + 28);
        Row(8397);
        Row(After);

        Run(() => Did($"Альфа return-task {After}"));

        Assert.StartsWith("том 28 — ", _queue.Stuck[8397].Why);
        alpha.Refused.Clear();
        _queue.Retry(8397, r => [r.Id], i => $"{i}");
        Run(() => Did("Альфа accept-task 8378"));
        At("Альфа accept-task 8378");
    }

    // Порядок строк: сначала верхняя
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Alone_RowsInOrder(bool circleFirst)
    {
        Add("Альфа", 75, Tome(29)).Done.Add(8397);
        foreach (var id in circleFirst ? new[] { 8397, After } : new[] { After, 8397 })
            Row(id);

        Run();

        Assert.Equal(circleFirst, At("Альфа accept-task 8376") < At($"Альфа accept-task {After}"));
        Assert.Empty(_queue.State.Rows);
        Assert.Equal(2, _queue.DoneCount);
    }

    // Награда на выбор: без выбора ждём и говорим один раз; выбрал — берём, сдаём с его вариантом
    [Fact]
    public void Alone_RewardChoice_WaitsForPlayer()
    {
        _choice = true;
        var alpha = Add("Альфа", 95, House);
        alpha.Done.Add(8397);
        Row(8397);

        Run(ticks: 300);
        Assert.Empty(_calls);
        Assert.Null(alpha.Stopped);
        Assert.Contains("Амулет или Идол", Assert.Single(_alerts));
        _queue.Choose(Chain.RewardPick("Альфа", 95, [], Card)! with { Id = 47443 }, i => $"{i}");
        Run();

        At("Альфа accept-task 8390");
        At("Альфа return-task 8390 награда 1");
        Assert.Empty(_queue.State.Rows);
    }

    // Группа: том 1 никто не отдаёт, пока он не у всех; тома — врозь; награду сдают вместе; следующая строка — после всех
    [Fact]
    public void Group_StartTogether_Apart_FinalTogether()
    {
        Add("Альфа", 75, 0, 3, 3, 3, 3, 3, 3, 3, 3, 3, 1, 1);
        Add("Бета", 82);
        Group();
        Row(8397);
        Row(After);
        var apart = 0;
        var waited = false;

        Run(() =>
        {
            apart = Math.Max(apart, Tomes("Альфа").Length - Tomes("Бета").Length + (_heroes[0].Item == House ? 100 : 0));
            waited |= _heroes[0].Brain.Status.Contains("жду на финале: Бета (том ");
            return false;
        });

        string[] nicks = ["Альфа", "Бета"];
        Assert.True(nicks.Max(n => At($"{n} accept-task 8398")) < nicks.Min(n => At($"{n} accept-task 8348")), string.Join(", ", _calls));
        Assert.Equal(12, Tomes("Альфа").Length);
        Assert.Equal(30, Tomes("Бета").Length);
        Assert.True(waited);
        Assert.True(At("Бета accept-task 8377") < At("Альфа accept-task 8378"), string.Join(", ", _calls));
        Assert.True(Math.Max(At("Альфа accept-task 8378"), At("Бета accept-task 8384")) < nicks.Min(n => At($"{n} accept-task {After}")), string.Join(", ", _calls));
        Assert.Empty(_queue.State.Rows);
        Assert.Equal(2, _queue.DoneCount);
    }

    // Мал уровень и «сегодня уже» — помогают: строку не держат, награду ждать не заставляют; вошёл с томом — продолжает свой
    [Fact]
    public void Group_HelpersDoNotHold_StartedGoesOn()
    {
        Add("Альфа", 60);
        Add("Бета").Done.Add(8397);
        Add("Гамма", 75, Tome(20)).Done.Add(8397);
        Add("Дельта", 75, Token);
        Group();
        Row(8397);

        var cells = new HashSet<string?>();

        Run(() =>
        {
            cells.UnionWith(new[] { "Альфа", "Бета", "Гамма" }.Select(n => _queue.CircleOf(n).Aside?.Text));
            return false;
        });

        Assert.Equal(["мал уровень", "сегодня уже прошёл"], cells.OfType<string>().OrderBy(t => t));
        Assert.All(_calls, c => Assert.Matches("^(Гамма|Дельта) ", c));
        Assert.Equal(Enumerable.Range(20, 11), Tomes("Гамма"));
        Assert.True(At("Дельта accept-task 8377") < At("Гамма accept-task 8378"));
        Assert.Empty(_queue.State.Rows);
        Assert.Equal(1, _queue.DoneCount);
    }

    // У одного NPC не меняет: после третьего раза он выбывает с причиной, второй доходит до награды; потом строка застряла, вечно не ждём
    [Fact]
    public void Group_OneCannot_OthersFinish()
    {
        var alpha = Add("Альфа", 75, Tome(28));
        alpha.Done.Add(8397);
        alpha.Refused.Add(8347 + 28);
        Add("Бета", 75, Tome(25)).Done.Add(8397);
        Group();
        Row(8397);
        Row(After);

        Run();

        At("Бета accept-task 8378");
        At($"Бета return-task {After}");
        Assert.Contains(_alerts, a => a.Contains("Альфа") && a.Contains("том 28"));
        Assert.Contains("том 28", _queue.Stuck[8397].Why);
        Assert.Single(_queue.State.Rows);
    }

    // Вылетел с томом: вернулся — награда вместе; не вернулся — общее правило группы: стоп, строка цела
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Group_Dropped(bool back)
    {
        Add("Альфа", 75, Tome(30)).Done.Add(8397);
        var beta = Add("Бета", 75, Tome(20));
        beta.Done.Add(8397);
        Group();
        Row(8397);
        Run(() => beta.Item == Tome(23));

        beta.Offline = true;
        Run(ticks: 600);
        Assert.False(Did("Альфа accept-task 8378"));
        Assert.Null(_heroes[0].Stopped);
        beta.Offline = !back;
        Run(() => !back && _heroes[0].Stopped is not null);

        Assert.Equal(back, Did("Альфа accept-task 8378"));
        Assert.Equal(back ? 0 : 1, _queue.State.Rows.Count);
        if (!back)
            Assert.Contains("Бета", _heroes[0].Stopped);
    }

    // Погиб с томом далеко от группы: воскрес в городе и дошёл сам, второй ждёт его на финале
    [Fact]
    public void Group_Died_GoesOnFromTown()
    {
        Add("Альфа", 75, Tome(30)).Done.Add(8397);
        var beta = Add("Бета", 75, Tome(20));
        beta.Done.Add(8397);
        Group();
        Row(8397);
        Run(() => beta.Item == Tome(23));

        beta.World.Hp = 0;
        Run();

        Assert.Contains("revive-town", beta.Actions.Calls);
        Assert.Equal(Enumerable.Range(20, 11), Tomes("Бета"));
        Assert.True(At("Бета accept-task 8377") < At("Альфа accept-task 8378"));
        Assert.Empty(_queue.State.Rows);
    }

    // Задание с лимитом времени круг не перебивает: группа делает его после награды
    [Fact]
    public void Group_TimedQuestDoesNotInterrupt()
    {
        Add("Альфа", 75, Tome(25)).Done.Add(8397);
        var beta = Add("Бета", 75, Tome(27));
        beta.Done.Add(8397);
        Group();
        Row(8397);
        Row(Timed);
        Run(() => beta.Item == Tome(28));
        foreach (var h in _heroes)
        {
            h.World.Quests = [Talk(Timed)];
            h.Done.Add(Timed);
        }

        Run();

        Assert.True(At("Альфа accept-task 8378") < At($"Альфа return-task {Timed}"), string.Join(", ", _calls));
        Assert.Empty(_queue.State.Rows);
    }

    // Награда на выбор у одного: второй сдаёт, строка ждёт игрока, выбрал — сдаёт и он
    [Fact]
    public void Group_RewardChoice_OnlyHisWaits()
    {
        _choice = true;
        Add("Альфа", 95, House).Done.Add(8397);
        Add("Бета", 75, Tome(30)).Done.Add(8397);
        Group();
        Row(8397);

        Run(ticks: 400);
        At("Бета accept-task 8378");
        Assert.False(Did("Альфа accept-task"));
        Assert.All(_heroes, h => Assert.Null(h.Stopped));
        Assert.Single(_queue.State.Rows);
        Assert.Contains("Альфа — награда", Assert.Single(_alerts));
        _queue.Choose(Chain.RewardPick("Альфа", 95, [], Card)! with { Id = 47435 }, i => $"{i}");
        Run();

        At("Альфа return-task 8390");
        Assert.Empty(_queue.State.Rows);
    }

    private string Dump() => string.Join("\n", _heroes.Select(h => $"{h.World.Name}: {h.Brain.Status} | стоп: {h.Stopped} | предмет {h.Item}"))
        + $"\n{string.Join("; ", _queue.Stuck.Select(x => $"{x.Key} {x.Value.Why}"))}\n{string.Join("; ", _queue.Notes.Values)}\n{string.Join(", ", _calls)}\n{string.Join(" / ", _alerts)}";

    // Кончились банки посреди круга: идёт к торговцу сразу, выпавшим не считается, хоть дорога дольше «ждать вылетевшего»; потом несёт том дальше
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Group_PotionsLow_GoesAtOnce_NotLost(bool low)
    {
        var potion = new PotionInfo(1, 25, 10, 0, 0);
        _vendors = _ => [new Vendor(2192, "Торговец", new Position(1500, 0, 0), [new ShopGood(0, null, 0, 0, 1796, "Зелье") { Potion = potion }])];
        var alpha = Add("Альфа", 75, Tome(1));
        var beta = Add("Бета", 75, Tome(1));
        foreach (var h in _heroes)
            h.Done.Add(8397);
        alpha.Settings.Potions.KeepHp = 20;
        Start(alpha);
        alpha.World.Bag.Add(new InventoryItem(0, 1796, 8, 20, potion, null) { Name = "Зелье" });
        Group();
        Row(8397);
        Run(() => alpha.Item == Tome(3));
        if (low)
            alpha.World.Bag.Clear();
        alpha.Driver.Teleport = false;

        Run(ticks: 2600);
        Assert.True(_heroes.All(h => h.Stopped is null), Dump());
        Assert.Equal(low, alpha.Actions.Calls.Any(x => x.StartsWith("drive (1500")));
        alpha.Driver.Teleport = true;
        Run();

        Assert.True(alpha.Item == Token && beta.Item == Token, Dump());
    }

    // Один не дошёл ни до одного места Ли Мэнбая — это его беда: второй сдаёт награду
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Group_OneCannotReachHost_OtherGetsReward(bool twoPlaces)
    {
        _secondHost = twoPlaces ? 3000 : null;
        var alpha = Add("Альфа", 75, Token);
        alpha.NoWay = true;
        Start(alpha);
        alpha.World.Position = new Position(-2000, 0, 0);
        var beta = Add("Бета", 75, Tome(20));
        beta.Done.Add(8397);
        Group();
        Row(8397);

        Run();

        Assert.True(beta.Item == Token, Dump());
    }

    // Не дошёл, а через 5 минут дорога нашлась: места пробует заново и круг доделывает
    [Fact]
    public void Group_CouldNotReachHost_RetriesAllPlaces()
    {
        _secondHost = 3000;
        var alpha = Add("Альфа", 75, Token);
        alpha.NoWay = true;
        Start(alpha);
        alpha.World.Position = new Position(-2000, 0, 0);
        Add("Бета", 75, Tome(1)).Done.Add(8397);
        Group();
        Row(8397);
        Run(() => alpha.Log.Any(l => l.Contains("попробую снова через")));
        Assert.Contains(alpha.Log, l => l.Contains("попробую снова через"));

        alpha.NoWay = false;
        alpha.Driver.Teleport = true;
        Run();

        Assert.True(_heroes.All(h => h.Item == Token), Dump());
        Assert.Empty(_queue.State.Rows);
    }

    // Один выбыл, пока другой ждёт выбора награды: строка не застревает, выбрали — награда сдана без «Повторить» и «Старт»
    [Fact]
    public void Group_OneOut_WhileOtherChooses()
    {
        _choice = true;
        var alpha = Add("Альфа", 75, Tome(28));
        alpha.Done.Add(8397);
        alpha.Refused.Add(8347 + 28);
        var beta = Add("Бета", 95, House);
        beta.Done.Add(8397);
        Group();
        Row(8397);
        Run(ticks: 3000);
        Assert.Empty(_queue.Stuck);

        _queue.Choose(Chain.RewardPick("Бета", 95, [], Card)! with { Id = 47435 }, i => $"{i}");
        Run(ticks: 3000);

        Assert.True(beta.Item == Token, Dump());
        // Больше делать некому — теперь застряла
        Assert.Contains("том 28", _queue.Stuck[8397].Why);
    }

    // Выбор награды — не правка порядка: задание с лимитом времени круг не перебивает
    [Fact]
    public void Group_RewardPick_DoesNotLetTimedIn()
    {
        _choice = true;
        Add("Альфа", 95, House).Done.Add(8397);
        var beta = Add("Бета", 75, Tome(20));
        beta.Done.Add(8397);
        Group();
        Row(8397);
        Row(Timed);
        Run(() => beta.Item == Tome(22));
        foreach (var h in _heroes)
        {
            h.World.Quests = [Talk(Timed)];
            h.Done.Add(Timed);
        }
        Run(ticks: 6);

        _queue.Choose(Chain.RewardPick("Альфа", 95, [], Card)! with { Id = 47435 }, i => $"{i}");
        Run();

        Assert.True(At("Бета accept-task 8378") < At($"Бета return-task {Timed}"), Dump());
    }
}
