using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using Notes.Core.Brain;
using Notes.Core.Brain.Follow;
using Notes.Core.Brain.Group;
using Notes.Core.Brain.Team;
using Notes.Core.Control;
using Notes.Core.Settings;
using Notes.Core.World;
using Notes.Tests.Fakes;
using Xunit;

namespace Notes.Tests.Control;

/// <summary>
/// Всё, что бот делает с группами (окно, страница, агент): создать, добавить, убрать, лидером, распустить, старт и стоп, ждать
/// вылетевшего, состояние; страница — только «лидером» и «убрать» в группе своего персонажа. На подделке окна.
/// </summary>
public class GroupServiceTests
{
    private static readonly DateTime Now = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
    private static readonly Dictionary<string, uint> Wids = new() { ["Альфа"] = 0x100, ["Бета"] = 0x200, ["Гамма"] = 0x300, ["Дельта"] = 0x400, ["Йота"] = 0x500 };

    private sealed class Host : IGroupHost
    {
        public List<GroupTabInfo> TabList { get; } = [];
        public Dictionary<string, WorldState> Worlds { get; } = [];
        public List<string> Started { get; } = [];
        public List<string> Stopped { get; } = [];
        public List<string> Idle { get; } = [];
        public List<string> Quests { get; } = [];
        public List<string> Logs { get; } = [];
        public string? StartProblem { get; set; }
        public IReadOnlyList<GroupTabInfo> Tabs => TabList;
        public WorldState? Snapshot(string nick) => Worlds.TryGetValue(nick, out var w) ? w : null;
        public string? Start(string nick) { Started.Add(nick); return StartProblem; }
        public void Stop(string nick) => Stopped.Add(nick);
        public void ToQuests(string nick) => Quests.Add(nick);
        public void LeaveIdle(string nick) => Idle.Add(nick);
        public void Log(string? nick, string text) => Logs.Add($"{nick}: {text}");
    }

    private readonly Host _host = new();
    private readonly GroupBoard _board = new();
    private readonly GroupBook _book = new();
    private readonly GroupService _service;

    public GroupServiceTests()
    {
        _service = new GroupService(_book, _host, _board, () => Now);
        _book.Changed += () => _board.SetGroups(_book.Groups);
        foreach (var nick in Wids.Keys.Take(4))
            Tab(nick);
        Tab(null);
    }

    private void Tab(string? nick, string server = "s", bool connected = true, bool running = false)
        => _host.TabList.Add(new GroupTabInfo(nick, server, server == "s" ? "Сервер" : "Другой", connected, running, false));

    private static GroupRequest R(GroupDo what, int group = 0, string nick = "", int minutes = 0, params string[] nicks) => new(what, group, nick, nicks, minutes);

    // Снимок: персонаж в пати с лидером и участниками (или вне пати)
    private void InParty(string nick, string leader, params string[] members)
    {
        var world = new FakeWorld { Name = nick, Wid = Wids[nick] };
        world.Party = new PartyInfo(Wids[leader], members.Select(n => new PartyMember(Wids[n], n, 1, 1, 1, 1, 1, null)).ToList());
        _host.Worlds[nick] = world.Snapshot() with { Time = Now };
        _board.Seen(nick, Wids[nick]);
    }

    private void Alone(string nick)
    {
        _host.Worlds[nick] = new FakeWorld { Name = nick, Wid = Wids[nick] }.Snapshot() with { Time = Now };
        _board.Seen(nick, Wids[nick]);
    }

    private static string[] Nicks(JObject reply, int group)
        => ((JArray)reply["groups"]!).Single(g => (int)g["id"]! == group)["members"]!.Select(m => (string)m["nick"]!).ToArray();

    [Fact]
    public void Create_makes_a_group_of_open_tabs_with_the_first_as_leader_and_logs_it()
    {
        var reply = _service.Run(R(GroupDo.Create, nicks: ["Бета", "Альфа"]), "Команда извне");

        Assert.Equal(["Бета", "Альфа"], Nicks(reply, 1));
        Assert.Equal("Группа 1: Бета, Альфа, лидер Бета", (string?)reply["done"]);
        Assert.Contains("Команда извне: группа — Группа 1", _host.Logs.Single());
        Assert.Equal(["Гамма", "Дельта"], reply["free"]!.Select(f => (string)f["nick"]!));
    }

