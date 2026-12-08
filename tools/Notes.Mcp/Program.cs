using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading.Tasks;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Notes.Mcp;

/// <summary>
/// Мост MCP по stdio: построчно JSON-RPC из stdin, ответы — в stdout. Всё прочее (ошибки самого моста) — в stderr: stdout только
/// для протокола.
/// </summary>
internal static class Program
{
    private static int Main()
    {
        var utf8 = new UTF8Encoding(false);
        using var input = new StreamReader(Console.OpenStandardInput(), utf8);
        using var output = new StreamWriter(Console.OpenStandardOutput(), utf8) { NewLine = "\n", AutoFlush = true };
        var version = typeof(Program).Assembly.GetName().Version?.ToString(3) ?? "";
        var server = new McpServer(BotTools.All(new PipeBotWindows()), version);

        while (input.ReadLine() is { } line)
        {
            if (line.Trim().Length == 0)
                continue;
            JObject message;
            try
            {
                message = JObject.Parse(line);
            }
            catch (JsonException e)
            {
                Console.Error.WriteLine($"Не JSON: {e.Message}");
                continue;
            }

            // Отмена вызова клиентом (агента прервали): «идти» в окне бота само не кончится — остановить его
            if ((string?)message["method"] == "notifications/cancelled")
            {
                if (message["params"]?["requestId"]?.ToString() is { } cancelled && pending.TryGetValue(cancelled, out var call))
                    _ = Task.Run(() => StopMove(server, call));
                continue;
            }

            // Вызов инструмента — в своём потоке: долгий «идти» не мешает читать отмену и следующие сообщения
            if ((string?)message["method"] == "tools/call" && message["id"] is { } id)
            {
                var key = id.ToString();
                pending[key] = message["params"] as JObject ?? new JObject();
                running.Add(Task.Run(() =>
                {
                    try
                    {
                        Write(output, server.Handle(message));
                    }
                    finally
                    {
                        pending.TryRemove(key, out _);
                    }
                }));
                continue;
            }

            Write(output, server.Handle(message));
        }

        // Вход кончился (клиент дописал запросы и закрыл stdin) — ответить на начатые вызовы
        Task.WaitAll(running.ToArray());
        return 0;
    }

    private static readonly ConcurrentDictionary<string, JObject> pending = new();
    private static readonly ConcurrentBag<Task> running = [];
    private static readonly object writing = new();

    private static void Write(StreamWriter output, JObject? reply)
    {
        if (reply is null)
            return;
        lock (writing)
            output.WriteLine(reply.ToString(Formatting.None));
    }

    // Прерванный «идти»/«подойти» — stop_move той же вкладке (те же character/pid/tab)
    private static void StopMove(McpServer server, JObject call)
    {
        var name = (string?)call["name"];
        if (name is not ("go" or "approach"))
            return;
        var target = new JObject();
        if (call["arguments"] is JObject arguments)
            foreach (var key in new[] { "character", "pid", "tab" })
                if (arguments[key] is { } value)
                    target[key] = value;
        server.Handle(new JObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = "stop-" + Guid.NewGuid().ToString("N"),
            ["method"] = "tools/call",
            ["params"] = new JObject { ["name"] = "stop_move", ["arguments"] = target },
        });
    }
}
