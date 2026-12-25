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
/// «Яшма» в очереди группы: номера у всех по своему уровню, а строка одна. Камни каждый добывает себе сам, стадии — вместе (взять у всех,
/// отдать камни, награда), строка закрывается после последнего. Каталог настоящий, игра у каждого персонажа своя, поддельная.
/// </summary>
public class PreparedGroupTests
{
    private const int VendorTid = 4445, MakerTid = 6637, GiverTid = 12970, TraderTid = 4447, FarTid = 5000, OtherTrader = 4461;
    // Кому отдаёт камни вариант старше 40: у вариантов торговцы бывают разные
    private int _olderTrader = TraderTid;
    private readonly Dictionary<string, FakeDriver> _drivers = [];
    // Обычное задание «поговорить» после «Яшмы»
    private const int After = 1201;
    private static readonly PreparedQuest Jade = PreparedQuests.Embedded.For("comeback146").Single(q => q.Key == "jade");
    private readonly Dictionary<int, float> Places = new() { [VendorTid] = 20, [MakerTid] = 40, [TraderTid] = 60, [OtherTrader] = 95, [GiverTid] = 80, [FarTid] = -300 };

    // Ещё места NPC, который даёт квест, и мастера телепортации (точки — номер строки и место)
    private readonly List<float> _moreGivers = [];
    private readonly List<TeleportMaster> _masters = [];

    private readonly TeamBoard _team = new();
    private readonly GroupBoard _groups = new();
    private readonly QuestQueue _queue = new();
    private readonly List<Hero> _heroes = [];
    private readonly List<string> _alerts = [];
    // Все действия группы по порядку: «ник действие»
    private readonly List<string> _calls = [];
    private int _waitMinutes = 10;

    private static int IdAt(int level) => Jade.VariantAt(level)!.IdAt(level)!.Value;
    private QuestInfo Give(int id) => new(id + 1, $"Отдать {id}", id, QuestGoals.Collect, (uint)(Jade.LevelOf(id) > 40 ? _olderTrader : TraderTid), [], Jade.VariantOf(id)!.Items.Select(t => new QuestTarget(t, 1, null)).ToList());
    private static QuestInfo Reward(int id) => new(id + 2, $"Награда {id}", id, QuestGoals.Instant, GiverTid, [], []);
    private static QuestInfo Top(int id) => new(id, $"Безумный камень {id}", 0, QuestGoals.Parts, 0, [], []) { GiverNpc = GiverTid };
    private static QuestInfo Talk() => new(After, "Поговорить", 0, QuestGoals.Talk, FarTid, [], []) { GiverNpc = FarTid };

    private QuestCard? Card(int id)
        => id == After ? new QuestCard(Talk()) { ByNpc = true }
            : Jade.VariantOf(id) is { } v ? new QuestCard(Top(id)) { ByNpc = true, Frequency = 1, RecordsDone = false, Parts = [Give(id), Reward(id)], MinLevel = Jade.LevelOf(id)!.Value }
            : Jade.VariantOf(id - 1) is not null ? new QuestCard(Give(id - 1)) { ByNpc = true }
            : Jade.VariantOf(id - 2) is not null ? new QuestCard(Reward(id - 2)) { ByNpc = true, WaitSeconds = 600 } : null;

    private sealed class Hero(FakeWorld world, FakeActions actions, List<string> calls, Func<int, QuestInfo> give, List<TeleportMaster> masters)
    {
        public FakeWorld World { get; } = world;
        public FakeActions Actions { get; } = actions;
        public IBotRunner Brain { get; set; } = null!;
        public HashSet<int> Today { get; } = [];
        public string? Stopped { get; set; }
        public bool Offline { get; set; }
        // Игра ещё грузит список заданий (вход в мир)
        public bool Unread { get; set; }
        // Перезашёл: журнал игры ещё пуст
        public bool Blank { get; set; }
        // Торговец не принимает камни
        public bool Refused { get; set; }
        // Алхимик не изготавливает
        public bool NotMade { get; set; }
        // Через сколько секунд после первого «привета» отвечает мастер телепортации
        public double MasterLate { get; set; }
        private DateTime? _opensAt;
        public List<string> Log { get; } = [];
        private int _seen;

