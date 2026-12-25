using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using System.Windows.Threading;
using Notes.App.Mvvm;
using Notes.App.Panels;
using Notes.Core.Actions;
using Notes.Core.Brain;
using Notes.Core.Brain.Follow;
using Notes.Core.Brain.Group;
using Notes.Core.Brain.Quests;
using Notes.Core.Clicker;
using Notes.Core.Calls;
using Notes.Core.Clients;
using Notes.Core.Control;
using Notes.Core.GameFiles;
using Notes.Core.Incidents;
using Notes.Core.Logging;
using Notes.Core.Memory;
using Notes.Core.Notify;
using Notes.Core.Profiles;
using Notes.Core.Resources;
using Notes.Core.Session;
using Notes.Core.Settings;
using Notes.Core.Stats;
using Notes.Core.World;

namespace Notes.App;

/// <summary>
/// Вкладка персонажа в главном окне: подключение к клиенту, запуск и остановка бота, режим, настройки персонажа (сохранение
/// через 0,5 с). У каждой вкладки своё подключение, бот, настройки персонажа и лог; общие настройки (settings.json) и отправка
/// в Telegram — одни на окно (<see cref="WindowServices"/>).
/// Разделы внутри вкладки («Бот», «Мобы», «Лог»…) — свои маленькие классы (<see cref="Status"/>, <see cref="Farm"/>, <see cref="Pets"/>, <see cref="Route"/>,
/// <see cref="Clicker"/>, <see cref="Log"/>): новая вкладка — ещё один такой класс, а не поля здесь. Снимок мира читается в фоне
/// (<see cref="WorldMonitor"/>), в поток окна переносится только последний.
/// </summary>
public sealed class CharacterTab : ObservableObject, IDisposable
{
    private readonly ProfileCatalog _catalog = ProfileCatalog.Default();

    // Общие настройки (settings.json: подключение + шаблон) и текущего персонажа (characters\<сервер>\Ник.json)
    private readonly SettingsService _config;
    private readonly ILogger _log;
    private readonly ILogger _connectionLog;
    private readonly Logger _logger;

    // Подключение к клиенту: снимки и бот (он принадлежит подключению — окно только просит запустить и остановить)
    private ClientConnection? _connection;
    // Запись мира вокруг смерти: одна на всё время работы — она же приёмник лога
    private readonly IncidentRecorder _incidents = new();
    // «Кто убил» текущего подключения — для сообщения о смерти в Telegram
    private KillerLog? _killer;
    private ServerProfile _profile;
    private bool _refreshing;

    // Точки ресурсов — общие на все серверы, персонажей и копии бота (%AppData%\Notes\resources.json), копятся в любом режиме
    private readonly SpotService _spots;
    // Маршруты обхода — общие у всех персонажей и копий бота
    private readonly RouteStore _routes;
    // Связки скиллов — общие у всех персонажей и копий бота
    private readonly ComboStore _combos;

    // Правка настроек — сохранить файл и отдать боту копию через 0,5 с после последней (число в поле набирают по цифре)
    private static readonly TimeSpan SaveDelay = TimeSpan.FromSeconds(0.5);
    private readonly DispatcherTimer _saveTimer = new() { Interval = SaveDelay };

    // Уведомления в Telegram: отправка — одна на окно (общая у вкладок), слежение за чатом — своё у подключения
    private readonly TelegramSender _telegram;
    // Общие настройки окна: правку в другой вкладке — показать и здесь
    private readonly AppSettings _appSettings;
    private readonly ILogger _chatLog;
    private ChatNotifier? _notifier;

    // Вопросы и сообщения пользователю — окна бота (MessageBox, «Открыть»/«Сохранить как»)
    private readonly IDialogs _dialogs;

    // Куда пишутся файлы разбора (логи бота и код, присланный сервером): %exe%\logs
    private readonly string _logsDirectory;
    // Файл лога: общий, пока персонаж неизвестен, потом — logs\<сервер>\<дата> Ник.log
    private readonly DailyFileSink _fileLog;
    // Последние записи лога в памяти — для окна и для страницы заданий
    private readonly RingBufferSink _ring;

    // Папка бота: в ней stats\<сервер>\Ник — статистика персонажа
    private readonly string _appDirectory;

    // «Персонажи»: логин, пароль и клиент каждого — %AppData%\Notes\accounts.json, общий у всех копий бота
    private readonly CharacterBook _book;

    // Группы окна (одни на все вкладки): метка группы на вкладке в полосе
    private readonly GroupBook _groupBook;

    /// <param name="services">Общее у вкладок окна: настройки settings.json и отправка в Telegram.</param>
    /// <param name="remembered">Вкладка из прошлого запуска (tabs.json); null — новая.</param>
    public CharacterTab(WindowServices services, IDialogs dialogs, OpenTab? remembered = null)
    {
        var appDirectory = services.AppDirectory;
        _groupBook = services.Groups;
        _dialogs = dialogs;
        _appDirectory = appDirectory;
        _logsDirectory = Path.Combine(appDirectory, "logs");
        var ring = new RingBufferSink(LogPanel.MaxLines);
        _ring = ring;
        var logger = new Logger().AddSink(ring).AddSink(_fileLog = new DailyFileSink(_logsDirectory)).AddSink(_incidents);
        _incidents.Closed += SaveIncident;
        ring.Added += entry => UiThread.Run(() => Log.Add(entry));
        _logger = logger;
        _log = logger.For(LogSources.Window);
        _connectionLog = logger.For(LogSources.Connection);
        _chatLog = logger.For(LogSources.Chat);
        _telegram = services.Telegram;

        _appSettings = services.Settings;
        _config = new SettingsService(_appSettings, _log, owner: this);
        _appSettings.Saved += AppSettingsSaved;
        // Что показывать в логе — своё у окна, как подключение: в settings.json
        Log.Load(_config.App.LogView);
        Log.FilterChanged += () =>
        {
            Log.Save(_config.App.LogView);
            SaveSettings();
        };
        _saveTimer.Tick += (_, _) => FlushSettings();
        Settings.Edited += SettingsEdited;

        var resourcesLog = logger.For(LogSources.Resources);
        var shared = SharedFolder.Prepare(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), resourcesLog);
        _spots = new SpotService(shared, resourcesLog);
        _routes = new RouteStore(Path.Combine(shared, RouteStore.FileName));
        _combos = new ComboStore(Path.Combine(shared, ComboStore.FileName));
        _spots.ImportOld(Path.Combine(appDirectory, "resources.json"));
        _book = new CharacterBook(Path.Combine(shared, CharacterBook.FileName));
        ImportOldCharacters(Path.Combine(appDirectory, "characters", CharacterBook.FileName));

