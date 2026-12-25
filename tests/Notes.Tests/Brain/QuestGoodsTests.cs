using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.Brain;
using Notes.Core.Brain.Group;
using Notes.Core.Brain.Quests;
using Notes.Core.Brain.Team;
using Notes.Core.Calls;
using Notes.Core.GameFiles;
using Notes.Core.Logging;
using Notes.Core.Profiles;
using Notes.Core.Settings;
using Notes.Core.World;
using Notes.Tests.Fakes;
using Xunit;

namespace Notes.Tests.Brain;

/// <summary>
/// Предмет задания продаёт NPC: дешёвое бот покупает сам — ровно сколько не хватает, второй раз не платит, запас денег не трогает;
/// дорогое — строка застряла с советом, после ручной покупки идёт дальше. В группе каждый покупает себе.
/// </summary>
public class QuestGoodsTests
{
    private const int Collect = 500, TakeWith = 600, Elder = 2206, VendorTid = 3853, OtherVendor = 3854;
    private const uint Trough = 3863, Water = 8796, Book = 9000, Fame = 9001;

    private readonly Dictionary<int, QuestCard> _cards = [];
    private readonly QuestQueue _queue = new();
    private readonly TeamBoard _team = new();
    private readonly GroupBoard _groups = new();
    private readonly List<Hero> _heroes = [];
    private readonly List<string> _alerts = [];
    private readonly List<QuestLink> _links = [];
    private readonly List<Vendor> _vendors = [new(VendorTid, "Мастер", new Position(60, 0, 0),
    [
        Good(0, Trough, 2100), Good(1, Water, 53), Good(2, Book, 10_500), Good(3, Fame, 100) with { NeedsMore = true }, Good(4, 9002, null),
    ])];

    private sealed class Hero
    {
        public FakeWorld World { get; init; } = null!;
        public FakeActions Actions { get; } = new() { Capabilities = Capabilities.All.Without(Capability.RemoteBuy, "тест") };
        public BotSettings Settings { get; } = new();
        public QuestGuide Guide { get; set; } = null!;
        public IBotRunner? Brain { get; set; }
        public string? Stopped { get; set; }
        /// <summary>Что делает сервер с покупкой: отдать вещи, взять деньги.</summary>
        public (bool Give, bool Charge) Buying { get; set; } = (true, true);
        /// <summary>Во сколько раз сервер берёт больше расчёта.</summary>
        public double Markup { get; set; } = 1;
        public int Seen { get; set; }
        public List<string> Buys => Actions.Calls.Where(c => c.StartsWith("buy")).ToList();
        public void Put(uint tid, int count) => World.Bag.Add(new InventoryItem(World.Bag.Count, tid, 0, count, null, null));
    }

    private static ShopGood Good(int index, uint tid, int? cost) => new(0, "I", index, index, tid, $"вещь {tid}") { Cost = cost };

    private Hero Add(string nick = "Альфа", int money = 100_000)
    {
        var world = new FakeWorld { Name = nick, Wid = 0x100u * (uint)(_heroes.Count + 1), Level = 40, BagSlots = 30, Money = money, Quests = [], QuestsDone = [], AvailableQuests = [], NpcDialogOpen = false };
        foreach (var (tid, x) in new[] { (Elder, 150f), (VendorTid, 60f) })
            world.Npcs.Add(new((uint)(0x5000 + tid), (uint)(0x5000 + tid), NpcKind.Npc, NpcState.Standing, 0, new Position(x, 0, 0), $"NPC {tid}", 0) { Tid = tid });
        var hero = new Hero { World = world };
        hero.Settings.Pet.Enabled = false;
        (hero.Settings.Potions.MpPercent, hero.Settings.Potions.HpPercent) = (0, 0);
        world.AddSkill(hero.Settings.Combat.AttackSkillId);
        hero.Guide = new QuestGuide(new GuidePoints(new Dictionary<int, List<Position>> { [Elder] = [new Position(150, 0, 0)] }))
        {
            Card = id => _cards.TryGetValue(id, out var card) ? card : null, Queue = _ => _queue, GroupQueue = _ => _queue, Chains = () => new QuestChains(_links),
            Journal = () => world.Quests, ItemName = tid => tid == Water ? "Чистая вода" : null,
        };
        _heroes.Add(hero);
        Start(hero);
        if (_heroes.Count > 1)
            _groups.SetGroups([new GroupInfo { Id = 1, Server = "comeback146", Members = _heroes.Select(h => h.World.Name).ToList() }]);
        return hero;
    }

