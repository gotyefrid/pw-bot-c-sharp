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
using Notes.Core.Travel;
using Notes.Core.World;
using Notes.Tests.Fakes;
using Xunit;

namespace Notes.Tests.Brain;

/// <summary>«Выполнение квестов» по очереди игрока: только её задания, порядок строк, «сделано», конец очереди, застрявшее.</summary>
public class QuestBehaviorQueueTests
{
    private const uint Elder = 2206, Guard = 2207, Mentor = 3518;

    private readonly FakeWorld _world = new() { Quests = [], AvailableQuests = [] };
    private readonly FakeActions _actions = new();
    private readonly BotSettings _settings = new();
    private readonly Dictionary<int, QuestCard> _cards = [];
    private readonly Dictionary<int, List<Position>> _points = [];
    private QuestQueue _queue = new();
    // Очередь по нику; null — у всех одна
    private Func<string, QuestQueue>? _own;
    private readonly QuestOrders _orders = new();
    private readonly List<string> _alerts = [];
    private QuestChains? _chains;
    private IReadOnlyList<PreparedQuest> _prepared = [];
    private FakeDriver? _driver;
    private FakeDriver Driver => _driver ??= new FakeDriver(_actions, _world);
    private string? _stopped;
    private IBotRunner? _brain;
    private readonly List<LogEntry> _log = [];

    private sealed class ListSink(List<LogEntry> entries) : ILogSink
    {
        public void Write(LogEntry entry) => entries.Add(entry);
    }

    public QuestBehaviorQueueTests()
    {
        _settings.Pet.Enabled = false;
        _settings.Potions.MpPercent = 0;
        _world.AddSkill(_settings.Combat.AttackSkillId);
        _points[(int)Elder] = [new Position(150, 0, 0)];
        _points[(int)Guard] = [new Position(0, 0, 200)];
        _points[(int)Mentor] = [new Position(3, 0, 0)];
    }

    private IBotRunner Brain
    {
        get
        {
            if (_brain is not null)
                return _brain;
            _brain = BotModes.Create(BotMode.LevelUp, new ActionRunner(new GameControl(_actions, requests: new WorldRequests(), driver: Driver), NullLogger.Instance),
                new ClassSkills(), _settings, new Logger { MinLevel = LogLevel.Debug }.AddSink(new ListSink(_log)).For("мозг"), random: new Random(1),
                quests: new QuestGuide(new GuidePoints(_points))
                {
                    Card = id => _cards.TryGetValue(id, out var card) ? card : null,
                    Queue = _own ?? (_ => _queue),
                    Orders = _orders,
                    Chains = _chains is null ? null : () => _chains,
                    Prepared = _prepared,
                }, land: FakeLand.Flat(), alert: _alerts.Add);
            _brain.StopRequested += reason => _stopped = reason;
            return _brain;
        }
    }

    private void Tick(double seconds = 0.25) => Brain.Tick(_world.Wait(seconds).Snapshot());

    // Задание «поговорить» у NPC: взять у giver, сдать ему же
    private QuestInfo Talk(int id, uint giver, bool canRedo = false)
    {
        var q = new QuestInfo(id, $"Задание {id}", 0, QuestGoals.Talk, giver, [], []) { GiverNpc = giver };
        _cards[id] = new QuestCard(q) { ByNpc = true, CanRedo = canRedo, RecordsDone = true, Category = new QuestCategory(103, "Основные") };
        return q;
    }

    private void Add(int id, bool chain = false)
        => _queue.Add(id, chain, QuestQueue.LinksOf(_chains, null, new HashSet<int>()), i => i.ToString());

    private string? Drive => _actions.Calls.LastOrDefault(c => c.StartsWith("drive"));

    [Fact]
    public void Only_queue_quests_are_taken()
    {
        // Без очереди бот взял бы ближнее у Наставницы
        _world.AvailableQuests = [Talk(1177, Mentor), Talk(50, Elder)];
        Talk(60, Guard);
        Add(50);

        Tick();
        Tick();

        Assert.Contains("(150,0; 0,0; h 0,0)", Drive);
        Assert.DoesNotContain(_actions.Calls, c => c.StartsWith("npc-hello"));
    }

    // Готово, сдаётся NPC, а кому — не знаем: строка застряла с причиной, а не «засчитается само» без конца
    [Fact]
    public void Turn_in_npc_unknown_row_is_stuck_with_reason()
    {
        _world.Quests = [Talk(50, 0)];
        _world.QuestsDone = [];
        Add(50);

        for (var i = 0; i < 8; i++)
            Tick();

        Assert.Equal("не знаю, где NPC, который его принимает", _queue.Stuck[50].Why);
    }

    [Fact]
    public void Link_missing_from_available_is_taken_after_game_check()
    {
        // В «Доступных» его нет (игра не всегда показывает звенья) — проверяем сами
        Talk(60, Guard);
        Add(60);

        Tick();
        Tick();

        Assert.Contains("(0,0; 200,0; h 0,0)", Drive);
    }

    [Fact]
    public void Reorder_switches_main_step()
    {
        Talk(50, Elder);
        Talk(60, Guard);
        Add(50);
        Add(60);
        Tick();
        Tick();
        Assert.Contains("(150,0; 0,0; h 0,0)", Drive);

        _queue.Move(60, 50, QuestQueue.LinksOf(null, null, new HashSet<int>()), i => i.ToString());
        Tick();
        Tick();

        Assert.Contains("(0,0; 200,0; h 0,0)", Drive);
    }

    [Fact]
    public void Row_is_done_when_listed_two_snapshots_in_a_row_and_queue_end_stops()
    {
        Talk(50, Elder);
        Talk(60, Guard);
        Add(50);
        Add(60);
        _world.QuestsDone = [new QuestDone(50, false)];

        Tick();
        Assert.Equal(2, _queue.State.Rows.Count);
        Tick();
        Assert.Equal([60], _queue.State.Rows.Select(r => r.Id));
        Assert.Equal(1, _queue.DoneCount);

        _world.QuestsDone = [new QuestDone(50, false), new QuestDone(60, false)];
        Tick();
        Tick();
        Assert.Empty(_queue.State.Rows);
        // Пройдена — сначала сдать готовое (его нет), потом стоп и одно сообщение в Telegram
        for (var i = 0; i < 8; i++)
            Tick(1);
        Assert.StartsWith("Очередь пройдена: сделано строк 2", _stopped);
        Assert.Equal([_stopped], _alerts);
    }

