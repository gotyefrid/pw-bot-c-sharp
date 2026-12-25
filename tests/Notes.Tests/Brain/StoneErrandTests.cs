using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.Brain;
using Notes.Core.Brain.Group;
using Notes.Core.Brain.Quests;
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
/// Добыча камней до взятия подготовленного квеста: купить у торговца, изготовить у алхимика, потом взять. Продолжение —
/// от сумки, три неудачи подряд — стоп строки до следующего «Старт».
/// </summary>
public class StoneErrandTests
{
    private const uint Elder = 2206, Low = 5292, High = 5293, Top = 5294;
    private const int Quest = 50, Quest41 = 51, VendorTid = 2001, MakerTid = 3001;

    private readonly FakeWorld _world = new() { Level = 40, BagSlots = 30, Money = 10000, Quests = [], AvailableQuests = [] };
    private readonly FakeActions _actions = new() { Capabilities = Capabilities.All.Without(Capability.RemoteBuy, "тест") };
    private readonly BotSettings _settings = new();
    private readonly QuestQueue _queue = new();
    private readonly GroupBoard _groups = new();
    private readonly List<string> _alerts = [];
    private readonly List<LogEntry> _log = [];
    private readonly List<Vendor> _vendors = [];
    private string? _stopped;
    private IBotRunner? _brain;
    private FakeDriver? _driver;
    // Дорога: сразу у цели или идём, пока тест не скажет «дошли»
    private bool _teleport = true;

    // 40 ур. — камень 2 ур. (3 камня 1 ур.), 41 ур. — камень 3 ур. (9 камней 1 ур.)
    private static readonly PreparedQuest Jade = new("jade", "Камень",
        [new PreparedVariant(40, 40, [High], [Quest]), new PreparedVariant(41, 41, [Top], [Quest41])])
    {
        Craft = new StoneCraft([900], 5396, 3, 530, [new StoneChain([Low, High, Top], [671, 672])]),
    };

    private sealed class ListSink(List<LogEntry> entries) : ILogSink
    {
        public void Write(LogEntry entry) => entries.Add(entry);
    }

    public StoneErrandTests()
    {
        _settings.Pet.Enabled = false;
        _settings.Potions.MpPercent = 0;
        _settings.Potions.HpPercent = 0;
        _world.AddSkill(_settings.Combat.AttackSkillId);
        _world.AvailableQuests!.Add(Card.Quest);
        _queue.Add(Quest, false, r => [r.Id], id => $"{id}");
        VendorAt(VendorTid, 20);
        _world.Npcs.Add(Npc(MakerTid, "Алхимик", 25));
    }

    private static readonly QuestCard Card = new(new QuestInfo(Quest, "Камень", 0, QuestGoals.Talk, Elder, [], []) { GiverNpc = Elder }) { ByNpc = true };
    private static readonly QuestCard Card41 = new(new QuestInfo(Quest41, "Камень", 0, QuestGoals.Talk, Elder, [], []) { GiverNpc = Elder }) { ByNpc = true };

    private static NpcInfo Npc(int tid, string name, float x)
        => new((uint)(0x5000 + tid), (uint)(0x5000 + tid), NpcKind.Npc, NpcState.Standing, 0, new Position(x, 0, 0), name, 0) { Tid = tid };

    private void VendorAt(int tid, float x, bool visible = true)
    {
        _vendors.Add(new Vendor(tid, $"Торговец {tid}", new Position(x, 0, 0), [new ShopGood(2, "III", 8, 72, Low, "Белая яшма 1 ур.")]) { Service = 900 });
        if (visible)
            _world.Npcs.Add(Npc(tid, $"Торговец {tid}", x));
    }

    private IBotRunner Brain
    {
        get
        {
            if (_brain is not null)
                return _brain;
            _driver = new FakeDriver(_actions, _world) { Teleport = _teleport };
            _brain = BotModes.Create(BotMode.LevelUp,
                new ActionRunner(new GameControl(_actions, requests: new WorldRequests(), driver: _driver), NullLogger.Instance),
                new ClassSkills(), _settings, new Logger { MinLevel = LogLevel.Debug }.AddSink(new ListSink(_log)).For("мозг"), random: new Random(1),
                quests: new QuestGuide(new GuidePoints(new Dictionary<int, List<Position>> { [(int)Elder] = [new Position(150, 0, 0)] }))
                {
                    Card = id => id == Quest ? Card : id == Quest41 ? Card41 : null,
                    Queue = _ => _queue,
                    Prepared = [Jade],
                    Makers = (_, service) => service == 5396 ? [new ServiceNpc(MakerTid, "Алхимик", new Position(25, 0, 0))] : [],
                    CanMake = true,
                }, land: FakeLand.Flat(), alert: _alerts.Add, vendors: _ => _vendors, groups: _groups);
            _brain.StopRequested += reason => _stopped ??= reason;
            return _brain;
        }
    }