    private void Start(Hero hero)
    {
        hero.Stopped = null;
        hero.Brain = BotModes.Create(BotMode.LevelUp,
            new ActionRunner(new GameControl(hero.Actions, requests: new WorldRequests(), driver: new FakeDriver(hero.Actions, hero.World) { Teleport = true }), NullLogger.Instance),
            new ClassSkills(), hero.Settings, NullLogger.Instance, random: new Random(1), quests: hero.Guide, groups: _groups, team: _team,
            land: FakeLand.Flat(), alert: _alerts.Add, vendors: _ => _vendors);
        hero.Brain.StopRequested += reason => hero.Stopped ??= reason;
    }

    private QuestInfo Gather(params (uint Tid, int Need)[] items)
    {
        var q = new QuestInfo(Collect, "Слёзы неба", 0, QuestGoals.Collect, Elder, [], items.Select(i => new QuestTarget(i.Tid, i.Need, null)).ToList()) { GiverNpc = Elder };
        _cards[Collect] = new QuestCard(q) { ByNpc = true, RecordsDone = true };
        _queue.Add(Collect, false, r => [r.Id], id => $"{id}");
        return q;
    }

    private void Run(int ticks, Func<bool>? until = null)
    {
        for (var i = 0; i < ticks && until?.Invoke() != true; i++)
            foreach (var h in _heroes)
            {
                Server(h);
                h.World.Wait(0.5);
                if (h.Stopped is null)
                    h.Brain!.Tick(h.World.Snapshot());
            }
    }

    private void Server(Hero h)
    {
        for (; h.Seen < h.Actions.Calls.Count; h.Seen++)
        {
            var call = h.Actions.Calls[h.Seen].Split(' ');
            if (call[0] == "npc-hello")
                h.World.NpcDialogOpen = true;
            else if (call[0] == "npc-back")
                h.World.NpcDialogOpen = false;
            else if (call[0] == "buy")
                foreach (var x in call.Skip(1).Select(g => g.Split('@', 'x')))
                {
                    if (h.Buying.Give)
                        h.Put(uint.Parse(x[0]), int.Parse(x[2]));
                    if (h.Buying.Charge)
                        h.World.Money -= (int)(_vendors[0].Goods.First(g => g.Tid == uint.Parse(x[0])).Cost!.Value * h.Markup) * int.Parse(x[2]);
                }
            else if (call[0] == "use")
                h.World.Consume(int.Parse(call[1]));
        }
    }

    private static bool GoesToElder(Hero h) => h.World.Position.HorizontalDistanceTo(new Position(150, 0, 0)) < 15;

    // Цена сервера: +5 %, вверх до 10 монет от 100 и до 100 от 1000 (первые две сверены с открытой лавкой)
    [Theory]
    [InlineData(2000, 2100)]
    [InlineData(500, 530)]
    [InlineData(50, 53)]
    [InlineData(160, 170)]
    [InlineData(400, 420)]
    [InlineData(435, 460)]
    public void Charge(int price, int coins) => Assert.Equal(coins, QuestGoods.Charge(price));

    // Сам — только за монеты, с известной ценой, и всё нужное число дешевле предела
    [Theory]
    [InlineData(Trough, 1, true)]
    [InlineData(Trough, 4, true)]
    [InlineData(Trough, 5, false)]
    [InlineData(Book, 1, false)]
    [InlineData(Fame, 1, false)]
    [InlineData(9002u, 1, false)]
    [InlineData(7777u, 1, false)]
    public void Buys(uint tid, int need, bool buys) => Assert.Equal(buys, new QuestGoods(_vendors).Buys(tid, need));

