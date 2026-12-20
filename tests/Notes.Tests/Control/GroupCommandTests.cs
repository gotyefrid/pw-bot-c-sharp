using System.Linq;
using Newtonsoft.Json.Linq;
using Notes.Core.Brain.Group;
using Notes.Core.Control;
using Notes.Core.Settings;
using Xunit;

namespace Notes.Tests.Control;

/// <summary>Протокол команды групп: разбор запроса (понятные отказы), вопросы перед «убрать» и «распустить», JSON группы.</summary>
public class GroupCommandTests
{
    private static GroupRequest Parse(string json) => GroupCommand.Parse(JObject.Parse(json));

    private static string Fail(string json) => Assert.Throws<ControlException>(() => Parse(json)).Message;

    [Fact]
    public void Without_do_it_is_only_the_state()
    {
        var request = Parse("""{ "command": "group" }""");

        Assert.Equal(GroupDo.State, request.Do);
        Assert.False(request.Changes);
        Assert.Equal(GroupDo.State, Parse("""{ "do": null }""").Do);
        Assert.Equal(GroupDo.State, Parse("""{ "do": "state" }""").Do);
    }

    [Fact]
    public void Every_action_is_parsed_with_its_fields()
    {
        var keep = Parse("""{ "do": "keepleader", "group": 1, "on": false }""");
        Assert.Equal((GroupDo.KeepLeader, false, true), (keep.Do, keep.On, keep.Changes));
        Assert.True(Parse("""{ "do": "keepleader", "group": 1 }""").On);
        Assert.Contains("on — true или false", Fail("""{ "do": "keepleader", "group": 1, "on": 5 }"""));
        Assert.Equal(new[] { "Альфа", "Бета" }, Parse("""{ "do": "create", "nicks": [" Альфа ", "Бета", ""] }""").Nicks);
        var add = Parse("""{ "do": "add", "group": 2, "nick": "Гамма" }""");
        Assert.Equal((GroupDo.Add, 2, "Гамма"), (add.Do, add.Group, add.Nick));
        Assert.Equal((GroupDo.Remove, "Бета"), (Parse("""{ "do": "remove", "nick": "Бета" }""").Do, Parse("""{ "do": "remove", "nick": "Бета" }""").Nick));
        Assert.Equal(GroupDo.Leader, Parse("""{ "do": "LEADER", "nick": "Бета" }""").Do);
        Assert.Equal(GroupDo.Disband, Parse("""{ "do": "disband", "group": 1 }""").Do);
        Assert.Equal(GroupDo.Start, Parse("""{ "do": "start", "group": 1 }""").Do);
        Assert.Equal(GroupDo.Stop, Parse("""{ "do": "stop", "group": 1 }""").Do);
        var wait = Parse("""{ "do": "wait", "group": 1, "minutes": 15 }""");
        Assert.Equal((15, true), (wait.Minutes, wait.Changes));
        Assert.Equal((GroupDo.Gather, 20), (Parse("""{ "do": "gather", "group": 1, "meters": 20 }""").Do, Parse("""{ "do": "gather", "group": 1, "meters": 20 }""").Meters));
        Assert.Equal((GroupDo.Revive, 90), (Parse("""{ "do": "revive", "group": 1, "seconds": 90 }""").Do, Parse("""{ "do": "revive", "group": 1, "seconds": 90 }""").Seconds));
        Assert.Equal(0, Parse("""{ "do": "revive", "group": 1, "seconds": 0 }""").Seconds);
        Assert.Equal((GroupDo.Scope, Notes.Core.Brain.Team.TeamScope.Most), (Parse("""{ "do": "scope", "group": 1, "scope": "Most" }""").Do,
            Parse("""{ "do": "scope", "group": 1, "scope": "Most" }""").Scope));
        Assert.Contains("any (любые), most", Fail("""{ "do": "scope", "group": 1, "scope": "all" }"""));
        Assert.Contains("номер группы", Fail("""{ "do": "scope", "scope": "common" }"""));
    }

