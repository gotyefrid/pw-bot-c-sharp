using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.Brain;
using Notes.Core.Brain.Quests;
using Notes.Core.GameFiles;
using Notes.Core.Logging;
using Notes.Core.Profiles;
using Notes.Core.Settings;
using Notes.Core.World;
using Notes.Tests.Fakes;
using Xunit;

namespace Notes.Tests.Brain;

/// <summary>
/// Добыча камней до взятия подготовленного квеста: купить у торговца, изготовить у алхимика, потом взять. Деньги — под защитой:
/// опоздавший ответ, предел трат, цена дороже расчёта; продолжение — от сумки.
/// </summary>
public class StoneSupplyBehaviorTests
{
    private const uint Elder = 2206, Low = 5292, High = 5293, Top = 5294;
    private const int Quest = 50, Quest41 = 51, VendorTid = 2001, MakerTid = 3001;

    private readonly FakeWorld _world = new() { Level = 40, BagSlots = 30, Money = 10000, Quests = [], AvailableQuests = [] };
    private readonly FakeActions _actions = new() { Capabilities = Capabilities.All.Without(Capability.RemoteBuy, "тест") };
    private readonly BotSettings _settings = new();
    private readonly QuestQueue _queue = new();
    private readonly List<string> _alerts = [];
    private readonly List<LogEntry> _log = [];
    private readonly List<Vendor> _vendors = [];
    // Учёт добычи персонажа за день — один на «Старты» (как файл рядом с настройками)
    private readonly StoneLedger _stones = new();
    private string? _stopped;
    private IBotRunner? _brain;

    // 40 ур. — камень 2 ур. (3 камня 1 ур.), 41 ур. — камень 3 ур. (9 камней 1 ур.)
    private static readonly PreparedQuest Jade = new("jade", "Камень", "1 камень",
        [new PreparedVariant(40, 40, [High], [Quest]), new PreparedVariant(41, 41, [Top], [Quest41])])
    {
        Craft = new StoneCraft([900], 5396, 3, 530, [new StoneChain([Low, High, Top], [671, 672])]),
    };

    private sealed class ListSink(List<LogEntry> entries) : ILogSink
    {
        public void Write(LogEntry entry) => entries.Add(entry);
    }