    [Fact]
    public void Limit_is_exclusive()
    {
        var goods = new QuestGoods([_vendors[0] with { Goods = [Good(0, 1, 5000), Good(1, 2, 4999)] }]);
        Assert.False(goods.Buys(1, 2));
        Assert.True(goods.Buys(2, 2));
    }

    // Недостающее с учётом сумки — одним разговором, потом сдавать
    [Fact]
    public void Buys_only_missing_in_one_talk_then_turns_in()
    {
        var h = Add();
        h.World.Quests = [Gather((Trough, 1), (Water, 5))];
        h.Put(Water, 2);

        Run(80, () => GoesToElder(h));

        Assert.Equal([$"buy {Trough}@0x1 {Water}@1x3"], h.Buys);
        Assert.True(GoesToElder(h));
        Assert.Empty(_queue.Stuck);
    }

    // Денег на покупку хватает, но не сверх запаса «Оставлять денег» — строка ждёт с причиной; деньги появились — покупает
    [Fact]
    public void Keeps_reserve()
    {
        var h = Add(money: 5000);
        h.Settings.Develop.KeepMoney = 3000;
        Start(h);
        h.World.Quests = [Gather((Trough, 1))];
        _queue.Add(999, false, r => [r.Id], id => $"{id}");
        _queue.MarkStuck(999, "тест", h.World.Snapshot().Time);

        Run(6);
        Assert.Empty(h.Buys);
        Assert.Contains("нужно 2 100 монет сверх запаса 3 000", _queue.Notes[Collect]);

        h.World.Money = 5100;
        Run(40, () => h.Buys.Count > 0);
        Assert.Single(h.Buys);
    }

    [Fact]
    public void Full_bag_waits_with_reason()
    {
        var h = Add();
        h.World.BagSlots = 1;
        h.Put(1, 1);
        h.World.Quests = [Gather((Trough, 1))];

        Run(20);

        Assert.Empty(h.Buys);
        Assert.Contains("нет места в сумке", h.Stopped);
    }

    // Торговца нет на месте, другого нет — строка ждёт с причиной, бот не встаёт и через паузу идёт снова: вернулся — покупает
    [Fact]
    public void Absent_vendor_is_tried_again()
    {
        var h = Add();
        var vendor = h.World.Npcs.Single(n => n.Tid == VendorTid);
        h.World.Npcs.Remove(vendor);
        h.World.Quests = [Gather((Trough, 1))];

        Run(80);
        Assert.Empty(h.Buys);
        Assert.Null(h.Stopped);
        Assert.Contains("торговца нет на месте или к нему не дойти", _queue.Stuck[Collect].Why);

        h.World.Npcs.Add(vendor);
        Run(800, () => GoesToElder(h));
        Assert.Single(h.Buys);
        Assert.True(GoesToElder(h));
    }

    // Торговца так и нет — после третьего раза стоп с причиной; новый «Старт» пробует снова
    [Fact]
    public void Vendor_never_came_stops_and_start_tries_again()
    {
        var h = Add();
        var vendor = h.World.Npcs.Single(n => n.Tid == VendorTid);
        h.World.Npcs.Remove(vendor);
        h.World.Quests = [Gather((Trough, 1))];

        Run(1600, () => h.Stopped is not null);
        Assert.Contains("торговца нет на месте", h.Stopped);
        Assert.Contains("нажмите «Старт»", h.Stopped);

        h.World.Npcs.Add(vendor);
        _queue.Started();
        Start(h);
        Run(60, () => h.Buys.Count > 0);
        Assert.Single(h.Buys);
    }

    // Нужную заданию банку не пьём, если есть другая или лишняя такая же
    [Theory]
    [InlineData(5, 3, "use 1")]
    [InlineData(6, 0, "use 0")]
    public void Drinks_spare_not_needed(int water, int other, string call)
    {
        var h = Thirsty(hp: 100);
        h.World.Quests = [Gather((Water, 5), (Book, 1))];
        h.World.AddPotion(0, Water, water, hp: 100, mp: 100);
        if (other > 0)
            h.World.AddPotion(1, 777, other, hp: 300);

        Run(10, () => h.Actions.Calls.Count > 0);

        Assert.Equal(call, h.Actions.Calls.First());
    }

