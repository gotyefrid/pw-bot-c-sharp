using System;
using System.Collections.Generic;
using System.IO;
using Notes.Core.Control;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Notes.Mcp;

/// <summary>Запущенные окна бота с каналом управления (в тестах — подставные).</summary>
public interface IBotWindows
{
    IReadOnlyList<int> Running();

    /// <summary>Запрос окну; ответ канала (<c>ok</c>, <c>result</c> / <c>error</c>).</summary>
    JObject Send(int pid, JObject request);
}

/// <summary>Окна бота по настоящим каналам (<see cref="ControlPipe"/>).</summary>
public sealed class PipeBotWindows : IBotWindows
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(15);

    public IReadOnlyList<int> Running() => ControlPipe.Running();

    public JObject Send(int pid, JObject request) => ControlPipe.Send(pid, request, Wait);
}

/// <summary>Инструменты MCP для окон бота.</summary>
public static class BotTools
{
    public static IReadOnlyList<McpTool> All(IBotWindows windows) =>
    [
        new("status",
            "Запущенные окна бота «Заметки» (Notes.exe) с включённым управлением: PID, папка копии, версия; по каждой вкладке — "
            + "персонаж, сервер, подключён ли к клиенту, работает ли бот, режим, состояние, HP и цель. Только чтение.",
            NoArguments(), _ => Status(windows)),
    ];

    private static JObject NoArguments() => new() { ["type"] = "object", ["properties"] = new JObject() };

    private static string Status(IBotWindows windows)
    {
        var pids = windows.Running();
        if (pids.Count == 0)
            return "Нет запущенных окон бота с управлением извне. Включается в settings.json копии бота: "
                + "\"connection\": { \"control\": true }, и действует со следующего запуска окна.";

        var all = new JArray();
        foreach (var pid in pids)
            all.Add(Ask(windows, pid, new JObject { ["command"] = "status" }));
        return all.ToString(Formatting.Indented);
    }

    // Ответ окна; не ответило — запись с ошибкой, остальные окна всё равно показываем
    private static JToken Ask(IBotWindows windows, int pid, JObject request)
    {
        try
        {
            var reply = windows.Send(pid, request);
            if (reply.Value<bool>("ok"))
                return reply["result"] ?? JValue.CreateNull();
            return new JObject { ["pid"] = pid, ["error"] = (string?)reply["error"] };
        }
        catch (Exception e) when (e is IOException or TimeoutException or JsonException or UnauthorizedAccessException)
        {
            return new JObject { ["pid"] = pid, ["error"] = $"Окно не ответило: {e.Message}" };
        }
    }
}