    public StoneSupplyBehaviorTests()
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
            _brain = BotModes.Create(BotMode.LevelUp,
                new ActionRunner(new GameControl(_actions, requests: new WorldRequests(), driver: new FakeDriver(_actions, _world) { Teleport = true }), NullLogger.Instance),
                new ClassSkills(), _settings, new Logger { MinLevel = LogLevel.Debug }.AddSink(new ListSink(_log)).For("мозг"), random: new Random(1),
                quests: new QuestGuide(new GuidePoints(new Dictionary<int, List<Position>> { [(int)Elder] = [new Position(150, 0, 0)] }))
                {
                    Card = id => id == Quest ? Card : id == Quest41 ? Card41 : null,
                    Queue = _queue,
                    Gate = QuestGate.Only([Quest, Quest41]),
                    Stones = _stones,
                    Prepared = [Jade],
                    Makers = (_, service) => service == 5396 ? [new ServiceNpc(MakerTid, "Алхимик", new Position(25, 0, 0))] : [],
                    CanMake = true,
                }, land: FakeLand.Flat(), alert: _alerts.Add, vendors: _ => _vendors);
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
    private void Bought(int count = 3, int price = 530)
    {
        Put(Low, count);
        _world.Money -= count * price;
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

    // Ответ на покупку опоздал: разговор кончился без камней — после паузы расчёт по сумке, второй покупки нет (предел — полный набор)
    [Fact]
    public void LateAnswer_NoSecondPurchase()
    {
        Ticks(6);
        Ticks(30);
        Bought();
        Ticks(6);

        Assert.Single(Calls("buy"));
        Assert.Contains(_alerts, a => a.Contains("камни пропадают"));
    }

    // Купленные камни пропали до изготовления — заново не покупает: предел трат за «Старт»
    [Fact]
    public void StonesVanish_SpendLimitHolds()
    {
        Ticks(6);
        Bought();
        Tick();
        _world.Bag.Clear();
        Ticks(30);

        Assert.Single(Calls("buy"));
        Assert.Empty(Calls("make"));
        Assert.Contains(_alerts, a => a.Contains("куплено уже 3 из 3"));
    }

    // Остановили после покупки (новый «Старт» — новый мозг): камни 1 ур. в сумке — сразу к алхимику, не покупает
    [Fact]
    public void RestartAfterBuy_ContinuesFromBag()
    {
        _stones.Save("jade", new StoneDay(StoneLedger.DayOf(_world.Snapshot().Time), 3, 0, null));
        Put(Low, 3);
        Ticks(10);

        Assert.Empty(Calls("buy"));
        Assert.Equal(["make 671x1"], Calls("make"));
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
        Ticks(30);

        Assert.Equal([$"buy {Low}@72x3"], Calls("buy"));
        Assert.Contains(_log, e => e.Message.Contains("Торговец 2001 нет на месте"));
    }

    // Первая покупка дороже расчёта больше чем на 10 % — строка встаёт
    [Fact]
    public void PriceAboveExpected_Stops()
    {
        Ticks(6);
        Bought(price: 600);
        Ticks(20);

        Assert.Empty(Calls("make"));
        Assert.Contains(_alerts, a => a.Contains("дороже расчёта: потрачено 1 800 вместо 1 590"));
    }

    // Изготовление на сервере не проверено (номера услуги нет в профиле) — не покупает под изготовление, говорит почему
    [Fact]
    public void MakeUnverified_DoesNotBuy()
    {
        _brain = BotModes.Create(BotMode.LevelUp,
            new ActionRunner(new GameControl(_actions, requests: new WorldRequests(), driver: new FakeDriver(_actions, _world)), NullLogger.Instance),
            new ClassSkills(), _settings, NullLogger.Instance, random: new Random(1),
            quests: new QuestGuide(GuidePoints.Empty) { Card = id => id == Quest ? Card : null, Queue = _queue, Gate = QuestGate.Only([Quest]), Prepared = [Jade] },
            land: FakeLand.Flat(), vendors: _ => _vendors);
        _brain.StopRequested += reason => _stopped ??= reason;
        Ticks(20);

        Assert.Empty(Calls("buy"));
        Assert.Contains("изготовление камней на этом сервере ещё не проверено", _stopped);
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

    // Купленное пропало, а бота перезапустили («Стоп/Старт», перезапуск окна): предел за день тот же — второй покупки нет
    [Fact]
    public void SpendLimit_SurvivesRestart()
    {
        Ticks(6);
        Bought();
        Ticks(2);
        _world.Bag.Clear();
        _brain = null;
        Ticks(30);

        Assert.Single(Calls("buy"));
        Assert.Contains(_alerts, a => a.Contains("куплено уже 3 из 3 за сегодня"));
    }

    // Остановка (цена дороже расчёта) держится и после перезапуска
    [Fact]
    public void Block_SurvivesRestart()
    {
        Ticks(6);
        Bought(price: 600);
        Ticks(10);
        _brain = null;
        _stopped = null;
        Ticks(20);

        Assert.Empty(Calls("make"));
        Assert.Contains("дороже расчёта", _stopped);
    }

    // Уровень вырос после покупки: предел — полный набор нового варианта вместе с уже купленным (3 + 6 = 9)
    [Fact]
    public void LevelUp_LimitCountsAlreadyBought()
    {
        Ticks(6);
        Bought();
        _world.Level = 41;
        _brain = null;
        Ticks(10);

        Assert.Equal([$"buy {Low}@72x3", $"buy {Low}@72x6"], Calls("buy"));
    }

    // Уровень вырос, а купленное пропало: 3 + 9 больше полного набора 41 ур. (9) — не покупает
    [Fact]
    public void LevelUp_LostStones_LimitHolds()
    {
        Ticks(6);
        Bought();
        _world.Bag.Clear();
        _world.Level = 41;
        _brain = null;
        Ticks(20);

        Assert.Single(Calls("buy"));
        Assert.Contains(_alerts, a => a.Contains("куплено уже 3 из 9 за сегодня"));
    }

    // Купил — итог в сумке, к алхимику сразу, без паузы
    [Fact]
    public void AfterPurchase_NoPause()
    {
        Ticks(6);
        Bought();
        Ticks(5);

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
}
