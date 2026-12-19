using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.Brain;
using Notes.Core.Logging;
using Notes.Core.Profiles;
using Notes.Core.Settings;
using Notes.Core.Travel;
using Notes.Core.World;
using Notes.Tests.Fakes;
using Xunit;

namespace Notes.Tests.Brain;

/// <summary>«Ремонтировать снаряжение»: из сумки или у NPC, с перелётом туда и обратно на фарм.</summary>
public class RepairBehaviorTests
{
    private static readonly ClassSkills Skills = new() { HealPet = 330, RevivePet = 329, DefaultAttack = 299, NotAttack = [167, 329, 330] };
    private const int SmithTid = 77;

    private readonly FakeWorld _world = new();
    private readonly FakeActions _actions = new();
    private readonly List<LogEntry> _log = [];
    private readonly BotSettings _settings = new();
    private IBotRunner? _brain;
    private FakeDriver? _driver;

    /// <summary>Водитель-подделка (<see cref="FakeDriver"/>): походы — «drive …» в журнале вызовов, итог задаёт тест.</summary>
    private FakeDriver Driver => _driver ??= new(_actions, _world) { Teleport = true };

    /// <summary>Местность нового пути (<see cref="FakeLand"/>): своя — до первого хода мозга.</summary>
    private Land? _land = FakeLand.Flat();

    private BotMode _mode = BotMode.FarmMobs;
    private int _seen;
    private int _flown;
    private int _walked;
    // Сервер чинит (нет — денег не хватило: команда ушла, а прочность та же)
    private bool _repairs = true;
    // Лавка из сумки открыта: без неё сервер из сумки не чинит и отвечает в чате
    private bool _shopOpen;
    // Лавка открывается по кнопке (нет — кнопка нажата, а окна нет)
    private bool _shopOpens = true;
    private bool _fromBag;
    private int _chatNumber;
    // Окно NPC читается (как на 1.4.6): «привет» открывает его, кроме первых _helloLost раз (сервер не ответил, как после перезахода);
    // «Починить всё» без окна — «Служба недоступна» в чат
    private bool _dialogs;
    private int _helloLost;
    private string? _stopped;
    // Сервер отвечает на «Починить всё» в чат, что денег нет
    private bool _noMoney;

    private sealed class ListSink(List<LogEntry> entries) : ILogSink
    {
        public void Write(LogEntry entry) => entries.Add(entry);
    }

    public RepairBehaviorTests()
    {
        _settings.Target.KillMobs = false;
        _settings.Pet.Enabled = false;
        _settings.Potions.MpPercent = 0;
        _settings.Potions.UseHp = false;
        _settings.Repair.Enabled = true;
        _settings.Repair.BelowPercent = 5;
        _settings.Repair.FlightHeight = 23;
        _world.HasFlyer = true;
        Wear(400, 10000);
    }

    private void Wear(int now, int max, bool noRepair = false, int slot = 0)
    {
        _world.Equipment.RemoveAll(i => i.Slot == slot);
        _world.Equipment.Add(new InventoryItem(slot, 100 + (uint)slot, 0, 1, null, null) { Durability = now, MaxDurability = max, NoRepair = noRepair });
    }

    // NPC стоит в игре здесь и выбран для ремонта (запомнили, где он стоял)
    // tid 0 — сервер вид NPC не показывает (1.3.6): ищем по имени
    private void Smith(Position at, bool inWorld = true, int tid = SmithTid)
    {
        _settings.Repair.Npc = RepairNpc.At(tid, "Кузнец Чан Ху", at);
        if (inWorld)
        {
            _world.Npcs.Add(new NpcInfo(0x5001, 5001, NpcKind.Npc, NpcState.Standing, 0, at with { X = at.X + 3 }, "Банкир", 0));
            _world.Npcs.Add(new NpcInfo(0x5000, 5000, NpcKind.Npc, NpcState.Standing, 0, at, "Кузнец Чан Ху", 0) { Tid = tid });
        }
    }