    [Fact]
    public void Create_refuses_unknown_tab_another_server_and_a_busy_character_with_a_clear_text()
    {
        Tab("Йота", "x");
        _service.Run(R(GroupDo.Create, nicks: ["Альфа", "Бета"]), "т");

        Assert.Contains("вкладки с этим персонажем нет", Assert.Throws<ControlException>(() => _service.Run(R(GroupDo.Create, nicks: ["Гамма", "Нет"]), "т")).Message);
        Assert.Contains("другой сервер", Assert.Throws<ControlException>(() => _service.Run(R(GroupDo.Create, nicks: ["Гамма", "Йота"]), "т")).Message);
        Assert.Contains("уже в группе 1", Assert.Throws<ControlException>(() => _service.Run(R(GroupDo.Create, nicks: ["Альфа", "Гамма"]), "т")).Message);
        Assert.Single(_book.Groups);
    }

    [Fact]
    public void Add_puts_an_open_tab_into_the_group_and_refuses_others()
    {
        _service.Run(R(GroupDo.Create, nicks: ["Альфа", "Бета"]), "т");
        Tab("Йота", "x");

        var reply = _service.Run(R(GroupDo.Add, 1, "Гамма"), "т");

        Assert.Equal(["Альфа", "Бета", "Гамма"], Nicks(reply, 1));
        Assert.Contains("с другого сервера", Assert.Throws<ControlException>(() => _service.Run(R(GroupDo.Add, 1, "Йота"), "т")).Message);
        Assert.Contains("Нет группы 9", Assert.Throws<ControlException>(() => _service.Run(R(GroupDo.Add, 9, "Дельта"), "т")).Message);
    }

    [Fact]
    public void Leader_puts_the_character_first_and_the_state_shows_it()
    {
        _service.Run(R(GroupDo.Create, nicks: ["Альфа", "Бета", "Гамма"]), "т");

        var reply = _service.Run(R(GroupDo.Leader, nick: "Гамма"), "т");

        Assert.Equal(["Гамма", "Альфа", "Бета"], Nicks(reply, 1));
        Assert.True((bool)((JArray)reply["groups"]!)[0]["members"]![0]!["leader"]!);
        Assert.Contains("Гамма — лидер группы 1", (string?)reply["done"]);
    }

    [Fact]
    public void Remove_of_a_member_of_a_running_bot_orders_the_keeper_to_leave_the_party_and_keeps_the_others()
    {
        _service.Run(R(GroupDo.Create, nicks: ["Альфа", "Бета", "Гамма"]), "т");
        foreach (var n in new[] { "Альфа", "Бета", "Гамма" })
            InParty(n, "Альфа", "Альфа", "Бета", "Гамма");
        _host.TabList[1] = _host.TabList[1] with { Running = true };

        var reply = _service.Run(R(GroupDo.Remove, nick: "Бета"), "Страница заданий");

        Assert.Equal(["Альфа", "Гамма"], Nicks(reply, 1));
        Assert.True(_board.HasLeaveOrder("Бета", Now));
        Assert.Empty(_host.Idle);
        Assert.Contains("Бета выходит из пати", (string?)reply["done"]);
    }

    [Fact]
    public void Remove_when_the_bot_is_stopped_but_the_client_is_connected_makes_the_tab_leave_itself()
    {
        _service.Run(R(GroupDo.Create, nicks: ["Альфа", "Бета", "Гамма"]), "т");
        foreach (var n in new[] { "Альфа", "Бета", "Гамма" })
            InParty(n, "Альфа", "Альфа", "Бета", "Гамма");

        _service.Run(R(GroupDo.Remove, nick: "Гамма"), "т");

        Assert.Equal(["Гамма"], _host.Idle);
        Assert.False(_board.HasLeaveOrder("Гамма", Now));
    }

    [Fact]
    public void Remove_from_a_group_of_two_removes_the_group_and_only_the_removed_one_leaves()
    {
        _service.Run(R(GroupDo.Create, nicks: ["Альфа", "Бета"]), "т");
        InParty("Альфа", "Альфа", "Альфа", "Бета");
        InParty("Бета", "Альфа", "Альфа", "Бета");

        var reply = _service.Run(R(GroupDo.Remove, nick: "Бета"), "т");

        Assert.Empty((JArray)reply["groups"]!);
        Assert.Equal(["Бета"], _host.Idle);
        Assert.Contains("группа 1 исчезла", (string?)reply["done"]);
    }