    private void Tick(double seconds = 0.5) => Brain.Tick(_world.Wait(seconds).Snapshot());

    private void Ticks(int n, double seconds = 0.5)
    {
        for (var i = 0; i < n; i++)
            Tick(seconds);
    }

    private IEnumerable<string> Calls(string prefix) => _actions.Calls.Where(c => c.StartsWith(prefix));

    private void Put(uint tid, int count) => _world.Bag.Add(new InventoryItem(_world.Bag.Count, tid, 0, count, null, null));

    private void Take(uint tid, int count)
    {
        var item = _world.Bag.First(i => i.Tid == tid);
        _world.Bag.Remove(item);
        if (item.Count > count)
            _world.Bag.Add(item with { Count = item.Count - count });
    }

    // Сервер выполнил покупку: камни в сумке, деньги ушли
    private void Bought(int count = 3)
    {
        Put(Low, count);
        _world.Money -= count * 530;
    }

    [Fact]
    public void Buys_Makes_ThenTakesQuest()
    {
        Ticks(6);
        Assert.Equal([$"buy {Low}@72x3"], Calls("buy"));
        Bought();
        Ticks(14);
        Assert.Equal(["make 671x1"], Calls("make"));
        Take(Low, 3);
        Put(High, 1);
        Ticks(20);

        Assert.Single(Calls("buy"));
        Assert.Single(Calls("make"));
        Assert.Contains(_actions.Calls, c => c.StartsWith("drive (150,0"));
        Assert.Null(_stopped);
    }

    // Ответ на покупку опоздал (разговор уже кончился): ждём перемены в сумке — второй покупки нет
    [Fact]
    public void LateAnswer_NoSecondPurchase()
    {
        while (!Calls("buy").Any())
            Tick();
        Ticks(14);
        Bought();
        Ticks(12);

        Assert.Single(Calls("buy"));
        Assert.Equal(["make 671x1"], Calls("make"));
    }

    // Сервер один раз не продал: расчёт по сумке — покупает ещё раз
    [Fact]
    public void RefusedOnce_BuysAgain()
    {
        while (Calls("buy").Count() < 2)
            Tick();
        Bought();
        Ticks(14);

        Assert.Equal(2, Calls("buy").Count());
        Assert.Equal(["make 671x1"], Calls("make"));
        Assert.Empty(_alerts);
    }

    // Не продал три раза подряд — строка встаёт с причиной; новый «Старт» пробует снова
    [Fact]
    public void RefusedThreeTimes_StopsUntilNextStart()
    {
        Ticks(120);

        Assert.Equal(3, Calls("buy").Count());
        Assert.Contains("не вышло 3 раза подряд", _stopped);
        Assert.Single(_alerts, a => a.StartsWith("«Камень»: добыть камни не вышло 3 раза подряд"));
        Assert.True(_queue.IsStuck(Quest, DateTime.UtcNow));

        (_brain, _stopped) = (null, null);
        Ticks(6);
        Assert.Equal(4, Calls("buy").Count());
    }

    // Застряла после трёх неудач, бот делает другое — «Повторить» снова ведёт к торговцу
    [Fact]
    public void RefusedThreeTimes_RetryBuysAgain()
    {
        // Вторая строка держит бота в работе: ждёт повтора по времени
        _queue.Add(999, false, r => [r.Id], id => $"{id}");
        _queue.MarkStuck(999, "тест", _world.Snapshot().Time);
        Ticks(120);
        Assert.Equal(3, Calls("buy").Count());
        Assert.Null(_stopped);

        _queue.Retry(Quest, r => [r.Id], id => $"{id}");
        Ticks(8);
        Assert.Equal(4, Calls("buy").Count());
    }

