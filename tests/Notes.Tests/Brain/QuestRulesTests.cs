using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using Notes.Core.Brain;
using Notes.Core.Control;
using Notes.Core.Settings;
using Notes.Core.World;
using Xunit;

namespace Notes.Tests.Brain;

/// <summary>Правила игрока для заданий: команды страницы, условия для планировщика, проверки канала.</summary>
public class QuestRulesTests
{
    private readonly QuestSettings _settings = new() { SkipNames = [] };
    private readonly QuestOrders _orders = new();
    private readonly Dictionary<int, QuestInfo> _quests = [];

    public QuestRulesTests()
    {
        Add(1, "Волки");
        Add(2, "Медведи");
        Add(3, "Ещё волки");
        Add(4, "волки");
        Add(5, "");
        Add(10, "Отважное сердце", goal: QuestGoals.Parts);
        Add(11, "Путь героя", parent: 10);
    }

    private void Add(int id, string name, int parent = 0, int goal = QuestGoals.Kill)
        => _quests[id] = new QuestInfo(id, name, parent, goal, 0, [], []);

    private QuestRuleResult Run(string json)
    {
        var result = QuestCommand.Run(JObject.Parse(json), _settings, _orders, id => _quests.TryGetValue(id, out var q) ? q : null);
        return new QuestRuleResult(result.Done ?? "", result.SettingsChanged);
    }

    private QuestInfo Q(int id) => _quests[id];

    private int? Urgent(int id) => QuestRules.Urgent(Q(id), _settings, _orders, ParentOf);

    private bool Skipped(int id) => QuestRules.Skipped(Q(id), _settings, _orders, ParentOf);

    private QuestInfo? ParentOf(int id) => _quests.TryGetValue(id, out var q) ? q : null;

    // Умолчание нового персонажа: «Первая Проба» (и её подзадания) и «Потерянный змей» не берутся, похожее название — берётся;
    // «пройти сейчас» игрока важнее умолчания
    [Fact]
    public void Default_never_list_skips_owner_quests_unless_player_says_now()
    {
        var settings = new QuestSettings();
        Add(20, "Первая Проба", goal: QuestGoals.Parts);
        Add(21, "Поговорить со старейшиной", parent: 20);
        Add(22, "Потерянный змей");
        Add(23, "Первая проба крыльев");
        Add(24, "Знаменитая Ло Ла");

        bool Skipped(int id) => QuestRules.Skipped(Q(id), settings, _orders, ParentOf);
        Assert.True(Skipped(20));
        Assert.True(Skipped(21));
        Assert.True(Skipped(22));
        Assert.False(Skipped(23));
        Assert.True(Skipped(24));

        QuestCommand.Run(JObject.Parse("""{ "do": "now", "id": 22 }"""), settings, _orders, ParentOf);
        Assert.False(Skipped(22));
        Assert.Equal(0, QuestRules.Urgent(Q(22), settings, _orders, ParentOf));
    }

    // Сторож по журналу (любая сдача — мозг, «Следовать», руками, засчитала игра): закреплённое было в журнале и пропало на 5 с —
    // снято; пока в журнале есть одноимённое — держится; одно пустое чтение и непрочитанный журнал — не в счёт; не бывшее в журнале
    // (закрепили из «Доступных») — не снимается
    [Fact]
    public void Journal_watch_unpins_only_quest_that_left_the_journal()
    {
        var t0 = new System.DateTime(2026, 1, 1);
        var wolves = Q(1);
        _orders.State = new QuestOrderState(null, []) { Pinned = ["волки", "Медведи"] };

        _orders.WatchJournal([wolves, wolves with { Id = 9 }], t0);
        _orders.WatchJournal([wolves with { Id = 9 }], t0.AddSeconds(1));
        _orders.WatchJournal([], t0.AddSeconds(2));
        _orders.WatchJournal(null, t0.AddSeconds(5));
        _orders.WatchJournal([wolves], t0.AddSeconds(6));
        _orders.WatchJournal([], t0.AddSeconds(7));
        _orders.WatchJournal([], t0.AddSeconds(11));
        Assert.Equal(["волки", "Медведи"], _orders.State.Pinned);

        _orders.WatchJournal([], t0.AddSeconds(12));
        Assert.Equal(["Медведи"], _orders.State.Pinned);
        _orders.WatchJournal([], t0.AddSeconds(60));
        Assert.Equal(["Медведи"], _orders.State.Pinned);
    }