    [Fact]
    public void Repeatable_quest_is_done_once_by_journal()
    {
        // «Рудокоп»: в сданных он есть, но повторяемый — сделано, когда сданный ботом пропал из журнала
        var miner = Talk(64250, Elder, canRedo: true);
        _world.QuestsDone = [new QuestDone(64250, false)];
        _world.Quests = [miner];
        Add(64250);
        Add(60);
        Talk(60, Guard);

        Tick();
        Tick();
        Assert.Equal(2, _queue.State.Rows.Count);

        _world.Quests = [];
        Tick();
        Tick(20);
        Assert.Equal(2, _queue.State.Rows.Count);
        Tick(11);
        Assert.Equal([60], _queue.State.Rows.Select(r => r.Id));
    }

    // Повторяемое сделано и ушло из очереди — поставили снова: строка работает, а не уходит сразу «сделанной»
    [Fact]
    public void Repeatable_quest_added_again_is_done_again()
    {
        var miner = Talk(64250, Elder, canRedo: true);
        _world.Quests = [miner];
        Add(64250);
        Add(60);
        Talk(60, Guard);
        Tick();
        _world.Quests = [];
        Tick();
        Tick(31);
        Assert.Equal([60], _queue.State.Rows.Select(r => r.Id));

        Add(64250);
        for (var i = 0; i < 4; i++)
            Tick(1);

        Assert.Contains(_queue.State.Rows, r => r.Id == 64250);
    }

    [Fact]
    public void Chain_row_goes_on_to_next_link_after_turn_in()
    {
        _chains = new QuestChains([new QuestLink(70, 71, [], 0, []), new QuestLink(71, 0, [], 0, [])]);
        Talk(70, Elder);
        Talk(71, Guard);
        Add(70, chain: true);
        _world.QuestsDone = [new QuestDone(70, false)];

        Tick();
        Tick();
        Tick();

        Assert.Single(_queue.State.Rows);
        Assert.Contains("(0,0; 200,0; h 0,0)", Drive);
    }

    [Fact]
    public void Nothing_to_do_stops_with_reasons_after_a_pause()
    {
        Talk(50, Elder);
        _actions.QuestCheckAnswers[50] = 7;
        Add(50);

        Tick();
        Tick(2);
        Assert.Null(_stopped);
        Tick(2);
        Tick(2);

        Assert.StartsWith("Очередь: делать больше нечего", _stopped);
        Assert.Contains("мал уровень", _stopped);
    }

    private const uint Moth = 1000;

    private QuestInfo Moths(int id = 1204)
    {
        var q = new QuestInfo(id, "Мотыльки", 0, QuestGoals.Kill, Elder, [new QuestTarget(Moth, 10, 3)], []);
        _cards[id] = new QuestCard(q) { ByNpc = true, RecordsDone = true };
        return q;
    }

    // Ни до одного места цели не дойти: без очереди — стоп; с очередью — строка застряла, бот идёт к следующей
    [Fact]
    public void All_spots_unreachable_row_is_stuck_and_next_row_goes_on()
    {
        _world.Quests = [Moths()];
        _points[(int)Moth] = [new Position(120, 0, 0)];
        Talk(60, Guard);
        Add(1204);
        Add(60);
        Tick();
        Tick();

        Driver.Finish(DriveStatus.Failed, "не дойти: цель вне сетки");
        for (var i = 0; i < 6; i++)
            Tick();

        Assert.Null(_stopped);
        Assert.Equal("не дойти ни до одного места цели", _queue.Stuck[1204].Why);
        Assert.Equal(1, _queue.Stuck[1204].Tries);
        Assert.Contains("(0,0; 200,0; h 0,0)", Drive);
    }

    // Строка одна: застряла — бот ждёт повтора, а не встаёт
    [Fact]
    public void Only_row_stuck_waits_for_retry_instead_of_stop()
    {
        _world.Quests = [Moths()];
        _points[(int)Moth] = [new Position(120, 0, 0)];
        Add(1204);
        Tick();
        Tick();

        Driver.Finish(DriveStatus.Failed, "не дойти: цель вне сетки");
        for (var i = 0; i < 10; i++)
            Tick(1);

        Assert.Null(_stopped);
        Assert.Equal(1, _queue.Stuck[1204].Tries);
        Assert.StartsWith("очередь: делать нечего — жду повтора", Brain.Part<QuestBehavior>()!.Status);
    }

    // Цель, которую бот не умеет, у задания из очереди: строка застряла, а не стоп
    [Fact]
    public void Unknown_goal_in_queue_is_stuck_not_stop()
    {
        var escort = new QuestInfo(800, "Проводить купца", 0, 9, Elder, [], []);
        _cards[800] = new QuestCard(escort) { ByNpc = true, RecordsDone = true };
        _world.Quests = [escort];
        Add(800);

        for (var i = 0; i < 4; i++)
            Tick();

        Assert.Null(_stopped);
        Assert.Equal($"цель «{QuestGoals.Text(9)}» бот пока не делает", _queue.Stuck[800].Why);
        Assert.Equal(1, _queue.Stuck[800].Tries);
    }

    // Мест мобов цели не знаем: у задания из очереди строка застряла, бот идёт к следующей
    [Fact]
    public void Unknown_mob_places_row_is_stuck_and_next_row_goes_on()
    {
        _world.Quests = [Moths()];
        Talk(60, Guard);
        Add(1204);
        Add(60);

        for (var i = 0; i < 4; i++)
            Tick();

        Assert.Null(_stopped);
        Assert.Equal("не знаю, где цель: мест нет в справочнике", _queue.Stuck[1204].Why);
        Assert.Contains("(0,0; 200,0; h 0,0)", Drive);
    }

    // Собрать предметы, а ресурса с ними нет в справочнике: у задания из очереди строка застряла, а не стоп
    [Fact]
    public void Unknown_resource_row_is_stuck_not_stop()
    {
        var herbs = new QuestInfo(500, "Собрать травы", 0, QuestGoals.Collect, Elder, [], [new QuestTarget(3098, 5, null)]);
        _cards[500] = new QuestCard(herbs) { ByNpc = true, RecordsDone = true };
        _world.Quests = [herbs];
        Add(500);

        for (var i = 0; i < 4; i++)
            Tick();

        Assert.Null(_stopped);
        Assert.StartsWith("не знаю, где взять предмет 3098", _queue.Stuck[500].Why);
    }

    // «Дойти до места», а где место — не знаем: у задания из очереди строка застряла, а не стоп
    [Fact]
    public void Unknown_place_to_reach_row_is_stuck_not_stop()
    {
        var reach = new QuestInfo(58217, "Зона", 0, QuestGoals.Reach, 0, [], []);
        _cards[58217] = new QuestCard(reach) { ByNpc = false, RecordsDone = true };
        _world.Quests = [reach];
        Add(58217);

        for (var i = 0; i < 4; i++)
            Tick();

        Assert.Null(_stopped);
        Assert.Equal("не знаю, где место", _queue.Stuck[58217].Why);
    }