    // Погиб после покупки: новый «Старт» продолжает от сумки — докупать нечего
    [Fact]
    public void DiedAfterPurchase_ContinuesFromBag()
    {
        while (!Calls("buy").Any())
            Tick();
        Bought();
        _world.Hp = 0;
        Tick();
        (_world.Hp, _brain, _stopped) = (400, null, null);
        Ticks(12);

        Assert.Single(Calls("buy"));
        Assert.Equal(["make 671x1"], Calls("make"));
    }

    // «Стоп» по дороге к торговцу: новый «Старт» покупает
    [Fact]
    public void StopOnTheWay_NextStartBuys()
    {
        Ticks(2);
        Assert.Empty(Calls("buy"));
        _brain = null;
        Ticks(6);

        Assert.Equal([$"buy {Low}@72x3"], Calls("buy"));
    }

    // Остановили после покупки (новый «Старт» — новый мозг): камни 1 ур. в сумке — сразу к алхимику, не покупает
    [Fact]
    public void RestartAfterBuy_ContinuesFromBag()
    {
        Put(Low, 3);
        Ticks(10);

        Assert.Empty(Calls("buy"));
        Assert.Equal(["make 671x1"], Calls("make"));
    }

    // В группе своя очередь не действует — камни по ней не покупает
    [Fact]
    public void InGroup_BuysNothing()
    {
        _groups.SetGroups([new GroupInfo { Id = 1, Server = "comeback146", Members = [_world.Name, "Бета"] }]);
        Ticks(20);

        Assert.Empty(Calls("buy"));
    }

    // Денег меньше на 1 — не начинает, причина числами; задания идут дальше (очередь кончилась — стоп с причиной)
    [Fact]
    public void NotEnoughMoney_DoesNotStart()
    {
        _world.Money = 1589;
        Ticks(20);

        Assert.Empty(Calls("buy"));
        Assert.Contains("нужно 1 590 монет, есть 1 589", _stopped);
    }

    // Ячеек меньше расчёта — не начинает
    [Fact]
    public void NotEnoughSlots_DoesNotStart()
    {
        _world.BagSlots = 1;
        Ticks(20);

        Assert.Empty(Calls("buy"));
        Assert.Contains("нужно 2 свободные ячейки, есть 1", _stopped);
    }

    // Игра квест сегодня не даёт — ничего не покупает
    [Fact]
    public void QuestNotAvailableToday_BuysNothing()
    {
        _actions.QuestCheckAnswers[Quest] = 21;
        Ticks(20);

        Assert.Empty(Calls("buy"));
        Assert.Contains("не его время", _stopped);
    }

    // Торговца нет на месте — следующая пара
    [Fact]
    public void VendorAbsent_NextPair()
    {
        _vendors.Clear();
        _world.Npcs.RemoveAll(n => n.Tid == VendorTid);
        VendorAt(VendorTid, 5, visible: false);
        VendorAt(2002, 300);
        for (var i = 0; i < 30 && !Calls("buy").Any(); i++)
            Tick();

        Assert.Equal([$"buy {Low}@72x3"], Calls("buy"));
        Assert.Contains(_log, e => e.Message.Contains("Торговец 2001 нет на месте"));

        // Пока торговца искали, задания уже решили «камня не хватает» — камень готов: всё равно идёт за квестом
        Bought();
        for (var i = 0; i < 20 && !Calls("make").Any(); i++)
            Tick();
        Take(Low, 3);
        Put(High, 1);
        Ticks(20);
        Assert.Null(_stopped);
        Assert.Contains(_actions.Calls, c => c.StartsWith("drive (150,0"));
    }

    // Изготовление на сервере не проверено (номера услуги нет в профиле) — не покупает под изготовление, говорит почему
    [Fact]
    public void MakeUnverified_DoesNotBuy()
    {
        _brain = BotModes.Create(BotMode.LevelUp,
            new ActionRunner(new GameControl(_actions, requests: new WorldRequests(), driver: new FakeDriver(_actions, _world)), NullLogger.Instance),
            new ClassSkills(), _settings, NullLogger.Instance, random: new Random(1),
            quests: new QuestGuide(GuidePoints.Empty) { Card = id => id == Quest ? Card : null, Queue = _ => _queue, Prepared = [Jade] },
            land: FakeLand.Flat(), vendors: _ => _vendors);
        _brain.StopRequested += reason => _stopped ??= reason;
        Ticks(20);

        Assert.Empty(Calls("buy"));
        Assert.Contains("изготовление камней на этом сервере ещё не проверено", _stopped);
    }

