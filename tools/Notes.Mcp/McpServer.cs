using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace Notes.Mcp;

/// <summary>Инструмент MCP: имя, описание для модели, схема аргументов и что делает (ответ — текст).</summary>
public sealed class McpTool(string name, string description, JObject inputSchema, Func<JObject, string> call)
{
    public string Name { get; } = name;
    public string Description { get; } = description;
    public JObject InputSchema { get; } = inputSchema;
    public Func<JObject, string> Call { get; } = call;
}

/// <summary>Инструмент не выполнен по понятной причине: текст уйдёт в ответ с <c>isError</c>.</summary>
public sealed class ToolException(string message) : Exception(message);

/// <summary>
/// Сервер MCP по JSON-RPC 2.0 — только то, что нужно для инструментов: initialize, tools/list, tools/call, ping. Одно сообщение —
/// один объект JSON; на уведомления (без id) ответа нет.
/// </summary>
public sealed class McpServer(IReadOnlyList<McpTool> tools, string version)
{
    // Ошибки JSON-RPC
    private const int MethodNotFound = -32601;
    private const int InvalidParams = -32602;

    /// <summary>Ответ на сообщение клиента; null — отвечать не надо (уведомление).</summary>
    public JObject? Handle(JObject message)
    {
        var id = message["id"];
        if (id is null)
            return null;

        var method = (string?)message["method"];
        var parameters = message["params"] as JObject ?? new JObject();
        return method switch
        {
            "initialize" => Result(id, Initialize(parameters)),
            "ping" => Result(id, new JObject()),
            "tools/list" => Result(id, new JObject { ["tools"] = new JArray(tools.Select(Describe)) }),
            "tools/call" => CallTool(id, parameters),
            _ => Error(id, MethodNotFound, $"Нет метода {method}"),
        };
    }

    // Версия протокола — та, что просит клиент: инструменты во всех версиях одинаковые
    private JObject Initialize(JObject parameters) => new()
    {
        ["protocolVersion"] = (string?)parameters["protocolVersion"] ?? "2025-06-18",
        ["capabilities"] = new JObject { ["tools"] = new JObject() },
        ["serverInfo"] = new JObject { ["name"] = "notes", ["version"] = version },
    };

    private static JObject Describe(McpTool tool) => new()
    {
        ["name"] = tool.Name,
        ["description"] = tool.Description,
        ["inputSchema"] = tool.InputSchema,
    };

    private JObject CallTool(JToken id, JObject parameters)
    {
        var name = (string?)parameters["name"];
        var tool = tools.FirstOrDefault(t => t.Name == name);
        if (tool is null)
            return Error(id, InvalidParams, $"Нет инструмента {name}");

        var arguments = parameters["arguments"] as JObject ?? new JObject();
        string text;
        bool failed;
        try
        {
            text = tool.Call(arguments);
            failed = false;
        }
        catch (ToolException e)
        {
            text = e.Message;
            failed = true;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            text = $"Сбой: {e.Message}";
            failed = true;
        }

        return Result(id, new JObject
        {
            ["content"] = new JArray(new JObject { ["type"] = "text", ["text"] = text }),
            ["isError"] = failed,
        });
    }

    private static JObject Result(JToken id, JObject result) => new() { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result };

    private static JObject Error(JToken id, int code, string message) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id,
        ["error"] = new JObject { ["code"] = code, ["message"] = message },
    };
}