    private IBotRunner Brain => _brain ??= Created(BotModes.Create(_mode, new ActionRunner(new GameControl(_actions, driver: Driver), NullLogger.Instance),
        Skills, _settings, new Logger { MinLevel = LogLevel.Debug }.AddSink(new ListSink(_log)).For("мозг"), random: new Random(1), land: _land));

    private IBotRunner Created(IBotRunner brain)
    {
        brain.StopRequested += reason => _stopped = reason;
        return brain;
    }

    // Шаг мозга, потом ответ «игры»: взлёт, полёт и ход (у обхода ресурсов — свои), ремонт; походы водителя — у подделки
    private void Tick()
    {
        Brain.Tick(_world.Wait(0.25).Snapshot());
        foreach (var call in _actions.Calls.Skip(_seen).ToList())
        {
            switch (call.Split(' ')[0])
            {
                case "fly-toggle":
                    _world.Flying = _world.Flying != true;
                    if (_world.Flying == false)
                        _world.Position = _world.Position with { Height = 0 };
                    break;
                case "fly":
                    _world.Position = _actions.FlyPoints[_flown++];
                    break;
                case "move":
                    _world.Position = _actions.MovePoints[_walked++];
                    break;
                case "shop":
                    _shopOpen = _shopOpens;
                    break;
                case "shop-close":
                    _shopOpen = false;
                    break;
                case "npc-hello" when _dialogs:
                    _world.NpcDialogOpen = _helloLost-- <= 0;
                    break;
                case "npc-back" when _dialogs:
                    _world.NpcDialogOpen = false;
                    break;
                case "repair-all" when _dialogs && _world.NpcDialogOpen != true:
                    _world.Chat.Add(new ChatMessage(++_chatNumber, 10, "Служба недоступна", 0));
                    break;
                case "repair-all" when _fromBag && !_shopOpen:
                    _world.Chat.Add(new ChatMessage(++_chatNumber, 10, "Служба недоступна", 0));
                    break;
                case "repair-all" when _noMoney:
                    _world.Chat.Add(new ChatMessage(++_chatNumber, 10, "Недостаточно денег", 0));
                    break;
                case "repair-all" when _repairs:
                    Wear(10000, 10000);
                    break;
            }
        }
        _seen = _actions.Calls.Count;
    }

    private void TickFor(double seconds)
    {
        for (var t = 0.0; t < seconds; t += 0.25)
            Tick();
    }

    private bool Logged(string text) => _log.Any(e => e.Message.Contains(text));

    private int Count(string call) => _actions.Calls.Count(c => c == call);

    private void FromBag() => _settings.Repair.FromBag = _fromBag = true;

    [Fact]
    public void FromBagOpensShopRepairsAndClosesIt()
    {
        FromBag();

        TickFor(8);

        Assert.Equal(new[] { "shop", "repair-all", "shop-close" }, _actions.Calls);
        Assert.False(_shopOpen);
        Assert.Equal(100, RepairBehavior.WornPercent(_world.Snapshot()));
        Assert.DoesNotContain(_actions.Calls, c => c.StartsWith("fly"));
        Assert.True(Logged("Починил"));
    }

    // Лавку закрывает та же ячейка, что банк, а ремонт сразу отдаёт ход: банк, которому пора убирать, держит ход — бой не берёт
    // цель раньше банка
    [Fact]
    public void AfterRepairStashGoesBeforeNextTarget()
    {
        FromBag();
        _settings.Target.KillMobs = true;
        _settings.Combat.UseSword = true;
        _settings.Loot.StashToBank = true;
        _settings.Loot.StashNames = ["Карта жизни"];
        _world.BankSlots = 4;
        _world.Bag.Add(new InventoryItem(3, 36309, 8, 14, null, null) { Name = "Карта жизни", MaxCount = 9999 });
        _world.AddMob(0x80100001, "Волк", 10);

        TickFor(10);

        var calls = _actions.Calls.Where(c => c is "shop-close" or "bank" || c.StartsWith("select")).ToList();
        Assert.Equal(["shop-close", "bank"], calls.Take(2));
    }

