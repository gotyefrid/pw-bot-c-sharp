using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using Notes.Core.Brain;
using Notes.Core.Control;
using Notes.Core.Settings;
using Notes.Core.World;
using Xunit;

namespace Notes.Tests.Brain;

/// <summary>Правила игрока для заданий: «не брать» (команда страницы и агента), условия для планировщика, проверки канала.</summary>
public class QuestRulesTests
{
    private readonly QuestSettings _settings = new() { SkipNames = [] };
    private readonly Dictionary<int, QuestInfo> _quests = [];

    public QuestRulesTests()
    {
        Add(1, "Волки");
        Add(2, "Медведи");
        Add(4, "волки");
        Add(5, "");
        Add(10, "Отважное сердце", goal: QuestGoals.Parts);
        Add(11, "Путь героя", parent: 10);
    }

    private void Add(int id, string name, int parent = 0, int goal = QuestGoals.Kill)
        => _quests[id] = new QuestInfo(id, name, parent, goal, 0, [], []);

    private QuestRuleResult Run(string json)
    {
        var result = QuestCommand.Run(JObject.Parse(json), _settings, id => _quests.TryGetValue(id, out var q) ? q : null);
        return new QuestRuleResult(result.Done ?? "", result.SettingsChanged);
    }

    private QuestInfo Q(int id) => _quests[id];

    private bool Skipped(int id) => QuestRules.Skipped(Q(id), _settings, ParentOf);

    private QuestInfo? ParentOf(int id) => _quests.TryGetValue(id, out var q) ? q : null;

    // Умолчание нового персонажа: «Первая Проба» (и её подзадания) и «Потерянный змей» не берутся, похожее название — берётся
    [Fact]
    public void Default_never_list_skips_owner_quests()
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
    }

    // По номеру — правило на название (все задания с ним, без учёта регистра); снять — по названию
    [Fact]
    public void Never_toggles_its_list()
    {
        var on = Run("""{ "do": "never", "id": 2 }""");
        Assert.True(on.SettingsChanged);
        Assert.Equal("Не брать никогда: «Медведи»", on.Text);
        Assert.Equal(["Медведи"], _settings.SkipNames);

        Run("""{ "do": "never", "id": 1 }""");
        Assert.True(Skipped(4));

        Run("""{ "do": "never", "name": "медведи", "on": false }""");
        Assert.Equal(["Волки"], _settings.SkipNames);
        Assert.False(Run("""{ "do": "never", "name": "Волки" }""").SettingsChanged);
    }

    // «Пройти сейчас», «закрепить», «пропустить сейчас», «всё равно брать», «порядок» — убраны (порядок задаёт очередь)
    [Theory]
    [InlineData("""{ "do": "dance", "id": 1 }""", "Не понял команду")]
    [InlineData("""{ "do": 5, "id": 1 }""", "Не понял команду")]
    [InlineData("""{ "do": "now", "id": 1 }""", "Не понял команду")]
    [InlineData("""{ "do": "pin", "id": 1 }""", "Не понял команду")]
    [InlineData("""{ "do": "skip", "id": 1 }""", "Не понял команду")]
    [InlineData("""{ "do": "force", "name": "Волки" }""", "Не понял команду")]
    [InlineData("""{ "do": "order", "names": [] }""", "Не понял команду")]
    [InlineData("""{ "do": "never" }""", "Нужен номер")]
    [InlineData("""{ "do": "never", "id": "один" }""", "число")]
    [InlineData("""{ "do": "never", "id": 99999999999 }""", "число")]
    [InlineData("""{ "do": "never", "id": 1, "on": "да" }""", "on")]
    [InlineData("""{ "do": "never", "id": 999 }""", "ни в журнале, ни в доступных")]
    [InlineData("""{ "do": "never", "id": 5 }""", "нет названия")]
    public void Bad_command_fails_and_changes_nothing(string json, string problem)
    {
        _settings.SkipNames = ["Рудокоп"];

        var e = Assert.Throws<ControlException>(() => Run(json));

        Assert.Contains(problem, e.Message);
        Assert.Equal(["Рудокоп"], _settings.SkipNames);
    }

    [Fact]
    public void Parent_rule_covers_subquest()
    {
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
