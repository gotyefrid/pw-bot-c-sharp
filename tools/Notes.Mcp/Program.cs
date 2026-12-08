using System;
using System.IO;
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

            if (server.Handle(message) is { } reply)
                output.WriteLine(reply.ToString(Formatting.None));
        }
        return 0;
    }
}