    [Fact]
    public void FromBagWaitsForShopWindowBeforeRepair()
    {
        // Окно лавки открывает ответ сервера: «Починить всё» — не сразу после кнопки
        FromBag();

        TickFor(1.75);

        Assert.Equal(new[] { "shop" }, _actions.Calls);
    }

    [Fact]
    public void NotWornEnoughDoesNothing()
    {
        FromBag();
        Wear(600, 10000);

        TickFor(4);

        Assert.Empty(_actions.Calls);
    }

    [Fact]
    public void NoRepairItemsDoNotCount()
    {
        FromBag();
        Wear(10000, 10000);
        Wear(0, 10000, noRepair: true, slot: 3);

        TickFor(4);

        Assert.Empty(_actions.Calls);
    }

    [Fact]
    public void OffDoesNothing()
    {
        _settings.Repair.Enabled = false;
        _settings.Repair.FromBag = true;

        TickFor(4);

        Assert.Empty(_actions.Calls);
    }

    [Fact]
    public void GatherResources_RepairsAfterFight()
    {
        // Сбор ресурсов: чинимся по тем же общим настройкам — когда драка кончилась, а не посреди неё
        _mode = BotMode.GatherResources;
        _settings.Route.Points = [RoutePoint.At("Руда", new Position(0, 0, 0))];
        FromBag();
        var wolf = _world.AddMob(0x80000001, "Волк", 4, targetWid: FakeWorld.HostWid, hp: 100);

        TickFor(3);
        Assert.DoesNotContain("shop", _actions.Calls);

        _world.Replace(wolf, m => m with { State = NpcState.Dead, TargetWid = 0 });
        TickFor(10);

        Assert.Equal(1, Count("shop"));
        Assert.Equal(1, Count("repair-all"));
        Assert.Equal(1, Count("shop-close"));
        Assert.True(Logged("Починил"));
    }

    [Fact]
    public void GatherResources_AfterNpcRepairRouteGoesOnFromItsPoint()
    {
        // У NPC починились — обратно не летим сами: обход дальше, к своей точке
        _mode = BotMode.GatherResources;
        _settings.Route.Points = [RoutePoint.At("Руда", new Position(0, 0, 0))];
        Smith(new Position(300, 0, 0));
        Driver.Teleport = true; // обход к своей точке — водителем

        TickFor(60);

        Assert.Equal(1, Count("repair-all"));
        Assert.Contains("drive (300,0; 0,0; h 0,0) воздух сесть — Кузнец Чан Ху", _actions.Calls);
        Assert.True(_world.Position.HorizontalDistanceTo(new Position(0, 0, 0)) < 5, $"стоим в {_world.Position}");
    }

    [Fact]
    public void FarNpcFliesThereRepairsAndFliesBackToFarm()
    {
        Smith(new Position(500, 0, 0));

        TickFor(30);

        Assert.Equal(1, Count("npc-hello"));
        Assert.Equal(1, Count("repair-all"));
        Assert.Equal(1, Count("npc-back"));
        Assert.Contains("drive (500,0; 0,0; h 0,0) воздух сесть — Кузнец Чан Ху", _actions.Calls);
        // Обратно — в центр фарма: точка старта
        Assert.Equal("drive (0,0; 0,0; h 0,0) воздух сесть — места", _actions.Calls.Last(c => c.StartsWith("drive")));
        Assert.True(_world.Position.HorizontalDistanceTo(new Position(0, 0, 0)) <= Trip.Arrived);
        Assert.True(Logged("Вернулся на фарм"));
    }

