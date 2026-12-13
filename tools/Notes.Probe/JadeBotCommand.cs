using System;
using System.Diagnostics;
using System.Globalization;
using System.Threading;
using Notes.Core.Brain;
using Notes.Core.Calls;
using Notes.Core.Clients;
using Notes.Core.Logging;
using Notes.Core.Memory;
using Notes.Core.Profiles;
using Notes.Core.Session;
using Notes.Core.Settings;
using Notes.Core.World;

namespace Notes.Probe;

/// <summary>
/// Живой прогон режима «Автояшма» без окна: подключается к клиенту, запускает того же
/// бота через <see cref="ClientConnection.StartBot"/> и печатает лог/состояние.
/// Клиент запускает владелец; C++-агент 3.1 на нём же запускать нельзя.
/// </summary>
internal static class JadeBotCommand
{
    public static int Run(ServerProfile profile, string[] args)
    {
        uint mask = ReadMask(args, 1);
        int seconds = ReadSeconds(args);

        using GameProcess client = Program.OpenClient(args, GameProcessRights.Read);
        int pid = client.Pid;
        var logger = new Logger().AddSink(new ConsoleSink());
        if (Array.IndexOf(args, "--debug") >= 0)
            logger.MinLevel = LogLevel.Debug;
        using var connection = ClientConnection.Open(pid, profile.Data, logger);

        WorldState? lastWorld = null;
        bool stopRequested = false;
        string stopReason = "";
        connection.WorldUpdated += world => lastWorld = world;
        connection.BotStatusChanged += status => Console.WriteLine($"  бот: {status}");
        connection.BotStopRequested += reason =>
        {
            stopRequested = true;
            stopReason = reason;
        };
        connection.Start();

        var wait = Stopwatch.StartNew();
        while (lastWorld is null && wait.Elapsed < TimeSpan.FromSeconds(5))
            Thread.Sleep(100);
        if (lastWorld is null)
        {
            Console.WriteLine("❌ снимок мира не пришёл: клиент не в игре?");
            return 3;
        }

        var settings = new BotSettings { Mode = BotMode.Jade };
        settings.Jade.StageMask = unchecked((int)mask);
        Console.WriteLine($"Автояшма: PID {pid}, маска 0x{mask:X}, не дольше {seconds} с. "
                          + "C++-агент 3.1 на этом клиенте не запускайте.");

        StartResult started = connection.StartBot(BotMode.Jade, settings, 0, CallTransport.Window);
        if (started.Status == StartStatus.WindowFailed)
        {
            Console.WriteLine($"окно игры не дало вызовов ({started.Problem}), пробую поток");
            started = connection.StartBot(BotMode.Jade, settings, 0, CallTransport.Thread);
        }
        if (started.Status != StartStatus.Started)
        {
            Console.WriteLine($"❌ бот не запустился: {started.Problem}");
            return 4;
        }

        var run = Stopwatch.StartNew();
        string lastStatus = "";
        while (!stopRequested && run.Elapsed < TimeSpan.FromSeconds(seconds))
        {
            Thread.Sleep(300);
            string status = connection.Bot?.Brain.Status ?? "";
            if (status.Length > 0 && status != lastStatus)
            {
                lastStatus = status;
                Console.WriteLine($"  шаг: {status}");
            }
        }

        Console.WriteLine(stopRequested
            ? $"⏹ бот остановился: {stopReason}"
            : "⏹ время прогона вышло — останавливаю");
        if (!connection.StopBotAsync().Wait(TimeSpan.FromSeconds(10)))
            Console.WriteLine("⚠ бот не остановился за 10 с — закройте его кнопкой «Стоп»");
        Console.WriteLine("Готово: клиент не закрывался.");
        return 0;
    }

    private static uint ReadMask(string[] args, uint fallback)
    {
        int index = Array.IndexOf(args, "--mask");
        if (index < 0 || index + 1 >= args.Length)
            return fallback;

        string text = args[index + 1].Trim();
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return uint.TryParse(text.Substring(2), NumberStyles.HexNumber,
                CultureInfo.InvariantCulture, out uint hex) ? hex : fallback;
        return uint.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture,
            out uint value) ? value : fallback;
    }

    private static int ReadSeconds(string[] args)
    {
        int index = Array.IndexOf(args, "--seconds");
        return index >= 0 && index + 1 < args.Length &&
               int.TryParse(args[index + 1], NumberStyles.Integer, CultureInfo.InvariantCulture,
                   out int value) && value > 0
            ? Math.Min(value, 3600)
            : 120;
    }

    private sealed class ConsoleSink : ILogSink
    {
        public void Write(LogEntry entry) => Console.WriteLine("  " + entry);
    }
}