    [Fact]
    public void Remove_does_not_touch_a_party_with_strangers_or_a_character_outside_of_any_party()
    {
        _service.Run(R(GroupDo.Create, nicks: ["Альфа", "Бета", "Гамма"]), "т");
        // Бета в чужой пати (с Йотой, он не из группы), Гамма вне пати
        InParty("Бета", "Йота", "Йота", "Бета");
        Alone("Гамма");

        _service.Run(R(GroupDo.Remove, nick: "Бета"), "т");
        _service.Run(R(GroupDo.Remove, nick: "Гамма"), "т");

        Assert.Empty(_host.Idle);
        Assert.False(_board.HasLeaveOrder("Бета", Now));
        Assert.False(_board.HasLeaveOrder("Гамма", Now));
    }

    [Fact]
    public void Remove_says_when_the_client_is_not_connected_or_the_tab_is_closed()
    {
        _service.Run(R(GroupDo.Create, nicks: ["Альфа", "Бета", "Гамма"]), "т");
        InParty("Бета", "Альфа", "Альфа", "Бета", "Гамма");
        InParty("Гамма", "Альфа", "Альфа", "Бета", "Гамма");
        _host.TabList[1] = _host.TabList[1] with { Connected = false };
        _host.TabList.RemoveAt(2);

        var gone = _service.Run(R(GroupDo.Remove, nick: "Бета"), "т");
        var closed = _service.Run(R(GroupDo.Remove, nick: "Гамма"), "т");

        Assert.Contains("клиент не подключён — из пати бот его не выведет", (string?)gone["done"]);
        Assert.Contains("вкладка закрыта — из пати бот его не выведет", (string?)closed["done"]);
        Assert.Empty(_host.Idle);
    }

    [Fact]
    public void Disband_makes_everybody_but_the_party_leader_leave_and_removes_the_group()
    {
        _service.Run(R(GroupDo.Create, nicks: ["Альфа", "Бета", "Гамма"]), "т");
        foreach (var n in new[] { "Альфа", "Бета", "Гамма" })
            InParty(n, "Альфа", "Альфа", "Бета", "Гамма");
        _host.TabList[1] = _host.TabList[1] with { Running = true };

        var reply = _service.Run(R(GroupDo.Disband, 1), "т");

        // Лидер не выходит: выйди он вместе со всеми, игра отдала бы лидерство Бете, и тот остался бы лидером пати-призрака
        Assert.Empty((JArray)reply["groups"]!);
        Assert.True(_board.HasLeaveOrder("Бета", Now));
        Assert.Equal(["Гамма"], _host.Idle);
        Assert.False(_board.HasLeaveOrder("Альфа", Now));
        Assert.Equal(["Альфа", "Бета", "Гамма", "Дельта"], reply["free"]!.Select(f => (string)f["nick"]!));
    }

    [Fact]
    public void Disband_makes_the_party_leader_leave_too_when_a_stranger_stays_in_the_party()
    {
        _service.Run(R(GroupDo.Create, nicks: ["Альфа", "Бета"]), "т");
        InParty("Альфа", "Альфа", "Альфа", "Бета", "Йота");
        InParty("Бета", "Альфа", "Альфа", "Бета", "Йота");

        _service.Run(R(GroupDo.Disband, 1), "т");

        Assert.Equal(["Альфа", "Бета"], _host.Idle);
    }

    [Fact]
    public void Start_and_stop_go_through_the_tabs_of_the_group_and_report_who_was_skipped()
    {
        _service.Run(R(GroupDo.Create, nicks: ["Альфа", "Бета", "Гамма", "Дельта"]), "т");
        _host.TabList[1] = _host.TabList[1] with { Connected = false };
        _host.TabList[2] = _host.TabList[2] with { Running = true };
        _host.TabList.RemoveAt(3);

        var started = _service.Run(R(GroupDo.Start, 1), "т");

        Assert.Equal(["Альфа"], _host.Started);
        Assert.Equal("запущены: Альфа; не запущены: Бета (клиент не подключён), Дельта (вкладка закрыта)", (string?)started["done"]);

        _host.TabList[0] = _host.TabList[0] with { Running = true };
        _service.Run(R(GroupDo.Stop, 1), "т");
        Assert.Equal(["Альфа", "Гамма"], _host.Stopped);
    }

