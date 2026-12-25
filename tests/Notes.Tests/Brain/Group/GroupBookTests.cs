using System;
using System.IO;
using System.Linq;
using Notes.Core.Brain.Group;
using Notes.Core.Brain.Team;
using Notes.Core.Settings;
using Xunit;

namespace Notes.Tests.Brain.Group;

/// <summary>Книга групп: правки без игры и файл groups.json.</summary>
public class GroupBookTests : IDisposable
{
    private const string Server = "comeback146";
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "notes-groups-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_folder))
            Directory.Delete(_folder, recursive: true);
    }

    private static GroupBook Book() => new();

    [Fact]
    public void Create_needs_two_to_ten_distinct_characters()
    {
        var book = Book();

        Assert.False(book.Create(Server, ["Альфа"]).Ok);
        Assert.False(book.Create(Server, ["Альфа", "альфа"]).Ok);
        Assert.False(book.Create(Server, Enumerable.Range(1, 11).Select(i => "Перс" + i).ToList()).Ok);
        Assert.False(book.Create(Server, ["Альфа", " "]).Ok);
        Assert.Empty(book.Groups);

        Assert.True(book.Create(Server, Enumerable.Range(1, 10).Select(i => "Перс" + i).ToList()).Ok);
        Assert.Equal(10, book.Groups.Single().Members.Count);
    }

    [Fact]
    public void Numbers_are_the_smallest_free_and_leaders_are_separate()
    {
        var book = Book();

        var first = book.Create(Server, ["Альфа", "Бета"]);
        var second = book.Create(Server, ["Дельта", "Гамма"]);
        Assert.Equal((1, 2), (first.GroupId, second.GroupId));
        Assert.Equal("Альфа", book.ById(1)!.Members[0]);
        Assert.Equal("Дельта", book.ById(2)!.Members[0]);

        book.Disband(1);
        Assert.Equal(1, book.Create(Server, ["Йота", "Каппа"]).GroupId);
    }

    [Fact]
    public void Character_cannot_be_in_two_groups_ignoring_case()
    {
        var book = Book();
        book.Create(Server, ["Альфа", "Бета"]);

        var result = book.Create(Server, ["бета", "Гамма"]);

        Assert.False(result.Ok);
        Assert.Contains("уже в группе 1", result.Text);
        Assert.False(book.Add(1, Server, "АЛЬФА").Ok);
        Assert.Single(book.Groups);
    }

    [Fact]
    public void Add_checks_group_server_and_size()
    {
        var book = Book();
        book.Create(Server, ["Альфа", "Бета"]);

        Assert.True(book.Add(1, Server, "Гамма").Ok);
        Assert.Equal(["Альфа", "Бета", "Гамма"], book.ById(1)!.Members);
        Assert.False(book.Add(1, "pwclassic136", "Дельта").Ok);
        Assert.False(book.Add(7, Server, "Дельта").Ok);
        for (var i = 4; i <= 10; i++)
            Assert.True(book.Add(1, Server, "Перс" + i).Ok);
        Assert.False(book.Add(1, Server, "Лишний").Ok);
    }

    [Fact]
    public void Remove_of_the_leader_makes_the_next_one_leader_and_the_removed_one_leaves_the_party()
    {
        var book = Book();
        book.Create(Server, ["Альфа", "Бета", "Гамма"]);

        var result = book.Remove("Альфа");

        Assert.True(result.Ok);
        Assert.Equal(["Альфа"], result.Left);
        Assert.False(result.Disbanded);
        Assert.Equal(["Бета", "Гамма"], book.ById(1)!.Members);
        Assert.Null(book.Of("Альфа"));
    }

    [Fact]
    public void Group_of_two_disappears_when_one_is_removed_and_only_the_removed_leaves_the_party()
    {
        var book = Book();
        book.Create(Server, ["Альфа", "Бета"]);

        var result = book.Remove("Бета");

        Assert.True(result.Disbanded);
        Assert.Equal(["Бета"], result.Left);
        Assert.Empty(book.Groups);
        Assert.False(book.Remove("Бета").Ok);
    }

    [Fact]
    public void Disband_makes_everyone_leave_and_removes_the_group()
    {
        var book = Book();
        book.Create(Server, ["Альфа", "Бета", "Гамма"]);

        var result = book.Disband(1);

        Assert.Equal(["Альфа", "Бета", "Гамма"], result.Left);
        Assert.Empty(book.Groups);
        Assert.False(book.Disband(1).Ok);
    }

    [Fact]
    public void MakeLeader_puts_the_character_first()
    {
        var book = Book();
        book.Create(Server, ["Альфа", "Бета", "Гамма"]);

        Assert.True(book.MakeLeader("гамма").Ok);

        Assert.Equal(["Гамма", "Альфа", "Бета"], book.ById(1)!.Members);
        Assert.True(book.MakeLeader("Гамма").Ok);
        Assert.False(book.MakeLeader("Дельта").Ok);
    }

    [Fact]
    public void SetWait_is_kept_in_bounds()
    {
        var book = Book();
        book.Create(Server, ["Альфа", "Бета"]);

        book.SetWait(1, 0);
        Assert.Equal(1, book.ById(1)!.WaitMinutes);
        book.SetWait(1, 25);
        Assert.Equal(25, book.ById(1)!.WaitMinutes);
        Assert.False(book.SetWait(5, 3).Ok);
    }

    [Fact]
    public void Free_characters_are_open_tabs_minus_those_in_groups()
    {
        var book = Book();
        book.Create(Server, ["Альфа", "Бета"]);

        Assert.Equal(["Гамма", "Дельта"], book.Free(["Альфа", "Гамма", "бета", "Дельта", "Гамма", ""]));
    }

    [Fact]
    public void Changed_is_raised_by_every_edit_and_failed_edits_say_nothing()
    {
        var book = Book();
        var changes = 0;
        book.Changed += () => changes++;

        book.Create(Server, ["Альфа", "Бета"]);
        book.Add(1, Server, "Гамма");
        book.MakeLeader("Гамма");
        book.SetWait(1, 4);
        book.Remove("Гамма");
        book.Disband(1);
        Assert.Equal(6, changes);

        book.Remove("Никто");
        book.Create(Server, ["Один"]);
        Assert.Equal(6, changes);
    }

    [Fact]
    public void Groups_survive_reopening_and_a_missing_file_means_no_groups()
    {
        var file = new GroupFile(_folder);
        Assert.Empty(new GroupBook(file).Groups);

        var book = new GroupBook(file);
        book.Create(Server, ["Альфа", "Бета"]);
        book.Create(Server, ["Дельта", "Гамма"]);
        book.MakeLeader("Бета");
        book.SetWait(2, 15);

        var again = new GroupBook(new GroupFile(_folder)).Groups;

        Assert.Equal(["Бета", "Альфа"], again[0].Members);
        Assert.Equal(("Дельта", 15, Server), (again[1].Members[0], again[1].WaitMinutes, again[1].Server));
    }

    [Fact]
    public void Broken_file_means_no_groups_without_exception_and_is_copied_to_bad()
    {
        Directory.CreateDirectory(_folder);
        var file = new GroupFile(_folder);
        File.WriteAllText(file.Path, "{ это не json");

        var book = new GroupBook(file);

        Assert.Empty(book.Groups);
        Assert.NotNull(book.Problem);
        Assert.True(File.Exists(file.Path + ".bad"));
    }

    [Fact]
    public void Entries_without_enough_nicks_are_dropped_on_load()
    {
        Directory.CreateDirectory(_folder);
        var file = new GroupFile(_folder);
        File.WriteAllText(file.Path, """{ "groups": [ { "id": 1, "server": "s", "members": ["Один"] }, { "id": 2, "server": "s", "members": ["А", "Б"], "waitMinutes": 3 } ] }""");

        var groups = new GroupBook(file).Groups;

        Assert.Equal(2, groups.Single().Id);
        Assert.Equal(3, groups.Single().WaitMinutes);
    }

    [Fact]
    public void Failed_save_is_reported_and_the_edit_still_applies()
    {
        Directory.CreateDirectory(_folder);
        var file = new GroupFile(_folder);
        Directory.CreateDirectory(file.Path); // вместо файла — папка: запись невозможна
        var book = new GroupBook(file);
        string? said = null;
        book.SaveFailed += text => said = text;

        var result = book.Create(Server, ["Альфа", "Бета"]);

        Assert.True(result.Ok);
        Assert.NotNull(said);
        Assert.Single(book.Groups);
    }

    [Fact]
    public void KeepLeader_is_on_by_default_can_be_switched_and_survives_reopening()
    {
        var file = new GroupFile(_folder);
        var book = new GroupBook(file);
        book.Create(Server, ["Альфа", "Бета"]);
        Assert.True(book.ById(1)!.KeepLeader);

        Assert.True(book.SetKeepLeader(1, false).Ok);

        Assert.False(new GroupBook(new GroupFile(_folder)).ById(1)!.KeepLeader);
        Assert.False(book.SetKeepLeader(9, true).Ok);
    }

    // Опечатка в «Scope» (или старый файл без поля) — «любые», остальные группы и поля целы, файл не уходит в .bad
    [Theory]
    [InlineData("\"Scope\": \"all\",", TeamScope.Any)]
    [InlineData("\"Scope\": 7,", TeamScope.Any)]
    [InlineData("\"Scope\": [1],", TeamScope.Any)]
    [InlineData("\"Scope\": \"most\",", TeamScope.Most)]
    [InlineData("\"Scope\": 2,", TeamScope.Common)]
    [InlineData("", TeamScope.Any)]
    public void Scope_typo_in_file_reads_as_any_and_keeps_groups(string scope, TeamScope expected)
    {
        Directory.CreateDirectory(_folder);
        var file = new GroupFile(_folder);
        File.WriteAllText(file.Path, "{ \"Groups\": [ { \"Id\": 1, \"Server\": \"s\", " + scope + " \"Members\": [\"Альфа\", \"Бета\"], \"WaitMinutes\": 15 } ] }");

        var groups = file.Load(out var problem).Groups;

        Assert.Null(problem);
        Assert.Equal((1, expected, 15), (groups.Single().Id, groups.Single().Scope, groups.Single().WaitMinutes));
        Assert.False(File.Exists(file.Path + ".bad"));
    }

    // «Задания группы»: по умолчанию «любые», как было; в groups.json — словом; переживает перезапуск
    [Fact]
    public void Scope_is_any_by_default_can_be_switched_and_survives_reopening()
    {
        var book = new GroupBook(new GroupFile(_folder));
        book.Create(Server, ["Альфа", "Бета"]);
        Assert.Equal(Notes.Core.Brain.Team.TeamScope.Any, book.ById(1)!.Scope);

        var change = book.SetScope(1, Notes.Core.Brain.Team.TeamScope.Common);

        Assert.Equal((true, "Группа 1: задания группы — только общие"), (change.Ok, change.Text));
        Assert.Contains("\"Scope\": \"Common\"", System.IO.File.ReadAllText(new GroupFile(_folder).Path));
        Assert.Equal(Notes.Core.Brain.Team.TeamScope.Common, new GroupBook(new GroupFile(_folder)).ById(1)!.Scope);
        Assert.False(book.SetScope(9, Notes.Core.Brain.Team.TeamScope.Most).Ok);
    }

    // Галка очереди группы «собирать автоматически по окончании»: по умолчанию выключена, переживает перезапуск
    [Fact]
    public void AutoGather_is_off_by_default_can_be_switched_and_survives_reopening()
    {
        var book = new GroupBook(new GroupFile(_folder));
        book.Create(Server, ["Альфа", "Бета"]);
        Assert.False(book.ById(1)!.AutoGather);

        Assert.Equal("Группа 1: по окончании очереди — собирать новую автоматически", book.SetAutoGather(1, true).Text);

        Assert.True(new GroupBook(new GroupFile(_folder)).ById(1)!.AutoGather);
        Assert.False(book.SetAutoGather(9, true).Ok);
    }
}