    // Где NPC, который даёт задание, не знаем: у задания из очереди строка застряла, а не стоп
    [Fact]
    public void Unknown_npc_row_is_stuck_not_stop()
    {
        _points.Remove((int)Guard);
        Talk(60, Guard);
        Add(60);

        for (var i = 0; i < 4; i++)
            Tick();

        Assert.Null(_stopped);
        Assert.Equal("не знаю, где NPC 2207", _queue.Stuck[60].Why);
    }

    private void AddNpc(uint wid, uint tid, string name, float distance)
        => _world.Npcs.Add(new NpcInfo(wid, wid, NpcKind.Npc, NpcState.Standing, 0, new Position(distance, 0, 0), name, 0) { Tid = (int)tid });

    // NPC трижды не принял сдачу: без очереди — в «не брать»; с очередью — строка застряла, «не брать» не трогаем
    [Fact]
    public void Turn_in_refused_three_times_is_stuck_not_never_take()
    {
        var never = new List<string>();
        _orders.NeverTake = never.Add;
        _world.Quests = [Talk(50, Elder)];
        AddNpc(0x801000FD, Elder, "Старейшина", 2);
        Add(50);

        for (var i = 0; i < 3; i++)
        {
            Tick();
            Tick(1.1);
            Tick(4.1);
        }
        for (var i = 0; i < 5; i++)
            Tick(1);

        Assert.Equal(3, _actions.Calls.Count(c => c == "return-task 50"));
        Assert.Empty(never);
        Assert.Equal("NPC не принимает сдачу (3 раза)", _queue.Stuck[50].Why);
        Assert.Null(_stopped);
    }

    // NPC трижды не дал задание из очереди: строка застряла (через 5 мин — снова), бот идёт к следующей
    [Fact]
    public void Take_refused_three_times_is_stuck_and_next_row_goes_on()
    {
        Talk(50, Elder);
        Talk(60, Guard);
        AddNpc(0x801000FD, Elder, "Старейшина", 2);
        Add(50);
        Add(60);

        for (var i = 0; i < 3; i++)
        {
            Tick();
            Tick(1.1);
            Tick(4.1);
        }
        for (var i = 0; i < 3; i++)
            Tick(1);

        Assert.Equal(3, _actions.Calls.Count(c => c == "accept-task 50"));
        Assert.Equal("NPC не дал 3 раза", _queue.Stuck[50].Why);
        Assert.Contains("(0,0; 200,0; h 0,0)", Drive);
        Assert.Null(_stopped);
    }

    // «Рейс»: повторяемое за деньги, выполняется при взятии. Перс рядом со Старейшиной
    private void AddTrip(bool? canRedo = true)
    {
        var q = new QuestInfo(77, "Рейс", 0, QuestGoals.Instant, 0, [], []) { GiverNpc = Elder };
        _cards[77] = new QuestCard(q) { ByNpc = false, CanRedo = canRedo, RecordsDone = false, WaitSeconds = 0, NeedMoney = 20000, Category = new QuestCategory(103, "Основные") };
        _world.Money = 100000;
        _world.QuestsDone = [];
        AddNpc(0x801000FD, Elder, "Старейшина", 2);
        Add(77);
    }

    private int Trips => _actions.Calls.Count(c => c == "accept-task 77");

    // Автосбор такое не ставит: купил бы, строка закрылась, очередь пуста — и снова по кругу. Причина — на странице
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Auto_gather_does_not_buy_paid_instant_quest(bool items)
    {
        _settings.Quests.AutoGather = true;
        AddTrip();
        if (items)
        {
            _cards[77] = _cards[77] with { NeedMoney = 0, Quest = _cards[77].Quest with { Goal = QuestGoals.Collect, Items = [new QuestTarget(900, 5, null)] } };
            _world.Bag.Add(new InventoryItem(0, 900, 0, 500, null, null));
        }
        _queue.Remove(77, r => [r.Id], i => i.ToString());
        _brain = null;
        _world.AvailableQuests = [_cards[77].Quest];
        for (var i = 0; i < 120 && _stopped is null; i++)
        {
            var before = Trips;
            Tick(1);
            _world.Money -= 20000 * (Trips - before);
        }

        Assert.Equal(0, Trips);
        Assert.Equal((77, "засчитывается само, повторяемое — добавьте сами"), (Assert.Single(_queue.Gathered!.Skipped).Id, _queue.Gathered.Skipped[0].Why));
        Assert.Contains("Собрать нечего", _stopped);
    }

    private void AskTrip()
    {
        for (var i = 0; i < 20 && Trips == 0; i++)
            Tick();
        Assert.Equal(1, Trips);
    }

    // В журнал не попало: видно по деньгам
    [Fact]
    public void Paid_instant_quest_is_bought_once_when_money_is_taken()
    {
        AddTrip();
        AskTrip();
        _world.Money -= 20000;
        for (var i = 0; i < 60; i++)
            Tick(1);

        Assert.Equal(1, Trips);
        Assert.Empty(_queue.State.Rows);
        Assert.Equal(1, _queue.DoneCount);

        // Игрок поставил снова — покупает ещё раз
        Add(77);
        Assert.Null(_queue.Asked(_world.Name, 77));
    }

    // Потрачено не столько, сколько стоит (игрок купил что-то сам) — это не «сделано»
    [Fact]
    public void Other_spending_is_not_a_paid_instant_quest()
    {
        AddTrip();
        AskTrip();
        _world.Money -= 30000;
        for (var i = 0; i < 10; i++)
            Tick(1);

        Assert.Equal(1, Trips);
        Assert.True(_queue.IsStuck(77, _world.Time));
    }

    // Мелькнуло в журнале (во время разговора) и пропало — сделано сразу, без ожидания
    [Fact]
    public void Paid_instant_quest_seen_in_journal_is_done_when_gone()
    {
        AddTrip();
        AskTrip();
        _world.Quests = [_cards[77].Quest];
        Tick();
        _world.Quests = [];
        for (var i = 0; i < 8; i++)
            Tick();

        Assert.Equal(1, Trips);
        Assert.Empty(_queue.State.Rows);
        Assert.Equal(1, _queue.DoneCount);
    }