    [Fact]
    public void NearNpcAlsoFlies()
    {
        // Всегда перелётом на заданной высоте, даже в 20 м: пешком по прямой — в дом или в гору
        Smith(new Position(20, 0, 0));

        TickFor(8);

        Assert.Equal("drive (20,0; 0,0; h 0,0) воздух сесть — Кузнец Чан Ху", _actions.Calls[0]);
        Assert.Equal(_settings.Repair.FlightHeight * 10, Driver.Options!.Air!.Cruise);
        Assert.Equal(1, Count("npc-hello"));
        Assert.Equal(1, Count("repair-all"));
    }

    [Fact]
    public void HoveringAboveNpcLandsBeforeTalking()
    {
        // Висим в воздухе в 11 м над кузнецом: по карте он рядом, но из воздуха сервер говорить не даёт
        Smith(new Position(2, 0, 0));
        _world.Flying = true;
        _world.Position = new Position(0, 11, 0);

        TickFor(8);

        var landed = _actions.Calls.IndexOf("drive (2,0; 0,0; h 0,0) воздух сесть — Кузнец Чан Ху");
        var hello = _actions.Calls.IndexOf("npc-hello");
        Assert.True(landed >= 0 && hello > landed, string.Join(", ", _actions.Calls));
        Assert.Equal(1, Count("repair-all"));
    }

    [Fact]
    public void HoveringNearNpcFliesOverHimAndLands()
    {
        Smith(new Position(20, 0, 0));
        _world.Flying = true;
        _world.Position = new Position(0, 11, 0);

        TickFor(8);

        // Перелётом: у него сел, подошёл на дальность разговора, потом заговорил
        Assert.Equal(["drive (20,0; 0,0; h 0,0) воздух сесть — Кузнец Чан Ху", "drive (20,0; 0,0; h 0,0) дальность 3 — Кузнец Чан Ху", "npc-hello"],
            _actions.Calls.Take(3));
        Assert.Equal(1, Count("repair-all"));
    }

    [Fact]
    public void InTalkReachDropsTripAndTalks()
    {
        // Перелёт ещё идёт, а перс уже висит в 3,4 м над кузнецом (сесть не даёт его тело — оно не читается): говорим отсюда
        Driver.Teleport = false;
        Smith(new Position(20, 0, 0));
        TickFor(0.5);
        Assert.Equal("drive (20,0; 0,0; h 0,0) воздух сесть — Кузнец Чан Ху", _actions.Calls[0]);

        _world.Flying = true;
        _world.Position = new Position(20, 3.4f, 0);
        Driver.Teleport = true;
        TickFor(4);

        Assert.Contains("drive (20,0; 0,0; h 3,4) стоять", _actions.Calls);
        Assert.Equal(1, Count("npc-hello"));
        Assert.Equal(1, Count("repair-all"));
    }

    [Fact]
    public void NpcFarBelowOnGroundIsNotTalkedTo()
    {
        // Стоим на крыше над кузнецом: водитель «дошёл» — ближе не встать; из такой дали не говорим и не чиним
        Driver.Teleport = false;
        Smith(new Position(2, 0, 0));
        _world.Position = new Position(0, 10, 0);
        TickFor(1);
        Assert.Equal("drive (2,0; 0,0; h 0,0) дальность 3 — Кузнец Чан Ху", _actions.Calls.Single());

        Driver.Finish(DriveStatus.Arrived, "ближе не встать: до цели 10,2 м");
        TickFor(2);

        Assert.Equal(0, Count("npc-hello"));
        Assert.True(Logged("Кузнец Чан Ху в 10 м — ближе не подойти"));
    }

    // У NPC: подойти на дальность разговора (к чему идём — он: его сторожа не помеха) и заговорить сразу, без секунды покоя
    [Fact]
    public void ApproachesToTalkReachAndSaysHelloAtOnce()
    {
        Smith(new Position(3, 0, 0));

        TickFor(1);

        Assert.Equal(["drive (3,0; 0,0; h 0,0) дальность 3 — Кузнец Чан Ху", "npc-hello"], _actions.Calls.Take(2));
        Assert.Equal(new Position(3, 0, 0), Driver.Options!.Near);
    }

