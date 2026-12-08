using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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

/// <summary>
/// Инструменты MCP для окон бота. Какая вкладка — по нику персонажа (надпись вкладки) или PID окна и номеру вкладки; одна
/// вкладка на всех — можно не указывать.
/// </summary>
public static class BotTools
{
    public static IReadOnlyList<McpTool> All(IBotWindows windows) =>
    [
        new("status",
            "Запущенные окна бота «Заметки» (Notes.exe) с включённым управлением: PID, папка копии, версия, режимы; по каждой вкладке — "
            + "персонаж, сервер, подключён ли к клиенту, работает ли бот, режим, состояние, HP и цель. Только чтение.",
            Schema(), _ => Status(windows)),
        new("start",
            "Запустить бота на вкладке (как кнопка «Старт»): клиент должен быть подключён. Возвращает состояние вкладки.",
            Schema(TargetProperties()), a => Command(windows, a, "start")),
        new("stop",
            "Остановить бота на вкладке (как кнопка «Стоп»). Остановка дожидается хода бота — состояние «Останавливаю…» ещё несколько "
            + "секунд. Возвращает состояние вкладки.",
            Schema(TargetProperties()), a => Command(windows, a, "stop")),
    ];

    private static JObject Schema(JObject? properties = null) => new()
    {
        ["type"] = "object",
        ["properties"] = properties ?? new JObject(),
    };

    private static JObject TargetProperties() => new()
    {
        ["character"] = new JObject { ["type"] = "string", ["description"] = "Ник персонажа — надпись вкладки (из status)" },
        ["pid"] = new JObject { ["type"] = "integer", ["description"] = "PID окна бота, если персонажа нет или ники совпадают" },
        ["tab"] = new JObject { ["type"] = "integer", ["description"] = "Номер вкладки в окне, с 1 (вместе с pid)" },
    };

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

    // Команда вкладке: ответ окна — текстом; отказ окна — ошибкой инструмента
    private static string Command(IBotWindows windows, JObject arguments, string command, JObject? extra = null)
    {
        var (pid, tab) = Find(windows, arguments);
        var request = new JObject { ["command"] = command, ["tab"] = tab };
        if (extra is not null)
            request.Merge(extra);
        var reply = Send(windows, pid, request);
        if (!reply.Value<bool>("ok"))
            throw new ToolException((string?)reply["error"] ?? "Окно отказало без причины");
        return reply["result"]?.ToString(Formatting.Indented) ?? "";
    }

    private static JObject Send(IBotWindows windows, int pid, JObject request)
    {
        try
        {
            return windows.Send(pid, request);
        }
        catch (Exception e) when (e is IOException or TimeoutException or JsonException or UnauthorizedAccessException)
        {
            throw new ToolException($"Окно {pid} не ответило: {e.Message}");
        }
    }

    // Ответ окна; не ответило — запись с ошибкой, остальные окна всё равно показываем
    private static JToken Ask(IBotWindows windows, int pid, JObject request)
    {
        try
        {
            var reply = Send(windows, pid, request);
            if (reply.Value<bool>("ok"))
                return reply["result"] ?? JValue.CreateNull();
            return new JObject { ["pid"] = pid, ["error"] = (string?)reply["error"] };
        }
        catch (ToolException e)
        {
            return new JObject { ["pid"] = pid, ["error"] = e.Message };
        }
    }

    /// <summary>Окно и вкладка из аргументов: pid + tab, иначе ник персонажа, иначе единственная вкладка.</summary>
    private static (int Pid, int Tab) Find(IBotWindows windows, JObject arguments)
    {
        var pid = (int?)arguments["pid"];
        var tab = (int?)arguments["tab"];
        var character = ((string?)arguments["character"])?.Trim();
        if (pid is int p && tab is int t)
            return (p, t);

        var pids = windows.Running();
        if (pids.Count == 0)
            throw new ToolException("Нет запущенных окон бота с управлением извне");
        if (tab is int only && pid is null && pids.Count == 1)
            return (pids[0], only);

        var places = new List<(int Pid, int Tab, string Character)>();
        foreach (var id in pids)
        {
            if (Ask(windows, id, new JObject { ["command"] = "status" })["tabs"] is not JArray tabs)
                continue;
            places.AddRange(tabs.Select(x => (id, (int)x["tab"]!, (string?)x["character"] ?? "")));
        }

        var known = string.Join("; ", places.Select(x => $"«{x.Character}» (pid {x.Pid}, вкладка {x.Tab})"));
        if (!string.IsNullOrEmpty(character))
        {
            var found = places.Where(x => string.Equals(x.Character, character, StringComparison.OrdinalIgnoreCase)).ToList();
            return found.Count switch
            {
                1 => (found[0].Pid, found[0].Tab),
                0 => throw new ToolException($"Нет вкладки с персонажем «{character}». Есть: {known}"),
                _ => throw new ToolException($"Вкладок с персонажем «{character}» несколько — укажите pid и tab: {known}"),
            };
        }

        if (places.Count == 1)
            return (places[0].Pid, places[0].Tab);
        throw new ToolException($"Укажите character (или pid и tab). Вкладки: {known}");
    }
}
