using System;
using System.Diagnostics;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Threading;
using Notes.Core.Brain;
using Notes.Core.Control;
using Notes.Core.Logging;
using Notes.Core.Settings;
using Newtonsoft.Json.Linq;

namespace Notes.App;

/// <summary>
/// Команды канала управления (<see cref="ControlServer"/>): выполняются в потоке окна, как нажатия в нём самом. Вкладки — по номеру
/// с 1, как в окне слева направо.
/// </summary>
internal sealed class ControlCommands
{
    // Окно не взяло команду за это время (занято) — ответить, что не вышло, а не висеть
    private static readonly TimeSpan UiWait = TimeSpan.FromSeconds(10);

    private readonly MainViewModel window;
    private readonly AgentCommands _agent;

    /// <param name="agent">Окно агента (settings.json → connection.agent): игровые команды разрешены.</param>
    public ControlCommands(MainViewModel window, bool agent)
    {
        this.window = window;
        _agent = new AgentCommands(this, agent);
    }

    /// <summary>Выполнить запрос (вызывается из потока канала).</summary>
    public JToken? Handle(JObject request)
    {
        var command = (string?)request["command"] ?? throw new ControlException("Нет поля command");
        // Команды агента ждут игру секундами — в потоке канала, в поток окна — только за его состоянием
        if (_agent.Handles(command))
            return _agent.Handle(command, request);
        return OnUi(() => Run(command, request));
    }

    /// <summary>Сделать в потоке окна и вернуть результат (ошибка — как есть, в поток канала).</summary>
    internal static T OnUi<T>(Func<T> action) where T : class
    {
        var dispatcher = Application.Current?.Dispatcher ?? throw new ControlException("Окно закрывается");
        // Ошибку ловим в потоке окна: иначе её поймал бы общий обработчик окна (сообщение «Ошибка в окне»), а не канал
        Exception? failed = null;
        var result = dispatcher.Invoke(() =>
        {
            try
            {
                return action();
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                failed = e;
                return null;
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
        "mode" => SetMode(TabOf(request), (string?)request["mode"]),
        "settings" => ReadSettings(TabOf(request), (string?)request["path"]),
        "set" => Set(TabOf(request), (string?)request["path"], request["value"]),
        QuestCommand.Name => Quests.QuestCommands.Rule(TabOf(request).Tab, request, "Команда извне: задания"),
        QuestQueueCommand.Name => Quests.QuestQueueCommands.Run(TabOf(request).Tab, request, "Команда извне: очередь"),
        GroupCommand.Name => Groups(request),
        _ => throw new ControlException($"Нет такой команды: {command}"),
    };

    // Группы окна: всё, что бот делает с группами (команда одна для окна, страницы и агента); вкладку не берёт — группы общие на окно
    private JToken Groups(JObject request) => window.Groups.Run(GroupCommand.Parse(request), "Команда извне");

    // Вкладка из запроса: "tab" — номер с 1 (в потоке окна)
    internal (CharacterTab Tab, int Number) TabOf(JObject request)
    {
        var number = (int?)request["tab"] ?? throw new ControlException("Нет поля tab (номер вкладки с 1)");
        if (number < 1 || number > window.Tabs.Count)
            throw new ControlException($"Нет вкладки {number}: в окне их {window.Tabs.Count}");
        return (window.Tabs[number - 1], number);
    }

    internal static JToken Start((CharacterTab Tab, int Number) at)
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

    internal static JToken Stop((CharacterTab Tab, int Number) at)
    {
        var tab = at.Tab;
        if (!tab.IsRunning && !tab.IsReconnecting)
            throw new ControlException(tab.IsStopping ? $"{tab.TabTitle}: бот уже останавливается" : $"{tab.TabTitle}: бот не работает");

        tab.WindowLog.Info("Команда извне: стоп");
        tab.Stop();
        return TabStatus(tab, at.Number);
    }

    // Режим — по названию, как в окне, или по имени в файле настроек; только те, что есть в окне
    private static JToken SetMode((CharacterTab Tab, int Number) at, string? name)
    {
        var tab = at.Tab;
        var choice = tab.Modes.FirstOrDefault(m => string.Equals(m.Title, name?.Trim(), StringComparison.OrdinalIgnoreCase)
                || string.Equals(m.Mode.ToString(), name?.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new ControlException($"Нет режима «{name}». Есть: {string.Join(", ", tab.Modes.Select(m => m.Title))}");

        if (tab.Mode != choice.Mode)
        {
            tab.WindowLog.Info($"Команда извне: режим «{choice.Title}»");
            // Работающий бот при смене режима останавливается — как при выборе в окне
            tab.Mode = choice.Mode;
        }
        return TabStatus(tab, at.Number);
    }

    private static JToken ReadSettings((CharacterTab Tab, int Number) at, string? path) => new JObject
    {
        ["owner"] = at.Tab.SettingsOwner,
        ["path"] = path ?? "",
        ["value"] = Read(at.Tab, path),
    };

    private static JToken Set((CharacterTab Tab, int Number) at, string? path, JToken? value)
    {
        var tab = at.Tab;
        if (string.IsNullOrWhiteSpace(path))
            throw new ControlException("Нет поля path (например walk.avoidAggro)");
        if (value is null)
            throw new ControlException("Нет поля value");
        if (path!.Trim() == "mode")
            return SetMode(at, (string?)value);

        var before = Read(tab, path);
        try
        {
            SettingsPath.Write(tab.Settings, path, value);
        }
        catch (SettingsPathException e)
        {
            throw new ControlException(e.Message);
        }
        tab.SettingsChangedOutside();
        var after = Read(tab, path);
        tab.WindowLog.Info($"Команда извне: {path} = {after.ToString(Newtonsoft.Json.Formatting.None)}");
        return new JObject
        {
            ["owner"] = tab.SettingsOwner,
            ["path"] = path,
            ["before"] = before,
            ["after"] = after,
            ["running"] = tab.IsRunning,
        };
    }

    private static JToken Read(CharacterTab tab, string? path)
    {
        try
        {
            return SettingsPath.Read(tab.Settings, path);
        }
        catch (SettingsPathException e)
        {
            throw new ControlException(e.Message);
        }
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
            ["modes"] = new JArray(window.Selected.Modes.Select(m => m.Title)),
            ["tabs"] = new JArray(window.Tabs.Select((t, i) => TabStatus(t, i + 1))),
        };
    }

    internal static JObject TabStatus(CharacterTab tab, int number) => new()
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