    // С «Рейсом» опустел весь журнал — это перезаход, а не «сделано»: сразу строку не закрываем и второй раз не просим
    [Fact]
    public void Paid_instant_quest_waits_when_whole_journal_is_gone()
    {
        var other = Talk(90, Guard);
        AddTrip();
        _world.Quests = [other];
        AskTrip();
        _world.Quests = [other, _cards[77].Quest];
        for (var i = 0; i < 4; i++)
            Tick();
        _world.Quests = [];
        for (var i = 0; i < 8; i++)
            Tick();
        Assert.Single(_queue.State.Rows);

        _world.Quests = [other];
        for (var i = 0; i < 4; i++)
            Tick();
        Assert.Empty(_queue.State.Rows);
        Assert.Equal(1, Trips);
    }

    // Неясно, прошло ли взятие: застряла без повтора по времени и после «Стоп → Старт»; «Повторить» — ещё одна просьба
    [Fact]
    public void Paid_instant_quest_unclear_is_stuck_until_retry()
    {
        AddTrip();
        AskTrip();
        for (var i = 0; i < 10; i++)
            Tick(1);
        Assert.Null(_queue.Stuck[77].Until);
        Assert.Contains("засчиталось ли", _queue.Stuck[77].Why);
        _brain = null;
        for (var i = 0; i < 40; i++)
            Tick(20);
        Assert.Equal(1, Trips);
        Assert.Single(_queue.State.Rows);

        _brain = null;
        _queue.Retry(77, QuestQueue.LinksOf(null, null, new HashSet<int>()), i => i.ToString());
        for (var i = 0; i < 40; i++)
            Tick(1);
        Assert.Equal(2, Trips);
        Assert.Null(_queue.Stuck[77].Until);
    }

    // Остановили посреди просьбы — после «Старт» второй раз не платим
    [Fact]
    public void Paid_instant_quest_stopped_in_deal_is_not_asked_again()
    {
        AddTrip();
        AskTrip();
        _brain = null;
        for (var i = 0; i < 40; i++)
            Tick(1);

        Assert.Equal(1, Trips);
        Assert.Null(_queue.Stuck[77].Until);
    }

    // Окно перезапустили: из очереди остаётся только сохранённое
    private void Restart()
    {
        _brain = null;
        _queue = new QuestQueue(_queue.State);
    }

    // Окно закрыли сразу после просьбы или когда уже «не видно» — платим один раз, дальше только по «Повторить»
    [Theory]
    [InlineData(0)]
    [InlineData(10)]
    public void Paid_instant_quest_is_not_asked_again_after_restart(int seconds)
    {
        AddTrip();
        AskTrip();
        for (var i = 0; i < seconds; i++)
            Tick(1);
        Restart();
        for (var i = 0; i < 40; i++)
            Tick(1);

        Assert.Equal(1, Trips);
        Assert.Null(_queue.Stuck[77].Until);

        _queue.Retry(77, QuestQueue.LinksOf(null, null, new HashSet<int>()), i => i.ToString());
        for (var i = 0; i < 40; i++)
            Tick(1);
        Assert.Equal(2, Trips);
    }

    [Fact]
    public void Ask_is_saved_before_it_is_sent()
    {
        int? sent = null;
        _queue = new QuestQueue(null, (_, now) =>
        {
            if (now.Asked.Count > 0)
                sent ??= Trips;
            return now;
        });
        AddTrip();
        AskTrip();

        Assert.Equal(0, sent);
    }

    // Взято за плату (повторяемое, обычная сдача у NPC)
    private QuestInfo AddPaid()
    {
        var q = Talk(80, Elder, canRedo: true);
        _cards[80] = _cards[80] with { NeedMoney = 5000 };
        _world.Money = 100000;
        _world.QuestsDone = [];
        AddNpc(0x801000FD, Elder, "Старейшина", 2);
        Add(80);
        return q;
    }

    private int Taken => _actions.Calls.Count(c => c == "accept-task 80");

    private bool Returned => _actions.Calls.Any(c => c.StartsWith("return-task 80"));

    private QuestInfo TakePaid()
    {
        var q = AddPaid();
        for (var i = 0; i < 20 && Taken == 0; i++)
            Tick();
        _world.Quests = [q];
        for (var i = 0; i < 3; i++)
            Tick();
        return q;
    }

    // Взяли за плату, окно закрыли, задание пропало (сдано руками или провалено): просьбы без ответа нет — решает игра
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Paid_quest_gone_while_window_was_closed_is_up_to_the_game(bool gives)
    {
        TakePaid();
        Assert.Empty(_queue.State.Asked);
        Restart();
        _world.Quests = [];
        _actions.QuestCheckAnswers[80] = gives ? 0u : 21u;
        for (var i = 0; i < 20; i++)
            Tick(1);

        Assert.Equal(gives, Taken > 1);
        Assert.DoesNotContain(_queue.Stuck.Values, s => s.Why.Contains("засчиталось ли"));
    }

    // Журнал после перезахода первые ходы пуст, а задание с отметкой «неясно» в нём лежит: сдаёт, а не стоит до «Повторить»
    [Theory]
    [InlineData(0)]
    [InlineData(4)]
    [InlineData(20)]
    [InlineData(40)]
    public void Unclear_quest_back_in_journal_goes_on(int empty)
    {
        var q = AddPaid();
        _queue.MarkAsked(_world.Name, 80, done: false);
        Restart();
        _world.Quests = [];
        for (var i = 0; i < empty; i++)
            Tick(1);
        Assert.Equal(empty > 30, _queue.Stuck.ContainsKey(80));
        Assert.Equal(empty > 35, _stopped is not null);
        _world.Quests = [q];
        for (var i = 0; i < 40 && !Returned; i++)
            Tick(1);

        Assert.True(Returned);
        Assert.Equal(0, Taken);
        Assert.Empty(_queue.Stuck);
    }

    // Просили, ответа не видели, а игра теперь не даёт: причина — её, а не «не видно»; даст — всё равно не просим
    [Fact]
    public void Unclear_quest_refused_by_the_game_is_not_stuck()
    {
        AddTrip();
        AskTrip();
        Restart();
        _actions.QuestCheckAnswers[77] = 21;
        for (var i = 0; i < 40; i++)
            Tick(1);
        Assert.Empty(_queue.Stuck);
        Assert.Contains("не его время", _stopped);

        _actions.QuestCheckAnswers.Remove(77);
        _brain = null;
        for (var i = 0; i < 60; i++)
            Tick(1);
        Assert.Contains("засчиталось ли", _queue.Stuck[77].Why);
        Assert.Equal(1, Trips);
    }

