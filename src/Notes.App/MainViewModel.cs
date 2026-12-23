using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;
using Notes.App.Mvvm;
using Notes.Core.Clients;
using Notes.Core.Control;
using Notes.Core.Brain.Group;
using Notes.Core.Brain.Quests;
using Notes.Core.Brain.Team;
using Notes.Core.Logging;
using Notes.Core.Notify;
using Notes.Core.Session;
using Notes.Core.Settings;

namespace Notes.App;

/// <summary>
/// Модель главного окна: вкладки персонажей (<see cref="CharacterTab"/>) и выбранная. У каждой вкладки своё подключение и
/// свой бот в своих потоках; окно показывает выбранную. Вкладка есть всегда: закрыли последнюю — на её месте новая.
/// Какие вкладки открыты — в tabs.json (<see cref="OpenTabsFile"/>): при запуске они открываются снова.
/// </summary>
public sealed class MainViewModel : ObservableObject, IDisposable
{
    private readonly WindowServices _services;
    private readonly IDialogs _dialogs;
    private readonly OpenTabsFile _remembered;
    private readonly TelegramPoller _commands;
    private ControlServer? _control;
    // Страница заданий в браузере — одна на окно (запускается при первом открытии)
    private PageServer? _questPage;

    /// <summary>Группы окна: все действия с ними (окно, страница заданий, агент) — через неё.</summary>
    internal GroupService Groups { get; }

    private readonly Panels.GroupPanel _groupPanel;
    private CharacterTab _selected;
    private bool _loading = true;

    public MainViewModel(string appDirectory, IDialogs dialogs)
    {
        _services = new WindowServices(appDirectory);
        _dialogs = dialogs;
        _remembered = new OpenTabsFile(appDirectory);
        Groups = new GroupService(_services.Groups, new GroupHost(() => Tabs), GroupBoard.Shared, team: TeamBoard.Shared, queues: Notes.Core.Brain.QuestQueues.Shared);
        _groupPanel = new Panels.GroupPanel(Groups, dialogs, () => _selected?.CharacterNick, SelectCharacter,
            nick => Tabs.FirstOrDefault(t => string.Equals(t.CharacterNick, nick, StringComparison.OrdinalIgnoreCase))?.Connection);
        _services.Groups.SaveFailed += text => UiThread.Run(() => Selected.WindowLog.Warning(text));
        var (tabs, selected) = _remembered.Load(out var problem);
        foreach (var tab in tabs)
            New(tab);
        _selected = Tabs.Count > 0 ? Tabs[selected] : New(null);
        if (_services.Groups.Problem is { } groupsProblem)
            _selected.WindowLog.Warning(groupsProblem);
        if (_services.Settings.Problem is { } settingsProblem)
            _selected.WindowLog.Warning(settingsProblem);
        if (problem is not null)
            _selected.WindowLog.Warning($"Список вкладок испорчен — открыта одна новая. {problem}");
        _loading = false;
        // Команды из Telegram — одни на окно; что не так — в лог «Чат» выбранной вкладки
        _commands = new TelegramPoller(() => _services.Settings.Value.ChatNotify, message => UiThread.Run(() => Answer(message)),
            text => UiThread.Run(() => Selected.ChatLog.Info(text)), text => UiThread.Run(() => Selected.ChatLog.Warning(text)));
        AddTabCommand = new RelayCommand(AddTab);
        CloseTabCommand = new RelayCommand<CharacterTab>(CloseTab);
        StartAllCommand = new RelayCommand(() => RunAll(t => t.StartCommand), () => Tabs.Any(t => t.StartCommand.CanExecute(null)));
        StopAllCommand = new RelayCommand(() => RunAll(t => t.StopCommand), () => Tabs.Any(t => t.StopCommand.CanExecute(null)));
    }

    /// <summary>«Старт все»: запустить ботов на всех вкладках, где клиент подключён, а бот стоит.</summary>
    public ICommand StartAllCommand { get; }

    /// <summary>«Стоп все»: остановить всех работающих ботов.</summary>
    public ICommand StopAllCommand { get; }

    private void RunAll(Func<CharacterTab, ICommand> command)
    {
        foreach (var tab in Tabs.ToList())
        {
            var c = command(tab);
            if (c.CanExecute(null))
                c.Execute(null);
        }
    }

    public ObservableCollection<CharacterTab> Tabs { get; } = new();

    public CharacterTab Selected
    {
        get => _selected;
        set
        {
            if (value is not null && SetProperty(ref _selected, value))
            {
                Remember();
                _groupPanel.Refresh();
            }
        }
    }

