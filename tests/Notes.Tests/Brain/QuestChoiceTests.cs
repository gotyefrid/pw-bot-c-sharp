using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using Notes.Core.Actions;
using Notes.Core.Brain;
using Notes.Core.Control;
using Notes.Core.GameFiles;
using Notes.Core.Logging;
using Notes.Core.Profiles;
using Notes.Core.Settings;
using Notes.Core.Travel;
using Notes.Core.World;
using Notes.Tests.Fakes;
using Xunit;

namespace Notes.Tests.Brain;

/// <summary>Выбор игрока в строке очереди — вариант «выполнить одно из» и ветка развилки: бот в одиночку, команда и страница.</summary>
public class QuestChoiceTests
{
    // Задание 10 «одно из»: 11 и 12; 60 — обычная строка ниже
    private const uint Master = 3518, Guard = 2207, Wolf = 1047;

    private readonly FakeWorld _world = new() { Quests = [], QuestsDone = [], AvailableQuests = [], QuestItems = [] };
    private readonly FakeActions _actions = new();
    private readonly BotSettings _settings = new();
    private readonly Dictionary<int, QuestCard> _cards = [];
    private readonly QuestQueue _queue = new();
    private readonly List<string> _alerts = [];
    private readonly List<LogEntry> _log = [];
    private QuestChains? _chains;
    private string? _stopped;
    private IBotRunner? _brain;

    private sealed class ListSink(List<LogEntry> entries) : ILogSink
    {
        public void Write(LogEntry entry) => entries.Add(entry);
    }

    public QuestChoiceTests()
    {
        _settings.Pet.Enabled = false;
        _settings.Potions.MpPercent = 0;
        _world.AddSkill(_settings.Combat.AttackSkillId);
        _world.Npcs.Add(new NpcInfo(0x80104103, 0x80104103, NpcKind.Npc, NpcState.Standing, 0, new Position(3, 0, 0), "Мастер", 3) { Tid = (int)Master });
        Talk(60, Guard);
        Options(QuestGoals.Kill);
    }

    private QuestInfo Quest(int id) => _cards[id].Quest;

    private void Talk(int id, uint giver)
        => _cards[id] = new QuestCard(new QuestInfo(id, $"Задание {id}", 0, QuestGoals.Talk, giver, [], []) { GiverNpc = giver }) { ByNpc = true, RecordsDone = true };

    private void Options(int goal, bool canRedo = false)
    {
        QuestInfo Option(int id) => new(id, $"Вариант {id}", 10, goal, goal == QuestGoals.Instant ? 0 : Master, goal == QuestGoals.Kill ? [new QuestTarget(Wolf, 1, 0)] : [], []) { GiverNpc = Master };
        _cards[10] = new QuestCard(new QuestInfo(10, "Одно из", 0, QuestGoals.Parts, 0, [], []) { GiverNpc = Master, Options = [Option(11), Option(12)] })
            { ByNpc = false, RecordsDone = !canRedo, CanRedo = canRedo };
        foreach (var id in new[] { 11, 12 })
        {
            _cards[id] = new QuestCard(Option(id)) { ByNpc = goal != QuestGoals.Instant };
            // На номер варианта игра всегда отвечает «подзадание»
            _actions.QuestCheckAnswers[id] = 18;
        }
    }

    private QuestCard? Card(int id) => _cards.TryGetValue(id, out var card) ? card : null;

    private IBotRunner Brain
    {
        get
        {
            if (_brain is not null)
                return _brain;
            var points = new Dictionary<int, List<Position>> { [(int)Master] = [new Position(3, 0, 0)], [(int)Guard] = [new Position(0, 0, 200)], [(int)Wolf] = [new Position(150, 0, 0)] };
            _brain = BotModes.Create(BotMode.LevelUp, new ActionRunner(new GameControl(_actions, requests: new WorldRequests(), driver: new FakeDriver(_actions, _world)), NullLogger.Instance),
                new ClassSkills(), _settings, new Logger { MinLevel = LogLevel.Debug }.AddSink(new ListSink(_log)).For("мозг"), random: new Random(1),
                quests: new QuestGuide(new GuidePoints(points)) { Card = Card, Queue = _queue, Chains = _chains is null ? null : () => _chains }, land: FakeLand.Flat(), alert: _alerts.Add);
            _brain.StopRequested += reason => _stopped ??= reason;
            return _brain;
        }
    }

    private void Ticks(int count, double seconds = 0.25)
    {
        for (var i = 0; i < count && _stopped is null; i++)
            Brain.Tick(_world.Wait(seconds).Snapshot());
    }