    // Платное повторяемое без сдачи NPC пропало из журнала, окно перезапустили до или после JournalGone, игра даёт его снова — платим
    // один раз
    [Theory]
    [InlineData(1, true, 36000)]
    [InlineData(10, true, 36000)]
    [InlineData(29, true, 36000)]
    [InlineData(32, true, 36000)]
    [InlineData(10, false, 36000)]
    [InlineData(1, true, 0)]
    [InlineData(29, true, 0)]
    public void Paid_self_completing_quest_is_paid_once(int seconds, bool restart, int limit)
    {
        TakeFee(limit);
        _world.Quests = [];
        for (var i = 0; i < seconds; i++)
            Tick(1);
        if (restart)
            Restart();
        else
            _brain = null;
        for (var i = 0; i < 60; i++)
            Tick(1);

        Assert.Equal(1, Taken);
    }

    // Журнал лишь мигнул (перезаход) — задание снова в нём, отметки нет
    [Fact]
    public void Paid_self_completing_quest_back_in_journal_leaves_no_mark()
    {
        var q = TakeFee(36000);
        _world.Quests = [];
        Tick(1);
        Assert.False(_queue.Asked(_world.Name, 80));
        _world.Quests = [q];
        Tick(1);

        Assert.Empty(_queue.State.Asked);
        Assert.DoesNotContain(_queue.Stuck.Values, s => s.Why.Contains("засчиталось ли"));
    }

    // «Убить» за взнос, засчитывается само; взято и лежит в журнале
    private QuestInfo TakeFee(int limit)
    {
        var q = new QuestInfo(80, "Взнос", 0, QuestGoals.Kill, 0, [new QuestTarget(500, 1, 0)], []) { GiverNpc = Elder, TimeLimit = limit };
        _cards[80] = new QuestCard(q) { ByNpc = false, CanRedo = true, RecordsDone = true, WaitSeconds = 0, NeedMoney = 5000, Category = new QuestCategory(103, "Основные") };
        _world.Money = 100000;
        _world.QuestsDone = [];
        AddNpc(0x801000FD, Elder, "Старейшина", 2);
        Add(80);
        for (var i = 0; i < 20 && Taken == 0; i++)
            Tick();
        Assert.Equal(1, Taken);
        _world.Quests = [q];
        for (var i = 0; i < 3; i++)
            Tick();
        return q;
    }

    // Просьба ушла, «Стоп» до ответа, NPC не дал: взятое было бы в журнале — просим снова
    [Fact]
    public void Paid_quest_stopped_in_deal_and_not_given_is_asked_again()
    {
        AddPaid();
        for (var i = 0; i < 20 && Taken == 0; i++)
            Tick();
        Restart();
        for (var i = 0; i < 20; i++)
            Tick(1);

        Assert.True(Taken > 1);
    }

    // Бот сдал, окно закрыли раньше, чем закрылась строка: после запуска — сделано, второй раз не берём и не платим
    [Fact]
    public void Paid_quest_handed_in_just_before_restart_is_done()
    {
        TakePaid();
        for (var i = 0; i < 20 && !Returned; i++)
            Tick();
        Assert.True(Returned);
        _world.Quests = [];
        Tick();
        Tick();
        Restart();
        for (var i = 0; i < 20; i++)
            Tick(1);

        Assert.Equal(1, Taken);
        Assert.Empty(_queue.Stuck);
        Assert.Empty(_queue.State.Rows);
        Assert.Empty(_queue.State.Asked);
    }

    // Застряло «не видно», игрок поставил задание заново — просим; автосбор такого не решает
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Unclear_quest_added_again_by_player_is_asked(bool gather)
    {
        AddTrip();
        AskTrip();
        for (var i = 0; i < 10; i++)
            Tick(1);
        Assert.Contains("засчиталось ли", _queue.Stuck[77].Why);
        _queue.Remove(77, r => [r.Id], i => $"{i}");
        if (gather)
            _queue.Together(() => Add(77));
        else
            Add(77);
        _brain = null;
        for (var i = 0; i < 20; i++)
            Tick(1);

        Assert.Equal(gather ? 1 : 2, Trips);
    }

    // NPC не дал — не заплачено: просим ещё, как обычное, и «не видно» не пишем
    [Fact]
    public void Paid_quest_not_given_is_asked_three_times()
    {
        AddPaid();
        for (var i = 0; i < 40; i++)
            Tick(1);

        Assert.Equal(3, Taken);
        Assert.Null(_queue.Asked(_world.Name, 80));
    }

    // Сдано — неясного не остаётся: поставили снова — берёт снова
    [Fact]
    public void Paid_quest_done_leaves_no_unclear_mark()
    {
        var q = AddPaid();
        for (var i = 0; i < 20 && Taken == 0; i++)
            Tick();
        _world.Quests = [q];
        for (var i = 0; i < 20 && !_actions.Calls.Any(c => c.StartsWith("return-task 80")); i++)
            Tick();
        _world.Quests = [];
        for (var i = 0; i < 10; i++)
            Tick(1);

        Assert.Empty(_queue.State.Rows);
        Assert.Empty(_queue.State.Asked);
    }

    // Повторяемое звено сделано, строка ещё идёт: после перезапуска — следующее звено, а не это заново
    [Fact]
    public void Repeatable_link_is_not_done_again_after_restart()
    {
        _chains = new QuestChains([new QuestLink(70, 71, [], 0, []), new QuestLink(71, 0, [], 0, [])]);
        var first = Talk(70, Elder, canRedo: true);
        Talk(71, Guard);
        Add(71, chain: true);
        _world.QuestsDone = [];
        _world.Quests = [first];
        Tick();
        _world.Quests = [];
        Tick();
        Tick(31);
        Restart();
        Tick();
        Tick();

        Assert.True(_queue.Asked(_world.Name, 70));
        Assert.Contains("(0,0; 200,0; h 0,0)", Drive);
    }

    // Ник не прочитан (вход в мир) — очередь в этот ход не трогаем; вошёл другой персонаж — его очередь только по «Старт»
    [Fact]
    public void Other_character_stops_the_bot_and_queues_are_left_alone()
    {
        Talk(50, Elder);
        Talk(60, Guard);
        Add(50);
        var other = new QuestQueue(QuestQueueState.Empty with { Rows = [new QuestQueueRow(60, false)] });
        _own = n => n == "Бета" ? other : _queue;
        _world.AvailableQuests = [_cards[50].Quest, _cards[60].Quest];
        _world.QuestsDone = [];
        var name = _world.Name;
        Tick();
        _world.QuestsDone = [new QuestDone(50, false)];
        _world.Name = "";
        for (var i = 0; i < 4; i++)
            Tick();
        Assert.Null(_stopped);
        Assert.Single(_queue.State.Rows);

        _world.Name = "Бета";
        _world.QuestsDone = [new QuestDone(50, false), new QuestDone(60, false)];
        for (var i = 0; i < 4; i++)
            Tick();
        Assert.StartsWith($"в клиенте другой персонаж: Бета, а бот запущен для {name}", _stopped);
        Assert.Single(_queue.State.Rows);
        Assert.Single(other.State.Rows);
        Assert.DoesNotContain("(0,0; 200,0; h 0,0)", Drive ?? "");
    }