    [Fact]
    public void ApproachFailedGivesUpAndGoesBack()
    {
        Driver.Teleport = false;
        _settings.Target.FarmPoints = [FarmPoint.At("Поляна", new Position(-100, 0, 0))];
        _settings.Target.FarmCenter = "Поляна";
        Smith(new Position(3, 0, 0));
        TickFor(1);

        Driver.Finish(DriveStatus.Failed, "застрял 9 раз");
        TickFor(1);

        Assert.True(Logged("не подошёл к Кузнец Чан Ху: застрял 9 раз"));
        Assert.Equal(0, Count("npc-hello"));
        Assert.StartsWith("drive (-100,0; 0,0; h 0,0) воздух сесть", _actions.Calls.Last());
    }

    [Fact]
    public void NpcWithoutTidIsFoundByName()
    {
        Smith(new Position(20, 0, 0), tid: 0);

        TickFor(8);

        Assert.Equal(1, Count("npc-hello"));
        Assert.Equal(1, Count("repair-all"));
    }

    [Fact]
    public void NoNpcChosenWarnsOnce()
    {
        TickFor(4);

        Assert.Empty(_actions.Calls);
        Assert.Single(_log, e => e.Message.Contains("не выбран NPC"));
    }

    [Fact]
    public void NpcMissingGivesUpAndFliesBack()
    {
        Smith(new Position(500, 0, 0), inWorld: false);

        TickFor(30);

        Assert.True(Logged("на месте нет"));
        Assert.Equal(0, Count("npc-hello"));
        Assert.True(_world.Position.HorizontalDistanceTo(new Position(0, 0, 0)) <= Trip.Arrived);
    }

    [Fact]
    public void FarNpcIsVisitedToo()
    {
        Smith(new Position(3100, 0, 0));

        TickFor(4);

        Assert.False(Logged("слишком далеко"));
        Assert.NotEmpty(_actions.Calls);
    }

    // Задания: чинит из сумки на месте, даже если «Чинить из сумки» выключено, к NPC из настроек не летит
    [Fact]
    public void QuestsRepairFromBagOnSpot()
    {
        _mode = BotMode.LevelUp;
        _fromBag = true;
        Smith(new Position(300, 0, 0));

        TickFor(8);

        Assert.Equal(["shop", "repair-all", "shop-close"], _actions.Calls.Where(c => c.StartsWith("shop") || c.StartsWith("repair")));
        Assert.DoesNotContain(_actions.Calls, c => c.StartsWith("fly") || c.StartsWith("drive") || c.StartsWith("npc-"));
        Assert.Equal(100, RepairBehavior.WornPercent(_world.Snapshot()));
    }

    // Задания на сервере без лавки из сумки — молчит: к NPC не идёт, в лог не жалуется
    [Fact]
    public void QuestsWithoutBagRepairDoNothing()
    {
        _mode = BotMode.LevelUp;
        _actions.Capabilities = Capabilities.All.Without(Capability.RemoteRepair, "нет лавки из сумки");
        Smith(new Position(3, 0, 0));

        TickFor(6);

        Assert.DoesNotContain(_actions.Calls, c => c.StartsWith("shop") || c.StartsWith("repair") || c.StartsWith("npc-") || c.StartsWith("fly"));
        Assert.False(Logged("чинить не умею"));
    }

    // Задания говорят с NPC — лавку из сумки не открывает, пока окно разговора открыто
    [Fact]
    public void QuestsRepairWaitsWhileTalkingToNpc()
    {
        _mode = BotMode.LevelUp;
        _fromBag = true;
        _world.NpcDialogOpen = true;

        TickFor(4);
        Assert.Equal(0, Count("shop"));

        _world.NpcDialogOpen = false;
        TickFor(8);
        Assert.Equal(1, Count("repair-all"));
    }