    // Другой банки HP нет — пьём и нужную, но заново не покупаем, пока других нет: иначе «выпил — купил» по кругу
    [Fact]
    public void Drinks_last_needed_but_does_not_buy_in_circle()
    {
        var h = Thirsty(hp: 100);
        h.World.Quests = [Gather((Water, 5))];
        h.World.AddPotion(0, Water, 5, hp: 100);

        Run(10, () => h.Actions.Calls.Contains("use 0"));
        Assert.Contains("use 0", h.Actions.Calls);
        Server(h);
        h.World.Hp = 500;
        Run(8);
        Assert.Empty(h.Buys);
        Assert.Contains("«Чистая вода» пришлось выпить", _queue.Notes[Collect]);

        h.World.AddPotion(7, 777, 3, hp: 300);
        Run(60, () => h.Buys.Count > 0);
        Assert.Equal([$"buy {Water}@1x1"], h.Buys);
    }

    // Нужную банку MP не пьём вовсе
    [Fact]
    public void Needed_mana_potion_is_not_drunk()
    {
        var h = Thirsty(hp: 500);
        h.World.Mp = 10;
        h.World.Quests = [Gather((Water, 5), (Book, 1))];
        h.World.AddPotion(0, Water, 5, mp: 100);

        Run(20);

        Assert.DoesNotContain("use 0", h.Actions.Calls);
    }

    private Hero Thirsty(int hp)
    {
        var h = Add();
        h.World.Hp = hp;
        (h.Settings.Potions.HpPercent, h.Settings.Potions.MpPercent) = (50, 50);
        (h.Settings.Potions.KeepHp, h.Settings.Potions.KeepMp) = (0, 0);
        Start(h);
        return h;
    }

    // Нужное заданию пету не скармливаем: другой корм или лишнее; только нужное — голоден
    [Theory]
    [InlineData(5, 0, null)]
    [InlineData(5, 2, "use 1")]
    [InlineData(6, 0, "use 0")]
    public void Feeds_pet_only_spare(int water, int other, string? call)
    {
        var h = Add();
        (h.Settings.Pet.Enabled, h.Settings.Pet.Feed, h.Settings.Pet.Food) = (true, true, "Чистая вода");
        Start(h);
        h.World.SetPet(1, hunger: 1);
        h.World.Quests = [Gather((Water, 5), (Book, 1))];
        h.World.AddFood(0, Water, water, loyalty: 10, "Чистая вода");
        if (other > 0)
            h.World.AddFood(1, 9757, other, loyalty: 20, "Зеленая трава");

        Run(20);

        Assert.Equal(call, h.Actions.Calls.FirstOrDefault(c => c.StartsWith("use")));
    }

    // «Держать в сумке» — сверх нужного заданию
    [Fact]
    public void Kept_potions_do_not_count_as_stock()
    {
        var w = new FakeWorld { Level = 40 };
        w.AddPotion(0, Water, 5, hp: 100);
        w.AddPotion(1, 777, 2, hp: 300);
        Assert.Equal(7, PotionStockBehavior.Have(w.Snapshot(), PotionKind.Hp));
        Assert.Equal(3, PotionStockBehavior.Have(w.Snapshot(), PotionKind.Hp, new Dictionary<uint, int> { [Water] = 4 }));
        Assert.Equal(2, PotionStockBehavior.Have(w.Snapshot(), PotionKind.Hp, new Dictionary<uint, int> { [Water] = 9 }));
    }

    // Нескольких недешёвых — сначала один: сервер взял как по расчёту — остальные разом
    [Fact]
    public void First_one_shows_price_then_rest()
    {
        var h = Add();
        h.World.Quests = [Gather((Trough, 4))];

        Run(120, () => GoesToElder(h));

        Assert.Equal([$"buy {Trough}@0x1", $"buy {Trough}@0x3"], h.Buys);
        Assert.True(GoesToElder(h));
    }