    // Не повторяемое с тем же видом цели — по-прежнему: игра больше не даёт — сделано, даёт — просим до трёх раз
    [Theory]
    [InlineData(false)]
    [InlineData(null)]
    public void Ordinary_instant_quest_keeps_three_tries(bool? canRedo)
    {
        AddTrip(canRedo);
        for (var i = 0; i < 40; i++)
            Tick(1);

        Assert.Equal(3, Trips);
        Assert.NotNull(_queue.Stuck[77].Until);
    }

    // Застрявшее звено через 5 мин — снова в работе
    [Fact]
    public void Stuck_link_is_tried_again_after_five_minutes()
    {
        Talk(50, Elder);
        AddNpc(0x801000FD, Elder, "Старейшина", 2);
        Add(50);
        for (var i = 0; i < 3; i++)
        {
            Tick();
            Tick(1.1);
            Tick(4.1);
        }
        Tick(1);
        Assert.True(_queue.IsStuck(50, _world.Snapshot().Time));

        Tick(300);
        Tick();
        Tick(1.1);

        Assert.Equal(4, _actions.Calls.Count(c => c == "accept-task 50"));
        Assert.Null(_stopped);
    }

    // Строки переставили посреди боя с мобом цели: бой доводится до конца, потом — новая главная строка
    [Fact]
    public void Reorder_during_fight_finishes_the_fight_first()
    {
        _settings.Combat.UseSkill = true;
        _world.Quests = [Moths()];
        // Места мотылей — за спиной: к строке 60 они не по дороге
        _points[(int)Moth] = [new Position(-150, 0, 0)];
        Talk(60, Guard);
        Add(1204);
        Add(60);
        var moth = new NpcInfo(0x80103FA0, 0x80103FA0, NpcKind.Mob, NpcState.Standing, 0, new Position(12, 0, 0), "Мотыль", 0) { Tid = (int)Moth };
        _world.Npcs.Add(moth);
        Tick();
        _world.TargetWid = moth.Wid;
        Tick();
        Assert.StartsWith("apply", _actions.Calls.Last());

        _queue.Move(60, 1204, QuestQueue.LinksOf(null, null, new HashSet<int>()), i => i.ToString());
        for (var i = 0; i < 4; i++)
            Tick(0.5);
        Assert.Null(Drive);

        // Моб убит — к новой первой строке
        _world.Npcs.Remove(moth);
        _world.TargetWid = 0;
        for (var i = 0; i < 4; i++)
            Tick(0.5);
        Assert.Contains("(0,0; 200,0; h 0,0)", Drive);
    }

    // Как 6037 после одного из 5988…5991: задание 3 сервер выдаёт после 1 или после 2
    private void AnyOfTwo()
    {
        _chains = new QuestChains([new QuestLink(1, 3, [], 0, []), new QuestLink(2, 3, [], 0, []), new QuestLink(3, 0, [], 0, [])]);
        Talk(1, Elder);
        Talk(2, Elder);
        Talk(3, Elder);
        _actions.QuestCheckAnswers[3] = 15;
    }

    // Источник не выбран: строка ждёт выбора игрока, бот идёт к следующей
    [Fact]
    public void Unchosen_variant_waits_for_player_and_next_row_goes_on()
    {
        AnyOfTwo();
        Talk(60, Guard);
        Add(3, chain: true);
        Add(60);

        for (var i = 0; i < 3; i++)
            Tick();

        Assert.Equal("добавьте одно из заданий: «Задание 1», «Задание 2»", _queue.Notes[3]);
        Assert.Contains("(0,0; 200,0; h 0,0)", Drive);
    }

    // Источник взят (ещё не сдан) — выбор сделан: он в строке, бот сдаёт его, а не ждёт вечно
    [Fact]
    public void Taken_variant_counts_as_choice()
    {
        AnyOfTwo();
        _world.Quests = [_cards[1].Quest];
        Add(3, chain: true);

        for (var i = 0; i < 3; i++)
            Tick();

        Assert.False(_queue.Notes.ContainsKey(3));
        Assert.Contains("(150,0; 0,0; h 0,0)", Drive);
    }

    // Готовых к сдаче 5: сдаём все до нуля — после первой сдачи (осталось 4) бот идёт к следующей сдаче, а не к главной строке
    [Fact]
    public void Five_ready_are_handed_in_to_zero_across_replans()
    {
        const uint NearNpc = 2300, BackNpc = 2400;
        _points[(int)NearNpc] = [new Position(2, 0, 0)];
        _points[(int)BackNpc] = [new Position(-200, 0, 0)];
        _points[(int)Moth] = [new Position(200, 0, 0)];
        AddNpc(0x80100100, NearNpc, "Ближний", 2);
        var ready = new[] { Killed(11, NearNpc) }.Concat(Enumerable.Range(12, 4).Select(id => Killed(id, BackNpc))).ToList();
        _world.Quests = [Moths(), .. ready];
        Add(1204);
        foreach (var q in ready)
            Add(q.Id);

        Tick();
        Tick(1.1);
        Assert.Equal("return-task 11", _actions.Calls.Last());
        _world.Quests = _world.Quests.Where(q => q.Id != 11).ToList();
        for (var i = 0; i < 4; i++)
            Tick(1.1);

        Assert.Contains("(-200,0; 0,0; h 0,0)", Drive);
    }

    // «Делать нечего» — 5 с подряд: ход занял бой — после него отсчёт заново, и конец очереди наступает как обычно
    [Fact]
    public void Nothing_to_do_counts_only_consecutive_seconds()
    {
        Talk(50, Elder);
        _actions.QuestCheckAnswers[50] = 7;
        Add(50);
        for (var i = 0; i < 4; i++)
            Tick(1);
        Assert.Contains("смотрю, что дальше", Brain.Status);

        var wolf = _world.AddMob(0x9001, "Волк", 2);
        _world.Replace(wolf, m => m with { TargetWid = _world.Snapshot().Host.Wid });
        for (var i = 0; i < 5; i++)
            Tick(1);
        _world.Npcs.RemoveAll(n => n.Wid == 0x9001);
        for (var i = 0; i < 4; i++)
            Tick(1);
        Assert.Null(_stopped);
        for (var i = 0; i < 4; i++)
            Tick(1);

        Assert.StartsWith("Очередь: делать больше нечего", _stopped);
    }