    // Пару NPC выбирает от нынешнего места, пока поход не начат; начал — держит; шаг сменился — снова от нового места
    [Fact]
    public void PairIsPickedWhenTurnComes()
    {
        VendorAt(2002, 900);
        _world.Money = 10000;
        var c = new BrainContext(new ActionRunner(new GameControl(_actions, requests: new WorldRequests(), driver: new FakeDriver(_actions, _world)), NullLogger.Instance),
            new ClassSkills(), NullLogger.Instance, new Random(1)) { Settings = _settings, Vendors = _ => _vendors, World = _world.Snapshot(), Owner = new QuestBehavior(new QuestGuide(GuidePoints.Empty)) };
        var errand = new StoneErrand(new QuestGuide(GuidePoints.Empty)
        {
            Prepared = [Jade], CanMake = true,
            Makers = (_, _) => [new ServiceNpc(MakerTid, "Алхимик", new Position(25, 0, 0)), new ServiceNpc(3002, "Дальний алхимик", new Position(905, 0, 0))],
        }, (_, _, _) => { });
        StoneErrand.Job Plan(float x)
        {
            _world.Position = new Position(x, 0, 0);
            c.World = _world.Wait(0.5).Snapshot();
            return errand.Plan(c, Jade, [Quest], new Dictionary<int, string>())!;
        }

        Assert.Equal((2001, MakerTid), (Plan(0).Trip!.Vendor!.Tid, Plan(0).Trip!.Maker!.Tid));
        Assert.Equal((2002, 3002), (Plan(850).Trip!.Vendor!.Tid, Plan(850).Trip!.Maker!.Tid));
        errand.Go(c, Plan(850));
        Assert.Equal(2002, Plan(0).Trip!.Vendor!.Tid);
        errand.Forget();
        Assert.Equal(2001, Plan(0).Trip!.Vendor!.Tid);
    }

    // Напали посреди разговора, а бой хода не взял: разговор бросает и окно закрывает, ход свободен
    [Fact]
    public void AttackedWhileTalking_DropsTalk()
    {
        var c = new BrainContext(new ActionRunner(new GameControl(_actions, requests: new WorldRequests(), driver: new FakeDriver(_actions, _world)), NullLogger.Instance),
            new ClassSkills(), NullLogger.Instance, new Random(1)) { Settings = _settings, Vendors = _ => _vendors, World = _world.Snapshot(), Owner = new QuestBehavior(new QuestGuide(GuidePoints.Empty)) };
        var errand = new StoneErrand(new QuestGuide(GuidePoints.Empty)
            { Prepared = [Jade], CanMake = true, Makers = (_, _) => [new ServiceNpc(MakerTid, "Алхимик", new Position(25, 0, 0))] }, (_, _, _) => { });
        Assert.True(errand.Go(c, errand.Plan(c, Jade, [Quest], new Dictionary<int, string>())!));
        Assert.True(errand.Talking);

        _world.NpcDialogOpen = true;
        _world.AddMob(0x80200001, "Волк", 3, FakeWorld.HostWid, hp: 100, maxHp: 100);
        c.World = _world.Wait(0.5).Snapshot();

        Assert.False(errand.Continue(c));
        Assert.False(errand.Talking);
        Assert.Contains("npc-back", _actions.Calls);
    }

    // Квест уже взят, нынешняя часть просит камень, а его нет — добывает так же
    [Fact]
    public void TakenAndPartNeedsStone_Supplies()
    {
        _world.Quests = [Card.Quest with { Goal = QuestGoals.Parts }, new QuestInfo(51, "Отдать камни", Quest, QuestGoals.Collect, 0, [], [new QuestTarget(High, 1, null)])];
        Ticks(6);

        Assert.Equal([$"buy {Low}@72x3"], Calls("buy"));
    }

    // Камни уже отданы (нынешняя часть — ждать награду): не докупает
    [Fact]
    public void TakenAndStonesHandedIn_DoesNotBuy()
    {
        _world.Quests = [Card.Quest with { Goal = QuestGoals.Parts }, new QuestInfo(52, "Ждать награду", Quest, QuestGoals.Instant, 0, [], [])];
        Ticks(10);

        Assert.Empty(Calls("buy"));
    }