    // Сервер взял больше расчёта, и всё нужное по такой цене — от 10 000: больше не платим, причина в строке
    [Fact]
    public void Real_price_over_limit_stops_buying()
    {
        var h = Add();
        h.Markup = 1.25;
        h.World.Quests = [Gather((Trough, 4))];

        Run(120);

        Assert.Equal([$"buy {Trough}@0x1"], h.Buys);
        Assert.Contains("за 7 875 монет (сервер берёт за штуку 2 625)", _queue.Stuck[Collect].Why);
    }

    // Запас «Оставлять денег» — от настоящей цены
    [Fact]
    public void Reserve_counts_real_price()
    {
        var h = Add(money: 8900);
        h.Markup = 4000 / 2100.0 + 0.0001;
        h.Settings.Develop.KeepMoney = 1000;
        Start(h);
        h.World.Quests = [Gather((Trough, 2))];
        _queue.Add(999, false, r => [r.Id], id => $"{id}");
        _queue.MarkStuck(999, "тест", h.World.Snapshot().Time);

        Run(60);

        Assert.Single(h.Buys);
        Assert.Contains("нужно 4 000 монет сверх запаса 1 000", _queue.Notes[Collect]);
    }

    // Очередь встала из-за дорогого: в итоге — причина и «нажмите «Старт»», а не «бот продолжит»; в группе — так же
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Stop_text_tells_to_press_start(bool group)
    {
        var h = Add();
        var q = Gather((Book, 1));
        h.World.Quests = [q];
        if (group)
            Add("Бета").World.Quests = [q];

        Run(1600, () => h.Stopped is not null);

        Assert.Contains($"нужно купить предмет {Book} за 10 500 монет", h.Stopped);
        Assert.Contains("купите сами и нажмите «Старт»", h.Stopped);
        Assert.DoesNotContain("бот продолжит", h.Stopped);
    }

    // «Дойти» (взято) → следующее игра выдаёт сама, но только с предметом в сумке: купить до похода в зону; в группе — каждый себе
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Buys_ahead_for_quest_given_by_game(bool group)
    {
        var h = Add();
        var reach = Chained(out _);
        h.World.Quests = [reach];
        if (group)
            Add("Бета").World.Quests = [reach];
        var zone = new Position(100, 0, 100);

        Run(200, () => _heroes.All(x => x.World.Position.HorizontalDistanceTo(zone) < 15));

        Assert.All(_heroes, x => Assert.Equal([$"buy {Trough}@0x1"], x.Buys));
        Assert.All(_heroes, x => Assert.True(x.World.Position.HorizontalDistanceTo(zone) < 15, x.Stopped ?? x.Brain!.Status));
    }

    // Прошлое звено уже сделано, а игра не даёт следующее без предмета — тоже купить
    [Fact]
    public void Buys_for_quest_given_by_game_when_refused()
    {
        var h = Add();
        Chained(out var next);
        h.World.QuestsDone = [new QuestDone(TakeWith, false)];
        h.World.AvailableQuests = [next];
        h.Actions.QuestCheckAnswers[TakeWith + 1] = 9;

        Run(60, () => h.Buys.Count > 0);

        Assert.Equal([$"buy {Trough}@0x1"], h.Buys);
    }

    private QuestInfo Chained(out QuestInfo next)
    {
        var zone = new QuestZone(new Position(95, 0, 95), new Position(105, 0, 105));
        var reach = new QuestInfo(TakeWith, "Полёт", 0, QuestGoals.Reach, 0, [], []);
        next = new QuestInfo(TakeWith + 1, "Закваска", 0, QuestGoals.Talk, Elder, [], []);
        _cards[TakeWith] = new QuestCard(reach) { ByNpc = false, RecordsDone = true, Zones = [zone] };
        _cards[TakeWith + 1] = new QuestCard(next) { ByNpc = true, RecordsDone = true, NeedItems = [new QuestTarget(Trough, 1, null)] };
        _links.AddRange([new QuestLink(TakeWith, TakeWith + 1, [], 0, []), new QuestLink(TakeWith + 1, 0, [TakeWith], 0, [])]);
        _queue.Add(TakeWith + 1, true, _ => [TakeWith, TakeWith + 1], id => $"{id}");
        return reach;
    }