    // Цель «убить» набрана — готово к сдаче
    private QuestInfo Killed(int id, uint award)
    {
        var q = new QuestInfo(id, $"Убито {id}", 0, QuestGoals.Kill, award, [new QuestTarget(Moth, 5, 5)], []);
        _cards[id] = new QuestCard(q) { ByNpc = true, RecordsDone = true };
        return q;
    }

    // «Поговорить» не из очереди — только попутно: очереди делать нечего, а его NPC за 3 км — бот туда не едет, а встаёт с причиной
    [Fact]
    public void Talk_out_of_queue_far_away_is_not_a_reason_to_go()
    {
        const uint FarNpc = 2900;
        _points[(int)FarNpc] = [new Position(3000, 0, 0)];
        _world.Quests = [Talk(70, FarNpc)];
        Talk(50, Elder);
        _actions.QuestCheckAnswers[50] = 7;
        Add(50);

        for (var i = 0; i < 6; i++)
            Tick(1.5);

        Assert.Null(Drive);
        Assert.StartsWith("Очередь: делать больше нечего", _stopped);
    }

    // Пустая очередь при «Старт» (галки нет): бот задания сам не берёт, встаёт с понятным текстом; Telegram — нет
    [Fact]
    public void Empty_queue_does_not_take_quests_and_stops_with_hint()
    {
        _world.AvailableQuests = [Talk(50, Elder), Talk(60, Guard)];

        for (var i = 0; i < 8; i++)
            Tick(1);

        Assert.Null(Drive);
        Assert.StartsWith("Очередь пуста — добавьте квесты", _stopped);
        Assert.Empty(_alerts);
    }

    // Решение владельца (22.12): пустая очередь, а в журнале готовое не из очереди — встать сразу, ничего не сдавая
    [Fact]
    public void Empty_queue_stops_at_once_without_handing_in()
    {
        _world.Quests = [Killed(11, Elder)];

        Tick();
        Tick();

        Assert.Null(Drive);
        Assert.StartsWith("Очередь пуста", _stopped);
    }

    // Галка «собирать по окончании»: очередь пуста — собрал новую по плану и пошёл делать
    [Fact]
    public void Auto_gather_fills_empty_queue_and_goes()
    {
        _settings.Quests.AutoGather = true;
        _world.AvailableQuests = [Talk(50, Elder), Talk(60, Guard)];

        for (var i = 0; i < 8; i++)
            Tick(1);

        Assert.Equal([50, 60], _queue.State.Rows.Select(r => r.Id));
        Assert.Equal(2, _queue.Gathered!.Added);
        Assert.Null(_stopped);
        Assert.Contains("(150,0; 0,0; h 0,0)", Drive);
    }

    // Собрать нечего — стоп, а не круг; в тексте — почему
    [Fact]
    public void Auto_gather_with_nothing_to_take_stops()
    {
        _settings.Quests.AutoGather = true;
        var escort = new QuestInfo(800, "Проводить купца", 0, 9, Elder, [], []) { GiverNpc = Elder };
        _cards[800] = new QuestCard(escort) { ByNpc = true, Category = new QuestCategory(103, "Основные") };
        _world.AvailableQuests = [escort];
        Talk(10, Elder);
        Add(10);
        _world.QuestsDone = [new QuestDone(10, false)];

        for (var i = 0; i < 12; i++)
            Tick(1);

        Assert.Contains("Собрать нечего", _stopped);
        Assert.Equal("Проводить купца", Assert.Single(_queue.Gathered!.Skipped).Name.Trim('«', '»'));
        Assert.Single(_alerts);
    }

    // Очередь убрал игрок на ходу («Очистить»), галка стоит: новую не собираем — сдать готовое и встать, без Telegram
    [Fact]
    public void Queue_cleared_by_player_is_not_gathered_again()
    {
        _settings.Quests.AutoGather = true;
        _world.AvailableQuests = [Talk(50, Elder), Talk(60, Guard)];
        Add(50);
        Tick();
        Tick();

        _queue.Clear();
        for (var i = 0; i < 8; i++)
            Tick(1);

        Assert.Equal("Очередь убрана — останавливаюсь", _stopped);
        Assert.Null(_queue.Gathered);
        Assert.Empty(_alerts);
    }

    // Ночной запуск: пустая при «Старт», галка — бот собрал; игрок «Очистил» на ходу — встать, а не собирать снова
    [Fact]
    public void Started_empty_with_auto_gather_then_cleared_by_player_stops()
    {
        _settings.Quests.AutoGather = true;
        _world.AvailableQuests = [Talk(50, Elder), Talk(60, Guard)];
        for (var i = 0; i < 8; i++)
            Tick(1);
        var first = _queue.Gathered!;
        Assert.Equal(2, first.Added);

        _queue.Clear();
        for (var i = 0; i < 8; i++)
            Tick(1);

        Assert.Equal("Очередь убрана — останавливаюсь", _stopped);
        Assert.Same(first, _queue.Gathered);
        Assert.Empty(_alerts);
    }

    // Пустая при «Старт», галка: собранная очередь кончилась сама — собирает снова (собрать нечего — стоп)
    [Fact]
    public void Started_empty_with_auto_gather_gathers_again_when_queue_ends_by_itself()
    {
        _settings.Quests.AutoGather = true;
        _world.AvailableQuests = [Talk(50, Elder)];
        for (var i = 0; i < 8; i++)
            Tick(1);
        var first = _queue.Gathered!;
        Assert.Equal([50], _queue.State.Rows.Select(r => r.Id));

        // Сдано — строка уходит сама; нового нет — новый сбор, собрать нечего, стоп с итогом
        _world.AvailableQuests = [];
        _world.QuestsDone = [new QuestDone(50, false)];
        for (var i = 0; i < 10; i++)
            Tick(1);

        Assert.NotSame(first, _queue.Gathered);
        Assert.StartsWith("Очередь пройдена: сделано строк 1", _stopped);
        Assert.Contains("Собрать нечего", _stopped);
    }

    // Очередь очистили до «Старт» (признак «убрал игрок» остался), галка: при «Старт» — первый сбор
    [Fact]
    public void Cleared_before_start_with_auto_gather_gathers_first_time()
    {
        _settings.Quests.AutoGather = true;
        Add(50);
        _queue.Clear();
        _world.AvailableQuests = [Talk(50, Elder), Talk(60, Guard)];

        for (var i = 0; i < 8; i++)
            Tick(1);

        Assert.Equal([50, 60], _queue.State.Rows.Select(r => r.Id));
        Assert.Null(_stopped);
    }