    // Закрепление снимается при сдаче задания — по названию, без учёта регистра; остальные закреплённые и «сейчас» остаются
    [Fact]
    public void Unpin_removes_only_that_name()
    {
        _orders.State = new QuestOrderState(2, [3]) { Pinned = ["Волки", "Медведи"] };

        _orders.Unpin(" волки");
        _orders.Unpin("Нет такого");

        Assert.Equal(["Медведи"], _orders.State.Pinned);
        Assert.Equal(2, _orders.State.Now);
        Assert.Equal([3], _orders.State.SkipNow);
    }

    [Fact]
    public void Pin_puts_first_without_duplicate_and_unpins()
    {
        Run("""{ "do": "pin", "id": 1 }""");
        Run("""{ "do": "pin", "name": "Медведи" }""");
        Assert.Equal(["Медведи", "Волки"], _orders.State.Pinned);

        // Повторное закрепление двигает в начало, регистр букв не важен
        var again = Run("""{ "do": "pin", "name": "ВОЛКИ", "on": true }""");
        Assert.Equal(["ВОЛКИ", "Медведи"], _orders.State.Pinned);
        // Закреплённые — в командах запуска, не в настройках персонажа: сохранять нечего
        Assert.False(again.SettingsChanged);
        Assert.Equal("Закреплено первым: «ВОЛКИ»", again.Text);

        Run("""{ "do": "pin", "name": "волки", "on": false }""");
        Assert.Equal(["Медведи"], _orders.State.Pinned);
    }

    // Перетащили карточку: первыми — задания сверху до перенесённой включительно (шаги одного задания — одно место); прежние
    // закреплённые не из отрезка (их может не быть на странице) остаются после него в прежнем порядке
    [Fact]
    public void Order_pins_names_up_to_moved_first_and_keeps_old_pins_after()
    {
        _orders.State = _orders.State with { Pinned = ["Старый маяк", "Ещё волки", "медведи"] };

        var result = Run("""{ "do": "order", "names": ["Волки", "", "Медведи", "волки", "Ещё волки"], "moved": "медведи" }""");

        Assert.Equal(["Волки", "Медведи", "Старый маяк", "Ещё волки"], _orders.State.Pinned);
        Assert.False(result.SettingsChanged);
        Assert.Equal("Порядок: 1. Волки, 2. Медведи — закреплено, дальше прежние закреплённые: 2", result.Text);
        Assert.Equal(1, Urgent(1));
        Assert.Equal(2, Urgent(2));
        Assert.Equal(4, Urgent(3));
    }

    // Порядок — как «закрепить» для каждого: снимает «не брать» и «пропустить сейчас»; чужие «не брать» остаются
    [Fact]
    public void Order_clears_never_and_skip_for_pinned_only()
    {
        _settings.SkipNames = ["Волки", "Ещё волки"];
        _orders.State = new QuestOrderState(null, [1, 3]);

        Run("""{ "do": "order", "names": ["Волки", "Ещё волки"], "moved": "Волки" }""");

        Assert.Equal(["Ещё волки"], _settings.SkipNames);
        Assert.Equal([3], _orders.State.SkipNow);
        Assert.Equal(["Волки"], _orders.State.Pinned);
    }

    [Fact]
    public void Order_with_empty_names_resets_all_pins()
    {
        _orders.State = _orders.State with { Pinned = ["Волки", "Медведи"] };

        var result = Run("""{ "do": "order", "names": [] }""");

        Assert.Empty(_orders.State.Pinned);
        Assert.Equal("Порядок сброшен — закреплённых нет", result.Text);
        Assert.False(Run("""{ "do": "order", "names": [] }""").SettingsChanged);
    }

    [Fact]
    public void Never_and_force_toggle_their_own_lists()
    {
        Run("""{ "do": "never", "id": 2 }""");
        Run("""{ "do": "force", "name": "Старый маяк" }""");
        Assert.Equal(["Медведи"], _settings.SkipNames);
        Assert.Equal(["Старый маяк"], _settings.ForceNames);

        Run("""{ "do": "never", "name": "медведи", "on": false }""");
        Run("""{ "do": "force", "name": "Старый маяк", "on": false }""");
        Assert.Empty(_settings.SkipNames);
        Assert.Empty(_settings.ForceNames);
    }