    [Fact]
    public void BagOptionWithoutServerSupportGoesToNpc()
    {
        _actions.Capabilities = Capabilities.All.Without(Capability.RemoteRepair, "нет лавки из сумки");
        _settings.Repair.FromBag = true;
        Smith(new Position(3, 0, 0));

        TickFor(6);

        Assert.Equal(0, Count("shop"));
        Assert.Equal(1, Count("npc-hello"));
    }

    [Fact]
    public void FromBagNotRepairedClosesShopAndRetriesLessOften()
    {
        FromBag();
        _repairs = false;

        TickFor(8);

        Assert.True(Logged("прочность не выросла — попробую снова через 10 с"));
        Assert.Equal(new[] { "shop", "repair-all", "shop-close" }, _actions.Calls);

        TickFor(40);

        Assert.Equal(3, Count("repair-all"));
        Assert.True(Logged("через 20 с"));
        Assert.True(Logged("через 40 с"));
        Assert.Equal(3, Count("shop-close"));
    }

    [Fact]
    public void FromBagRetryWaitStopsGrowingAtOneMinute()
    {
        FromBag();
        _repairs = false;

        TickFor(4 * 60);

        Assert.True(Logged("через 60 с"));
        Assert.DoesNotContain(_log, e => e.Message.Contains("через 80 с") || e.Message.Contains("через 120 с"));
    }

    [Fact]
    public void FromBagRepairsOnRetryAndGoesBackToFarming()
    {
        FromBag();
        _repairs = false;
        TickFor(8);

        _repairs = true;
        TickFor(15);

        Assert.Equal(2, Count("repair-all"));
        Assert.True(Logged("Починил"));
        Assert.Equal(100, RepairBehavior.WornPercent(_world.Snapshot()));
    }

    [Fact]
    public void ServerReplyFromChatGoesToLog()
    {
        // Как было в игре: лавки нет — сервер на «Починить всё» пишет в чат «Служба недоступна»; это и есть причина в логе
        FromBag();
        _shopOpens = false;
        _world.Chat.Add(new ChatMessage(++_chatNumber, 10, "Выполняется другая операция", 0));

        TickFor(8);

        Assert.True(Logged("прочность не выросла — сервер: «Служба недоступна» — попробую снова через 10 с"));
        // Старое сообщение (до ремонта) — не ответ
        Assert.DoesNotContain(_log, e => e.Message.Contains("Выполняется другая операция"));
    }

    [Fact]
    public void ShopOpenRefusedRetriesWithoutClosing()
    {
        FromBag();
        _actions.Refuse.Add("shop");

        TickFor(4);

        Assert.True(Logged("лавка не открылась"));
        Assert.Equal(0, Count("repair-all"));
        Assert.Equal(0, Count("shop-close"));
    }

    [Fact]
    public void RefusedRepairCommandClosesShop()
    {
        FromBag();
        _actions.Refuse.Add("repair-all");

        TickFor(8);

        Assert.True(Logged("«Починить всё» не ушло"));
        Assert.Equal(new[] { "shop", "repair-all", "shop-close" }, _actions.Calls);
    }

    // Не чинит (денег нет, NPC не тот) — 3 попытки разговора, потом стоп и Telegram: с ломающимися вещами не фармим
    [Fact]
    public void StillWornAtNpcThreeTriesThenStops()
    {
        Smith(new Position(20, 0, 0));
        _repairs = false;

        for (var i = 0; i < 240 && _stopped is null; i++)
            Tick();

        Assert.True(Logged("прочность не выросла — заговорю снова через 5 с (попытка 2 из 3)"));
        Assert.Equal(3, Count("repair-all"));
        Assert.Equal(3, Count("npc-hello"));
        Assert.Contains("3 попытки у Кузнец Чан Ху не вышли, прочность 4 % — с ломающимися вещами не фармлю", _stopped);
    }