    // Уровень вырос после покупки: докупает только разницу до нового варианта (3 + 6 = 9)
    [Fact]
    public void LevelUp_BuysDifference()
    {
        Ticks(6);
        Bought();
        _world.Level = 41;
        _brain = null;
        Ticks(10);

        Assert.Equal([$"buy {Low}@72x3", $"buy {Low}@72x6"], Calls("buy"));
    }

    // Купил — итог в сумке, к алхимику сразу, без паузы
    [Fact]
    public void AfterPurchase_NoPause()
    {
        Ticks(6);
        Bought();
        Ticks(7);

        Assert.Equal(["make 671x1"], Calls("make"));
    }

    // Сервер сделал меньше, чем просили (сумка полна): доделывает остаток по сумке
    [Fact]
    public void MadeLess_ContinuesFromBag()
    {
        _world.Level = 41;
        Put(Low, 9);
        Ticks(6);
        Assert.Equal(["make 671x3"], Calls("make"));
        Take(Low, 3);
        Put(High, 1);
        Ticks(30);

        Assert.Equal(["make 671x3", "make 671x2"], Calls("make"));
        Assert.Empty(Calls("buy"));
    }

    // Все рецепты — одним разговором: команда, камни в сумке, следующая команда; окно закрываем в конце
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AllRecipes_OneConversation(bool playerClosesWindow)
    {
        _world.Level = 41;
        Put(Low, 9);
        _world.NpcDialogOpen = false;
        var seen = 0;
        for (var i = 0; i < 40 && !_actions.Calls.Any(c => c.StartsWith("drive (150,0")); i++)
        {
            Tick();
            for (; seen < _actions.Calls.Count; seen++)
                switch (_actions.Calls[seen])
                {
                    case "npc-hello":
                        _world.NpcDialogOpen = true;
                        break;
                    case "npc-back":
                        _world.NpcDialogOpen = false;
                        break;
                    case "make 671x3":
                        Take(Low, 9);
                        Put(High, 3);
                        _world.NpcDialogOpen = !playerClosesWindow;
                        break;
                    case "make 672x1":
                        Take(High, 3);
                        Put(Top, 1);
                        break;
                }
        }

        Assert.Equal(playerClosesWindow ? ["npc-hello", "make 671x3", "npc-hello", "make 672x1", "npc-back"] : ["npc-hello", "make 671x3", "make 672x1", "npc-back"],
            _actions.Calls.Where(c => c.StartsWith("npc-") || c.StartsWith("make")));
        Assert.Null(_stopped);
    }

    // Сеанс целиком на PW Classic, окно изготовления ни разу не открывали: настоящее подключение к процессу (самих тестов), как у бота.
    // Перед командой в окне «рецепт не выбран», команды уходят, оба рецепта готовы одним разговором
    [Fact]
    public void MakeWindowNeverOpened_WholeSession()
    {
        using var client = new OwnClient("pwclassic136");
        _world.Level = 41;
        Put(Low, 9);
        _world.NpcDialogOpen = false;
        // Что ушло в игру: рецепт в пакете и номер рецепта в окне. «Сервер» отвечает только на это
        List<(int Sent, int Window)> made = [];
        _actions.Make = (recipe, count) =>
        {
            var result = client.Caller.NpcMakeItem(recipe, count);
            if (result.Ok)
                made.Add((client.SentRecipe, client.WindowRecipe));
            return result;
        };
        var (seen, answered) = (0, 0);
        for (var i = 0; i < 40 && !_actions.Calls.Any(c => c.StartsWith("drive (150,0")); i++)
        {
            Tick();
            for (; seen < _actions.Calls.Count; seen++)
                switch (_actions.Calls[seen])
                {
                    case "npc-hello":
                        _world.NpcDialogOpen = true;
                        break;
                    case "npc-back":
                        _world.NpcDialogOpen = false;
                        break;
                }
            for (; answered < made.Count; answered++)
            {
                Take(made[answered].Sent == 671 ? Low : High, made[answered].Sent == 671 ? 9 : 3);
                Put(made[answered].Sent == 671 ? High : Top, made[answered].Sent == 671 ? 3 : 1);
            }
        }

        Assert.Equal([(671, -1), (672, -1)], made);
        Assert.Equal(["npc-hello", "make 671x3", "make 672x1", "npc-back"], _actions.Calls.Where(c => c.StartsWith("npc-") || c.StartsWith("make")));
        Assert.Null(_stopped);
    }