        Servers = _catalog.Ids.Select(id => _catalog.Load(id)).ToList();
        // Вкладка из прошлого запуска — её сервер и персонаж; новая — сервер из общих настроек
        _wanted = remembered?.Nick;
        _profile = Servers.FirstOrDefault(s => s.Id == (remembered?.Server ?? _config.App.Connection.ServerId)) ?? Servers.First();
        Patch = new ClientPatchPanel(() => _profile, () => _config.App.Connection, SaveSettings, dialogs, _connectionLog);
        // Сменилась «Игра» — в списке теперь клиенты её exe. Подключённого не подменяем: список заперт до отключения,
        // а после отключения его обновит ⟳
        Patch.GameChanged += () =>
        {
            if (!IsConnected)
                ReloadClients();
        };
        // Строка в свёрнутой карточке показывает и состояние патча
        Patch.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ClientPatchPanel.State))
                OnPropertyChanged(nameof(Summary));
        };

        // Бот просит «не брать» задание (NPC не принимает сдачу) — как команда со страницы заданий: в настройки персонажа и окно
        QuestOrders.NeverTake = name => UiThread.Run(() =>
        {
            try
            {
                if (QuestRules.Apply(new QuestRuleCommand("never", true, null, name), Settings.Quests, _ => null).SettingsChanged)
                    SettingsChangedOutside();
                _log.Info($"Бот: «{name}» — в «не брать»");
            }
            catch (Notes.Core.Control.ControlException e)
            {
                _log.Warning($"Бот: «{name}» в «не брать» не добавлено — {e.Message}");
            }
        });
        Pets = new PetsPanel(() => Settings, SettingsEdited);
        Potions = new PotionsPanel(() => Settings, SettingsEdited);
        Develop = new DevelopPanel(() => Settings, SettingsEdited, () => _lastWorld, GearAddons, () => IsRunning,
            () => IsRunning ? _connection?.Bot?.Brain.Part<DevelopBehavior>()?.Note : null,
            () => IsRunning ? _connection?.Bot?.Brain.Part<DevelopBehavior>()?.SkillNote : null,
            () => _allGear is { Count: > 0 } all && _gearFor is { } connection ? (all, connection.RewardGear) : null,
            // Снимок нового персонажа приходит раньше его настроек (SwitchCharacter)
            nick => nick == _config.Character && _profile.Id == _config.Server, () => _profile.Id,
            question => _dialogs.AskYesNo(question, enterIsNo: true),
            (add, from) => _connection is { } connection ? Task.Run(() => connection.Invest(add, from))
                : Task.FromResult(new AgentResult(false, "клиент не подключён")), _log, () => _connection?.StatHold);
        Repair = new RepairPanel(() => Settings, _log, SettingsEdited);
        Farm = new FarmPanel(() => Settings, () => _lastWorld, () => _profile, id => _connection?.SkillIcons.Get(id),
            _log, SettingsEdited, () =>
        {
            // Список скиллов пересобран — выбор в окне перечитать заново
            OnPropertyChanged(nameof(Settings));
            Pets.Rebind();
            Potions.Rebind();
            Repair.Rebind();
        });
        Route = new RoutePanel(() => Settings, () => _lastWorld,
            () => IsRunning ? _connection?.Bot?.Brain.Part<IRouteProgress>()?.Index : null, _spots, _log, SettingsEdited,
            _routes, () => _config.Character, dialogs);
        // Бафы клиента — для выбора в условиях связки и кликера; справочник читается при первом открытии списка
        Func<IReadOnlyList<PickOption>> buffs = () => PickLists.Buffs(_connection?.Buffs, Farm.ToImage);
        SkillLimits = new SkillLimitsPanel(() => Settings, SettingsEdited, () => _lastWorld,
            cls => _connection?.SkillsOfClass(cls) ?? [], Farm.SkillImage);
        Combos = new ComboPanel(() => Settings, () => _lastWorld, () => _profile, Farm.SkillImage, _log, SettingsEdited, _combos, dialogs, buffs);
        PetSkills = new PetSkillsPanel(() => Settings, () => _lastWorld, Farm.SkillImage, _log, SettingsEdited, buffs);
        Clicker = new ClickerPanel(() => Settings,
            () => IsRunning ? _connection?.Bot?.Brain.Part<IClickerProgress>()?.Current : null,
            new ClickerChoices(() => Farm.LootOptions(), () => Route.RouteOptions(), () => Farm.TargetOptions(),
                () => PickLists.Foods(_lastWorld?.Inventory ?? []), () => PickLists.Skills(_lastWorld?.Skills ?? []),
                () => PickLists.PartyMembers(_lastWorld), () => PickLists.PartyTargets(_lastWorld), buffs), SettingsEdited, dialogs);
        Heal = new HealPanel(() => Settings, () => _lastWorld, () => _profile, SettingsEdited);
        Buffs = new BuffsPanel(() => Settings, () => _lastWorld, () => _profile.Data.Player.Buffs != 0, () => IsRunning,
            () => _connection?.Bot?.Brain.Part<IBuffKeeper>(), buffs, Farm.SkillImage, id => _connection?.Buffs.Name(id), SettingsEdited);
        Chat = new ChatPanel(() => _config.App.ChatNotify, () => _profile, SaveSettings, _chatLog);
        Farm.Load();
        Route.Load();
        Combos.Load();
        PetSkills.Load();
        Clicker.Load();
        Heal.Load();
        Buffs.Load();
        OpenQuestsCommand = new RelayCommand(OpenQuests);

        // Пока подключены, список заперт: обновление могло бы выбрать в нём не того клиента, к которому подключены
        RefreshCommand = new RelayCommand(RefreshClients, () => !IsConnected);
        ConnectCommand = new RelayCommand(() => Connect(anyway: false), () => !IsConnected && SelectedClient is not null);
        ConnectAnywayCommand = new RelayCommand(() => Connect(anyway: true), () => CanConnectAnyway);
        DisconnectCommand = new RelayCommand(() => Disconnect(), () => IsConnected);
        ToggleConnectionCommand = new RelayCommand(() => ConnectionExpanded = !ConnectionExpanded);
        StartCommand = new RelayCommand(Start, () => IsConnected && !IsRunning && !IsStopping);
        StopCommand = new RelayCommand(Stop, () => IsRunning || IsReconnecting);
        CancelLaunchCommand = new RelayCommand(CancelLaunch, () => IsLaunching);
        LaunchOwnCommand = new RelayCommand(LaunchOwn, () => CanOpenCharacters && _wanted is not null);

        StartGroupCommand = new RelayCommand(() => GroupPanel.Run(new GroupRequest(GroupDo.Start, GroupId, "", [], 0)), () => GroupService.CanStart(GroupId));
        StopGroupCommand = new RelayCommand(() => GroupPanel.Run(new GroupRequest(GroupDo.Stop, GroupId, "", [], 0)), () => GroupService.CanStop(GroupId));

        _groupBook.Changed += RefreshGroupBadge;
        _log.Info("Запущено");
    }

    // Только на время StartUp: ⟳ и всё, что позже, читают клиентов сами
    private StartNicks? _startNicks;

    /// <summary>
    /// Первое обновление списка клиентов — отдельно от конструктора: окно зовёт это по Loaded, когда оно уже показано.
    /// Вкладка из прошлого запуска (tabs.json) и клиент её персонажа запущен и свободен — подключиться к нему (бот не
    /// стартует); иначе только заполнить список. <paramref name="nicks"/> — ники, прочитанные другими вкладками окна.
    /// </summary>
    public void StartUp(StartNicks nicks)
    {
        _startNicks = nicks;
        try
        {
            RefreshClients();
        }
        finally
        {
            _startNicks = null;
        }
        if (_wanted is { } nick && SelectedClient is { } client && client.Nick == nick && !ClientLock.IsTaken(client.Pid))
        {
            _connectionLog.Info($"{nick}: вкладка из прошлого запуска — подключаюсь");
            Connect(anyway: false);
        }
    }

    // ── Подключение ──────────────────────────────────────────────────────────

    public IReadOnlyList<ServerProfile> Servers { get; }

    public ServerProfile SelectedServer
    {
        get => _profile;
        set
        {
            if (value is null || !SetProperty(ref _profile, value))
                return;

            _config.App.Connection.ServerId = value.Id;
            SaveSettings();
            OnPropertyChanged(nameof(CanRecallPet));
            OnPropertyChanged(nameof(CanStashToBank));
            OnPropertyChanged(nameof(CanRepairFromBag));
            OnPropertyChanged(nameof(CanMeditate));
            OnPropertyChanged(nameof(CanJumpFar));
            Heal.Load();
            Buffs.Load();
            OnPropertyChanged(nameof(Summary));
            OnPropertyChanged(nameof(Remembered));
            Chat.Refresh();
            // Читать клиента теперь по другим смещениям — старое подключение не годится
            Disconnect();
            RefreshClients();
        }
    }

    public ObservableCollection<GameClient> Clients { get; } = new();

    private GameClient? _selectedClient;

    public GameClient? SelectedClient
    {
        get => _selectedClient;
        set
        {
            if (!SetProperty(ref _selectedClient, value) || _refreshing)
                return;

            // Выбрали — не подключаемся: подключение только кнопкой «Подключить»
            ClearHint();
        }
    }

    public bool RenameWindows
    {
        get => _config.App.Connection.RenameWindows;
        set
        {
            if (_config.App.Connection.RenameWindows == value)
                return;

            _config.App.Connection.RenameWindows = value;
            OnPropertyChanged();
            SaveSettings();
            if (value)
                RenameAll();
        }
    }

    private bool _isConnected;

    public bool IsConnected
    {
        get => _isConnected;
        private set
        {
            if (!SetProperty(ref _isConnected, value))
                return;

            OnPropertyChanged(nameof(CanChoose));
            OnPropertyChanged(nameof(CanOpenCharacters));
            OnPropertyChanged(nameof(Summary));
            CommandManager.InvalidateRequerySuggested();
        }
    }

    /// <summary>Сервер и клиента можно менять, только пока не подключены: сменить персонажа = отключиться → выбрать → подключить.</summary>
    public bool CanChoose => !IsConnected;

    private string _connectionText = "";

    /// <summary>Кто подключён: ник из мира, пока не прочитан — ник клиента или PID.</summary>
    private string ConnectionText
    {
        get => _connectionText;
        set
        {
            if (SetProperty(ref _connectionText, value))
                OnPropertyChanged(nameof(Summary));
        }
    }

    private string? _nick;

    /// <summary>Ник подключённого персонажа (надпись вкладки); null — не подключены или ник ещё не знаем.</summary>
    public string? Nick
    {
        get => _nick;
        private set
        {
            if (!SetProperty(ref _nick, value))
                return;
            if (value is not null)
            {
                _wanted = value;
                // Пока вкладка стояла, очередь могло доделать другое окно
                QuestQueues.Shared.Refresh(_profile.Id, value);
            }
            ReportGroup();
            OnPropertyChanged(nameof(TabTitle));
            RefreshGroupBadge();
            OnPropertyChanged(nameof(Remembered));
        }
    }

    // Чей это вкладка: последний подключённый здесь персонаж (или из tabs.json) — его клиент выбирается и после отключения
    private string? _wanted;

    /// <summary>Надпись на вкладке окна: ник подключённого, иначе — чья это вкладка, иначе «Новый персонаж».</summary>
    public string TabTitle => Nick ?? _wanted ?? "Новый персонаж";

    /// <summary>Персонаж этой вкладки (подключённый или тот, что был здесь последним); null — вкладка новая.</summary>
    internal string? CharacterNick => Nick ?? _wanted;

    /// <summary>
    /// В <see cref="Settings"/> — настройки персонажа этой вкладки: окно берёт их при подключении к нему, до этого там общие. Править
    /// правила заданий извне (страница, агент) можно только тогда.
    /// </summary>
    internal bool HasOwnSettings => _config.Character is { } own && string.Equals(own, CharacterNick, StringComparison.OrdinalIgnoreCase);

    // ── Группа: метка на вкладке в полосе (цветной квадратик с номером и корона у лидера) ──

    /// <summary>Номер группы персонажа этой вкладки; 0 — не в группе.</summary>
    public int GroupId => CharacterNick is { } nick ? _groupBook.Of(nick)?.Id ?? 0 : 0;

    public bool InGroup => GroupId > 0;

    public string GroupNumber => GroupId > 0 ? GroupId.ToString() : "";

    public System.Windows.Media.Brush GroupBrush => Panels.GroupColors.OfGroup(GroupId);

    /// <summary>Персонаж — выбранный лидер своей группы (корона на вкладке).</summary>
    public bool IsGroupLeader => CharacterNick is { } nick && _groupBook.Of(nick) is { } g && string.Equals(g.Members[0], nick, StringComparison.OrdinalIgnoreCase);

    // Меню вкладки: все персонажи её группы (пункты видны, только если она в группе)
    public string StartGroupText => $"Старт группы {GroupId} · все персонажи";
    public string StopGroupText => $"Стоп группы {GroupId} · все персонажи";
    public ICommand StartGroupCommand { get; }
    public ICommand StopGroupCommand { get; }

    /// <summary>Вкладка «Группа» — общая у всех вкладок окна (одна модель на окно).</summary>
    public Panels.GroupPanel GroupPanel { get; internal set; } = null!;

    /// <summary>Действия с группами окна (общие на все вкладки): страница заданий берёт отсюда группу своего персонажа.</summary>
    internal Notes.Core.Control.GroupService GroupService { get; set; } = null!;

    /// <summary>Все вкладки окна (с этой): правило заданий уходит всей группе персонажа.</summary>
    internal Func<IReadOnlyList<CharacterTab>> AllTabs { get; set; } = () => [];

    private void RefreshGroupBadge() => UiThread.Run(() =>
    {
        OnPropertyChanged(nameof(GroupId));
        OnPropertyChanged(nameof(InGroup));
        OnPropertyChanged(nameof(GroupNumber));
        OnPropertyChanged(nameof(StartGroupText));
        OnPropertyChanged(nameof(StopGroupText));
        OnPropertyChanged(nameof(GroupBrush));
        OnPropertyChanged(nameof(IsGroupLeader));
    });

    /// <summary>Что запомнить о вкладке до следующего запуска (tabs.json): сервер и персонаж.</summary>
    public OpenTab Remembered => new(_profile.Id, Nick ?? _wanted);

    // ── Карточка «Подключение»: свёрнутая строка, подсказка следующего шага ──

    /// <summary>Строка свёрнутой карточки: «Вася · Comeback 1.4.6 · патч ✓».</summary>
    public string Summary
    {
        get
        {
            var who = IsConnected ? (ConnectionText.Length > 0 ? ConnectionText : "Подключено") : "Не подключено";
            var patch = Patch.Recipe is null || !IsConnected ? ""
                : Patch.State == ClientPatchState.Patched ? " · патч ✓" : " · без патча";
            return $"{who} · {_profile.Name}{patch}";
        }
    }

    private bool _connectionExpanded = true;

    /// <summary>
    /// Карточка развёрнута. Сворачивается сама после подключения, разворачивается при отключении и закрытии клиента;
    /// вручную — в любой момент (между запусками не запоминается).
    /// </summary>
    public bool ConnectionExpanded
    {
        get => _connectionExpanded;
        set => SetProperty(ref _connectionExpanded, value);
    }

    private string _connectHint = "";

    /// <summary>Строка-причина под выбором клиента: что не так и что нажать дальше. Модальных окон в этом флоу нет.</summary>
    public string ConnectHint
    {
        get => _connectHint;
        private set
        {
            if (SetProperty(ref _connectHint, value))
                OnPropertyChanged(nameof(HasHint));
        }
    }

    public bool HasHint => ConnectHint.Length > 0;

    // Чем закончилась последняя проверка — от этого зависит, какая кнопка следующего шага видна
    private ConnectVerdict? _hintVerdict;

    public bool CanConnectAnyway => !IsConnected && _hintVerdict
        is ConnectVerdict.NotPatched or ConnectVerdict.OutdatedPatch or ConnectVerdict.UnknownBuild
        or ConnectVerdict.ProtectorChanged or ConnectVerdict.ProtectorUnknown;

    private void ShowHint(ConnectVerdict? verdict, string text)
    {
        _hintVerdict = verdict;
        ConnectHint = text;
        OnPropertyChanged(nameof(CanConnectAnyway));
        CommandManager.InvalidateRequerySuggested();
    }

    private void ClearHint() => ShowHint(null, "");

    // ── Персонажи: запуск клиента с автовходом ──────────────────────────────

    // Клиент грузится и входит до минуты; после — ещё до двух нажатий Enter на выборе персонажа
    private static readonly TimeSpan LoginTimeout = TimeSpan.FromSeconds(90);

    /// <summary>Модель окна «Персонажи»: новая на каждое открытие (список читается с диска заново).</summary>
    public CharactersPanel CreateCharacters(IDialogs dialogs)
        => new(_book, Servers, GamePathFor, dialogs, _connectionLog, OpenCharacter);

    private string? GamePathFor(string server) => _config.App.Connection.ClientPaths.TryGetValue(server, out var path) ? path : null;

    private bool _isLaunching;

    /// <summary>Идёт запуск клиента из «Персонажей»: второй не начинаем, пока этот не вошёл или не сдался.</summary>
    public bool IsLaunching
    {
        get => _isLaunching;
        private set
        {
            if (SetProperty(ref _isLaunching, value))
                OnPropertyChanged(nameof(CanOpenCharacters));
        }
    }

    public bool CanOpenCharacters => !IsConnected && !IsLaunching;

    private string _launchText = "";

    /// <summary>Как идёт запуск: «запускаю», «жду персонажа: 20 с», «жму Enter».</summary>
    public string LaunchText
    {
        get => _launchText;
        private set => SetProperty(ref _launchText, value);
    }

    /// <summary>
    /// «Открыть» в «Персонажах»: сервер персонажа → он уже в игре — подключаемся к нему, нет — запускаем клиент с логином,
    /// паролем и ником, ждём персонажа в мире (в фоне) и подключаемся. Бот не запускается — только подключение.
    /// </summary>
    private void OpenCharacter(CharacterAccount account)
    {
        if (!CanOpenCharacters)
            return;

        if (Servers.FirstOrDefault(s => s.Id == account.Server) is not { } profile)
        {
            ShowHint(null, $"Сервера {account.Server} нет в этой версии бота.");
            return;
        }

        ChooseServer(profile);
        if (Clients.FirstOrDefault(c => c.Nick == account.Nick) is { } running)
        {
            if (ClientLock.IsTaken(running.Pid))
            {
                ShowHint(null, $"{account.Nick} уже в игре, и к нему подключено другое окно бота.");
                return;
            }

            _connectionLog.Info($"{account.Nick} уже в игре (PID {running.Pid}) — подключаюсь");
            SelectedClient = running;
            Connect(anyway: false);
            return;
        }

        Launch(account, profile, resume: null);
    }

    /// <summary>
    /// ПКМ по вкладке → «Запустить клиент с персонажем»: персонаж вкладки ищется в «Персонажах» (тот же сервер и ник) и
    /// открывается, как кнопкой «Открыть» там: уже в игре — подключаемся, нет — запуск клиента с входом.
    /// </summary>
    private void LaunchOwn()
    {
        if (_wanted is not { } nick || !CanOpenCharacters)
            return;

        var account = _book.Load(out _).FirstOrDefault(a => a.Is(_profile.Id, nick));
        if (account is null || account.Login.Trim().Length == 0)
        {
            ShowHint(null, $"{nick} не записан в «Персонажах» с логином — добавьте его туда, чтобы запускать клиент.");
            return;
        }

        OpenCharacter(account);
    }

    /// <summary>
    /// Запустить клиент персонажа и войти (в фоне). <paramref name="resume"/> — переподключение: сначала закрыть выпавший
    /// клиент, после входа снова «Старт» с той же точки маршрута.
    /// </summary>
    private void Launch(CharacterAccount account, ServerProfile profile, Resume? resume)
    {
        // Профиль знает окна клиента — бот входит сам, по этапам; нет — клиент входит по логину и паролю в аргументах
        var steps = LoginScreen.Supported(profile.Data);
        ClientLaunch launch;
        string password;
        try
        {
            launch = account.Launch(profile.Data.LaunchArguments, Patch.GamePath, credentials: !steps);
            password = account.PlainPassword();
        }
        catch (InvalidOperationException e)
        {
            LaunchFailed(e.Message);
            return;
        }

        ClearHint();
        IsLaunching = true;
        _resume = resume;
        LaunchText = resume is null ? $"{account.Nick}: запускаю клиент…" : $"{account.Nick}: переподключаюсь…";
        // Пароль в лог не попадает: ToString его не показывает
        _connectionLog.Info($"Запуск {account.Nick}{(steps ? " (вход по этапам)" : "")}: {launch}");
        var cancel = _launchCancel = new CancellationTokenSource();
        Task.Run(() =>
        {
            if (resume is not null)
            {
                _connectionLog.Info($"{account.Nick}: закрываю клиент PID {resume.Pid}");
                ClientLoginAttempt.Close(resume.Pid);
            }

            if (steps)
                LoginBySteps(account, profile, launch, password, cancel.Token);
            else
                Login(account, profile, launch);
        });
    }

    /// <summary>Переподключение: какой клиент закрыть, с какой точки маршрута продолжить и в какой группе был (0 — ни в какой).</summary>
    private sealed record Resume(int Pid, int? RouteIndex, int Group);

    // Идёт переподключение: после входа — снова «Старт»
    private Resume? _resume;

    /// <summary>Идёт переподключение: после входа бот продолжит сам, если его не остановить.</summary>
    internal bool IsReconnecting => _resume is not null;

    /// <summary>
    /// Персонаж выпал из игры или у игры кончается память, пока бот работал (после «Стопа» — ничего). Персонаж есть в
    /// «Персонажах» с логином — остановить бота, закрыть клиент, войти заново и снова «Старт». Нет — только остановить:
    /// клиент остаётся, как есть.
    /// </summary>
    private void Reconnect(ClientConnection connection, string reason)
    {
        if (_connection != connection || !IsRunning)
            return;

        var nick = Nick;
        var profile = _profile;
        _log.Warning(Capitalize(reason));
        var account = nick is null ? null : _book.Load(out _).FirstOrDefault(a => a.Is(profile.Id, nick));
        if (account is null || account.Login.Trim().Length == 0)
        {
            _log.Warning($"Переподключиться нечем: {nick ?? "персонаж"} не записан в «Персонажах» с логином — бот остановлен");
            Stop();
            return;
        }

        if (_crashes.Repeats(connection.HasExited ? connection.LastSent : null, DateTime.UtcNow))
        {
            var text = $"клиент второй раз подряд закрылся на одном и том же: «{connection.LastSent!.Action.Name}» — заново не вхожу, бот остановлен";
            _log.Warning(Capitalize(text));
            Alarm(text);
            Disconnect();
            RefreshClients();
            // После списка клиентов: он стирает подсказку
            ShowHint(null, Capitalize(text));
            return;
        }

        var resume = new Resume(connection.Pid, connection.Bot?.Brain.Part<IRouteProgress>()?.Index, GroupId);
        _holdStarted = true;
        Disconnect();

        _log.Info($"Переподключаю {account.Nick}");
        BotState = "Переподключение…";
        // До Launch: не вышло и запустить — LaunchFailed снимет «Переподключение…»
        _resume = resume;
        Launch(account, profile, resume);
    }

    // Клиент падает на одном действии — не ходить по кругу «вход — падение»
    private readonly CrashLoop _crashes = new();

    private CancellationTokenSource? _launchCancel;

    private void CancelLaunch()
    {
        _launchCancel?.Cancel();
        LaunchText = "останавливаю вход…";
    }

    // Не в потоке окна: вход с повторами — до десятка минут
    private void LoginBySteps(CharacterAccount account, ServerProfile profile, ClientLaunch launch, string password, CancellationToken token)
    {
        LoginRun run;
        try
        {
            var runner = new LoginRunner(() =>
            {
                using var process = launch.Start();
                _connectionLog.Info($"{account.Nick}: клиент запущен, PID {process.Id}");
                return process.Id;
            }, pid => new ClientLoginAttempt(pid, profile.Data), pid =>
            {
                _connectionLog.Warning($"{account.Nick}: закрываю зависший клиент PID {pid}");
                ClientLoginAttempt.Close(pid);
            });
            run = runner.Run(account.Login.Trim(), password, account.Nick, text =>
            {
                _connectionLog.Info($"{account.Nick}: {text}");
                UiThread.Run(() => LaunchText = $"{account.Nick}: {text}");
            }, token);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            UiThread.Run(() => LaunchFailed($"Не удалось запустить клиент {account.Nick}: {e.Message}"));
            return;
        }

        UiThread.Run(() =>
        {
            if (run.Result is { Ok: true, Nick: { } nick } && run.Pid is { } pid)
                Entered(account, profile, launch.ExePath, pid, nick);
            else if (run.Result.Outcome == LoginOutcome.Cancelled)
                LaunchFailed($"Вход {account.Nick} остановлен.");
            else
                LaunchFailed($"{account.Nick} не вошёл: {run.Result.Text}");
        });
    }

    // Не в потоке окна: вход — до пары минут ожидания
    private void Login(CharacterAccount account, ServerProfile profile, ClientLaunch launch)
    {
        int pid;
        LoginWait result;
        try
        {
            using var process = launch.Start();
            pid = process.Id;
            result = ClientLogin.EnterWorld(pid, profile.Data, LoginTimeout,
                progress: text => UiThread.Run(() => LaunchText = $"{account.Nick}: {text}"));
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            UiThread.Run(() => LaunchFailed($"Не удалось запустить клиент {account.Nick}: {e.Message}"));
            return;
        }

        UiThread.Run(() => LoggedIn(account, profile, launch, pid, result));
    }

    private void LoggedIn(CharacterAccount account, ServerProfile profile, ClientLaunch launch, int pid, LoginWait result)
    {
        if (result.State != LoginState.InWorld)
        {
            if (result.Problem is { } problem)
                _connectionLog.Info($"Последняя ошибка чтения при входе: {problem}");
            LaunchFailed(result.State == LoginState.Exited ? $"Клиент {account.Nick} закрылся, не дойдя до игры."
                : !result.WindowFound ? $"Окно клиента {account.Nick} не появилось."
                : $"{account.Nick} не вошёл в игру за {result.Elapsed.TotalSeconds:0} с — посмотрите окно игры (вход или выбор персонажа).");
            return;
        }

        _connectionLog.Info($"{result.Nick} в игре ({result.Elapsed.TotalSeconds:0} с)");
        Entered(account, profile, launch.ExePath, pid, result.Nick!);
    }

    /// <summary>Персонаж в мире — подключить к нему окно бота.</summary>
    private void Entered(CharacterAccount account, ServerProfile profile, string exePath, int pid, string nick)
    {
        var resume = _resume;
        _resume = null;
        IsLaunching = false;
        LaunchText = "";
        _connectionLog.Info($"{nick} в игре (PID {pid})");
        if (nick != account.Nick)
            _connectionLog.Warning($"Вошёл {nick}, а в «Персонажах» записан {account.Nick} — проверьте ник");
        // Пока ждали, окно подключили к другому клиенту — его не трогаем
        if (IsConnected)
        {
            _connectionLog.Info($"Окно уже подключено — {nick} можно подключить в другом окне бота");
            _holdStarted = false;
            return;
        }

        ChooseServer(profile);
        if (Clients.FirstOrDefault(c => c.Pid == pid) is not { } client)
        {
            // Клиент персонажа — не «Игра» сервера: в списке его нет, добавляем сами
            client = new GameClient(pid, nick, NativeWindows.FindMainWindow(pid, includeHidden: false), exePath);
            Clients.Add(client);
        }

        SelectedClient = client;
        Connect(anyway: false);
        // Пока перезаходил, вывели из группы: на свою очередь сам не перехожу, как и бот на ходу
        if (resume is { Group: > 0 } && Settings.Mode == BotMode.LevelUp && _groupBook.Of(nick)?.Id != resume.Group)
        {
            _log.Warning($"{nick} больше не в группе {resume.Group} — бот не запущен. Своя очередь — по «Старт»");
            BotState = "Ожидание";
        }
        else if (resume is not null && IsConnected)
        {
            _log.Info($"{nick} снова в игре — продолжаю");
            Start(CallTransport.Window, resume.RouteIndex);
        }

        if (!IsRunning)
        {
            _holdStarted = false;
            ReportGroup();
        }
    }

    private void LaunchFailed(string text)
    {
        _holdStarted = false;
        if (_resume is not null)
        {
            BotState = "Ожидание";
            ReportGroup(started: false);
        }

        _resume = null;
        IsLaunching = false;
        LaunchText = "";
        _connectionLog.Warning(text);
        ConnectionExpanded = true;
        ShowHint(null, text);
    }

    /// <summary>Сервер персонажа и свежий список его клиентов.</summary>
    private void ChooseServer(ServerProfile profile)
    {
        if (_profile != profile)
            SelectedServer = profile;
        else
            ReloadClients();
    }

    // Что бот уже записал в «Персонажи» про подключённого: сервер, ник, класс, уровень
    private string? _seen;

    /// <summary>Подключённый персонаж есть в «Персонажах» — запомнить класс и уровень (в фоне: файл общий, под замком).</summary>
    private void NoteSeen(HostState host)
    {
        if (host.Level <= 0)
            return;

        var (server, nick, @class, level) = (_profile.Id, host.Name, host.Class, host.Level);
        var key = $"{server}|{nick}|{@class}|{level}";
        if (key == _seen)
            return;

        _seen = key;
        Task.Run(() =>
        {
            try
            {
                _book.Seen(server, nick, @class, level, DateTime.Now);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                _connectionLog.Warning($"Не удалось записать уровень {nick} в «Персонажи»: {e.Message}");
            }
        });
    }

    // ── Игра и патч (панель: путь, состояние, кнопки) ───────────────────────

    /// <summary>Строки «Игра» и «Патч»: exe сервера, состояние файла, кнопки «Выбрать…», «Пропатчить», «Откат».</summary>
    public ClientPatchPanel Patch { get; }

    /// <summary>
    /// Версия бота (Directory.Build.props) — в шапке окна: по ней видно, какой релиз запущен.
    /// </summary>
    public string Version { get; } = typeof(CharacterTab).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                                     ?? typeof(CharacterTab).Assembly.GetName().Version?.ToString(3) ?? "";

    // ── Состояние ────────────────────────────────────────────────────────────

    /// <summary>Персонаж, цель, пет — на вкладке «Бот».</summary>
    public StatusPanel Status { get; } = new();

    /// <summary>Статистика персонажа: убито, добыто, смерти, опыт — за сессию, день, неделю, месяц.</summary>
    public StatsPanel Stats { get; } = new();

    /// <summary>Лог в окне.</summary>
    public LogPanel Log { get; } = new();

    private string _botState = "Ожидание";
    public string BotState { get => _botState; private set => SetProperty(ref _botState, value); }

    private string? _mapState;
    /// <summary>«Строится карта места, N %»; null — не строится.</summary>
    public string? MapState { get => _mapState; private set => SetProperty(ref _mapState, value); }

    // ── Команды ──────────────────────────────────────────────────────────────

    public ICommand RefreshCommand { get; }
    public ICommand ConnectCommand { get; }
    public ICommand ConnectAnywayCommand { get; }
    public ICommand DisconnectCommand { get; }
    public ICommand ToggleConnectionCommand { get; }
    public ICommand StartCommand { get; }
    public ICommand StopCommand { get; }

    /// <summary>Остановить вход из «Персонажей» (клиент, который бот запустил, остаётся открытым).</summary>
    public ICommand CancelLaunchCommand { get; }
    public ICommand LaunchOwnCommand { get; }

    private bool _isRunning;

    public bool IsRunning
    {
        get => _isRunning;
        private set
        {
            SetProperty(ref _isRunning, value);
            ReportGroup();
            // Уведомления — только пока бот запущен
            if (_notifier is not null)
                _notifier.Active = value;
        }
    }

    private bool _isStopping;

    /// <summary>Бот останавливается: дожидается своего хода (вызов в игру — до 5 с). «Старт» пока нельзя.</summary>
    public bool IsStopping
    {
        get => _isStopping;
        private set => SetProperty(ref _isStopping, value);
    }

    public void Start()
    {
        _crashes.Reset();
        Start(CallTransport.Window);
    }

    /// <summary>
    /// Старт по команде извне (канал управления): без вопросов в окне — запасной способ вызовов не предлагается, причину
    /// отказа видно в ответе и в логе. null — запущен.
    /// </summary>
    internal string? StartQuietly()
    {
        _crashes.Reset();
        return Start(CallTransport.Window, quiet: true);
    }

    /// <summary>Подключение к клиенту (команды агента извне); null — не подключены.</summary>
    internal ClientConnection? Connection => _connection;

    // Сервер — этого запуска: в списке его могут сменить раньше, чем бот встанет
    private static Func<string, QuestQueue> OwnQueue(string server) => name => QuestQueues.Shared.OfCharacter(server, name);

    /// <param name="routeStart">Обход: с какой точки (переподключение — где был); null — выбранная в списке (не выбрана — ближайшая к персонажу).</param>
    /// <param name="quiet">Без окон с вопросами и сообщениями (команда извне): только лог.</param>
    /// <returns>Почему не запущен; null — запущен (или уже работает).</returns>
    private string? Start(CallTransport transport, int? routeStart = null, bool quiet = false)
    {
        if (IsRunning || IsStopping || _connection is null)
            return _connection is null ? "клиент не подключён" : null;

        if (CharacterNick is { Length: > 0 } nick)
            QuestQueues.Shared.Refresh(_profile.Id, nick);

        // Смерть на фарме — в Telegram: её замечает статистика мозга, поэтому уведомление стоит перед книгой статистики
        var stats = new DeathNotifier(Stats.Book, () => _config.App.ChatNotify, () => Nick, () => DeathNotifier.Revives(Settings), Notify,
            time => _killer?.KillerAt(time));
        var result = _connection.StartBot(Settings.Mode, Settings, routeStart ?? Route.StartIndex, transport, stats, _spots,
            _config.DrainMark(), Alarm, time => _killer?.PlayerKilledAt(time) == true, QuestOrders,
            OwnQueue(_profile.Id));
        switch (result.Status)
        {
            case StartStatus.Started:
                _holdStarted = false;
                IsRunning = true;
                BotState = "Запуск…";
                _log.Info($"Старт: {BotModes.Title(Settings.Mode)}{(transport == CallTransport.Thread ? " (вызовы отдельным потоком)" : "")}");
                return null;

            // Основной способ не вышел — сам на поток не переходим (на нём падал 1.4.6): спрашиваем. Выбор не запоминаем
            case StartStatus.WindowFailed:
                _log.Warning($"Вызовы через окно игры не подключились: {result.Problem}");
                if (quiet)
                    return $"вызовы через окно игры не подключились ({result.Problem}); запасной способ — только кнопкой «Старт» в окне";
                if (_dialogs.AskYesNo($"Не удалось подключиться к окну игры ({result.Problem}).\n\nМожно попробовать запасной способ — он работает, " +
                             "но на некоторых клиентах игра от него падает. Попробовать?"))
                    return Start(CallTransport.Thread);
                _log.Info("Запасной способ не выбран — бот не запущен");
                return "запасной способ не выбран";

            case StartStatus.NotReady:
                _log.Info($"Бот не запущен: {result.Problem}");
                return result.Problem;

            default:
                _log.Error($"Бот не может управлять этим клиентом: {result.Problem}");
                if (!quiet)
                    _dialogs.Tell($"Не получается управлять этим клиентом:\n{result.Problem}");
                return $"бот не может управлять этим клиентом: {result.Problem}";
        }
    }

    /// <summary>
    /// Остановить бота: сразу «Останавливаю…», ожидание его хода — в фоне, окно не замирает. Переподключается — вход отменяется, а
    /// успеет войти — бот всё равно не продолжит.
    /// </summary>
    public void Stop()
    {
        if (IsReconnecting && !IsRunning)
        {
            _resume = null;
            _holdStarted = false;
            BotState = "Ожидание";
            ReportGroup(started: false);
            _log.Info("Стоп: переподключение отменено");
            CancelLaunch();
            return;
        }
        Stop(null);
    }

    // Бот встал сам — причина остаётся в окне до следующего «Старт»
    private void Stop(string? reason)
    {
        if (!IsRunning || _connection is not { } connection)
            return;

        _holdStarted = false;
        IsRunning = false;
        IsStopping = true;
        BotState = "Останавливаю…";
        connection.StopBotAsync().ContinueWith(_ => UiThread.Run(() =>
        {
            _log.Info("Стоп");
            IsStopping = false;
            BotState = reason is null ? "Ожидание" : $"Остановлен: {reason}";
            CommandManager.InvalidateRequerySuggested();
        }));
    }

    private static string Capitalize(string text) => text.Length == 0 ? text : char.ToUpper(text[0]) + text.Substring(1);

    // ── Настройки бота ──────────────────────────────────────────────────────

    private int _tab;

    /// <summary>Вкладка в середине окна: 0 — бот, 1 — настройки, 2 — лог, 3 — ресы, 4 — кликер.</summary>
    public int Tab
    {
        get => _tab;
        set => SetProperty(ref _tab, value);
    }

    /// <summary>Настройки окна. Поля привязаны напрямую; о правке сообщают сами (<see cref="BotSettings.Edited"/>).</summary>
    public BotSettings Settings => _config.Current;

    /// <summary>Центр фарма, списки мобов, лута и ресурсов, атакующий скилл — вкладки «Мобы» и «Общее».</summary>
    public FarmPanel Farm { get; }

    /// <summary>Кого звать петом по среде.</summary>
    public PetsPanel Pets { get; }
    public PotionsPanel Potions { get; }

    /// <summary>Карточка «Развитие»: очки характеристик и скиллы.</summary>
    public DevelopPanel Develop { get; }

    /// <summary>Окно «Ограничения скиллов» и подпись его кнопки в карточке «Развитие».</summary>
    public SkillLimitsPanel SkillLimits { get; }

    /// <summary>Карточка «Ремонт»: у какого NPC чинить.</summary>
    public RepairPanel Repair { get; }

    // ── Маршрут обхода (режим «Собирать ресурсы») ─────────────────────────────

    /// <summary>Вкладка «Ресы»: точки маршрута, что копать, опасные мобы.</summary>
    public RoutePanel Route { get; }

    /// <summary>Окно «Связка скиллов»: строки связки, выбор и правка общих связок.</summary>
    public ComboPanel Combos { get; }

    /// <summary>Окно «Скиллы пета»: строки скилл пета + условия.</summary>
    public PetSkillsPanel PetSkills { get; }

    /// <summary>Вкладка «Кликер»: сценарий — шаги по кругу, у каждого действие и условие.</summary>
    public ClickerPanel Clicker { get; }

    /// <summary>«Задания» в полоске вкладок (режим «Выполнение квестов»): страница заданий окна на этом персонаже, окно остаётся на своей вкладке.</summary>
    public ICommand OpenQuestsCommand { get; }

    // Двойной щелчок — одна страница: повтор раньше этого не открывает
    private static readonly TimeSpan OpenQuestsAgain = TimeSpan.FromSeconds(1.5);
    private DateTime _questsOpened;

    private void OpenQuests()
    {
        var now = DateTime.UtcNow;
        if (now - _questsOpened < OpenQuestsAgain)
            return;
        _questsOpened = now;
        OpenQuestPage?.Invoke(this);
    }

    /// <summary>Открыть страницу заданий на вкладке «Настройки» для этой вкладки (окно; вопрос о режиме группы — там).</summary>
    internal Action<CharacterTab>? OpenQuestPage { get; set; }

    /// <summary>Вкладка «Чат»: уведомления в Telegram.</summary>
    public ChatPanel Chat { get; }

    /// <summary>Карточка «Лечение пати»: строки «скилл + порог HP» лекаря в заданиях группой.</summary>
    public HealPanel Heal { get; }
    public BuffsPanel Buffs { get; }

    /// <summary>Галочка «Пет только на время боя» — только у сервера, где найден отзыв пета.</summary>
    public bool CanRecallPet => _profile.Capabilities.Has(Capability.RecallPet);

    /// <summary>«Убирать в банк» — только у сервера, где банк открывается из сумки (Comeback).</summary>
    public bool CanStashToBank => _profile.Capabilities.Has(Capability.RemoteBank);

    /// <summary>«Чинить из сумки» — только у сервера, где лавка открывается кнопкой в сумке (Comeback).</summary>
    public bool CanRepairFromBag => _profile.Capabilities.Has(Capability.RemoteRepair);

    /// <summary>Карточка «Медитация» — только у сервера, где найдены команды «сесть/встать» и признак «сидит».</summary>
    public bool CanMeditate => _profile.Capabilities.Has(Capability.Meditate);

    /// <summary>Переносы в дальнем пути — только у сервера, где известно, куда ведёт портал в город.</summary>
    public bool CanJumpFar => _profile.Data.GameFiles.TownAreas.Length > 0;

    /// <summary>Сколько «Порталов в город» в сумке.</summary>
    public int TownScrollsLeft { get => _townScrollsLeft; private set => SetProperty(ref _townScrollsLeft, value); }
    private int _townScrollsLeft;

    /// <summary>Сколько рун переноса в сумке (тех, что тратит автопуть).</summary>
    public int WayRunesLeft { get => _wayRunesLeft; private set => SetProperty(ref _wayRunesLeft, value); }
    private int _wayRunesLeft;

    /// <summary>
    /// Любая правка настройки (привязкой — сообщают сами настройки, из кода — так же или явным вызовом): через 0,5 с после
    /// последней — сохранить файл и отдать копию работающему боту. Поле не переписывается на ходу (иначе «1» по дороге к «100»
    /// сразу стало бы 5) — границы применяет копия для бота.
    /// </summary>
    // Табло группы (сторож пати): ник и работает ли у вкладки сторож — клиент подключён, бот запущен или нет. При перезаходе вкладка из группы не
    // выпадает — остаётся «на связи», пока не вернётся (_holdStarted); отключение и неудачный перезаход снимают отметку
    private bool _holdStarted;

    private void ReportGroup(bool? started = null)
    {
        if ((Nick ?? _wanted) is not { Length: > 0 } nick || Nick is null && started is null)
            return;
        GroupBoard.Shared.Report(nick, started ?? (_holdStarted || IsConnected));
    }

    private void SettingsEdited()
    {
        ReportGroup();
        // Персонаж не подключён — снимков нет, карточка бафов обновляется от самой правки
        if (_lastWorld is null)
            Buffs?.Observe();
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    // Отложенная правка — сейчас (по таймеру, перед сменой персонажа и при закрытии)
    private void FlushSettings()
    {
        if (!_saveTimer.IsEnabled)
            return;

        _saveTimer.Stop();
        SaveCharacter();
        _connection?.Bot?.UpdateSettings(Settings);
    }

    /// <summary>Лог окна — для страховки выхода (<see cref="ExitWatchdog"/>), когда модель уже освобождена.</summary>
    internal ILogger WindowLog => _log;

    /// <summary>
    /// Двойной щелчок по вкладке: окно игры её персонажа — сразу под окно бота (<paramref name="botWindow"/>), фокус
    /// остаётся у бота. Окно ищем сейчас, по PID подключения (после переподключения клиент другой); не подключены —
    /// клиента, выбранного в списке.
    /// </summary>
    public void ShowGameWindow(IntPtr botWindow)
    {
        if ((_connection?.Pid ?? SelectedClient?.Pid) is not { } pid)
        {
            _connectionLog.Info("Окно игры: вкладка не подключена и клиент не выбран");
            return;
        }

        var window = NativeWindows.FindMainWindow(pid, includeHidden: true);
        if (window == IntPtr.Zero)
            _connectionLog.Warning($"Окно игры PID {pid} не найдено");
        else if (!NativeWindows.IsVisible(window))
            _connectionLog.Info($"Окно игры PID {pid} скрыто в трей — откройте его значком в трее");
        else if (!NativeWindows.PlaceBelow(window, botWindow))
            _connectionLog.Info($"Окно игры PID {pid}: Windows не дала поставить его под окно бота");
    }

    /// <summary>Лог «Чат» вкладки — туда же пишут команды из Telegram.</summary>
    internal ILogger ChatLog => _chatLog;

    // Когда пришёл последний снимок мира: нет свежего — персонаж не в мире (экран входа, разрыв), шептать нельзя
    private DateTime _lastWorldAt;
    private static readonly TimeSpan FreshWorld = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Шепнуть от этого персонажа (команда из Telegram) — в фоне: вызов в игру ждёт до 5 с. Бот может и стоять — нужно только
    /// подключение и персонаж в мире. Задача — null, если отправлено, иначе причина.
    /// </summary>
    public async Task<string?> WhisperAsync(string nick, string text)
    {
        if (_connection is not { } connection)
            return "вкладка не подключена";
        if (_lastWorld is null || DateTime.UtcNow - _lastWorldAt > FreshWorld)
            return "персонаж не в мире";

        var result = await Task.Run(() => connection.Whisper(nick, text));
        if (result.Ok)
            _chatLog.Info($"Шёпот из Telegram — {nick}: {text}");
        else
            _chatLog.Warning($"Шёпот из Telegram {nick} не отправлен: {result.Details}");
        return result.Ok ? null : result.Details;
    }

    /// <summary>
    /// Закрыть вкладку: настройки и точки — на диск, вход из «Персонажей» — прервать, отключиться. Задача — когда подключение
    /// закрыто (бот работал — до 7 с: окно закрывает все вкладки разом и ждёт их вместе).
    /// </summary>
    public Task CloseAsync()
    {
        FlushSettings();
        if ((Nick ?? _wanted) is { } closingNick)
            GroupBoard.Shared.Remove(closingNick);
        _launchCancel?.Cancel();
        var closing = Disconnect();
        _spots.Save();
        Route.Dispose();
        Combos.Dispose();
        _appSettings.Saved -= AppSettingsSaved;
        _groupBook.Changed -= RefreshGroupBadge;
        return closing;
    }

    // Общие настройки сохранила другая вкладка — показать её правку (уведомления, переименование окон, фильтр лога)
    private void AppSettingsSaved(object? by)
    {
        if (by == this)
            return;
        Chat.Reload();
        Log.Reload(_config.App.LogView);
        OnPropertyChanged(nameof(RenameWindows));
    }

    public void Dispose()
    {
        CloseAsync().Wait(ClientConnection.StopWait + TimeSpan.FromSeconds(1));
    }

    /// <summary>Последние записи лога (все источники) — для страницы заданий; окно фильтрует их само.</summary>
    internal IReadOnlyList<LogEntry> RecentLog(int count = 300)
    {
        var all = _ring.Snapshot();
        return all.Skip(Math.Max(0, all.Count - count)).ToList();
    }

    // Сообщение из чата — в Telegram (в фоне, разметка HTML: ники копируются нажатием) и в лог
    private void Notify(string html)
    {
        var s = _config.App.ChatNotify;
        _chatLog.Info($"В Telegram: {TelegramCommands.Plain(html).Replace('\n', ' ')}");
        _telegram.Post(s.Token, s.ChatId, html, _chatLog, html: true);
    }

    // Бот стоит, нужна помощь игрока — в Telegram, если включено (в лог мозг уже написал)
    private void Alarm(string text)
    {
        var s = _config.App.ChatNotify;
        if (s.CanSend && s.Stuck)
            Notify($"{TelegramCommands.Code(Nick ?? "Персонаж")} — {TelegramCommands.Escape(text)}");
    }

    // ── Внутреннее ──────────────────────────────────────────────────────────

    /// <summary>⟳, запуск, смена сервера: список клиентов и состояние файла «Игры» — заново.</summary>
    private void RefreshClients()
    {
        ReloadClients();
        Patch.Refresh();
    }

    /// <summary>
    /// Перестроить список запущенных клиентов и выбрать последнего персонажа. Никуда не подключается. У сервера с
    /// «Игрой» в списке только клиенты из её exe; «Игра» не задана, а у всех клиентов сервера один exe — он и
    /// становится «Игрой».
    /// </summary>
    private void ReloadClients()
    {
        // Подсказка и её кнопки — про прежний список: после обновления там может быть выбран уже другой клиент
        ClearHint();
        var keep = _selectedClient?.Pid;
        IClientSource source = new SystemClientSource(_profile.Data);
        if (_startNicks is { } nicks)
            source = nicks.For(_profile.Id, source);
        var processes = source.FindProcesses();
        var game = Patch.GamePath;
        var clients = ClientList.Build(source, processes, game);
        if (game is null && ClientList.GuessGame(clients) is { } guessed)
        {
            // Список перестроится уже по «Игре»: Adopt → GameChanged → сюда же
            Patch.Adopt(guessed);
            return;
        }

        _refreshing = true;
        try
        {
            Clients.Clear();
            foreach (var client in clients)
                Clients.Add(client);
            SelectedClient = ClientList.KeepSelection(clients, keep, _wanted ?? _config.App.Connection.LastCharacter, ClientLock.IsTaken);
        }
        finally
        {
            _refreshing = false;
        }

        var others = processes.Where(p => !ClientList.IsOfGame(p.ExePath, game)).ToList();
        if (processes.Count == 0)
            _connectionLog.Warning("Клиенты игры не найдены — запустите игру и нажмите «обновить»");
        else if (others.Count > 0)
            _connectionLog.Info("Не из exe «Игры», в списке не показаны: "
                                + string.Join(", ", others.Select(p => $"PID {p.Pid} — {p.ExePath ?? "путь не прочитать"}")));
        if (clients.Count == 0 && others.Count > 0)
            ShowHint(null, "Запущенные клиенты — не из exe «Игры». Чтобы подключиться к ним, укажите их exe кнопкой «Выбрать…».");

        RenameAll();
        CommandManager.InvalidateRequerySuggested();
    }

    private void RenameAll()
    {
        if (!RenameWindows)
            return;

        foreach (var client in Clients.Where(c => c.Nick is not null))
        {
            if (NativeWindows.GetTitle(client.Window) != client.WindowTitle && NativeWindows.SetTitle(client.Window, client.WindowTitle))
                _connectionLog.Info($"Окно PID {client.Pid} → «{client.WindowTitle}»");
        }
    }

    /// <summary>«Подключить»: проверка (<see cref="ConnectCheck"/>) → подключение. Не прошла — строка-подсказка и кнопка шага.</summary>
    private void Connect(bool anyway)
    {
        if (SelectedClient is not { } client)
            return;

        ClearHint();
        var alive = SystemClientSource.Running().Any(c => c.Pid == client.Pid);
        var recipe = Patch.Recipe;
        // «Игра» ещё не задана (клиенты сервера из разных exe) — ею становится exe клиента, к которому подключаемся
        if (alive && Patch.GamePath is null && client.ExePath is { } path)
            Patch.Adopt(path);

        // Файл «Игры» — прямо сейчас, а не по прошлой проверке: его могли пропатчить или обновить после ⟳
        var state = alive && recipe is not null ? Patch.CheckNow() : ClientPatchState.Missing;
        var protector = CheckProtector(alive, client);
        var decision = ConnectCheck.Decide(recipe is not null, alive, state, anyway, protector);
        if (decision.Verdict != ConnectVerdict.Ready)
        {
            _connectionLog.Warning(decision.Text);
            ConnectionExpanded = true;
            ShowHint(decision.Verdict, decision.Text);
            return;
        }

        if (anyway)
            _connectionLog.Warning("Подключение к клиенту без проверки патча — по просьбе пользователя");

        Open(client);
    }

    /// <summary>
    /// Сторож рядом с клиентом: путь берётся от exe «Игры», а не от процесса — файл тот же, даже если клиент запущен
    /// из другого места. Эталона в профиле нет или клиента нет — проверять нечего (null). Подробности (path, размер,
    /// дата, sha256) — в лог: в окне игроку они ни к чему, а при разборе обновления нужны.
    /// </summary>
    private ProtectorState? CheckProtector(bool alive, GameClient client)
    {
        if (!alive)
            return null;

        var gamePath = Patch.GamePath ?? client.ExePath;
        if (gamePath is null)
            return null;

        var spec = _profile.Data.Protector;
        if (spec is not { IsConfigured: true })
            return null;

        var (state, file) = ProtectorCheck.Check(gamePath, spec);
        switch (state)
        {
            case ProtectorState.Changed when file is not null:
                _connectionLog.Warning($"Защита клиента обновилась: {file.Path}\n"
                                       + $"  {file.Length} байт, изменён {file.Modified:yyyy-MM-dd HH:mm}, "
                                       + $"sha256 {file.Sha256} (эталон {spec.Sha256})");
                break;
            case ProtectorState.Missing:
                _connectionLog.Warning($"Файл защиты клиента не найден рядом с «{gamePath}»");
                break;
            case ProtectorState.Unreadable:
                _connectionLog.Warning("Файл защиты клиента не читается (нет прав?)");
                break;
        }

        return state;
    }

    private void Open(GameClient client)
    {
        try
        {
            var connection = _connection = ClientConnection.Open(client.Pid, _profile.Data, _logger);
            _spots.Server = _profile.Id;
            // Блокноту ресурсов, логу урона и «кто убил» — каждый снимок, прямо в потоке снимков; окну — только последний
            connection.WorldUpdated += _spots.Observe;
            connection.WorldUpdated += new DamageLog(_logger.For(LogSources.Damage)).Observe;
            // Запись мира вокруг смерти — первой: «кто убил» отмечает событие снимком, который она уже видела
            connection.WorldUpdated += _incidents.Observe;
            var killer = _killer = new KillerLog(_logger.For(LogSources.Brain), _profile.Data.Chat.KilledBy, _profile.Data.Chat.PetDied);
            killer.Noted += _incidents.Mark;
            connection.WorldUpdated += killer.Observe;
            connection.WorldUpdated += PartyErrorLog.ForClient(_logger.For(LogSources.Brain), client.ExePath, _profile.Data).Observe;
            _notifier = new ChatNotifier(_profile.Data.Chat.Channels, () => _config.App.ChatNotify, Notify) { Active = IsRunning };
            connection.WorldUpdated += _notifier.Observe;
            // «Следовать»: помощники других вкладок смотрят снимки главного
            connection.WorldUpdated += LeaderBoard.Shared.Publish;
            // Окну — только от текущего подключения: прошлое ещё может гаснуть в фоне (см. Disconnect)
            connection.WorldUpdated += world =>
            {
                if (_connection == connection)
                    ShowLatest(world);
            };
            connection.WorldFailed += message => UiThread.Run(() =>
            {
                if (_connection == connection)
                    ShowFailure(message);
            });
            connection.BotStatusChanged += status => UiThread.Run(() => BotState = Capitalize(status));
            connection.MapStatusChanged += status => UiThread.Run(() =>
            {
                if (_connection == connection)
                    MapState = status is null ? null : Capitalize(status);
            });
            // Из хода бота — остановку не здесь, а в потоке окна (бот ждёт как раз этот ход)
            connection.BotStopRequested += reason => UiThread.Run(() => Stop(reason));
            connection.LinkLost += reason => UiThread.Run(() => Reconnect(connection, reason));
            connection.RestartRequested += reason => UiThread.Run(() => Reconnect(connection, $"{reason} — перезапускаю клиент"));

            IsConnected = true;
            ConnectionText = client.Nick ?? $"PID {client.Pid}";
            Nick = client.Nick;
            ConnectionExpanded = false;
            _connectionLog.Info($"Подключено: {client.Display}, сервер {_profile.Name}");
            connection.Start();
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            Disconnect();
            // В окне — без подробностей: в тексте ошибки бывают адреса памяти
            ShowHint(null, "Не удалось подключиться — подробности в логе.");
            _connectionLog.Error($"Не удалось подключиться к PID {client.Pid}: {e.Message}");
        }
    }

    /// <summary>
    /// Отключиться. Подключение сначала останавливает бота и ждёт его ход (до 7 с): бот работал или ещё останавливается — ждём
    /// в фоне, чтобы не замерло окно со всеми вкладками; вкладка сразу «не подключена», события гаснущего подключения она
    /// пропускает. Бот стоит — подключение закрывается сразу. Задача — когда подключение закрыто.
    /// </summary>
    private Task Disconnect()
    {
        var wasRunning = IsRunning;
        IsRunning = false;
        var closing = Close(_connection);
        _connection = null;
        _notifier = null;
        _incidents.Flush();
        Interlocked.Exchange(ref _latest, null);
        if (wasRunning)
            _log.Info("Стоп");
        IsStopping = false;
        BotState = "Ожидание";
        MapState = null;
        IsConnected = false;
        ConnectionText = "";
        Nick = null;
        ConnectionExpanded = true;
        ClearWorld();
        _idleKeeper?.Reset();
        _idleKeeper = null;
        // Клиент отключён — сторожа у вкладки нет (перезаход работающего бота держит _holdStarted)
        ReportGroup(started: _holdStarted);
        return closing;
    }

    private Task Close(ClientConnection? connection)
    {
        if (connection is null)
            return Task.CompletedTask;
        if (connection.Bot is null && !connection.IsStopping)
        {
            connection.Dispose();
            return Task.CompletedTask;
        }

        return Task.Run(() =>
        {
            try
            {
                connection.Dispose();
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                _connectionLog.Error($"Отключение: {e.Message}");
            }
        });
    }

    // «Персонажи» из папки бота (до общего файла) — в общий
    private void ImportOldCharacters(string file)
    {
        if (!File.Exists(file))
            return;

        try
        {
            var changed = _book.ImportOld(file, out var problem);
            if (problem is not null)
                _log.Warning($"{problem} Он остался в {file}, в общий список не перенесён");
            else
                _log.Info($"«Персонажи» из папки бота перенесены в общий список {_book.Path}: новых и обновлённых {changed}");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Другая копия, запущенная одновременно, уже перенесла
            _log.Warning($"«Персонажи» из {file} не перенесены: {e.Message}");
        }
    }

    // Файл — не в потоке снимков: текст случая собирается из сотен снимков
    private void SaveIncident(Incident incident) => Task.Run(() =>
    {
        var log = _logger.For(LogSources.Brain);
        try
        {
            var path = new IncidentFiles(Path.Combine(_logsDirectory, IncidentFiles.FolderName)).Write(incident);
            log.Info($"Что было вокруг: {path}");
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            log.Error($"Не удалось записать, что было вокруг: {e.Message}");
        }
    });

    // Снимок, который окно ещё не показало. Окно не успевает (4 снимка в секунду) — промежуточные пропускаем: очередь
    // в поток окна не копится, показывается свежее
    private WorldState? _latest;

    private void ShowLatest(WorldState state)
    {
        if (Interlocked.Exchange(ref _latest, state) is null)
            UiThread.Run(() =>
            {
                if (Interlocked.Exchange(ref _latest, null) is { } world)
                    Show(world);
            });
    }

    private void Show(WorldState w)
    {
        if (_connection is null)
            return;

        _lastWorld = w;
        _lastWorldAt = DateTime.UtcNow;
        if (_liveSceneShown != LiveSceneOn)
        {
            _liveSceneShown = LiveSceneOn;
            OnPropertyChanged(nameof(LiveSceneOn));
        }
        // «Задания»: варианты списка «не брать» — из «Доступных», их читаем, пока выбран этот режим. Ушли из режима — не читаем,
        // кроме запущенного бота: он сам просит задания каждый тик, пока работает
        // «Следовать»: журнал нужен и помощнику, и главному, у которого его просит помощник другой вкладки; так же просит страница заданий,
        // пока смотрит на этого персонажа (или его группу)
        // Приглашения в пати — только персонажу из группы (и если сервер умеет собирать пати); режим не важен
        _connection.Requests.PartyInvites = GroupBoard.Shared.GroupOf(w.Host.Name).Length > 0
                                            && _profile.Capabilities.Has(Capability.Party);
        if (Settings.Mode is BotMode.LevelUp or BotMode.Follow || LeaderBoard.Shared.QuestsWanted(w.Host.Name, w.Time))
            _connection.Requests.Quests = true;
        else if (_connection.Bot is null)
            _connection.Requests.Quests = false;
        TownScrollsLeft = w.TownScrolls.Sum(i => i.Count);
        WayRunesLeft = w.WayRunes.Sum(i => i.Count);
        Pets.Observe(w);
        Potions.Observe(w, _connection.Bot?.Brain.Part<IPotionFallback>());
        Develop.Observe(w);
        Repair.Observe(w);
        Farm.Observe(w);
        var h = w.Host;
        if (h.Name.Length > 0)
        {
            SwitchCharacter(h.Name);
            Nick = h.Name;
            NoteSeen(h);
        }
        ConnectionText = h.Name;
        Status.Show(w);
        Farm.ShowFor(w);
        Combos.Observe();
        PetSkills.Observe();
        Heal.Observe();
        Buffs.Observe();
        Route.ShowDistances(w);
        Clicker.ShowCurrent();
        ShowLeaderChoices(w);
        ReportGroup();
        KeepParty(w);
    }

    // Пати группы держится и при стоящем боте (запущенный бот держит её сам, из своего мозга): вкладка зовёт сторожа с каждым снимком
    private PartyIdleKeeper? _idleKeeper;
    private ClientConnection? _idleFor;

    private void KeepParty(WorldState w)
    {
        if (_connection is not { } connection)
            return;
        if (connection.Bot is not null || IsRunning || IsStopping)
        {
            _idleKeeper = null;
            return;
        }

        if (_idleKeeper is null || _idleFor != connection)
        {
            _idleKeeper?.Reset();
            _idleKeeper = new PartyIdleKeeper(LeaderBoard.Shared, GroupBoard.Shared, _log, _profile.Capabilities, connection.Act, Alarm);
            _idleFor = connection;
        }

        _idleKeeper.Tick(w);
    }

    /// <summary>«Следовать»: кого можно выбрать главным — персонажи других вкладок этого окна (по свежим снимкам).</summary>
    public IReadOnlyList<string> LeaderChoices { get; private set; } = [];

    public sealed record FollowPathChoice(FollowPath Path, string Title);

    public IReadOnlyList<FollowPathChoice> FollowPaths { get; } =
        [new(FollowPath.Direct, "По прямой"), new(FollowPath.Obstacles, "Обход — бот"), new(FollowPath.Client, "Автопуть клиента")];

    private void ShowLeaderChoices(WorldState w)
    {
        if (Settings.Mode != BotMode.Follow)
            return;
        var choices = LeaderBoard.Shared.Nicks(w.Time).Where(n => !string.Equals(n, w.Host.Name, StringComparison.OrdinalIgnoreCase)).ToList();
        if (choices.SequenceEqual(LeaderChoices))
            return;
        LeaderChoices = choices;
        OnPropertyChanged(nameof(LeaderChoices));
    }

    private void ShowFailure(string message)
    {
        if (_connection is { HasExited: true } connection)
        {
            // Бот работал — переподключиться (сторож увидел бы то же самое через пару секунд)
            if (IsRunning)
            {
                Reconnect(connection, "клиент игры закрылся");
                return;
            }

            _connectionLog.Warning("Клиент игры закрыт");
            Disconnect();
            RefreshClients();
            ShowHint(null, "Клиент игры закрыт — бот отключился.");
            return;
        }

        ConnectionText = "Персонаж не в мире";
        ClearWorld();
        Status.SnapshotInfo = message;
    }

    /// <summary>
    /// Отладка (Ctrl+Shift+D, не для игрока): открыть в браузере живую 3D-картинку «как видит бот» — землю, камни, мобов,
    /// куда идёт и путь водителя туда.
    /// </summary>
    /// <summary>Кнопка «3D» вверху окна: выключена — включить и открыть (как Ctrl+Shift+D), включена — выключить сервер.</summary>
    public ICommand LiveSceneCommand => _liveSceneCommand ??= new RelayCommand(() =>
    {
        if (_connection?.LiveSceneRunning == true)
        {
            _connection.StopLiveScene();
            _log.Info("Картинка «как видит бот» выключена");
        }
        else
        {
            OpenLiveScene();
        }
        OnPropertyChanged(nameof(LiveSceneOn));
    }, () => IsConnected);

    private ICommand? _liveSceneCommand;
    private bool _liveSceneShown;

    /// <summary>Картинка «как видит бот» включена у этой вкладки.</summary>
    public bool LiveSceneOn => _connection?.LiveSceneRunning == true;

    public void OpenLiveScene()
    {
        if (_connection is null)
        {
            _log.Info("Картинка «как видит бот»: сначала подключитесь к клиенту");
            return;
        }

        if (_connection.LiveSceneUrl(out var problem) is not { } url)
        {
            _log.Warning($"Картинка «как видит бот» не открылась: {problem}");
            return;
        }

        _log.Info($"Картинка «как видит бот»: {url}");
        OnPropertyChanged(nameof(LiveSceneOn));
        try
        {
            System.Diagnostics.Process.Start(url);
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            _log.Warning($"Браузер не открылся ({e.Message}) — откройте адрес сами: {url}");
        }
    }

    // ── Страница заданий в браузере (одна на окно — MainViewModel) ──────────

    /// <summary>
    /// Связь бота заданий с окном на этот запуск: бот просит положить задание в «не брать» (NPC не принимает сдачу).
    /// </summary>
    internal Notes.Core.Brain.QuestOrders QuestOrders { get; } = new();

    // Свойства надетых вещей текстом — для «своих» характеристик в «Развитии». Каталог игры грузится не в потоке окна (первый раз
    // читает файлы клиента); пока не готов — null, окно пишет «свойства ещё не прочитаны»
    private ClientConnection? _gearFor;
    private GearCatalog? _gear;
    // Всё оружие, броня и украшения справочника — для очков «под вещи» (первый раз — обход справочника, не в потоке окна)
    private IReadOnlyList<GearInfo>? _allGear;
    // Не прочиталось — снова не раньше этого времени (файлы клиента могли быть заняты)
    private DateTime _gearRetryAt;
    private static readonly TimeSpan GearRetry = TimeSpan.FromSeconds(30);

    private Func<InventoryItem, IEnumerable<string>>? GearAddons()
    {
        if (_connection is not { } connection)
            return null;
        if (_gearFor != connection && DateTime.UtcNow >= _gearRetryAt)
        {
            (_gearFor, _gear, _allGear) = (connection, null, null);
            Task.Run(() =>
            {
                try
                {
                    var gear = connection.GearCatalog();
                    var all = gear.All?.Invoke();
                    UiThread.Run(() =>
                    {
                        if (_gearFor != connection)
                            return;
                        (_gear, _allGear) = (gear, all);
                        Develop.Refresh();
                    });
                }
                catch (Exception e)
                {
                    _connectionLog.Warning($"Свойства вещей для «Развития» не прочитать: {e.Message} — снова через {GearRetry.TotalSeconds:0} с");
                    UiThread.Run(() =>
                    {
                        if (_gearFor == connection)
                            (_gearFor, _gearRetryAt) = (null, DateTime.UtcNow + GearRetry);
                    });
                }
            });
        }
        return _gear?.Addons;
    }

    // Мир не читается (другой сервер, загрузка, отключились) — старое состояние не показываем, как будто оно верное
    private void ClearWorld()
    {
        _lastWorld = null;
        Develop.Refresh();
        Buffs.Observe();
        _spots.Forget();
        Status.Clear();
    }

    private void SaveSettings() => _config.SaveApp();

    private void SaveCharacter() => _config.SaveCurrent();

    /// <summary>Подключились к другому персонажу — берём его настройки (новый персонаж — копия общих) и отдаём боту.</summary>
    private void SwitchCharacter(string nick)
    {
        if (nick == _config.Character && _profile.Id == _config.Server)
            return;

        // Правки прошлого персонажа — в его файл, пока он ещё текущий
        FlushSettings();
        Settings.Edited -= SettingsEdited;
        _config.SwitchTo(_profile.Id, nick);
        _fileLog.SetCharacter(_profile.Id, nick);
        Settings.Edited += SettingsEdited;
        OpenStats(nick);

        _connection?.Bot?.UpdateSettings(Settings);
        ShowSettings();
        ReportGroup();
        OnPropertyChanged(nameof(SettingsOwner));
    }

    /// <summary>
    /// Настройки поменяли извне (канал управления): показать их заново и, как после правки в окне, через 0,5 с сохранить и отдать
    /// работающему боту.
    /// </summary>
    internal void SettingsChangedOutside()
    {
        ShowSettings();
        SettingsEdited();
    }

    // Все вкладки настроек — заново из Settings (другой персонаж или правка не из окна)
    private void ShowSettings()
    {
        OnPropertyChanged(nameof(Settings));
        Pets.Rebind();
        Potions.Rebind();
        Develop.Rebind();
        SkillLimits.Observe();
        Repair.Rebind();
        Farm.Load();
        Route.Load();
        Combos.Load();
        PetSkills.Load();
        Clicker.Load();
        Heal.Load();
        Buffs.Load();
        ModeChanged();
    }

    // Статистика персонажа: старые месяцы дочитываются в фоне, бот может писать сразу
    private void OpenStats(string nick)
    {
        var book = new StatsBook(StatsBook.DirectoryFor(_appDirectory, _profile.Id, nick), DateTime.Now, _log);
        Stats.SetBook(book, moneyKnown: _profile.Data.Host.Money != 0);
        Task.Run(book.Load);
    }

    private WorldState? _lastWorld;

    /// <summary>Мир персонажа читается (вошёл в игру).</summary>
    internal bool InWorld => _lastWorld is not null;

    public sealed record ModeChoice(BotMode Mode, string Title);

    /// <summary>
    /// Режимы в окне. «Выполнение квестов» (<see cref="BotMode.LevelUp"/>) — квестовый режим: берёт и сдаёт задания по плану
    /// (<see cref="Notes.Core.Brain.QuestBehavior"/>). Сохранённый у персонажа режим не подменяется.
    /// </summary>
    public IReadOnlyList<ModeChoice> Modes { get; } =
        [.. new[] { BotMode.LevelUp, BotMode.FarmMobs, BotMode.GatherResources, BotMode.Follow, BotMode.Clicker }
            .Select(m => new ModeChoice(m, BotModes.Title(m)))];

    /// <summary>Режим бота у этого персонажа. Смена во время работы останавливает бота.</summary>
    public BotMode Mode
    {
        get => Settings.Mode;
        set
        {
            if (Settings.Mode == value)
                return;

            if (IsRunning)
            {
                Stop();
                _log.Info("Режим сменён — бот остановлен, нажмите «Старт»");
            }

            Settings.Mode = value;
            SettingsEdited();
            ModeChanged();
        }
    }

    public bool ShowResourcesTab => Settings.Mode == BotMode.GatherResources;
    public bool ShowMobsTab => Settings.Mode == BotMode.FarmMobs;
    public bool ShowClickerTab => Settings.Mode == BotMode.Clicker;
    public bool ShowQuestsTab => Settings.Mode == BotMode.LevelUp;
    public bool ShowFollowTab => Settings.Mode == BotMode.Follow;
    // Кликер — только свои шаги: бой, лут, банки и пет из «Общего» он не использует
    public bool ShowCommonTab => Settings.Mode != BotMode.Clicker;

    private void ModeChanged()
    {
        OnPropertyChanged(nameof(Mode));
        OnPropertyChanged(nameof(ShowResourcesTab));
        OnPropertyChanged(nameof(ShowClickerTab));
        OnPropertyChanged(nameof(ShowMobsTab));
        OnPropertyChanged(nameof(ShowQuestsTab));
        OnPropertyChanged(nameof(ShowFollowTab));
        OnPropertyChanged(nameof(ShowCommonTab));
        // Вкладка исчезла — на «Бот»
        if ((Tab == TabResources && !ShowResourcesTab) || (Tab == TabClicker && !ShowClickerTab) || (Tab == TabMobs && !ShowMobsTab)
            || (Tab == TabFollow && !ShowFollowTab) || (Tab == TabCommon && !ShowCommonTab))
            Tab = 0;
    }

    public const int TabMobs = 1;
    public const int TabResources = 3;
    public const int TabClicker = 4;
    public const int TabCommon = 5;
    public const int TabFollow = 8;
    public const int TabGroup = 9;

    /// <summary>Чьи настройки сейчас на вкладках «Мобы» и «Общее».</summary>
    public string SettingsOwner => _config.Character is null ? "Общие настройки (персонаж не выбран)" : $"Настройки персонажа {_config.Character}";
}