    private HashSet<int> Have => [.. _world.QuestsDone!.Select(d => d.Id), .. _world.Quests!.Select(q => q.Id)];

    private IReadOnlyList<int> Links(QuestQueueRow row)
        => QuestQueue.LinksOf(_chains, null, QuestChoices.Chosen(_queue.State.Picks, _world.Name, Have))(row);

    // Команда — как с кнопки страницы
    private JObject Run(string json)
        => QuestQueueCommand.Run(JObject.Parse(json), _queue, Links, id => $"«{id}»", _ => true, _world.Time, owner: id => QuestChoices.Owner(id, Card),
            pick: (_, id) => _queue.State.Rows.SelectMany(r => QuestChoices.Of(_world.Name, r, _chains, null, _world.Level, Have, _queue.State.Picks, Card))
                .FirstOrDefault(p => p.Options.Contains(id)) is { } open ? open with { Id = id } : null);

    private IEnumerable<string> Accepts => _actions.Calls.Where(c => c.StartsWith("accept-task"));

    private JObject PageRow(ISet<int>? offered = null)
        => (JObject)QueueJson.Build(new QueueFacts(_queue, _chains, null, _world.Level, new HashSet<int>(_world.QuestsDone!.Select(d => d.Id)),
            new HashSet<int>(_world.Quests!.Select(q => q.Id)), offered ?? new HashSet<int>(), Card, _ => null, _ => false, false, _world.Time) { Nick = _world.Name }, [])["rows"]![0]!;

    // Не выбрано: строка ждёт и не застряла, бот идёт к следующей
    [Fact]
    public void Not_chosen_row_waits_and_next_row_goes_on()
    {
        Run("""{"do":"add","id":10}""");
        Run("""{"do":"add","id":60}""");

        Ticks(6);

        Assert.Equal("ждёт выбора игрока: «Вариант 11» или «Вариант 12»", _queue.Notes[10]);
        Assert.Empty(_queue.Stuck);
        Assert.Empty(Accepts);
        Assert.Contains(_actions.Calls, c => c.StartsWith("drive") && c.Contains("200,0"));
    }

    // Выбрал — бот берёт у NPC именно этот вариант; строка родителя, а не варианта
    [Theory]
    [InlineData(11)]
    [InlineData(12)]
    public void Chosen_option_is_taken(int option)
    {
        Run("""{"do":"add","id":10}""");
        Ticks(3);
        Run($$"""{"do":"choose","id":{{option}}}""");
        Ticks(12);

        Assert.Equal([$"accept-task {option}"], Accepts.Distinct());
        Assert.False(_queue.Notes.ContainsKey(10));
    }

    // Передумал, пока не взято, — берёт последний выбор; отказ NPC по прошлому варианту строку не держит
    [Fact]
    public void Another_choice_replaces_the_first_and_frees_the_row()
    {
        Run("""{"do":"add","id":10}""");
        Run("""{"do":"choose","id":11}""");
        Ticks(80);
        Assert.True(_queue.IsStuck(10, _world.Time));
        _actions.Calls.Clear();

        Run("""{"do":"choose","id":12}""");
        Assert.False(_queue.IsStuck(10, _world.Time));
        Ticks(12);

        Assert.Equal(["accept-task 12"], Accepts.Distinct());
    }

    // Подходит один вариант (класс, уровень) — выбирать нечего, берёт сам; на странице кнопок нет
    [Fact]
    public void Only_fitting_option_is_taken_without_asking()
    {
        _cards[11] = _cards[11] with { MinLevel = _world.Level + 10 };
        Run("""{"do":"add","id":10}""");
        Assert.Null(PageRow()["picks"]);

        Ticks(12);

        Assert.Equal(["accept-task 12"], Accepts.Distinct());
    }

    [Fact]
    public void Options_of_other_class_are_not_offered()
    {
        _cards[11] = _cards[11] with { Classes = [4] };

        Assert.Equal([12], QuestChoices.Fit(Quest(10), Card, 3, 20).Select(o => o.Id));
        Assert.Equal([11, 12], QuestChoices.Fit(Quest(10), Card, 4, 20).Select(o => o.Id));
    }

    // Игрок взял вариант у NPC сам, пока строка ждала: бот сразу делает взятый, чем бы ни был нажатый на странице
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Taken_by_hand_is_the_choice_and_goes_on_at_once(bool other)
    {
        Run("""{"do":"add","id":10}""");
        Run("""{"do":"add","id":60}""");
        Ticks(6);
        if (other)
            Run("""{"do":"choose","id":11}""");
        _world.Quests = [Quest(10), Quest(12)];
        _actions.QuestCheckAnswers[10] = 3;
        _actions.Calls.Clear();
        Ticks(6);

        Assert.Contains(_actions.Calls, c => c.StartsWith("drive") && c.Contains("(150,0"));
        Assert.Empty(Accepts);
        Assert.False(_queue.Notes.ContainsKey(10));
        Assert.Null(PageRow()["picks"]);
    }