        private DateTimeOffset Now => new(World.Time);

        private void Change(uint tid, int by)
        {
            var have = World.Bag.Where(i => i.Tid == tid).Sum(i => i.Count) + by;
            Assert.True(have >= 0, $"{World.Name}: не хватает {tid}");
            World.Bag.RemoveAll(i => i.Tid == tid);
            if (have > 0)
                World.Bag.Add(new InventoryItem(Enumerable.Range(0, 99).First(n => World.Bag.All(i => i.Slot != n)), tid, 0, have, null, null));
        }

        public void Server()
        {
            for (; _seen < Actions.Calls.Count; _seen++)
            {
                var call = Actions.Calls[_seen].Split(' ');
                if (call[0] is "buy" or "make" or "accept-task" or "return-task" or "teleport")
                    calls.Add($"{World.Name} {call[0]} {call[1]}");
                switch (call[0])
                {
                    case "npc-hello" when MasterLate > 0 && masters.Any(m => m.At.HorizontalDistanceTo(World.Position) < 6):
                        _opensAt ??= World.Time.AddSeconds(MasterLate);
                        break;
                    case "npc-hello": World.NpcDialogOpen = true; break;
                    case "npc-back": World.NpcDialogOpen = false; break;
                    case "teleport":
                        Assert.True(World.NpcDialogOpen, $"{World.Name}: телепорт без окна мастера");
                        World.Position = masters.SelectMany(m => m.Points).First(p => p.Index == int.Parse(call[1])).Position;
                        break;
                    case "buy":
                        foreach (var x in call.Skip(1).Select(g => g.Split('@', 'x')))
                        {
                            Change(uint.Parse(x[0]), int.Parse(x[2]));
                            World.Money -= 530 * int.Parse(x[2]);
                        }
                        break;
                    case "make" when NotMade: break;
                    case "make":
                        var (recipe, count) = (int.Parse(call[1].Split('x')[0]), int.Parse(call[1].Split('x')[1]));
                        var chain = Jade.Craft!.Chains.First(c => c.Recipes.Contains(recipe));
                        var from = chain.Recipes.ToList().IndexOf(recipe);
                        Change(chain.Tids[from], -3 * count);
                        Change(chain.Tids[from + 1], count);
                        break;
                    case "accept-task" when int.Parse(call[1]) is var id:
                        Assert.Equal(0u, Actions.QuestCheckAnswers[id]);
                        World.Quests = id == After ? [.. World.Quests!, Talk() with { TakenAt = Now }] : [.. World.Quests!, Top(id), give(id) with { TakenAt = Now }];
                        Today.Add(id);
                        break;
                    case "return-task" when int.Parse(call[1]) is var part:
                        if (Refused)
                            break;
                        if (part == After)
                            World.Quests = World.Quests!.Where(q => q.Id != part).ToList();
                        else if (Jade.VariantOf(part - 1) is { } given)
                        {
                            foreach (var tid in given.Items)
                                Change(tid, -1);
                            World.Quests = [.. World.Quests!.Where(q => q.Id != part), Reward(part - 1) with { TakenAt = Now }];
                        }
                        else
                        {
                            Assert.True(World.Quests!.Single(q => q.Id == part).TakenAt!.Value.AddSeconds(600) <= Now, $"{World.Name}: награда рано");
                            World.Quests = World.Quests!.Where(q => q.Id != part && q.Id != part - 2).ToList();
                        }
                        break;
                }
            }
            if (_opensAt <= World.Time)
                (World.NpcDialogOpen, _opensAt) = (true, null);
            Rules();
        }

