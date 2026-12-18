using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Notes.Mcp;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Notes.Tests.Control;

/// <summary>Мост MCP: протокол JSON-RPC и инструменты на подставных окнах бота.</summary>
public class McpServerTests
{
    private sealed class FakeWindows : IBotWindows
    {
        // Окно: PID → что ответит на запрос (null — канал оборвался)
        public readonly Dictionary<int, Func<JObject, JObject?>> Windows = new();
        public readonly List<(int Pid, JObject Request)> Sent = [];

        public IReadOnlyList<int> Running() => [.. Windows.Keys];

        public JObject Send(int pid, JObject request)
        {
            Sent.Add((pid, request));
            return Windows[pid](request) ?? throw new IOException("канал оборвался");
        }
    }

    private readonly FakeWindows _windows = new();
    private readonly McpServer _server;

    public McpServerTests() => _server = new McpServer(BotTools.All(_windows), "1.0.0");

    private static JObject Ok(JToken result) => new() { ["ok"] = true, ["result"] = result };

    private static JObject Failed(string error) => new() { ["ok"] = false, ["error"] = error };

    // Окно с вкладками-персонажами: на status — список, на прочее — «вкладка такая-то, команда такая-то»
    private void Window(int pid, params string[] characters) => _windows.Windows[pid] = r => (string?)r["command"] == "status"
        ? Ok(new JObject
        {
            ["pid"] = pid,
            ["tabs"] = new JArray(characters.Select((c, i) => new JObject { ["tab"] = i + 1, ["character"] = c })),
        })
        : Ok(new JObject { ["tab"] = r["tab"], ["did"] = r["command"] });

    private JObject Call(string method, JObject? parameters = null)
        => _server.Handle(new JObject { ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = method, ["params"] = parameters })!;

    private JObject CallTool(string name, JObject? arguments = null)
        => (JObject)Call("tools/call", new JObject { ["name"] = name, ["arguments"] = arguments ?? new JObject() })["result"]!;

    private static string Text(JObject result) => (string)result["content"]![0]!["text"]!;

    private (int Pid, JObject Request) LastCommand() => _windows.Sent.Last(s => (string?)s.Request["command"] != "status");

    [Fact]
    public void Initialize_answers_with_client_protocol_and_tools()
    {
        var result = Call("initialize", new JObject { ["protocolVersion"] = "2025-03-26" })["result"]!;

        Assert.Equal("2025-03-26", (string?)result["protocolVersion"]);
        Assert.NotNull(result["capabilities"]!["tools"]);
        Assert.Equal("notes", (string?)result["serverInfo"]!["name"]);
    }

