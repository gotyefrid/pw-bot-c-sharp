using System;
using System.Diagnostics;
using System.Linq;
using System.Windows;
using System.Windows.Threading;
using Notes.Core.Brain;
using Notes.Core.Control;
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
        return dispatcher.Invoke(() => Run(command, request), DispatcherPriority.Normal, default, UiWait)
            ?? throw new ControlException("Окно бота занято и не ответило");
    }

    private JToken Run(string command, JObject request) => command switch
    {
        "status" => Status(),
        _ => throw new ControlException($"Нет такой команды: {command}"),
    };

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