    // Из игры (22.12): задание когда-то провалили, потом взяли снова — в списке сданных старая отметка «провалено», а в журнале оно
    // есть. Строка не застревает: проваленным считается только то, чего в журнале нет
    [Fact]
    public void Failed_long_ago_but_taken_again_is_not_stuck()
    {
        var talk = Talk(50, Elder);
        _world.Quests = [talk];
        _world.QuestsDone = [new QuestDone(50, true)];
        Add(50);

        Tick();
        Tick();

        Assert.False(_queue.IsStuck(50, _world.Time));
        Assert.DoesNotContain(_log, e => e.Message.Contains("провалено"));

        // Провалено и в журнале его нет — застряло, как раньше
        _world.Quests = [];
        Tick();
        Tick();
        Assert.True(_queue.IsStuck(50, _world.Time));
    }

    // Лог и итог очереди (и сообщение в Telegram) называют задание, как журнал игры: текущее подзадание, родитель — рядом
    [Fact]
    public void Queue_names_current_part_like_the_game()
    {
        var parent = new QuestInfo(23, "Любовь без памяти", 0, QuestGoals.Parts, 0, [], []);
        var part = new QuestInfo(84, "Потерянная память", 23, QuestGoals.Collect, 9999, [], [new QuestTarget(2334, 1, 0)]);
        _cards[23] = new QuestCard(parent);
        _cards[84] = new QuestCard(part);
        _world.Quests = [parent, part];
        Add(23);

        for (var i = 0; i < 4; i++)
            Tick(1);

        Assert.Contains(_log, e => e.Message.StartsWith("Очередь: «Потерянная память» (часть «Любовь без памяти») застряло"));
        // Застряло трижды — повтор только по «Повторить», делать нечего: итог очереди с тем же именем
        for (var i = 0; i < 3 && _stopped is null; i++)
            for (var t = 0; t < 8 && _stopped is null; t++)
                Tick(60);
        for (var i = 0; i < 4 && _stopped is null; i++)
            Tick(2);
        Assert.Contains("«Потерянная память» (часть «Любовь без памяти»)", _stopped);
    }

    // Подготовленный квест: 40 ур. — задание 50 и камень 5292, 41 ур. — задание 60 и камень 5293
    private void Prepared()
    {
        _prepared = [new PreparedQuest("jade", "Камень", [new PreparedVariant(40, 40, [5292], [50]), new PreparedVariant(41, 41, [5293], [60])])];
        _world.Level = 40;
        _world.AvailableQuests = [Talk(50, Elder), Talk(60, Guard)];
    }

    // Без камня в сумке подготовленный квест не берём: ожидание с причиной, а не «застряло»; итог называет, чего нет
    [Fact]
    public void Prepared_without_items_is_not_taken_and_named()
    {
        Prepared();
        Add(50);

        for (var i = 0; i < 8; i++)
            Tick(1);

        Assert.Null(Drive);
        Assert.DoesNotContain(_actions.Calls, c => c.StartsWith("accept-task"));
        Assert.Empty(_queue.Stuck);
        Assert.Contains("не хватает: предмет 5292", _stopped);
    }

    // Сегодня уже сделан (игра отвечает 21), камней нет — строка закрыта с «не его время», а не «не хватает»; сделанной не считается
    [Fact]
    public void Prepared_game_refusal_wins_over_missing_items()
    {
        Prepared();
        _actions.QuestCheckAnswers[50] = 21;
        Add(50);

        for (var i = 0; i < 8; i++)
            Tick(1);

        Assert.Null(Drive);
        Assert.Contains("не его время", _stopped);
        Assert.DoesNotContain("не хватает", _stopped);
        Assert.Empty(_queue.State.Rows);
        Assert.Equal(0, _queue.DoneCount);
    }

    // Незнакомый отказ — строка ждёт с номером кода, а не уходит
    [Fact]
    public void Prepared_unknown_refusal_keeps_row()
    {
        Prepared();
        _actions.QuestCheckAnswers[50] = 77;
        Add(50);

        for (var i = 0; i < 8; i++)
            Tick(1);

        Assert.Contains("код 77", _stopped);
        Assert.Single(_queue.State.Rows);
    }

    // Отказ сменился на «можно», пока ждали, — строка остаётся и берётся
    [Fact]
    public void Prepared_refusal_gone_row_is_taken()
    {
        Prepared();
        _world.Bag.Add(new InventoryItem(0, 5292, 0, 1, null, null));
        _actions.QuestCheckAnswers[50] = 23;
        Add(50);
        Tick(1);
        Tick(1);
        _actions.QuestCheckAnswers.Remove(50);
        for (var i = 0; i < 4; i++)
            Tick(1);

        Assert.Single(_queue.State.Rows);
        Assert.Contains("(150,0; 0,0; h 0,0)", Drive);
        Assert.Null(_stopped);
    }

    // Обычное задание с тем же отказом строку не закрывает
    [Fact]
    public void Ordinary_refusal_keeps_row()
    {
        _world.AvailableQuests = [Talk(50, Elder)];
        _actions.QuestCheckAnswers[50] = 21;
        Add(50);
        for (var i = 0; i < 8; i++)
            Tick(1);

        Assert.Single(_queue.State.Rows);
        Assert.Contains("не его время", _stopped);
    }

    [Fact]
    public void Prepared_with_items_is_taken()
    {
        Prepared();
        _world.Bag.Add(new InventoryItem(0, 5292, 0, 1, null, null));
        Add(50);

        Tick();
        Tick();

        Assert.Contains("(150,0; 0,0; h 0,0)", Drive);
        Assert.Null(_stopped);
    }

    // Уровень вырос до взятия — строка та же, а берёт вариант нового уровня (другие камни)
    [Fact]
    public void Prepared_row_follows_level_until_taken()
    {
        Prepared();
        _world.Bag.Add(new InventoryItem(0, 5293, 0, 1, null, null));
        Add(50);
        _world.Level = 41;

        Tick();
        Tick();

        Assert.Equal([50], _queue.State.Rows.Select(r => r.Id));
        Assert.Contains("(0,0; 200,0; h 0,0)", Drive);
    }

    // Взятый на 40 ур. доделывает и после роста, хоть строку добавили номером нового уровня; строка одна
    [Fact]
    public void Prepared_taken_variant_stays_after_level_up()
    {
        Prepared();
        Add(60);
        _world.Quests = [_world.AvailableQuests![0]];
        _world.Level = 41;

        Tick();
        Tick();

        Assert.Equal([60], _queue.State.Rows.Select(r => r.Id));
        Assert.Contains("(150,0; 0,0; h 0,0)", Drive);
    }
}
