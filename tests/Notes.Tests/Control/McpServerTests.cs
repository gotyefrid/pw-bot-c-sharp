using System.Collections.Generic;
using System.IO;
using Notes.Mcp;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Notes.Tests.Control;

/// <summary>Мост MCP: протокол JSON-RPC и инструмент «status» на подставных окнах бота.</summary>
public class McpServerTests
{
    private sealed class FakeWindows : IBotWindows
    {
        public readonly Dictionary<int, JObject?> Replies = new();

        public IReadOnlyList<int> Running() => [.. Replies.Keys];

        public JObject Send(int pid, JObject request) => Replies[pid] ?? throw new IOException("канал оборвался");
    }

    private readonly FakeWindows _windows = new();
    private readonly McpServer _server;

    public McpServerTests() => _server = new McpServer(BotTools.All(_windows), "1.0.0");

    private JObject Call(string method, JObject? parameters = null)
        => _server.Handle(new JObject { ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = method, ["params"] = parameters })!;

    private JObject CallTool(string name) => (JObject)Call("tools/call", new JObject { ["name"] = name })["result"]!;

    private static string Text(JObject result) => (string)result["content"]![0]!["text"]!;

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
    public void Tools_list_has_status_with_schema()
    {
        var tools = (JArray)Call("tools/list")["result"]!["tools"]!;

        var status = Assert.Single(tools);
        Assert.Equal("status", (string?)status["name"]);
        Assert.Equal("object", (string?)status["inputSchema"]!["type"]);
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
        _windows.Replies[10] = new JObject { ["ok"] = true, ["result"] = new JObject { ["pid"] = 10, ["tabs"] = new JArray() } };
        _windows.Replies[20] = null;
        _windows.Replies[30] = new JObject { ["ok"] = false, ["error"] = "Окно бота занято и не ответило" };

        var all = JArray.Parse(Text(CallTool("status")));

        Assert.Equal(3, all.Count);
        Assert.Equal(10, (int)all[0]["pid"]!);
        Assert.Contains("канал оборвался", (string)all[1]["error"]!);
        Assert.Equal("Окно бота занято и не ответило", (string?)all[2]["error"]);
    }

    [Fact]
    public void Unknown_tool_is_error()
        => Assert.Equal(-32602, (int)Call("tools/call", new JObject { ["name"] = "nope" })["error"]!["code"]!);
}