        // «Можно взять»: взят — 3, сегодня уже был — 21, рядом по уровню взят или был — 23, мал уровень — 7, перерос — 8
        private void Rules()
        {
            bool Has(int id) => World.Quests!.Any(q => q.Id == id);
            Actions.QuestCheckAnswers.Clear();
            foreach (var id in Jade.Ids)
                Actions.QuestCheckAnswers[id] = Jade.LevelOf(id) > World.Level ? 7u : Jade.LevelOf(id) < World.Level ? 8u : Has(id) ? 3u : Today.Contains(id) ? 21u
                    : Jade.Ids.Any(x => Jade.LevelOf(x) is var l && l < World.Level && l >= World.Level - 5 && (Has(x) || Today.Contains(x))) ? 23u : 0u;
            Actions.QuestCheckAnswers[After] = Has(After) ? 3u : Today.Contains(After) ? 6u : 0u;
            World.AvailableQuests = [.. Jade.Ids.Append(After).Where(id => Actions.QuestCheckAnswers[id] == 0).Select(id => id == After ? Talk() : Top(id))];
        }
    }

    private sealed class ListSink(List<string> entries) : ILogSink
    {
        public void Write(LogEntry entry) => entries.Add(entry.Message);
    }

    private Hero Add(string nick, int level, int money = 3000000)
    {
        var world = new FakeWorld { Name = nick, Wid = 0x100u * (uint)(_heroes.Count + 1), Level = level, BagSlots = 30, Money = money, Quests = [], NpcDialogOpen = false };
        var npcs = Places.Select(p => (p.Key, p.Value)).Concat(_moreGivers.Select(x => (GiverTid, x))).Concat(_masters.Select(m => (m.Tid, m.At.X)));
        foreach (var ((tid, x), n) in npcs.Select((p, n) => (p, (uint)n << 16)))
            world.Npcs.Add(new(n + (uint)(0x5000 + tid), n + (uint)(0x5000 + tid), NpcKind.Npc, NpcState.Standing, 0, new Position(x, 0, 0), $"NPC {tid}", 0) { Tid = tid });
        var actions = new FakeActions { Capabilities = Capabilities.All.Without(Capability.RemoteBuy, "тест") };
        var settings = new BotSettings();
        settings.Pet.Enabled = false;
        (settings.Potions.MpPercent, settings.Potions.HpPercent) = (0, 0);
        world.AddSkill(settings.Combat.AttackSkillId);
        var vendor = new Vendor(VendorTid, "Торговец", new Position(Places[VendorTid], 0, 0),
            Jade.Craft!.Chains.Select((c, i) => new ShopGood(2, "III", i, 72 + i, c.Tids[0], "яшма")).ToList()) { Service = 2673 };
        var hero = new Hero(world, actions, _calls, Give, _masters);
        hero.Brain = BotModes.Create(BotMode.LevelUp,
            new ActionRunner(new GameControl(actions, requests: new WorldRequests(), driver: _drivers[nick] = new FakeDriver(actions, world) { Teleport = true }), NullLogger.Instance),
            new ClassSkills(), settings, new Logger().AddSink(new ListSink(hero.Log)).For("мозг"), random: new Random(1),
            quests: new QuestGuide(new GuidePoints(Places.ToDictionary(p => p.Key, p => new[] { p.Value }.Concat(p.Key == GiverTid ? _moreGivers : []).Select(x => new Position(x, 0, 0)).ToList())))
            {
                Chains = () => hero.Unread ? null : new QuestChains([]), Card = Card, Queue = _ => new QuestQueue(), GroupQueue = _ => _queue, Prepared = [Jade], CanMake = true,
                Makers = (_, _) => [new ServiceNpc(MakerTid, "Алхимик", new Position(Places[MakerTid], 0, 0))],
            }, groups: _groups, team: _team, land: FakeLand.Flat(), alert: _alerts.Add, vendors: _ => [vendor], masters: _ => _masters);
        hero.Brain.StopRequested += reason => hero.Stopped ??= reason;
        _heroes.Add(hero);
        _groups.SetGroups([new GroupInfo { Id = 1, Server = "comeback146", Members = _heroes.Select(h => h.World.Name).ToList(), WaitMinutes = _waitMinutes }]);
        return hero;
    }

