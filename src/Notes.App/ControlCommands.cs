using System;
using System.Diagnostics;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Threading;
using Notes.Core.Brain;
using Notes.Core.Control;
using Notes.Core.Logging;
using Newtonsoft.Json.Linq;

namespace Notes.App;

/// <summary>
/// Команды канала управления (<see cref="ControlServer"/>): выполняются в потоке окна, как нажатия в нём самом. Вкладки — по номеру
/// с 1, как в окне слева направо.
/// </summary>
internal sealed class ControlCommands(MainViewModel window)
{
    // Окно не взяло команду за это время (занято) — ответить, что не вышло, а не висеть
    private static readonly TimeSpan UiWait = TimeSpan.FromSeconds(10);

    /// <summary>Выполнить запрос (вызывается из потока канала).</summary>
    public JToken? Handle(JObject request)
    {
        var command = (string?)request["command"] ?? throw new ControlException("Нет поля command");
        var dispatcher = Application.Current?.Dispatcher ?? throw new ControlException("Окно закрывается");
        // Ошибку ловим в потоке окна: иначе её поймал бы общий обработчик окна (сообщение «Ошибка в окне»), а не канал
        Exception? failed = null;
        var result = dispatcher.Invoke(() =>
        {
            try
            {
                return Run(command, request);
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                failed = e;
                return JValue.CreateNull();
            }
        }, DispatcherPriority.Normal, default, UiWait);
        if (failed is not null)
            ExceptionDispatchInfo.Capture(failed).Throw();
        return result ?? throw new ControlException("Окно бота занято и не ответило");
    }

    private JToken Run(string command, JObject request) => command switch
    {
        "status" => Status(),
        "start" => Start(TabOf(request)),
        "stop" => Stop(TabOf(request)),
        _ => throw new ControlException($"Нет такой команды: {command}"),
    };

    // Вкладка из запроса: "tab" — номер с 1
    private (CharacterTab Tab, int Number) TabOf(JObject request)
    {
        var number = (int?)request["tab"] ?? throw new ControlException("Нет поля tab (номер вкладки с 1)");
        if (number < 1 || number > window.Tabs.Count)
            throw new ControlException($"Нет вкладки {number}: в окне их {window.Tabs.Count}");
        return (window.Tabs[number - 1], number);
    }

    private static JToken Start((CharacterTab Tab, int Number) at)
    {
        var tab = at.Tab;
        if (tab.IsRunning)
            throw new ControlException($"{tab.TabTitle}: бот уже работает");
        if (tab.IsStopping)
            throw new ControlException($"{tab.TabTitle}: бот ещё останавливается — повторите через несколько секунд");
        if (!tab.IsConnected)
            throw new ControlException($"{tab.TabTitle}: клиент не подключён — бот не запустится");

        tab.WindowLog.Info("Команда извне: старт");
        if (tab.StartQuietly() is { } problem)
            throw new ControlException($"{tab.TabTitle}: не запустился — {problem}");
        return TabStatus(tab, at.Number);
    }

    private static JToken Stop((CharacterTab Tab, int Number) at)
    {
        var tab = at.Tab;
        if (!tab.IsRunning)
            throw new ControlException(tab.IsStopping ? $"{tab.TabTitle}: бот уже останавливается" : $"{tab.TabTitle}: бот не работает");

        tab.WindowLog.Info("Команда извне: стоп");
        tab.Stop();
        return TabStatus(tab, at.Number);
    }

    private JToken Status()
    {
        using var process = Process.GetCurrentProcess();
        return new JObject
        {
            ["pid"] = process.Id,
            ["folder"] = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\'),
            ["version"] = typeof(ControlCommands).Assembly.GetName().Version?.ToString(3),
            ["selectedTab"] = window.Tabs.IndexOf(window.Selected) + 1,
            ["tabs"] = new JArray(window.Tabs.Select((t, i) => TabStatus(t, i + 1))),
        };
    }

    private static JObject TabStatus(CharacterTab tab, int number) => new()
    {
        ["tab"] = number,
        ["character"] = tab.TabTitle,
        ["server"] = tab.SelectedServer.Name,
        ["connected"] = tab.IsConnected,
        ["running"] = tab.IsRunning,
        ["stopping"] = tab.IsStopping,
        ["mode"] = BotModes.Title(tab.Mode),
        ["state"] = tab.BotState,
        ["hp"] = tab.IsConnected ? tab.Status.HpText : null,
        ["target"] = tab.IsConnected ? tab.Status.TargetName : null,
    };
}