    // «Чтобы взять» у звена в середине цепочки бережём, пока оно не сделано
    [Fact]
    public void Kept_for_middle_of_chain()
    {
        var h = Add();
        _links.AddRange([new QuestLink(700, 701, [], 0, []), new QuestLink(701, 702, [], 0, []), new QuestLink(702, 0, [], 0, [])]);
        foreach (var id in new[] { 700, 701, 702 })
            _cards[id] = new QuestCard(new QuestInfo(id, $"Звено {id}", 0, QuestGoals.Talk, Elder, [], []) { GiverNpc = Elder })
                { NeedItems = id == 701 ? [new QuestTarget(Trough, 2, null)] : null };
        _queue.Add(702, true, _ => [700, 701, 702], id => $"{id}");

        Assert.Equal(2, h.Guide.Needed(h.World.Snapshot(), "", [Trough])[Trough]);
        h.World.QuestsDone = [new QuestDone(700, false), new QuestDone(701, false)];
        Assert.Empty(h.Guide.Kept(h.World.Snapshot(), "", [Trough]));
    }

    // Деньги ушли, а предмета нет — второй раз не платит; предмет дошёл позже — строка снова в работе
    [Fact]
    public void Money_gone_without_item_never_pays_twice()
    {
        var h = Add();
        h.Buying = (false, true);
        h.World.Quests = [Gather((Trough, 1))];
        _queue.Add(999, false, r => [r.Id], id => $"{id}");
        _queue.MarkStuckUntilStart(999, "тест");

        Run(120, () => _queue.Stuck.ContainsKey(Collect));
        Assert.Single(h.Buys);
        Assert.Contains("деньги ушли", _queue.Stuck[Collect].Why);
        Assert.Contains(_alerts, a => a.Contains("деньги ушли"));

        h.Put(Trough, 1);
        h.Stopped = null;
        Run(1);
        Assert.False(_queue.Stuck.ContainsKey(Collect));
        Assert.Single(h.Buys);
    }

    // Напали посреди покупки, деньги уже ушли: бой дольше ожидания ответа — всё равно второй раз не платит
    [Fact]
    public void Attacked_after_payment_never_pays_twice()
    {
        var h = Add();
        h.Buying = (false, true);
        h.World.Quests = [Gather((Trough, 1))];
        Run(60, () => h.Buys.Count > 0);
        Server(h);
        var mob = new NpcInfo(0x9001, 0x9001, NpcKind.Mob, NpcState.Standing, 100, h.World.Position, "Волк", 1) { Tid = 77, MaxHp = 100, TargetWid = h.World.Wid };
        h.World.Npcs.Add(mob);
        Run(40);
        h.World.Npcs.Remove(mob);
        Run(60);

        Assert.Single(h.Buys);
    }

    // Не продал и денег не взял — пробует ещё, трижды — строка застряла
    [Fact]
    public void Refused_three_times_is_stuck()
    {
        var h = Add();
        h.Buying = (false, false);
        h.World.Quests = [Gather((Trough, 1))];

        Run(200);

        Assert.Equal(3, h.Buys.Count);
        Assert.Contains("купить нужное не вышло 3 раза подряд", _queue.Stuck[Collect].Why);
    }

    // Остановили после покупки: новый «Старт» смотрит в сумку
    [Fact]
    public void Restart_after_purchase_does_not_buy_again()
    {
        var h = Add();
        h.World.Quests = [Gather((Trough, 1))];
        Run(60, () => h.Buys.Count > 0);
        Server(h);
        Start(h);
        Run(40, () => GoesToElder(h));

        Assert.Single(h.Buys);
        Assert.True(GoesToElder(h));
    }