    [Fact]
    public void Now_and_skip_toggle_orders_by_number_without_touching_settings()
    {
        var now = Run("""{ "do": "now", "id": 1 }""");
        Run("""{ "do": "skip", "id": 2 }""");
        Run("""{ "do": "skip", "id": 3 }""");

        Assert.False(now.SettingsChanged);
        Assert.Equal(1, _orders.State.Now);
        Assert.Equal([2, 3], _orders.State.SkipNow);

        Run("""{ "do": "skip", "id": 2, "on": false }""");
        Run("""{ "do": "now", "id": 1, "on": false }""");
        Assert.Null(_orders.State.Now);
        Assert.Equal([3], _orders.State.SkipNow);
        Assert.Empty(_orders.State.Pinned);
    }

    [Fact]
    public void Last_command_wins_never_clears_pin_force_and_now()
    {
        Run("""{ "do": "pin", "id": 1 }""");
        Run("""{ "do": "force", "id": 1 }""");
        Run("""{ "do": "now", "id": 1 }""");

        Run("""{ "do": "never", "id": 1 }""");

        Assert.Empty(_orders.State.Pinned);
        Assert.Empty(_settings.ForceNames);
        Assert.Equal(["Волки"], _settings.SkipNames);
        Assert.Null(_orders.State.Now);
    }

    [Fact]
    public void Last_command_wins_pin_now_and_force_clear_never_and_skip()
    {
        // Задания 1 и 4 — одно название: правило на оба
        _settings.SkipNames = ["Волки", "Медведи", "Ещё волки"];
        _orders.State = new QuestOrderState(null, [1, 4, 2]);

        Run("""{ "do": "pin", "id": 1 }""");
        Assert.Equal(["Медведи", "Ещё волки"], _settings.SkipNames);
        Assert.Equal([2], _orders.State.SkipNow);

        Run("""{ "do": "force", "name": "Медведи" }""");
        Assert.Equal(["Ещё волки"], _settings.SkipNames);
        Assert.Empty(_orders.State.SkipNow);

        Run("""{ "do": "now", "id": 3 }""");
        Assert.Empty(_settings.SkipNames);
        Assert.Equal(3, _orders.State.Now);
    }

    [Fact]
    public void Last_command_wins_skip_clears_now_and_new_now_replaces_old()
    {
        Run("""{ "do": "now", "id": 1 }""");
        Run("""{ "do": "now", "id": 2 }""");
        Assert.Equal(2, _orders.State.Now);

        Run("""{ "do": "skip", "id": 2 }""");
        Assert.Null(_orders.State.Now);
        Assert.Equal([2], _orders.State.SkipNow);

        // «Сейчас» снимает «пропустить» с того же задания
        Run("""{ "do": "now", "id": 2 }""");
        Assert.Equal(2, _orders.State.Now);
        Assert.Empty(_orders.State.SkipNow);
    }

    [Theory]
    [InlineData("""{ "do": "dance", "id": 1 }""", "Не понял команду")]
    [InlineData("""{ "do": 5, "id": 1 }""", "Не понял команду")]
    [InlineData("""{ "do": "pin" }""", "Нужен номер")]
    [InlineData("""{ "do": "pin", "id": "один" }""", "число")]
    [InlineData("""{ "do": "pin", "id": 99999999999 }""", "число")]
    [InlineData("""{ "do": "pin", "id": 1, "on": "да" }""", "on")]
    [InlineData("""{ "do": "now", "name": "Волки" }""", "Нужен номер")]
    [InlineData("""{ "do": "now", "id": 999 }""", "ни в журнале, ни в доступных")]
    [InlineData("""{ "do": "skip", "id": 999 }""", "ни в журнале, ни в доступных")]
    [InlineData("""{ "do": "pin", "id": 999 }""", "ни в журнале, ни в доступных")]
    [InlineData("""{ "do": "never", "id": 5 }""", "нет названия")]
    [InlineData("""{ "do": "force", "id": 5 }""", "нет названия")]
    public void Bad_command_fails_and_changes_nothing(string json, string problem)
    {
        _settings.SkipNames = ["Рудокоп"];
        _settings.ForceNames = ["Старый маяк"];
        _orders.State = new QuestOrderState(2, [3]) { Pinned = ["Медведи"] };

        var e = Assert.Throws<ControlException>(() => Run(json));

        Assert.Contains(problem, e.Message);
        Assert.Equal(["Рудокоп"], _settings.SkipNames);
        Assert.Equal(["Медведи"], _orders.State.Pinned);
        Assert.Equal(["Старый маяк"], _settings.ForceNames);
        Assert.Equal(2, _orders.State.Now);
        Assert.Equal([3], _orders.State.SkipNow);
    }