    private void Row(int id) => _queue.Add(id, false, r => [r.Id], i => $"{i}");

    // До остановки всех или пока не выполнится условие
    private void Run(Func<bool>? until = null, int ticks = 4000)
    {
        for (var i = 0; i < ticks && _heroes.Any(h => h.Stopped is null) && until?.Invoke() != true; i++)
            foreach (var h in _heroes)
            {
                var journal = h.World.Quests;
                if (h.Blank)
                    h.World.Quests = [];
                h.Server();
                h.World.Wait(0.5);
                if (!h.Offline && h.Stopped is null)
                    h.Brain.Tick(h.World.Snapshot());
                if (h.Blank)
                    h.World.Quests = journal;
            }
        foreach (var h in _heroes)
            h.Server();
    }

    private int At(string call) => _calls.IndexOf(call) is var i and >= 0 ? i : throw new Xunit.Sdk.XunitException($"нет «{call}»: {string.Join(", ", _calls)}; {string.Join(" | ", _heroes.Select(h => $"{h.World.Name}: {h.Brain.Status} {h.Stopped}"))}");
    private bool Did(string start) => _calls.Any(c => c.StartsWith(start));

    // 45, 52 и 79: камни у каждого свои; взяли все — отдают все — награда у всех; строка закрыта после последнего
    [Fact]
    public void ThreeLevels_OwnStones_StagesTogether_RowClosedAfterLast()
    {
        int[] levels = [45, 52, 79];
        string[] nicks = ["Альфа", "Бета", "Гамма"];
        foreach (var (nick, level) in nicks.Zip(levels, (n, l) => (n, l)))
            Add(nick, level);
        Row(Jade.Ids.First());
        var closed = -1;

        Run(() =>
        {
            if (closed < 0 && _queue.State.Rows.Count == 0)
                closed = _calls.Count;
            return false;
        });

        var take = nicks.Select((n, i) => At($"{n} accept-task {IdAt(levels[i])}")).ToList();
        var give = nicks.Select((n, i) => At($"{n} return-task {IdAt(levels[i]) + 1}")).ToList();
        var reward = nicks.Select((n, i) => At($"{n} return-task {IdAt(levels[i]) + 2}")).ToList();
        Assert.All(nicks, n => Assert.Single(_calls, c => c.StartsWith($"{n} buy")));
        Assert.True(take.Max() < give.Min(), string.Join(", ", _calls));
        Assert.True(give.Max() < reward.Min(), string.Join(", ", _calls));
        Assert.True(closed > reward.Max());
        Assert.Equal(1, _queue.DoneCount);
        Assert.Equal(3, reward.Count);
        Assert.Contains("Очередь пройдена: сделано строк 1", Assert.Single(_alerts));
    }

    // Нет денег у одного: строка отложена у всех с причиной, другая строка идёт; деньги появились — ожила и закрылась после последнего
    [Fact]
    public void OneHasNoMoney_RowWaitsForAll_OtherRowGoes_ThenComesAlive()
    {
        Add("Альфа", 45);
        var beta = Add("Бета", 52, money: 100);
        Row(Jade.Ids.First());
        Row(After);
        string? note = null;

        Run(() =>
        {
            note = _queue.Notes.Values.FirstOrDefault(n => n.Contains("монет")) ?? note;
            return Did($"Альфа accept-task {After}");
        });
        Assert.DoesNotContain(_calls, c => c.Contains("buy") || c.Contains($"accept-task {IdAt(45)}"));
        Assert.Contains("Бета: нужно ", note);
        beta.World.Money = 3000000;
        Run();

        At($"Альфа return-task {IdAt(45) + 2}");
        At($"Бета return-task {IdAt(52) + 2}");
        Assert.Empty(_queue.State.Rows);
    }