    [Fact]
    public void Group_menu_items_are_enabled_only_when_there_is_someone_to_start_or_stop()
    {
        (bool Start, bool Stop) Menu(int group = 1) => (_service.CanStart(group), _service.CanStop(group));
        _service.Run(R(GroupDo.Create, nicks: ["Альфа", "Бета"]), "т");
        Assert.Equal((true, false), Menu());

        // Работают не все — можно и то и другое; чужой (Гамма) не в счёт
        _host.TabList[0] = _host.TabList[0] with { Running = true };
        _host.TabList[2] = _host.TabList[2] with { Running = true };
        Assert.Equal((true, true), Menu());
        _host.TabList[1] = _host.TabList[1] with { Running = true };
        Assert.Equal((false, true), Menu());

        // Останавливается, не подключён — запускать некого; группы нет — ничего нельзя
        _host.TabList[0] = _host.TabList[0] with { Running = false, Stopping = true };
        _host.TabList[1] = _host.TabList[1] with { Running = false, Connected = false };
        Assert.Equal((false, false), Menu());
        Assert.Equal((false, false), Menu(0));
    }

    [Fact]
    public void Start_reports_why_a_bot_did_not_start()
    {
        _service.Run(R(GroupDo.Create, nicks: ["Альфа", "Бета"]), "т");
        _host.StartProblem = "не выбран клиент";

        var reply = _service.Run(R(GroupDo.Start, 1), "т");

        Assert.Equal("запущены: никто; не запущены: Альфа (не выбран клиент), Бета (не выбран клиент)", (string?)reply["done"]);
    }

    [Fact]
    public void Wait_sets_the_minutes_of_the_group()
    {
        _service.Run(R(GroupDo.Create, nicks: ["Альфа", "Бета"]), "т");

        var reply = _service.Run(R(GroupDo.Wait, 1, minutes: 25), "т");

        Assert.Equal(25, (int)reply["groups"]![0]!["waitMinutes"]!);
        Assert.Contains("ждать вылетевшего 25 мин", (string?)reply["done"]);
        Assert.Contains("Нет группы 5", Assert.Throws<ControlException>(() => _service.Run(R(GroupDo.Wait, 5, minutes: 3), "т")).Message);
    }

    [Fact]
    public void Gather_sets_the_radius_of_the_group()
    {
        _service.Run(R(GroupDo.Create, nicks: ["Альфа", "Бета"]), "т");
        Assert.Equal(GroupBook.DefaultGather, (int)_service.Reply(null)["groups"]![0]!["gatherRadius"]!);

        var reply = _service.Run(new GroupRequest(GroupDo.Gather, 1, "", [], 0, Meters: 20), "т");

        Assert.Equal(20, (int)reply["groups"]![0]!["gatherRadius"]!);
        Assert.Contains("сбор перед боем 20 м", (string?)reply["done"]);
        Assert.Equal(20, _board.GatherRadiusOf("1"));
    }

    // «Задания группы»: по умолчанию «любые»; команда scope меняет, ответ и табло видят
    [Fact]
    public void Scope_sets_which_quests_the_group_does()
    {
        _service.Run(R(GroupDo.Create, nicks: ["Альфа", "Бета"]), "т");
        Assert.Equal("any", (string?)_service.Reply(null)["groups"]![0]!["scope"]);

        var reply = _service.Run(new GroupRequest(GroupDo.Scope, 1, "", [], 0, Scope: Notes.Core.Brain.Team.TeamScope.Common), "т");

        Assert.Equal(("common", "только общие"), ((string?)reply["groups"]![0]!["scope"], (string?)reply["groups"]![0]!["scopeText"]));
        Assert.Contains("задания группы — только общие", (string?)reply["done"]);
        Assert.Equal(Notes.Core.Brain.Team.TeamScope.Common, _board.ScopeOf("1"));
    }

    // Ждать воскрешения: по умолчанию 60 с, 0 — не ждать, больше предела — предел
    [Fact]
    public void Revive_sets_how_long_the_dead_waits()
    {
        _service.Run(R(GroupDo.Create, nicks: ["Альфа", "Бета"]), "т");
        Assert.Equal(GroupBook.DefaultReviveWait, (int)_service.Reply(null)["groups"]![0]!["reviveWaitSeconds"]!);
        Assert.Equal(TimeSpan.FromSeconds(60), _board.ReviveWaitOf("1"));

        var reply = _service.Run(new GroupRequest(GroupDo.Revive, 1, "", [], 0, Seconds: 0), "т");
        Assert.Equal(0, (int)reply["groups"]![0]!["reviveWaitSeconds"]!);
        Assert.Contains("воскрешения не ждать", (string?)reply["done"]);
        Assert.Equal(TimeSpan.Zero, _board.ReviveWaitOf("1"));

        _service.Run(new GroupRequest(GroupDo.Revive, 1, "", [], 0, Seconds: 1000), "т");
        Assert.Equal(TimeSpan.FromSeconds(GroupBook.MaxReviveWait), _board.ReviveWaitOf("1"));
    }