    // Поставили сам вариант: строка — его задание, а вариант — сразу выбор; задание уже в очереди — просто выбор
    [Fact]
    public void Adding_an_option_queues_its_parent_and_chooses_it()
    {
        Run("""{"do":"add","id":12}""");
        Assert.Equal([10], _queue.State.Rows.Select(r => r.Id));
        Ticks(12);
        Assert.Equal(["accept-task 12"], Accepts.Distinct());

        Run("""{"do":"add","id":11}""");
        Assert.Equal([10], _queue.State.Rows.Select(r => r.Id));
        Assert.Equal(11, Assert.Single(_queue.State.Picks).Id);
        Assert.Throws<ControlException>(() => Run("""{"do":"choose","id":60}"""));
    }

    private int LogOf(string text) => _log.Count(e => e.Message.Contains(text));

    // Вся очередь стоит только из-за выбора — не стоп: стоим, одно сообщение на всё ожидание, лог не растёт; выбрал — продолжает сам
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Queue_waiting_only_for_choice_waits_and_goes_on(bool autoGather)
    {
        _settings.Quests.AutoGather = autoGather;
        Run("""{"do":"add","id":10}""");
        Ticks(40);
        var logged = _log.Count;
        Ticks(3000, 1);

        Assert.Null(_stopped);
        Assert.Contains("жду вашего выбора на странице заданий — «Одно из»: «Вариант 11» или «Вариант 12»", Assert.Single(_alerts));
        Assert.Contains("жду вашего выбора", Brain.Status);
        Assert.Equal(logged, _log.Count);
        Assert.DoesNotContain(_actions.Calls, c => c.StartsWith("drive"));

        Run("""{"do":"choose","id":12}""");
        Ticks(12);
        Assert.Equal(["accept-task 12"], Accepts.Distinct());
        Assert.Null(_stopped);
    }

    // Развилка — так же: ждёт, после выбора берёт ветку
    [Fact]
    public void Fork_waits_for_choice_and_goes_on()
    {
        foreach (var id in new[] { 1, 2, 3 })
            Talk(id, Master);
        _chains = new QuestChains([new QuestLink(1, 0, [], 0, []), new QuestLink(2, 4, [1], 0, []), new QuestLink(3, 5, [1], 0, [])]);
        _world.QuestsDone = [new QuestDone(1, false)];
        Run("""{"do":"add","id":1}""");
        Ticks(200);
        Assert.Null(_stopped);
        Assert.Contains("дальше «Задание 2» или «Задание 3»", Assert.Single(_alerts));

        // Первый ход список сданных ещё проверяет — тогда просил и сделанное
        _actions.Calls.Clear();
        Run("""{"do":"choose","id":3}""");
        Ticks(12);
        Assert.Equal(["accept-task 3"], Accepts.Distinct());
        Assert.Null(_stopped);
    }

    // Пока ждали, появилось дело — следующее ожидание новое; ждать нечего — обычный стоп
    [Fact]
    public void Second_wait_is_told_again_and_removed_row_stops()
    {
        Run("""{"do":"add","id":10}""");
        Ticks(60);
        Assert.False(_queue.TakeChoiceNotice(_world.Time));
        Run("""{"do":"add","id":60}""");
        Ticks(4);
        Run("""{"do":"remove","id":60}""");
        Assert.True(_queue.TakeChoiceNotice(_world.Time));
        Assert.False(_queue.TakeChoiceNotice(_world.Time.AddMinutes(9)));

        Run("""{"do":"remove","id":10}""");
        Ticks(40);
        Assert.NotNull(_stopped);
    }

    // Ждём в зоне моба, который нападает сам, — отходим; потом стоим
    [Fact]
    public void Waits_outside_of_aggressive_mobs()
    {
        Run("""{"do":"add","id":10}""");
        _world.Replace(_world.AddMob(0x300, "Волк", 10), m => m with { Aggressive = true, AggroRadius = 12, Level = 1 });
        Ticks(40);

        Assert.Null(_stopped);
        Assert.Contains(_actions.Calls, c => c.StartsWith("drive"));
        Assert.Equal(1, LogOf("Отхожу и жду в стороне: рядом Волк"));
    }