    [Fact]
    public void Notification_gets_no_answer()
        => Assert.Null(_server.Handle(new JObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/initialized" }));

    [Fact]
    public void Unknown_method_is_error()
        => Assert.Equal(-32601, (int)Call("resources/list")["error"]!["code"]!);

    [Fact]
    public void Unknown_tool_is_error()
        => Assert.Equal(-32602, (int)Call("tools/call", new JObject { ["name"] = "nope" })["error"]!["code"]!);

    [Fact]
    public void Every_tool_has_object_schema()
    {
        var tools = (JArray)Call("tools/list")["result"]!["tools"]!;

        Assert.Contains(tools, t => (string?)t["name"] == "status");
        Assert.All(tools, t => Assert.Equal("object", (string?)t["inputSchema"]!["type"]));
    }

    [Fact]
    public void Status_without_windows_says_how_to_enable()
    {
        var result = CallTool("status");

        Assert.False((bool)result["isError"]!);
        Assert.Contains("\"control\": true", Text(result));
    }

    [Fact]
    public void Status_shows_every_window_and_which_did_not_answer()
    {
        _windows.Windows[10] = _ => Ok(new JObject { ["pid"] = 10, ["tabs"] = new JArray() });
        _windows.Windows[20] = _ => null;
        _windows.Windows[30] = _ => Failed("Окно бота занято и не ответило");

        var all = JArray.Parse(Text(CallTool("status")));

        Assert.Equal(3, all.Count);
        Assert.Equal(10, (int)all[0]["pid"]!);
        Assert.Contains("канал оборвался", (string)all[1]["error"]!);
        Assert.Equal("Окно бота занято и не ответило", (string?)all[2]["error"]);
    }

    [Fact]
    public void Start_by_character_goes_to_its_window_and_tab()
    {
        Window(10, "Первый", "Второй");
        Window(20, "Третий");

        var result = CallTool("start", new JObject { ["character"] = "второй" });

        Assert.False((bool)result["isError"]!);
        var (pid, request) = LastCommand();
        Assert.Equal(10, pid);
        Assert.Equal(2, (int)request["tab"]!);
        Assert.Equal("start", (string?)request["command"]);
    }

    [Fact]
    public void Stop_by_pid_and_tab_does_not_ask_status()
    {
        Window(10, "Первый");

        CallTool("stop", new JObject { ["pid"] = 10, ["tab"] = 1 });

        var (pid, request) = Assert.Single(_windows.Sent);
        Assert.Equal(10, pid);
        Assert.Equal("stop", (string?)request["command"]);
    }

    [Fact]
    public void Single_tab_needs_no_target()
    {
        Window(10, "Первый");

        CallTool("start");

        Assert.Equal((10, 1), (LastCommand().Pid, (int)LastCommand().Request["tab"]!));
    }

    [Fact]
    public void Several_tabs_without_target_is_error_with_list()
    {
        Window(10, "Первый", "Второй");

        var result = CallTool("start");

        Assert.True((bool)result["isError"]!);
        Assert.Contains("«Второй» (pid 10, вкладка 2)", Text(result));
    }

    [Fact]
    public void Unknown_character_is_error()
    {
        Window(10, "Первый");

        var result = CallTool("stop", new JObject { ["character"] = "Никто" });

        Assert.True((bool)result["isError"]!);
        Assert.Contains("Нет вкладки с персонажем «Никто»", Text(result));
    }

    [Fact]
    public void Set_setting_passes_path_and_json_value()
    {
        Window(10, "Первый");

        CallTool("set_setting", new JObject { ["path"] = "loot.itemNames", ["value"] = new JArray("Камень") });

        var request = LastCommand().Request;
        Assert.Equal("set", (string?)request["command"]);
        Assert.Equal("loot.itemNames", (string?)request["path"]);
        Assert.Equal("Камень", (string?)request["value"]![0]);
    }

    [Fact]
    public void Quest_rule_passes_do_id_name_and_on_to_the_window()
    {
        Window(10, "Первый");

        CallTool("quest_rule", new JObject { ["do"] = "pin", ["id"] = 1204, ["name"] = "Волки", ["on"] = false });

        var request = LastCommand().Request;
        Assert.Equal("quest_rule", (string?)request["command"]);
        Assert.Equal(1, (int?)request["tab"]);
        Assert.Equal(("pin", 1204, "Волки", false), ((string?)request["do"], (int?)request["id"], (string?)request["name"], (bool?)request["on"]));
    }

    [Fact]
    public void Group_tool_passes_do_group_nick_nicks_and_minutes_to_the_window_and_is_listed()
    {
        Window(10, "Первый");
        var tools = (JArray)Call("tools/list")["result"]!["tools"]!;
        Assert.Contains(tools, t => (string?)t["name"] == "group");

        CallTool("group", new JObject { ["command"] = "stop", ["do"] = "create", ["nicks"] = new JArray("Альфа", "Бета"), ["group"] = 2, ["nick"] = "Гамма", ["minutes"] = 7 });

        var request = LastCommand().Request;
        Assert.Equal("group", (string?)request["command"]);
        Assert.Equal(("create", 2, "Гамма", 7), ((string?)request["do"], (int?)request["group"], (string?)request["nick"], (int?)request["minutes"]));
        Assert.Equal(["Альфа", "Бета"], request["nicks"]!.Select(n => (string)n!));
        // Группы общие на окно: вкладку из аргументов окну не передаём
        Assert.Null(request["character"]);
    }

    // Аргумент «command» от агента не подменяет команду окну
    [Fact]
    public void Quest_rule_argument_command_does_not_replace_the_command()
    {
        Window(10, "Первый");

        CallTool("quest_rule", new JObject { ["command"] = "stop", ["do"] = "now", ["id"] = 1 });

        Assert.Equal("quest_rule", (string?)LastCommand().Request["command"]);
    }

    [Fact]
    public void Quest_rule_without_do_sends_no_do_and_window_refusal_is_tool_error()
    {
        Window(10, "Первый");
        CallTool("quest_rule");
        Assert.Null(LastCommand().Request["do"]);

        var normal = _windows.Windows[10];
        _windows.Windows[10] = r => (string?)r["command"] == "quest_rule" ? Failed("Задания нет ни в журнале, ни в доступных") : normal(r);
        var result = CallTool("quest_rule", new JObject { ["do"] = "now", ["id"] = 999 });

        Assert.True((bool)result["isError"]!);
        Assert.Contains("Задания нет ни в журнале, ни в доступных", Text(result));
    }

    [Fact]
    public void Set_mode_and_get_settings_go_as_window_commands()
    {
        Window(10, "Первый");

        CallTool("set_mode", new JObject { ["mode"] = "Кликер" });
        Assert.Equal(("mode", "Кликер"), ((string?)LastCommand().Request["command"], (string?)LastCommand().Request["mode"]));

        CallTool("get_settings", new JObject { ["path"] = "walk" });
        Assert.Equal(("settings", "walk"), ((string?)LastCommand().Request["command"], (string?)LastCommand().Request["path"]));
    }

    [Fact]
    public void Agent_tool_passes_arguments_but_not_which_tab()
    {
        Window(10, "Первый");

        CallTool("go", new JObject { ["character"] = "Первый", ["x"] = 1.5, ["y"] = 2, ["h"] = 3, ["avoidMobs"] = true });

        var request = LastCommand().Request;
        Assert.Equal("go", (string?)request["command"]);
        Assert.Equal(1, (int)request["tab"]!);
        Assert.Equal(1.5, (double)request["x"]!);
        Assert.True((bool)request["avoidMobs"]!);
        Assert.Null(request["character"]);
    }

    [Fact]
    public void World_passes_parts_and_full()
    {
        Window(10, "Первый");

        CallTool("world", new JObject { ["parts"] = new JArray("quests", "mobs"), ["full"] = true });

        var request = LastCommand().Request;
        Assert.Equal("world", (string?)request["command"]);
        Assert.Equal(new[] { "quests", "mobs" }, request["parts"]!.Select(p => (string?)p));
        Assert.True((bool)request["full"]!);
    }

    [Fact]
    public void Dialog_choose_sends_option_number()
    {
        Window(10, "Первый");

        var result = CallTool("dialog_choose", new JObject { ["option"] = 1 });

        Assert.False((bool)result["isError"]!);
        var request = LastCommand().Request;
        Assert.Equal("dialog_choose", (string?)request["command"]);
        Assert.Equal(1, (int)request["option"]!);
    }

    [Fact]
    public void Dialog_choose_requires_option()
    {
        var tool = (JArray)Call("tools/list")["result"]!["tools"]!;
        var schema = tool.Single(t => (string?)t["name"] == "dialog_choose")["inputSchema"]!;

        Assert.Equal(["option"], schema["required"]!.Select(r => (string)r!));
    }

    [Fact]
    public void Hunt_sends_mob_list()
    {
        Window(10, "Первый");

        CallTool("hunt", new JObject { ["mobs"] = new JArray("Малая росянка"), ["radius"] = 25 });

        var request = LastCommand().Request;
        Assert.Equal("hunt", (string?)request["command"]);
        Assert.Equal("Малая росянка", (string?)request["mobs"]![0]);
        Assert.Equal(25, (int)request["radius"]!);
    }

    [Fact]
    public void Window_refusal_becomes_tool_error()
    {
        _windows.Windows[10] = r => (string?)r["command"] == "status"
            ? Ok(new JObject { ["tabs"] = new JArray(new JObject { ["tab"] = 1, ["character"] = "Первый" }) })
            : Failed("Первый: клиент не подключён — бот не запустится");

        var result = CallTool("start");

        Assert.True((bool)result["isError"]!);
        Assert.Equal("Первый: клиент не подключён — бот не запустится", Text(result));
    }
}