    [Fact]
    public void State_without_do_changes_nothing_and_lists_groups_and_free_characters()
    {
        _service.Run(R(GroupDo.Create, nicks: ["Альфа", "Бета"]), "т");
        _host.Logs.Clear();

        var reply = _service.Run(R(GroupDo.State), "т");

        Assert.Null(reply["done"]);
        Assert.Empty(_host.Logs);
        Assert.Equal(["Альфа", "Бета"], Nicks(reply, 1));
        Assert.Equal(["Гамма", "Дельта"], reply["free"]!.Select(f => (string)f["nick"]!));
    }

    [Fact]
    public void Page_may_only_make_leader_and_remove_inside_the_group_of_its_own_character()
    {
        Tab("Йота");
        _service.Run(R(GroupDo.Create, nicks: ["Альфа", "Бета", "Гамма"]), "т");
        _service.Run(R(GroupDo.Create, nicks: ["Дельта", "Йота"]), "т");

        var ok = _service.Run(R(GroupDo.Leader, nick: "Бета"), "Страница заданий", pageNick: "Гамма");
        Assert.Single((JArray)ok["groups"]!);
        Assert.Equal(["Бета", "Альфа", "Гамма"], Nicks(ok, 1));

        foreach (var request in new[] { R(GroupDo.Create, nicks: ["Гамма"]), R(GroupDo.Add, 1, "Дельта"), R(GroupDo.Disband, 1), R(GroupDo.Start, 1), R(GroupDo.Wait, 1, minutes: 5) })
            Assert.Contains("только делать лидером и убирать", Assert.Throws<ControlException>(() => _service.Run(request, "Страница заданий", pageNick: "Гамма")).Message);
        // Настройки заданий своей группы — можно, чужой — нет
        _service.Run(new GroupRequest(GroupDo.Scope, 1, "", [], 0, Scope: Notes.Core.Brain.Team.TeamScope.Most), "Страница заданий", pageNick: "Гамма");
        _service.Run(new GroupRequest(GroupDo.Gather, 1, "", [], 0, Meters: 25), "Страница заданий", pageNick: "Гамма");
        _service.Run(new GroupRequest(GroupDo.Revive, 1, "", [], 0, Seconds: 0), "Страница заданий", pageNick: "Гамма");
        Assert.Equal((Notes.Core.Brain.Team.TeamScope.Most, 25, 0), (_book.ById(1)!.Scope, _book.ById(1)!.GatherRadius, _book.ById(1)!.ReviveWaitSeconds));
        foreach (var request in new[] { new GroupRequest(GroupDo.Scope, 2, "", [], 0), new GroupRequest(GroupDo.Gather, 2, "", [], 0, Meters: 25), new GroupRequest(GroupDo.Revive, 2, "", [], 0) })
            Assert.Contains("меняет только группу своего персонажа", Assert.Throws<ControlException>(() => _service.Run(request, "Страница заданий", pageNick: "Гамма")).Message);
        // Чужая группа и персонаж не из группы
        Assert.Contains("меняет только группу своего персонажа", Assert.Throws<ControlException>(() => _service.Run(R(GroupDo.Leader, nick: "Дельта"), "Страница заданий", pageNick: "Гамма")).Message);
        Assert.Contains("меняет только группу своего персонажа", Assert.Throws<ControlException>(() => _service.Run(R(GroupDo.Remove, nick: "Альфа"), "Страница заданий", pageNick: "Йота")).Message);
        Assert.Contains("меняет только группу своего персонажа", Assert.Throws<ControlException>(() => _service.Run(R(GroupDo.Leader, nick: "Бета"), "Страница заданий", pageNick: "Нет такого")).Message);
        Assert.Equal(["Бета", "Альфа", "Гамма"], _book.ById(1)!.Members);
    }

    // ── «Старт» и «Стоп» страницы заданий ──