    // Один сегодня уже сделал, второй ниже 30, третий перерос: строку не держат, не добывают и ходят с тем, кому она нужна
    [Fact]
    public void DoneToday_TooYoung_Overgrown_Help_DoNotHoldRow()
    {
        Add("Альфа", 45).Today.Add(IdAt(45));
        Add("Бета", 25);
        Add("Гамма", 100);
        Add("Дельта", 52);
        Row(Jade.Ids.First());
        var roles = new HashSet<string>();
        var near = 0;

        Run(() =>
        {
            if (_team.Current("1") is { } task)
            {
                roles.UnionWith(task.Candidate.Roles.Where(r => r.Nick != "Дельта").Select(r => $"{r.Nick} {r.Text}"));
                near += task.Step.Kind == QuestStepKind.TurnIn && _heroes.All(h => h.World.Position.HorizontalDistanceTo(task.At) < 60) ? 1 : 0;
            }
            return false;
        });

        At($"Дельта return-task {IdAt(52) + 2}");
        Assert.All(_calls, c => Assert.StartsWith("Дельта", c));
        Assert.Contains(roles, r => r.StartsWith("Альфа помогает"));
        Assert.Contains("Бета помогает (мал уровень)", roles);
        Assert.Contains("Гамма помогает (уровень выше нужного)", roles);
        Assert.True(near > 0);
        Assert.Empty(_queue.State.Rows);
        Assert.Equal(1, _queue.DoneCount);
    }

    // Все сегодня уже сделали — строка закрывается; никому не по уровню — остаётся с причиной, группа встаёт
    [Theory]
    [InlineData(45, 52, true)]
    [InlineData(25, 28, false)]
    public void NobodyNeedsRow(int first, int second, bool closed)
    {
        foreach (var h in new[] { Add("Альфа", first), Add("Бета", second) })
            if (h.World.Level >= 30)
                h.Today.Add(IdAt(h.World.Level));
        Row(Jade.Ids.First());

        Run();

        Assert.Empty(_calls);
        Assert.Equal(closed ? 0 : 1, _queue.State.Rows.Count);
        Assert.Contains(closed ? "Очередь пройдена" : "никому в группе не по уровню", _heroes[0].Stopped);
    }

    // Пока у кого-то идут 10 минут, группа делает другую строку; награду забирают, когда готово у всех
    [Fact]
    public void Waiting_OtherRowGoes_RewardWhenAllReady()
    {
        Add("Альфа", 45);
        Add("Бета", 52);
        Row(Jade.Ids.First());
        Row(After);
        string? note = null;

        Run(() =>
        {
            note = _queue.Notes.Values.FirstOrDefault(n => n.Contains("ждёт до")) ?? note;
            return false;
        });

        foreach (var (nick, level) in new[] { ("Альфа", 45), ("Бета", 52) })
            Assert.InRange(At($"{nick} return-task {After}"), At($"{nick} return-task {IdAt(level) + 1}"), At($"{nick} return-task {IdAt(level) + 2}"));
        Assert.Contains("ждёт до", note);
        Assert.Empty(_queue.State.Rows);
        Assert.Single(_alerts);
    }

    // Вылетел в ожидании: вернулся в срок — забирают вместе; не вернулся — группа встаёт, строка остаётся
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DroppedWhileWaiting(bool back)
    {
        Add("Альфа", 45);
        var beta = Add("Бета", 52);
        Row(Jade.Ids.First());
        Run(() => Did($"Альфа return-task {IdAt(45) + 1}") && Did($"Бета return-task {IdAt(52) + 1}"));
        Run(ticks: 20);

        beta.Offline = true;
        Run(ticks: 600);
        Assert.Null(_heroes[0].Stopped);
        beta.Offline = !back;
        Run(() => !back && _heroes[0].Stopped is not null);

        Assert.Equal(back, Did($"Альфа return-task {IdAt(45) + 2}"));
        Assert.Equal(back ? 0 : 1, _queue.State.Rows.Count);
        if (!back)
            Assert.Contains("Бета", _heroes[0].Stopped);
    }

