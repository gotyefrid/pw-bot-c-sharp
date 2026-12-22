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

    private bool Skipped(int id) => QuestRules.Skipped(Q(id), _settings, ParentOf);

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

        bool Skipped(int id) => QuestRules.Skipped(Q(id), settings, ParentOf);
        Assert.True(Skipped(20));
        Assert.True(Skipped(21));
        Assert.True(Skipped(22));
        Assert.False(Skipped(23));
        Assert.True(Skipped(24));

        QuestCommand.Run(JObject.Parse("""{ "do": "now", "id": 22 }"""), settings, _orders, ParentOf);
        Assert.False(Skipped(22));
        Assert.Equal(0, QuestRules.Urgent(Q(22), settings, _orders, ParentOf));
    }

    [Fact]
    public void Never_toggles_its_list()
    {
        Run("""{ "do": "never", "id": 2 }""");
        Assert.Equal(["Медведи"], _settings.SkipNames);

        Run("""{ "do": "never", "name": "медведи", "on": false }""");
        Assert.Empty(_settings.SkipNames);
    }

    [Fact]
    public void Now_toggles_by_number_without_touching_settings()
    {
        var now = Run("""{ "do": "now", "id": 1 }""");

        Assert.False(now.SettingsChanged);
        Assert.Equal(1, _orders.State.Now);

        Run("""{ "do": "now", "id": 1, "on": false }""");
        Assert.Null(_orders.State.Now);
    }

    [Fact]
    public void Last_command_wins_never_clears_now_and_now_clears_never()
    {
        // Задания 1 и 4 — одно название: правило на оба
        Run("""{ "do": "now", "id": 1 }""");

        Run("""{ "do": "never", "id": 4 }""");

        Assert.Equal(["волки"], _settings.SkipNames);
        Assert.Null(_orders.State.Now);
    }

    [Fact]
    public void New_now_replaces_old()
    {
        Run("""{ "do": "now", "id": 1 }""");
        Run("""{ "do": "now", "id": 2 }""");
        Assert.Equal(2, _orders.State.Now);
    }

    [Theory]
    [InlineData("""{ "do": "dance", "id": 1 }""", "Не понял команду")]
    [InlineData("""{ "do": 5, "id": 1 }""", "Не понял команду")]
    [InlineData("""{ "do": "never" }""", "Нужен номер")]
    [InlineData("""{ "do": "never", "id": "один" }""", "число")]
    [InlineData("""{ "do": "never", "id": 99999999999 }""", "число")]
    [InlineData("""{ "do": "never", "id": 1, "on": "да" }""", "on")]
    [InlineData("""{ "do": "now", "name": "Волки" }""", "Нужен номер")]
    [InlineData("""{ "do": "now", "id": 999 }""", "ни в журнале, ни в доступных")]
    [InlineData("""{ "do": "skip", "id": 2 }""", "Не понял команду")]
    [InlineData("""{ "do": "never", "id": 999 }""", "ни в журнале, ни в доступных")]
    [InlineData("""{ "do": "pin", "id": 1 }""", "Не понял команду")]
    [InlineData("""{ "do": "order", "names": [] }""", "Не понял команду")]
    [InlineData("""{ "do": "never", "id": 5 }""", "нет названия")]
    [InlineData("""{ "do": "force", "name": "Волки" }""", "Не понял команду")]
    public void Bad_command_fails_and_changes_nothing(string json, string problem)
    {
        _settings.SkipNames = ["Рудокоп"];
        _orders.State = new QuestOrderState(2);

        var e = Assert.Throws<ControlException>(() => Run(json));

        Assert.Contains(problem, e.Message);
        Assert.Equal(["Рудокоп"], _settings.SkipNames);
        Assert.Equal(2, _orders.State.Now);
    }

    [Fact]
    public void ClearNow_drops_now_only_for_that_quest_and_each_command_bumps_serial()
    {
        Run("""{ "do": "now", "id": 1 }""");
        var first = _orders.State.Serial;
        Run("""{ "do": "now", "id": 1 }""");
        Assert.True(_orders.State.Serial > first);
        Assert.NotEqual(_orders.State.Fingerprint, new QuestOrderState(1, first).Fingerprint);

        _orders.ClearNow(2);
        Assert.Equal(1, _orders.State.Now);
        _orders.ClearNow(1);
        Assert.Null(_orders.State.Now);
    }

    // «Не брать» по другому заданию не меняет Serial: отсрочки «сейчас»-задания не снимаются
    [Fact]
    public void Only_now_bumps_serial()
    {
        Run("""{ "do": "now", "id": 1 }""");
        var serial = _orders.State.Serial;

        Run("""{ "do": "never", "name": "Медведи" }""");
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
    public void Nameless_service_quest_can_be_now_but_not_never()
    {
        Run("""{ "do": "now", "id": 5 }""");

        Assert.Equal(0, Urgent(5));
        Assert.Throws<ControlException>(() => Run("""{ "do": "never", "id": 5 }"""));
    }

    [Fact]
    public void Parent_rule_covers_subquest()
    {
        _orders.State = new QuestOrderState(10);
        Assert.Equal(0, Urgent(11));

        _orders.State = QuestOrderState.Empty;
        _settings.SkipNames = ["Отважное сердце"];
        Assert.True(Skipped(11));
        Assert.True(Skipped(10));
        Assert.False(Skipped(1));
    }

    [Fact]
    public void Goal_the_bot_cannot_do_is_named()
    {
        var escort = new QuestInfo(800, "Проводить купца", 0, 9, 0, [], []);

        Assert.Contains("проводить NPC до места", QuestRules.CannotDo(escort, _settings));
        Assert.Null(QuestRules.CannotDo(Q(1), _settings));
    }
}