    // members — кто был на кнопке; null — страница свежая
    private JObject Press(string what, string @for, string? who = null, string[]? members = null)
        => _service.PageRun(new JObject
        {
            ["do"] = what, ["for"] = @for, ["who"] = who,
            ["members"] = new JArray(members ?? _service.PageRunState(@for, who)["members"]!.Select(m => (object)(string)m["nick"]!).ToArray()),
        });

    [Fact]
    public void Page_start_and_stop_of_one_character_touch_only_him()
    {
        var state = _service.PageRunState("nick:Альфа", null);
        Assert.Equal(("Альфа", true, false), ((string?)state["who"], (bool)state["canStart"]!, (bool)state["canStop"]!));

        Assert.Equal("Запущен: Альфа", (string?)Press("start", "nick:Альфа")["done"]);
        Assert.Equal(["Альфа"], _host.Started);
        Assert.Empty(_host.Quests);

        // Второе нажатие: уже работает — не запускаем ещё раз
        _host.TabList[0] = _host.TabList[0] with { Running = true };
        var again = Press("start", "nick:Альфа");
        Assert.Equal(("Уже работает: Альфа", false), ((string?)again["done"], (bool)again["bad"]!));
        Assert.Equal(["Альфа"], _host.Started);

        Press("stop", "nick:Альфа");
        _host.TabList[0] = _host.TabList[0] with { Running = false, Stopping = true };
        Assert.Equal("Никто не работает", (string?)Press("stop", "nick:Альфа")["done"]);
        Assert.Equal(["Альфа"], _host.Stopped);
        var early = Press("start", "nick:Альфа");
        Assert.True((bool)early["bad"]!);
        Assert.Contains("ещё останавливается", (string?)early["done"]);
        Assert.Equal(["Альфа"], _host.Started);
    }

    // Работают не все: доступны обе кнопки, «Старт» запускает остальных, причина — у каждого своя
    [Fact]
    public void Page_start_of_group_runs_the_rest_and_says_why_others_did_not()
    {
        _service.Run(R(GroupDo.Create, nicks: ["Альфа", "Бета", "Гамма", "Дельта"]), "т");
        _host.TabList[0] = _host.TabList[0] with { Running = true };
        _host.TabList[2] = _host.TabList[2] with { InWorld = false };
        _host.TabList[3] = _host.TabList[3] with { Connected = false, State = "Остановлен: очередь пуста" };

        var state = _service.PageRunState("group:1", null);
        Assert.Null((string?)state["who"]);
        Assert.Equal((1, true, true), ((int)state["running"]!, (bool)state["canStart"]!, (bool)state["canStop"]!));
        Assert.Equal(["работает", "остановлен", "остановлен · персонаж не в мире", "остановлен: очередь пуста · клиент не подключён"],
            state["members"]!.Select(m => (string)m["text"]!));

        var reply = Press("start", "group:1");
        Assert.Equal(["Бета"], _host.Started);
        Assert.True((bool)reply["bad"]!);
        Assert.Equal("Запущен: Бета; уже работает: Альфа; не запущены: Гамма (персонаж не в мире), Дельта (клиент не подключён)", (string?)reply["done"]);

        Press("stop", "group:1");
        Assert.Equal(["Альфа"], _host.Stopped);
    }

    [Fact]
    public void Page_buttons_for_chosen_member_touch_only_him()
    {
        _service.Run(R(GroupDo.Create, nicks: ["Альфа", "Бета"]), "т");

        Assert.Equal("Бета", (string?)_service.PageRunState("group:1", "Бета")["who"]);
        Press("start", "group:1", "Бета");
        Assert.Equal(["Бета"], _host.Started);

        // Чужой участник и персонаж, которого тем временем взяли в группу, — отказ, никого не запускаем
        Assert.Throws<ControlException>(() => Press("start", "group:1", "Гамма", ["Гамма"]));
        Assert.Contains("Состав сменился", Assert.Throws<ControlException>(() => Press("start", "nick:Альфа", members: ["Альфа"])).Message);
        Assert.Throws<ControlException>(() => Press("restart", "group:1"));
        Assert.Equal(["Бета"], _host.Started);
    }