    // Старый вариант взят на прошлом уровне и ждёт, игра даёт и новый: группа делает оба
    [Fact]
    public void OldVariantTaken_GroupDoesBoth()
    {
        var alpha = Add("Альфа", 46);
        Add("Бета", 60);
        alpha.World.Quests = [Top(IdAt(40)), Reward(IdAt(40)) with { TakenAt = new DateTimeOffset(alpha.World.Time) }];
        Row(Jade.Ids.First());

        Run();

        At($"Альфа return-task {IdAt(40) + 2}");
        At($"Альфа return-task {IdAt(46) + 2}");
        At($"Бета return-task {IdAt(60) + 2}");
        Assert.Empty(_queue.State.Rows);
    }

    // Торговец не принял у одного: остальные отдают, потом строка ждёт его у всех с причиной; приняли — награда у всех
    [Fact]
    public void TraderRefusesOne_OthersHandIn_ThenRowWaitsForHim()
    {
        Add("Альфа", 45).Refused = true;
        Add("Бета", 52);
        Row(Jade.Ids.First());

        Run(() => _queue.Stuck.Count > 0);
        Run(ticks: 20);
        At($"Бета return-task {IdAt(52) + 1}");
        Assert.Contains("Альфа", _queue.Notes.Values.Single());
        Assert.Null(_heroes[1].Stopped);
        _heroes[0].Refused = false;
        Run();

        At($"Альфа return-task {IdAt(45) + 2}");
        At($"Бета return-task {IdAt(52) + 2}");
        Assert.Empty(_queue.State.Rows);
    }

    // Все уже сделали, но у одного список заданий ещё не готов: строка не закрывается, пока он не прочитан
    [Fact]
    public void UnreadList_RowNotClosed()
    {
        foreach (var (nick, level) in new[] { ("Альфа", 45), ("Бета", 52) })
            Add(nick, level).Today.Add(IdAt(level));
        _heroes[1].Unread = true;
        Row(Jade.Ids.First());

        Run(ticks: 60);
        Assert.Single(_queue.State.Rows);
        Assert.All(_heroes, h => Assert.Null(h.Stopped));
        _heroes[1].Unread = false;
        Run();

        Assert.Empty(_queue.State.Rows);
        Assert.Empty(_calls);
    }

    // Один сегодня уже сделал, второй ждёт награду и перезашёл: пока его журнал пуст, строку не закрывают
    [Fact]
    public void RelogWhileOthersDone_RowKept_RewardTaken()
    {
        Add("Альфа", 45).Today.Add(IdAt(45));
        var beta = Add("Бета", 52);
        Row(Jade.Ids.First());
        Run(() => Did($"Бета return-task {IdAt(52) + 1}"));
        Run(ticks: 40);

        beta.Blank = true;
        Run(ticks: 8);
        Assert.Single(_queue.State.Rows);
        beta.Blank = false;
        Run();

        At($"Бета return-task {IdAt(52) + 2}");
        Assert.Empty(_queue.State.Rows);
    }

    // У одного 10 минут уже идут, другой ещё не взял: второй берёт и отдаёт камни сразу, а не после первого; награда — вместе
    [Fact]
    public void OneWaits_OtherHasNotTaken_GoesAtOnce()
    {
        var alpha = Add("Альфа", 45);
        Add("Бета", 52);
        var start = alpha.World.Time;
        alpha.World.Quests = [Top(IdAt(45)), Reward(IdAt(45)) with { TakenAt = new DateTimeOffset(start) }];
        alpha.Today.Add(IdAt(45));
        Row(Jade.Ids.First());

        Run(() => Did($"Бета return-task {IdAt(52) + 1}"));
        At($"Бета return-task {IdAt(52) + 1}");
        Assert.True(alpha.World.Time < start.AddMinutes(5), $"прошло {alpha.World.Time - start}");
        Run();

        At($"Альфа return-task {IdAt(45) + 2}");
        At($"Бета return-task {IdAt(52) + 2}");
        Assert.Empty(_queue.State.Rows);
    }