    // Дорогое — не покупает: совет; игрок купил сам — продолжает
    [Fact]
    public void Expensive_is_stuck_until_player_buys()
    {
        var h = Add();
        h.World.Quests = [Gather((Book, 1))];
        Run(4);

        Assert.Empty(h.Buys);
        var why = _queue.Stuck[Collect].Why;
        Assert.Contains($"нужно купить предмет {Book} за 10 500 монет, продаёт Мастер", why);
        Assert.EndsWith("купите сами, бот продолжит", why);

        h.Put(Book, 1);
        Run(40, () => GoesToElder(h));
        Assert.True(GoesToElder(h));
        Assert.Empty(_queue.Stuck);
    }

    // Без предмета не дают взять: дешёвый — купил и пошёл брать; дорогой — совет в причине
    [Theory]
    [InlineData(Trough, true)]
    [InlineData(Book, false)]
    public void Item_to_take_quest(uint tid, bool buys)
    {
        var h = Add();
        var q = new QuestInfo(TakeWith, "С письмом", 0, QuestGoals.Talk, Elder, [], []) { GiverNpc = Elder };
        _cards[TakeWith] = new QuestCard(q) { ByNpc = true, RecordsDone = true, NeedItems = [new QuestTarget(tid, 1, null)] };
        h.World.AvailableQuests = [q];
        h.Actions.QuestCheckAnswers[TakeWith] = 9;
        _queue.Add(TakeWith, false, r => [r.Id], id => $"{id}");

        Run(60, () => GoesToElder(h));

        Assert.Equal(buys ? [$"buy {tid}@0x1"] : [], h.Buys);
        Assert.Equal(buys, GoesToElder(h));
        if (!buys)
            Assert.Contains("чтобы взять, нужно купить", h.Stopped);
    }

    // Нужное заданиям очереди не продаём и не убираем в банк; строку убрали — можно
    [Fact]
    public void Kept_while_quest_is_in_queue()
    {
        var h = Add();
        h.World.Quests = [Gather((Trough, 1))];
        Assert.Contains(Trough, h.Guide.Kept(h.World.Snapshot(), "", [Trough]));

        _cards[TakeWith] = new QuestCard(new QuestInfo(TakeWith, "С письмом", 0, QuestGoals.Talk, Elder, [], [])) { NeedItems = [new QuestTarget(Water, 1, null)] };
        _queue.Add(TakeWith, false, r => [r.Id], id => $"{id}");
        Assert.Contains(Water, h.Guide.Kept(h.World.Snapshot(), "", [Water]));

        _queue.Remove(Collect, r => [r.Id], id => $"{id}");
        Assert.DoesNotContain(Trough, h.Guide.Kept(h.World.Snapshot(), "", [Trough]));
    }

    // Группа: у одного уже есть — другой покупает себе, сдают вместе
    [Fact]
    public void Group_each_buys_own()
    {
        var (a, b) = (Add(), Add("Бета"));
        var q = Gather((Trough, 1));
        (a.World.Quests, b.World.Quests) = ([q], [q]);
        a.Put(Trough, 1);

        Run(200, () => GoesToElder(a) && GoesToElder(b));

        Assert.Empty(a.Buys);
        Assert.Equal([$"buy {Trough}@0x1"], b.Buys);
        Assert.True(GoesToElder(a) && GoesToElder(b), $"{a.Brain!.Status} {a.Stopped} | {b.Brain!.Status} {b.Stopped}");
    }

    // Группа: у одного нет денег — строка отложена у всех с причиной, никто не покупает
    [Fact]
    public void Group_one_without_money_waits_for_all()
    {
        var (a, b) = (Add(), Add("Бета", money: 100));
        var q = Gather((Trough, 1));
        (a.World.Quests, b.World.Quests) = ([q], [q]);
        string? note = null;

        Run(40, () => (note = _queue.Notes.Values.FirstOrDefault(n => n.Contains("Бета")) ?? note) is not null);

        Assert.Contains("сверх запаса", note);
        Assert.Empty(a.Buys);
        Assert.Empty(b.Buys);
    }
}