    // Команда изготовления не уходит (отказ или сбой) — не висим: три раза, причина в логе, строка отложена с причиной
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MakeNotSent_RowIsStuckWithReason(bool throws)
    {
        Put(Low, 3);
        _actions.Make = (_, _) => throws ? throw new InvalidOperationException("нет доступа") : CallResult.Refused("нет доступа");

        Ticks(120);

        Assert.Equal(3, Calls("make").Count());
        Assert.Contains(_log, e => e.Level == LogLevel.Warning && e.Message.StartsWith("Камни: NPC не изготовил камни") && e.Message.Contains("нет доступа"));
        Assert.Contains("нет доступа", Assert.Single(_alerts, a => a.StartsWith("«Камень»: добыть камни не вышло 3 раза подряд")));
        Assert.True(_queue.IsStuck(Quest, DateTime.UtcNow));
    }

    // Напали между рецептами — дерётся; после боя доделывает по сумке
    [Fact]
    public void AttackedBetweenRecipes_ContinuesFromBag()
    {
        _world.Level = 41;
        Put(Low, 9);
        while (!Calls("make").Any())
            Tick();
        var mob = _world.AddMob(0x80200001, "Волк", 3, FakeWorld.HostWid, hp: 100, maxHp: 100);
        Tick();
        Take(Low, 9);
        Put(High, 3);
        Ticks(4);
        Assert.Equal(["make 671x3"], Calls("make"));
        _world.Npcs.RemoveAll(n => n.Wid == mob.Wid);
        Ticks(30);

        Assert.Equal(["make 671x3", "make 672x1"], Calls("make").Take(2));
    }

    // Двух торговцев подряд нет на месте, дорога к каждому дольше 5 с: «делать нечего» между ними — не конец очереди
    [Fact]
    public void TwoVendorsAbsent_GoesToThird()
    {
        _vendors.Clear();
        _world.Npcs.RemoveAll(n => n.Tid == VendorTid);
        VendorAt(2002, 200, visible: false);
        VendorAt(2003, 1000, visible: false);
        VendorAt(2004, 3000);
        _teleport = false;
        for (var i = 0; i < 3; i++)
        {
            Ticks(20);
            Assert.Null(_stopped);
            _driver!.Finish(Notes.Core.Travel.DriveStatus.Arrived);
            _world.Position = _driver.State.Goal;
        }
        for (var i = 0; i < 20 && !Calls("buy").Any(); i++)
            Tick();

        Assert.Null(_stopped);
        Assert.Equal([$"buy {Low}@72x3"], Calls("buy"));
    }

    // Окно NPC закрывается позже команды (на 1, 2 снимка; первое «закрыть» пропало): ход держит добыча, бот доделывает и идёт за квестом
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(5)]
    public void DialogClosesLater_KeepsTurn(int lag)
    {
        _world.NpcDialogOpen = false;
        var (seen, closing) = (0, 0);
        for (var i = 0; i < 60; i++)
        {
            if (closing > 0 && --closing == 0)
                _world.NpcDialogOpen = false;
            for (; seen < _actions.Calls.Count; seen++)
            {
                var call = _actions.Calls[seen];
                if (call == "npc-hello")
                    (_world.NpcDialogOpen, closing) = (true, 0);
                else if (call == "npc-back" && closing == 0)
                    closing = lag;
                else if (call.StartsWith("buy"))
                    Bought();
                else if (call.StartsWith("make"))
                {
                    Take(Low, 3);
                    Put(High, 1);
                }
            }
            Tick();
            if (_actions.Calls.Any(c => c.StartsWith("drive (150,0")))
                break;
            // Открытое окно задания не видят, пока его держит добыча
            Assert.DoesNotContain("смотрю, что дальше", Brain.Status ?? "");
        }

        Assert.Null(_stopped);
        Assert.Single(Calls("buy"));
        Assert.Single(Calls("make"));
        Assert.Contains(_actions.Calls, c => c.StartsWith("drive (150,0"));
    }
}