    // У вариантов разные торговцы, второй идёт к своему дольше: первый успел отдать камни — второй отдаёт своему, а не стоит у чужого
    [Theory]
    [InlineData(35, 45)]
    [InlineData(45, 35)]
    public void DifferentTraders_SecondLate_GoesToOwn(int first, int second)
    {
        _olderTrader = OtherTrader;
        Add("Альфа", first);
        var beta = Add("Бета", second);
        Row(Jade.Ids.First());
        Run(() =>
        {
            var late = _team.Current("1") is { Step.Kind: QuestStepKind.TurnIn } && !Did("Альфа return-task");
            _drivers["Бета"].Teleport = !late;
            if (late)
                beta.World.Position = new Position(300, 0, 0);
            return false;
        });

        Assert.Empty(_queue.State.Rows);
        Assert.Contains($"Бета return-task {IdAt(second) + 1}", _calls);
    }

    // Алхимик далеко, к нему — телепортом: мастер в 10 м. Квест дают в двух местах: у алхимика и там, куда со старта быстрее всего
    private void FarMaker()
    {
        (Places[MakerTid], Places[TraderTid], Places[GiverTid]) = (3000, 3060, 3150);
        _moreGivers.Add(-3000);
        _masters.Add(new TeleportMaster(4000, "Мастер", new Position(10, 0, 0),
            [new TeleportPoint(1, 7, "Город алхимика", new Position(2900, 0, 0), 500), new TeleportPoint(2, 8, "Другой город", new Position(-2990, 0, 0), 1000)]));
    }

    private void Fill(Hero hero, int level)
    {
        foreach (var tid in Jade.VariantAt(level)!.Items)
            hero.World.Bag.Add(new InventoryItem(hero.World.Bag.Count, tid, 0, 1, null, null));
    }

    // Весь поход группой: у одного камни готовы, другому изготовить у далёкого алхимика — по дороге телепорт, окно мастера открыл сам
    // автопуть. Место квеста выбирают, когда камни готовы, и от алхимика: в другой город не летит никто
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MakerFar_TeleportOnTheWay_ThenAllGoToGiverNearMaker(bool makerLeads)
    {
        FarMaker();
        foreach (var nick in makerLeads ? new[] { "Бета", "Альфа" } : ["Альфа", "Бета"])
        {
            var hero = Add(nick, nick == "Бета" ? 52 : 45);
            hero.World.OpenWaypoints = [7, 8];
            if (nick == "Альфа")
                Fill(hero, 45);
        }
        Row(Jade.Ids.First());

        Run();

        var made = _calls.FindLastIndex(c => c.StartsWith("Бета make"));
        Assert.True(made > At("Бета teleport 1"), string.Join(", ", _calls));
        // Первый ждёт камней, а не летит заранее
        Assert.True(At("Альфа teleport 1") > made, string.Join(", ", _calls));
        Assert.DoesNotContain(_calls, c => c.EndsWith("teleport 2"));
        At($"Альфа return-task {IdAt(45) + 2}");
        At($"Бета return-task {IdAt(52) + 2}");
        Assert.Empty(_queue.State.Rows);
    }

    // Мастер ответил, когда бот уже отчаялся (три «привета») и ждёт перед новой попыткой: окно всё равно своё, поход продолжается
    [Theory]
    [InlineData(6)]
    [InlineData(14)]
    [InlineData(15)]
    [InlineData(16)]
    [InlineData(17)]
    public void MasterAnswersLate_WindowIsOurs(double seconds)
    {
        FarMaker();
        foreach (var (nick, level) in new[] { ("Альфа", 45), ("Бета", 52) })
            Add(nick, level).World.OpenWaypoints = [7, 8];
        Fill(_heroes[0], 45);
        _heroes[1].MasterLate = seconds;
        Row(Jade.Ids.First());

        Run();

        At($"Бета return-task {IdAt(52) + 2}");
        Assert.Empty(_queue.State.Rows);
    }