    // Другой режим: стоит — предупреждаем и переключаем на «Выполнение квестов»; работает — не трогаем и говорим, в каком
    [Fact]
    public void Page_start_switches_idle_bot_to_quests_and_leaves_running_one_alone()
    {
        _service.Run(R(GroupDo.Create, nicks: ["Альфа", "Бета"]), "т");
        _host.TabList[0] = _host.TabList[0] with { Mode = BotMode.FarmMobs };
        _host.TabList[1] = _host.TabList[1] with { Mode = BotMode.FarmMobs, Running = true };
        var farm = BotModes.Title(BotMode.FarmMobs);

        var state = _service.PageRunState("group:1", null);
        Assert.Equal($"«Старт» переключит режим на «Выполнение квестов»: Альфа (сейчас «{farm}»)", (string?)state["hint"]);
        Assert.Equal($"работает в режиме «{farm}»", (string?)state["members"]![1]!["text"]);

        var reply = Press("start", "group:1");
        Assert.Equal(["Альфа"], _host.Quests);
        Assert.Equal(["Альфа"], _host.Started);
        Assert.Equal($"Запущен: Альфа; уже работает: Бета (режим «{farm}»)", (string?)reply["done"]);
    }

    // Нажатие с отставшей страницы: под тем же номером другая группа, добавили участника, состав не прислан — никого не трогаем
    [Fact]
    public void Page_press_for_another_membership_is_refused()
    {
        _service.Run(R(GroupDo.Create, nicks: ["Альфа", "Бета"]), "т");
        _service.Run(R(GroupDo.Disband, 1), "т");
        _service.Run(R(GroupDo.Create, nicks: ["Гамма", "Дельта"]), "т");
        _host.TabList[2] = _host.TabList[2] with { Running = true };

        foreach (var members in new string[][] { ["Альфа", "Бета"], ["Гамма"], ["Гамма", "Дельта", "Бета"], [] })
            foreach (var what in new[] { "start", "stop" })
                Assert.Contains("Состав сменился", Assert.Throws<ControlException>(() => Press(what, "group:1", members: members)).Message);
        Assert.Empty(_host.Started);
        Assert.Empty(_host.Stopped);

        // Сменили только лидера — те же люди
        Press("start", "group:1", members: ["дельта", "Гамма"]);
        Assert.Equal(["Дельта"], _host.Started);
    }

    // Переподключается: бот не работает, но после входа продолжил бы сам — «Стоп» доходит до вкладки и со страницы, и из окна
    [Fact]
    public void Stop_reaches_reconnecting_character_from_page_and_window()
    {
        _service.Run(R(GroupDo.Create, nicks: ["Альфа", "Бета"]), "т");
        _host.TabList[1] = _host.TabList[1] with { Connected = false, Reconnecting = true, State = "Переподключение…" };

        Assert.True(_service.CanStop(1));
        foreach (var who in new[] { null, "Бета" })
            Assert.Equal((0, true), ((int)_service.PageRunState("group:1", who)["running"]!, (bool)_service.PageRunState("group:1", who)["canStop"]!));

        Assert.Equal("Остановлен: Бета", (string?)Press("stop", "group:1")["done"]);
        Press("stop", "group:1", "Бета");
        Assert.Equal("остановлены: Бета", (string?)_service.Run(R(GroupDo.Stop, 1), "Окно")["done"]);
        Assert.Equal(["Бета", "Бета", "Бета"], _host.Stopped);
    }

    [Fact]
    public void Page_start_that_failed_after_mode_switch_says_the_mode_changed()
    {
        _host.StartProblem = "нет окна игры";
        _host.TabList[0] = _host.TabList[0] with { Mode = BotMode.FarmMobs };

        Assert.Equal("Не запущен: Альфа (нет окна игры; режим теперь «Выполнение квестов»)", (string?)Press("start", "nick:Альфа")["done"]);
    }

    [Fact]
    public void Page_start_tells_why_the_bot_did_not_start()
    {
        _host.StartProblem = "бот не может управлять этим клиентом";

        var reply = Press("start", "nick:Альфа");

        Assert.True((bool)reply["bad"]!);
        Assert.Equal("Не запущен: Альфа (бот не может управлять этим клиентом)", (string?)reply["done"]);
        Assert.Contains("вкладка закрыта", (string?)Press("start", "nick:Нет такого")["done"]);
    }

