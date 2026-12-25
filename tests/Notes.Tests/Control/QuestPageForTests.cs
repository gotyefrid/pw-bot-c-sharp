using System.Collections.Generic;
using System.Linq;
using Notes.Core.Brain.Group;
using Notes.Core.Control;
using Notes.Core.World;
using Xunit;

namespace Notes.Tests.Control;

/// <summary>
/// Страница заданий одна на окно: кого она показывает (<c>for</c>), чья вкладка собирает страницу и что можно выбрать вверху.
/// </summary>
public class QuestPageForTests
{
    private sealed class Host : IGroupHost
    {
        public List<GroupTabInfo> TabList { get; } = [];
        public IReadOnlyList<GroupTabInfo> Tabs => TabList;
        public WorldState? Snapshot(string nick) => null;
        public string? Start(string nick) => null;
        public void Stop(string nick) { }
        public void ToQuests(string nick) { }
        public void LeaveIdle(string nick) { }
        public void Log(string? nick, string text) { }
    }

    private readonly Host _host = new();
    private readonly GroupBook _book = new();
    private readonly GroupService _groups;

    public QuestPageForTests()
    {
        _groups = new GroupService(_book, _host, new GroupBoard());
        Tab("Альфа", connected: false);
        Tab("Бета");
        Tab("Гамма");
        Tab("Дельта", connected: false);
        Tab(null);
        _book.Create("s", ["Альфа", "Бета"]);
    }

    private void Tab(string? nick, bool connected = true)
        => _host.TabList.Add(new GroupTabInfo(nick, "s", "Сервер", connected, false, false));

    [Fact]
    public void Character_in_group_is_his_group_free_one_is_himself()
    {
        Assert.Equal("group:1", QuestPageFor.Of(_groups, "бета"));
        Assert.Equal("nick:Гамма", QuestPageFor.Of(_groups, "Гамма"));
        Assert.Null(QuestPageFor.Of(_groups, null));
    }

    // Группа — вкладка лидера, а лидер не подключён — следующего подключённого; персонаж из группы — его группа
    [Fact]
    public void Group_page_is_built_by_first_connected_member()
    {
        Assert.Equal(("Бета", "group:1"), QuestPageFor.Tab(_groups, "group:1"));
        Assert.Equal(("Бета", "group:1"), QuestPageFor.Tab(_groups, "nick:Альфа"));
        Assert.Equal(("Гамма", "nick:Гамма"), QuestPageFor.Tab(_groups, " nick:Гамма "));
    }

    [Theory]
    [InlineData(null, "Выберите")]
    [InlineData("", "Выберите")]
    [InlineData("nick:", "Выберите")]
    [InlineData("group:x", "Выберите")]
    [InlineData("Гамма", "Выберите")]
    [InlineData("group:7", "Группы 7 нет")]
    public void Unknown_choice_is_a_clear_refusal(string? value, string text)
        => Assert.StartsWith(text, Assert.Throws<ControlException>(() => QuestPageFor.Tab(_groups, value)).Message);

    // Не подключён никто — страница всё равно открывается (настройки группы): первый с вкладкой, вкладок нет — лидер
    [Fact]
    public void Group_without_connected_clients_opens_on_first_member_with_a_tab()
    {
        _book.Create("s", ["Эпсилон", "Гамма", "Дельта"]);
        _host.TabList[2] = new GroupTabInfo("Гамма", "s", "Сервер", false, false, false);
        Assert.Equal(("Гамма", "group:2"), QuestPageFor.Tab(_groups, "group:2"));

        _book.Create("s", ["Дзета", "Эта"]);
        Assert.Equal(("Дзета", "group:3"), QuestPageFor.Tab(_groups, "group:3"));
    }

    // Вверху: группы по номерам (первый — лидер), потом персонажи вкладок вне групп; вкладка без персонажа — не в списке
    [Fact]
    public void Choices_are_groups_then_free_characters()
    {
        var choices = QuestPageFor.Choices(_groups);

        Assert.Equal(["group:1", "nick:Гамма", "nick:Дельта"], choices.Select(c => (string)c["for"]!));
        Assert.Equal(["Альфа", "Бета"], choices[0]["members"]!.Select(m => (string)m!));
        Assert.Equal([true, true, false], choices.Select(c => (bool)c["connected"]!));
    }
}