    // Щелчок по «Задания» в полоске вкладок: вкладка в группе, а у кого-то из участников режим не «Выполнение квестов» — сперва
    // вопрос, переключить ли всех (чтобы после «Старт» группа делала задания; нет — страница без переключения: журнал она читает в любом
    // режиме). Потом — страница окна на «Очереди», выбор в адресе: вкладка (свободная) или её группа
    private void OpenQuests(CharacterTab tab)
    {
        // Публичная сборка: страницы нет — задания на своей вкладке окна
        if (QuestGate.PublicEdition)
            return;
        if (tab.CharacterNick is { } nick && _services.Groups.Of(nick) is { } group)
        {
            var tabs = group.Members.Select(n => Tabs.FirstOrDefault(t => string.Equals(t.CharacterNick, n, StringComparison.OrdinalIgnoreCase)))
                .Where(t => t is not null).Select(t => t!).ToList();
            if (GroupLayout.NotInQuestMode(tabs.Select(t => (t.TabTitle, t.Mode))).Count > 0
                && _dialogs.AskYesNo(GroupLayout.SwitchToQuestsAsk(tabs.Select(t => (t.TabTitle, t.Mode, t.IsRunning)))))
                foreach (var other in tabs.Where(t => t.Mode != BotMode.LevelUp))
                    other.Mode = BotMode.LevelUp;
        }

        if (ServeQuestPage() is not { } url)
            return;
        if (QuestPageFor.Of(Groups, tab.CharacterNick) is { } chosen)
            url += "?for=" + Uri.EscapeDataString(chosen);
        url += "#queue";
        tab.WindowLog.Info($"Задания в браузере: {url}");
        try
        {
            System.Diagnostics.Process.Start(url);
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            tab.WindowLog.Warning($"Браузер не открылся ({e.Message}) — откройте адрес сами: {url}");
            _dialogs.Tell($"Страница заданий не открылась: {e.Message}. Адрес: {url}");
        }
    }

    // Сервер страницы заданий окна; не вышло — null, причина в логе выбранной вкладки
    private string? ServeQuestPage()
    {
        try
        {
            _questPage ??= new PageServer(Quests.QuestPage.Text(), query => Quests.QuestPageState.Build(Groups, Tabs, query),
                request => Quests.QuestCommands.Page(Groups, Tabs, request), QuestPageFor.Commands, Selected.WindowLog,
                _services.Settings.Value.Connection.PagePort);
            if (_services.Settings.Value.Connection.PagePort == 0)
            {
                _services.Settings.Value.Connection.PagePort = _questPage.Port;
                _services.Settings.Save();
            }
            return _questPage.Url;
        }
        catch (Exception e)
        {
            Selected.WindowLog.Warning($"Задания в браузере не открылись: {e.Message}");
            _dialogs.Tell($"Страница заданий не запустилась: {e.Message}");
            return null;
        }
    }

    /// <summary>Открыть вкладку персонажа (щелчок по нику в карточке группы).</summary>
    private void SelectCharacter(string nick)
    {
        if (Tabs.FirstOrDefault(t => string.Equals(t.CharacterNick, nick, StringComparison.OrdinalIgnoreCase)) is { } tab)
            Selected = tab;
    }

    /// <summary>«+»: новая вкладка — пустая, как только что открытое окно бота.</summary>
    public ICommand AddTabCommand { get; }

    /// <summary>Крестик на вкладке: отключиться и закрыть (бот работает — сначала спросить).</summary>
    public ICommand CloseTabCommand { get; }

    /// <summary>Вкладка добавлена (окну — сделать ей вид).</summary>
    public event Action<CharacterTab>? TabAdded;

    /// <summary>Вкладка закрыта и освобождена (окну — убрать её вид).</summary>
    public event Action<CharacterTab>? TabClosed;

    /// <summary>Окно показано: первые списки клиентов во вкладках, вкладки прошлого запуска подключаются к своим.</summary>
    public void StartUp()
    {
        var nicks = new StartNicks();
        foreach (var tab in Tabs)
            tab.StartUp(nicks);
        _commands.Start();
        StartControl();
    }

    // Управление извне (мост MCP): только если включено в settings.json
    private void StartControl()
    {
        if (!_services.Settings.Value.Connection.Control)
            return;
        // Публичная сборка: канал не запускается, даже если включён в settings.json
        if (QuestGate.PublicEdition)
        {
            Selected.WindowLog.Info("Управления извне в этой сборке нет (settings.json → connection.control не действует)");
            return;
        }
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        var agent = _services.Settings.Value.Connection.Agent;
        _control = new ControlServer(process.Id, new ControlCommands(this, agent).Handle, Selected.WindowLog);
        Selected.WindowLog.Info(agent ? "Управление извне включено, окно агента: игровые команды разрешены"
            : "Управление извне включено (settings.json → connection.control)");
    }