    // Страница группы показывает любого участника своей группы (ник — как в книге), чужого — нет
    [Fact]
    public void Page_shows_only_members_of_its_own_group()
    {
        Tab("Йота");
        _service.Run(R(GroupDo.Create, nicks: ["Альфа", "Бета", "Гамма"]), "т");
        _service.Run(R(GroupDo.Create, nicks: ["Дельта", "Йота"]), "т");

        Assert.Null(_service.PageMember("Альфа", null));
        Assert.Null(_service.PageMember("Альфа", " "));
        Assert.Equal("Бета", _service.PageMember("Альфа", "бета"));
        Assert.Equal("Альфа", _service.PageMember("Альфа", "Альфа"));
        Assert.Contains("только свою группу", Assert.Throws<ControlException>(() => _service.PageMember("Альфа", "Дельта")).Message);
        // Вне группы — только сам
        _service.Run(R(GroupDo.Remove, nick: "Дельта"), "т");
        Assert.Equal("Йота", _service.PageMember("Йота", "Йота"));
        Assert.Throws<ControlException>(() => _service.PageMember("Йота", "Альфа"));
    }

    // Блок заданий группы (team) — в ответе канала, если есть табло заданий
    [Fact]
    public void Reply_has_team_block_with_members_when_team_board_is_given()
    {
        var team = new TeamBoard();
        var service = new GroupService(_book, _host, _board, () => Now, team);
        service.Run(R(GroupDo.Create, nicks: ["Альфа", "Бета"]), "т");
        team.Publish(new QuestFacts("Альфа", Now, 12, null, new Position(0, 0, 0), true, [], [], new Dictionary<int, uint>(), [], "жду"));

        var block = (JObject)((JArray)service.Reply(null)["groups"]!)[0]["team"]!;

        Assert.Equal("idle", (string)block["state"]!);
        Assert.Equal([true, false], block["members"]!.Select(m => (bool)m["inQuests"]!));
        // Агенту — без таблицы заданий (она огромная), странице — с ней
        Assert.Null(block["quests"]);
        Assert.NotNull(((JArray)service.Reply(null, "Альфа")["groups"]!)[0]["team"]!["quests"]);
        Assert.Null(((JArray)_service.Reply(null)["groups"]!)[0]["team"]);
    }

    // Погибшего воскрешает лекарь пати (обещание на табло снимков) — в строке участника и в блоке заданий
    [Fact]
    public void Dead_member_shows_who_revives_him()
    {
        var team = new TeamBoard();
        var leaders = new LeaderBoard();
        var service = new GroupService(_book, _host, _board, () => Now, team, leaders);
        service.Run(R(GroupDo.Create, nicks: ["Альфа", "Бета", "Гамма"]), "т");
        QuestFacts Facts(string nick, bool alive) => new(nick, Now, 12, null, new Position(0, 0, 0), alive, [], [], new Dictionary<int, uint>(), [], null);
        var facts = new[] { Facts("Альфа", true), Facts("Бета", false), Facts("Гамма", true) };
        foreach (var f in facts)
            team.Publish(f);
        team.Step("1", facts, 30, Now, wait: TimeSpan.FromSeconds(60));
        Assert.StartsWith("выпал: погиб,", service.Views()[0].View.Members[1].Role);

        leaders.PromiseRevive("Альфа", "Бета", Now);

        Assert.StartsWith("выпал: погиб — Альфа воскрешает,", service.Views()[0].View.Members[1].Role);
        Assert.Equal("погиб — Альфа воскрешает", (string)service.Reply(null)["groups"]![0]!["team"]!["lost"]![0]!["why"]!);
    }

    [Fact]
    public void Leader_asks_the_keeper_to_hand_over_the_leadership_even_when_the_auto_return_is_off()
    {
        _service.Run(R(GroupDo.Create, nicks: ["Альфа", "Бета"]), "т");
        _service.Run(new GroupRequest(GroupDo.KeepLeader, 1, "", [], 0, false), "т");
        Assert.False(_board.KeepLeaderOf("1"));
        Assert.False(_board.LeaderRequested("1", Now));

        var reply = _service.Run(R(GroupDo.Leader, nick: "Бета"), "т");

        Assert.True(_board.LeaderRequested("1", Now));
        Assert.False((bool)reply["groups"]![0]!["keepLeader"]!);
    }

    [Fact]
    public void Leave_orders_that_were_not_carried_out_are_reported_to_the_log_once()
    {
        _board.OrderLeave("Бета", Now - TimeSpan.FromSeconds(30));

        _service.ReportExpiredLeaves();
        _service.ReportExpiredLeaves();

        Assert.Single(_host.Logs);
        Assert.Contains("Бета: из пати не вышел", _host.Logs[0]);
    }
}