    [Theory]
    [InlineData("""{ "do": "fly" }""", "Не понял команду")]
    [InlineData("""{ "do": 5 }""", "do — строка")]
    [InlineData("""{ "do": "create", "nicks": ["Один"] }""", "от двух персонажей")]
    [InlineData("""{ "do": "create" }""", "nicks")]
    [InlineData("""{ "do": "add", "nick": "А" }""", "номер группы")]
    [InlineData("""{ "do": "add", "group": 1 }""", "ник")]
    [InlineData("""{ "do": "remove" }""", "ник")]
    [InlineData("""{ "do": "leader" }""", "ник")]
    [InlineData("""{ "do": "disband" }""", "номер группы")]
    [InlineData("""{ "do": "start" }""", "номер группы")]
    [InlineData("""{ "do": "wait", "group": 1 }""", "минут")]
    [InlineData("""{ "do": "gather", "group": 1 }""", "метров")]
    [InlineData("""{ "do": "revive", "group": 1 }""", "секунд")]
    [InlineData("""{ "do": "revive", "group": 1, "seconds": -5 }""", "секунд")]
    [InlineData("""{ "do": "revive", "seconds": 60 }""", "номер группы")]
    [InlineData("""{ "do": "remove", "nick": "А", "group": "один" }""", "group — число")]
    public void Bad_requests_say_what_is_wrong(string json, string part)
        => Assert.Contains(part, Fail(json));

    private static GroupInfo Group(params string[] members) => new() { Id = 1, Server = "s", Members = [.. members] };

    [Fact]
    public void Questions_match_the_plan_words()
    {
        Assert.Equal("Бета выйдет из пати и из группы 1. Его командные задания могут провалиться. Убрать?", GroupQuestions.Remove(Group("Альфа", "Бета", "Гамма"), "Бета", true));
        Assert.Equal("Бета выйдет из пати, группа 1 исчезнет: в группе должно быть от двух. Убрать?", GroupQuestions.Remove(Group("Альфа", "Бета"), "Бета", true));
        Assert.Equal("Альфа выйдет из пати и из группы 1, лидером станет Бета. Командные задания Альфа могут провалиться. Убрать?", GroupQuestions.Remove(Group("Альфа", "Бета", "Гамма"), "Альфа", true));
        Assert.Equal("Каппа уйдёт из группы 1. Из пати бот его не выведет: клиент не подключён. Убрать?", GroupQuestions.Remove(Group("Альфа", "Каппа", "Гамма"), "Каппа", false));
        Assert.Equal("Бета уйдёт из группы 1, группа исчезнет: в группе должно быть от двух. Из пати бот его не выведет: клиент не подключён. Убрать?", GroupQuestions.Remove(Group("Альфа", "Бета"), "Бета", false));
        Assert.Equal("Оба выйдут из пати, группа 1 исчезнет. Командные задания могут провалиться. Распустить?", GroupQuestions.Disband(Group("Альфа", "Бета")));
        Assert.StartsWith("Все выйдут", GroupQuestions.Disband(Group("Альфа", "Бета", "Гамма")));
    }

    [Fact]
    public void Json_of_a_group_has_summary_members_and_the_question()
    {
        var board = new GroupBoard();
        var group = Group("Альфа", "Бета");
        board.SetGroups([group]);
        board.Report("Альфа", true);
        var view = GroupView.Build(group, board, _ => null, n => new TabState(true, false), System.DateTime.UtcNow);

        var json = GroupCommand.Json(view, group, _ => false);

        Assert.Equal(1, (int)json["id"]!);
        Assert.Equal("собираю пати: 0 из 2", (string?)json["summary"]);
        var members = (JArray)json["members"]!;
        Assert.Equal(["Альфа", "Бета"], members.Select(m => (string)m["nick"]!));
        Assert.True((bool)members[0]["leader"]!);
        Assert.Equal("клиент не подключён", (string?)members[1]["text"]);
        Assert.Contains("клиент не подключён", (string?)members[1]["askRemove"]);
    }
}