    // Сообщение из Telegram (в потоке окна): выполнить, ответ — в тот же чат, ответом на него
    private async void Answer(TelegramMessage message)
    {
        var log = Selected.ChatLog;
        log.Info($"Из Telegram: {message.Text.Replace('\n', ' ')}");
        string reply;
        try
        {
            reply = TelegramCommands.Parse(message) switch
            {
                ListRequest => TelegramCommands.List(Tabs.Where(t => t.IsConnected && t.Nick is not null)
                    .Select(t => new TelegramCharacter(t.Nick!, t.SelectedServer.Name, t.IsRunning)).ToList()),
                WhisperRequest w => await Whisper(w),
                ReplyRequest r => r.Html,
                _ => TelegramCommands.Escape(TelegramCommands.Help),
            };
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            log.Error($"Команда из Telegram не выполнена: {e.Message}");
            reply = "❌ Сбой — подробности в логе бота";
        }

        var s = _services.Settings.Value.ChatNotify;
        _services.Telegram.Post(s.Token, s.ChatId, reply, log, html: true, replyTo: message.MessageId);
    }

    // Шёпот — от вкладки с этим персонажем (ник без учёта регистра: в Telegram его могли набрать руками)
    private async Task<string> Whisper(WhisperRequest w)
    {
        var tab = Tabs.FirstOrDefault(t => t.IsConnected && string.Equals(t.Nick, w.From, StringComparison.OrdinalIgnoreCase));
        if (tab is null)
            return TelegramCommands.NotConnected(w.From);
        var sent = w with { From = tab.Nick! };
        return TelegramCommands.Whispered(sent, await tab.WhisperAsync(sent.To, sent.Text));
    }

    private CharacterTab New(OpenTab? remembered)
    {
        var tab = new CharacterTab(_services, _dialogs, remembered);
        tab.GroupPanel = _groupPanel;
        tab.GroupService = Groups;
        tab.AllTabs = () => Tabs;
        tab.OpenQuestPage = OpenQuests;
        tab.PropertyChanged += TabChanged;
        Tabs.Add(tab);
        TabAdded?.Invoke(tab);
        Remember();
        return tab;
    }

    private void TabChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(CharacterTab.Remembered))
        {
            Remember();
            _groupPanel.Refresh();
        }
    }

    // Список вкладок — в tabs.json (при каждой перемене: окно может и упасть)
    private void Remember()
    {
        if (_loading || Tabs.Count == 0)
            return;
        if (_remembered.TrySave(Tabs.Select(t => t.Remembered).ToList(), Math.Max(0, Tabs.IndexOf(_selected))) is { } problem)
            _selected.WindowLog.Warning($"Не удалось запомнить вкладки: {problem}");
    }

    private void AddTab()
    {
        var tab = New(null);
        Selected = tab;
        tab.StartUp(new StartNicks());
    }

    private void CloseTab(CharacterTab? tab)
    {
        if (tab is null || !Tabs.Contains(tab))
            return;
        if (tab.IsRunning && !_dialogs.AskYesNo($"Бот {tab.TabTitle} работает. Остановить его и закрыть вкладку?"))
            return;

        var index = Tabs.IndexOf(tab);
        if (Tabs.Count == 1)
            AddTab();
        else if (tab == Selected)
            Selected = Tabs[index == Tabs.Count - 1 ? index - 1 : index + 1];

        tab.PropertyChanged -= TabChanged;
        Tabs.Remove(tab);
        Remember();
        // Бот работал — его остановка дожидается в фоне, окно не ждёт
        _ = tab.CloseAsync();
        TabClosed?.Invoke(tab);
    }

    /// <summary>
    /// Окно закрывается: все вкладки отключаются разом, ждём их вместе (а не по 7 с на каждую), потом — общее окна. Список
    /// вкладок остаётся.
    /// </summary>
    public void Dispose()
    {
        _loading = true;
        _control?.Dispose();
        _questPage?.Dispose();
        _commands.Dispose();
        var closing = Tabs.Select(tab => tab.CloseAsync()).ToArray();
        Task.WaitAll(closing, ClientConnection.StopWait + TimeSpan.FromSeconds(1));
        _services.Dispose();
    }
}