    [Fact]
    public void ClearNow_drops_now_only_for_that_quest_and_each_command_bumps_serial()
    {
        Run("""{ "do": "now", "id": 1 }""");
        var first = _orders.State.Serial;
        Run("""{ "do": "now", "id": 1 }""");
        Assert.True(_orders.State.Serial > first);
        Assert.NotEqual(_orders.State.Fingerprint, new QuestOrderState(1, [], first).Fingerprint);

        _orders.ClearNow(2);
        Assert.Equal(1, _orders.State.Now);
        _orders.ClearNow(1);
        Assert.Null(_orders.State.Now);
    }

    // Закрепить, не брать, всё равно брать, пропустить по другому заданию не меняют Serial: отсрочки «сейчас»-задания не снимаются
    [Fact]
    public void Only_now_bumps_serial()
    {
        Run("""{ "do": "now", "id": 1 }""");
        var serial = _orders.State.Serial;

        Run("""{ "do": "pin", "id": 2 }""");
        Run("""{ "do": "never", "name": "Медведи" }""");
        Run("""{ "do": "force", "name": "Старый маяк" }""");
        Run("""{ "do": "skip", "id": 2 }""");
        Assert.Equal(serial, _orders.State.Serial);

        Run("""{ "do": "now", "id": 1 }""");
        Assert.Equal(serial + 1, _orders.State.Serial);
    }

    [Fact]
    public void New_now_forgets_old_seen_mark()
    {
        _orders.NowSeen = 1;
        Run("""{ "do": "now", "id": 1 }""");
        Assert.Null(_orders.NowSeen);
    }

    [Fact]
    public void Now_overrides_goal_the_bot_cannot_do()
    {
        var escort = new QuestInfo(800, "Проводить купца", 0, 9, 0, [], []);
        _quests[800] = escort;

        Run("""{ "do": "now", "id": 800 }""");

        Assert.Null(QuestRules.CannotDo(escort, _settings, _orders));
    }

    [Fact]
    public void Nameless_service_quest_can_be_now_or_skipped_but_not_pinned()
    {
        Run("""{ "do": "now", "id": 5 }""");
        Run("""{ "do": "skip", "id": 5 }""");

        Assert.Equal([5], _orders.State.SkipNow);
        Assert.Null(Urgent(5));
        Assert.True(Skipped(5));
    }

    [Fact]
    public void Urgent_rank_now_is_zero_pinned_follow_list_order()
    {
        _orders.State = new QuestOrderState(3, []) { Pinned = ["Медведи", "Волки"] };

        Assert.Equal(0, Urgent(3));
        Assert.Equal(1, Urgent(2));
        Assert.Equal(2, Urgent(1));
        // Название то же, что у закреплённого, — то же место (регистр букв не важен)
        Assert.Equal(2, Urgent(4));
        Assert.Null(Urgent(5));
    }

    [Fact]
    public void Parent_rule_covers_subquest()
    {
        _orders.State = _orders.State with { Pinned = ["Отважное сердце"] };
        Assert.Equal(1, Urgent(11));

        _orders.State = _orders.State with { Pinned = [] };
        _settings.SkipNames = ["Отважное сердце"];
        Assert.True(Skipped(11));
        Assert.True(Skipped(10));
        Assert.False(Skipped(1));
    }

    [Fact]
    public void Skip_now_is_skipped_and_not_urgent_even_if_pinned()
    {
        _orders.State = new QuestOrderState(null, [1]) { Pinned = ["Волки"] };

        Assert.True(Skipped(1));
        Assert.Null(Urgent(1));
        Assert.False(Skipped(2));
    }

    [Fact]
    public void Goal_the_bot_cannot_do_is_named_unless_forced()
    {
        var escort = new QuestInfo(800, "Проводить купца", 0, 9, 0, [], []);

        Assert.Contains("проводить NPC до места", QuestRules.CannotDo(escort, _settings));
        Assert.Null(QuestRules.CannotDo(Q(1), _settings));

        _settings.ForceNames = ["проводить купца"];
        Assert.Null(QuestRules.CannotDo(escort, _settings));
    }
}