    // Цель, которую бот не умеет: выбрал игрок — бот так и пишет и не берёт
    [Fact]
    public void Option_bot_cannot_do_is_told()
    {
        Options(goal: 99);
        Run("""{"do":"add","id":10}""");
        Run("""{"do":"choose","id":11}""");
        Ticks(6);

        Assert.StartsWith("ждёт выбора игрока: вариант «Вариант 11»: цель", _queue.Notes[10]);
        Assert.Empty(Accepts);
    }

    // Вариант выполняется при взятии: «сделано» — только по «уже сдано» (6); журнал полон (5) или нет предметов (9) — не взялось
    [Theory]
    [InlineData(6u, true)]
    [InlineData(5u, false)]
    [InlineData(9u, false)]
    public void Instant_option_is_done_only_when_the_game_says_so(uint code, bool done)
    {
        Options(QuestGoals.Instant);
        Run("""{"do":"add","id":10}""");
        Run("""{"do":"choose","id":11}""");
        for (var i = 0; i < 60 && _stopped is null; i++)
        {
            Ticks(1);
            if (Accepts.Any())
                _actions.QuestCheckAnswers[10] = code;
        }

        Assert.Equal(done ? 1 : 0, _queue.DoneCount);
        Assert.Equal(done, _queue.State.Rows.Count == 0);
    }

    // Обычное задание (не «при взятии»), которое сервер не дал, — тоже не «сделано»
    [Fact]
    public void Ordinary_quest_refused_after_asking_is_not_done()
    {
        Talk(70, Master);
        Run("""{"do":"add","id":70}""");
        for (var i = 0; i < 60 && _stopped is null; i++)
        {
            Ticks(1);
            if (Accepts.Any())
                _actions.QuestCheckAnswers[70] = 5;
        }

        Assert.NotEmpty(Accepts);
        Assert.Equal((0, 1), (_queue.DoneCount, _queue.State.Rows.Count));
    }

    // Повторяемый обмен: игра даёт его снова и снова — просим один раз, вещи второй раз не отдаём
    [Fact]
    public void Repeatable_exchange_is_asked_once()
    {
        Options(QuestGoals.Instant, canRedo: true);
        Run("""{"do":"add","id":10}""");
        Run("""{"do":"choose","id":11}""");
        Ticks(80);

        Assert.Equal(["accept-task 11"], Accepts);
        Assert.Equal(0, _queue.DoneCount);
    }

    // Развилка — теми же кнопками: выбранная ветка продолжает строку, без отдельной строки
    [Fact]
    public void Fork_branch_is_chosen_the_same_way()
    {
        foreach (var id in new[] { 1, 2, 3, 4, 5 })
            Talk(id, Master);
        _chains = new QuestChains([new QuestLink(1, 0, [], 0, []), new QuestLink(2, 4, [1], 0, []), new QuestLink(3, 5, [1], 0, []),
            new QuestLink(4, 0, [2], 0, []), new QuestLink(5, 0, [3], 0, [])]);
        _world.QuestsDone = [new QuestDone(1, false)];
        Run("""{"do":"add","id":1}""");
        Assert.Equal([2, 3], PageRow()["picks"]![0]!["options"]!.Select(o => (int)o["id"]!));
        Assert.Equal("wait", (string?)PageRow()["state"]);

        Run("""{"do":"choose","id":3}""");

        Assert.Equal([1], _queue.State.Rows.Select(r => r.Id));
        Assert.Equal([1, 3, 5], Links(_queue.State.Rows[0]));
        Assert.Equal([false, true], PageRow()["picks"]![0]!["options"]!.Select(o => (bool)o["picked"]!));
        Ticks(12);
        Assert.Equal(["accept-task 3"], Accepts.Distinct());
    }

    // Страница: кнопки прямо в строке (не раскрытой), строка ждёт, хоть игра и даёт задание; выбрано — «можно взять»
    [Fact]
    public void Page_row_has_buttons_until_taken()
    {
        Run("""{"do":"add","id":10}""");
        var row = PageRow(new HashSet<int> { 10 });

        Assert.Equal("wait", (string?)row["state"]);
        Assert.StartsWith("ждёт выбора: «Вариант 11» или «Вариант 12»", (string?)row["why"]);
        Assert.Equal((_world.Name, "Одно из"), ((string?)row["picks"]![0]!["nick"], (string?)row["picks"]![0]!["name"]));
        Assert.Equal(["Вариант 11", "Вариант 12"], row["picks"]![0]!["options"]!.Select(o => (string?)o["name"]));

        Run("""{"do":"choose","id":11}""");
        row = PageRow(new HashSet<int> { 10 });
        Assert.Equal("можно взять", (string?)row["why"]);
        Assert.Equal([true, false], row["picks"]![0]!["options"]!.Select(o => (bool)o["picked"]!));
    }
}