    // Порог поднят (50 %), прочность 40 % — 3 попытки не вышли: не стоп, а фарм и снова через 5 мин, потом через 10;
    // в Telegram — один раз, после первой серии
    [Fact]
    public void HighThreshold_ThreeFailures_FarmsAndRetriesLater()
    {
        _settings.Repair.BelowPercent = 50;
        Wear(4000, 10000);
        Smith(new Position(20, 0, 0));
        _repairs = false;

        TickFor(60);
        Assert.Null(_stopped);
        Assert.True(Logged("3 попытки у Кузнец Чан Ху не вышли; прочность 40 % — фармлю дальше, снова через 5 мин"));
        Assert.True(Logged("Вернулся на фарм"));
        Assert.Equal(3, Count("repair-all"));

        TickFor(5 * 60);
        Assert.Equal(6, Count("repair-all"));
        Assert.True(Logged("прочность 40 % — фармлю дальше, снова через 10 мин"));
        Assert.Single(_log, e => e.Message == "Ремонт у Кузнец Чан Ху не выходит, прочность 40 % — продолжаю фарм, повторю позже");
    }

    // Денег ноль (сервер в чат ничего не сказал) — тоже «нет денег»: стоп и Telegram и при высокой прочности
    [Fact]
    public void HighThreshold_ZeroMoney_Stops()
    {
        _settings.Repair.BelowPercent = 50;
        Wear(4000, 10000);
        Smith(new Position(20, 0, 0));
        _repairs = false;
        _world.Money = 0;

        for (var i = 0; i < 240 && _stopped is null; i++)
            Tick();

        Assert.NotNull(_stopped);
    }

    // Нет денег — стоп и Telegram и при высокой прочности: чинить нечем
    [Fact]
    public void HighThreshold_NoMoney_Stops()
    {
        _settings.Repair.BelowPercent = 50;
        Wear(4000, 10000);
        Smith(new Position(20, 0, 0));
        _repairs = false;
        _noMoney = true;

        for (var i = 0; i < 240 && _stopped is null; i++)
            Tick();

        Assert.Contains("сервер: «Недостаточно денег»", _stopped);
    }

    // Как у игрока после перезахода: «привет» остался без ответа — «Починить всё» не шлём вслепую, заговариваем снова и чиним
    [Fact]
    public void NpcWindowNotOpened_TalksAgainAndRepairs()
    {
        Smith(new Position(20, 0, 0));
        _dialogs = true;
        _helloLost = 1;

        TickFor(40);

        Assert.True(Logged("Ремонт: окно NPC не открылось — заговорю снова через 5 с (попытка 2 из 3)"));
        Assert.Equal(2, Count("npc-hello"));
        Assert.Equal(1, Count("repair-all"));
        Assert.True(Logged("Починил"));
        Assert.True(Logged("Вернулся на фарм"));
        Assert.Null(_stopped);
    }

    // «Служба недоступна» после «Починить всё» — временный отказ: снова заговорить, а не бросать ремонт до «Старт»
    [Fact]
    public void ServiceUnavailableAtNpc_RetriedNotGivenUp()
    {
        Smith(new Position(20, 0, 0));
        _dialogs = true;
        _repairs = false;

        TickFor(12);
        Assert.True(Logged("прочность не выросла — заговорю снова"));
        _repairs = true;
        TickFor(30);

        Assert.True(Logged("Починил"));
        Assert.Null(_stopped);
    }

    [Fact]
    public void DrainDueGoesFirst()
    {
        FromBag();
        _settings.ExpDrain.Enabled = true;
        _settings.ExpDrain.MaxLevel = _world.Level;
        _world.Exp = 90;
        _world.ExpToLevel = 100;

        TickFor(3);

        Assert.Equal(0, Count("shop"));
    }
}