    // «Стоп» посреди разговора: окно, которое открыл бот, он закрывает
    [Theory]
    [InlineData(4000)]
    [InlineData(VendorTid)]
    [InlineData(MakerTid)]
    public void StopWhileTalking_ClosesOwnWindow(int npc)
    {
        FarMaker();
        var hero = Add("Альфа", 45);
        Fill(Add("Бета", 52), 52);
        hero.World.OpenWaypoints = [7, 8];
        Row(Jade.Ids.First());
        var at = npc == 4000 ? 10 : Places[npc];
        // Окно прошлого разговора закрылось, этого — открылось
        foreach (var open in new[] { false, true })
            Run(() => hero.World.NpcDialogOpen == open && Math.Abs(hero.World.Position.X - at) < 5);
        hero.Brain.Tick(hero.World.Wait(0.25).Snapshot());
        Assert.True(hero.World.NpcDialogOpen);
        var before = hero.Actions.Calls.Count;

        hero.Brain.Reset();

        Assert.Contains("npc-back", hero.Actions.Calls.Skip(before));
    }

    // «Стоп», а окно открыл игрок: до «Старт» или после разговора бота — не трогаем
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Stop_KeepsPlayerWindow(bool fromStart)
    {
        var hero = Add("Альфа", 45);
        hero.World.NpcDialogOpen = fromStart;
        Fill(Add("Бета", 52), 52);
        Row(Jade.Ids.First());
        if (!fromStart)
        {
            Run(() => Did("Альфа accept-task"));
            Run(() => hero.World.NpcDialogOpen == false);
            hero.Brain.Tick(hero.World.Wait(0.25).Snapshot());
            hero.World.NpcDialogOpen = true;
        }
        hero.Brain.Tick(hero.World.Wait(0.25).Snapshot());
        var before = hero.Actions.Calls.Count;

        hero.Brain.Reset();

        Assert.DoesNotContain("npc-back", hero.Actions.Calls.Skip(before));
    }

    // Изготовить не вышло: тот, кто ждал его камней, не ждёт вечно: группа встаёт с причиной
    [Fact]
    public void MakerFails_OtherDoesNotWaitForever()
    {
        FarMaker();
        foreach (var (nick, level) in new[] { ("Альфа", 45), ("Бета", 52) })
            Add(nick, level).World.OpenWaypoints = [7, 8];
        Fill(_heroes[0], 45);
        _heroes[1].NotMade = true;
        Row(Jade.Ids.First());

        Run(() => _queue.Stuck.Count > 0);
        Run();

        Assert.All(_heroes, h => Assert.Contains("добыть камни не вышло 3 раза подряд", h.Stopped));
    }

    // Окно NPC открыл игрок: ждём недолго, потом строка отложена у всех с причиной и идёт другая (её разговор окно закроет — камни
    // оживают); другой нет — группа встаёт и говорит почему
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PlayerWindowOpen_RowPutOffWithReason(bool other)
    {
        const string why = "отложено у всей группы — Альфа: открыто окно NPC — закройте его в игре";
        Add("Альфа", 45).World.NpcDialogOpen = true;
        Fill(Add("Бета", 52), 52);
        Row(Jade.Ids.First());
        if (other)
            Row(After);

        Run(ticks: 40);
        Assert.DoesNotContain(_calls, c => c.StartsWith("Альфа"));
        Assert.Contains("открыто окно NPC", _heroes[0].Brain.Status);
        Run();

        Assert.Contains(_heroes[0].Log, m => m.Contains(why));
        Assert.Contains(_heroes[0].Log, m => m.StartsWith("Открыто окно NPC, открыл его не я"));
        if (other)
        {
            Assert.True(At($"Альфа accept-task {After}") < _calls.FindIndex(c => c.StartsWith("Альфа buy")));
            At($"Альфа return-task {IdAt(45) + 2}");
            Assert.Empty(_queue.State.Rows);
        }
        else
            Assert.Contains(why, _heroes[0].Stopped);
    }
}
