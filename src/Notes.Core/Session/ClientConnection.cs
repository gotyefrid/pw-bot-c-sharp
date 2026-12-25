using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Notes.Core.Actions;
using Notes.Core.Brain;
using Notes.Core.Calls;
using Notes.Core.Clients;
using Notes.Core.GameFiles;
using Notes.Core.Logging;
using Notes.Core.Memory;
using Notes.Core.Profiles;
using Notes.Core.Settings;
using Notes.Core.Stats;
using Notes.Core.Travel;
using Notes.Core.World;

namespace Notes.Core.Session;

/// <summary>Чем кончился «Старт».</summary>
public enum StartStatus
{
    Started,

    /// <summary>Основной способ вызовов (через окно игры) не подключился — можно попробовать запасной (<see cref="CallTransport.Thread"/>).</summary>
    WindowFailed,

    /// <summary>Не вышло совсем.</summary>
    Failed,

    /// <summary>Рано: персонаж ещё не прочитан — «Старт» через пару секунд пройдёт (с клиентом всё в порядке).</summary>
    NotReady,
}

/// <param name="Problem">Причина для пользователя (пусто, если запущен).</param>
public sealed record StartResult(StartStatus Status, string Problem = "");

/// <summary>
/// Подключение к одному клиенту игры: дескриптор чтения, метка клиента, снимки мира, названия и иконки скиллов — и текущий
/// бот. Бот принадлежит подключению: запускает и останавливает его только оно (<see cref="StartBot"/>,
/// <see cref="StopBotAsync"/>), окно лишь просит. Закрывается по порядку: бот (дождавшись его хода) → обработчик окна игры →
/// снимки → дескриптор → метка.
/// </summary>
public sealed partial class ClientConnection : IDisposable
{
    private static readonly TimeSpan SnapshotPeriod = TimeSpan.FromMilliseconds(250);

    /// <summary>Сколько отключение ждёт остановки бота (его ход с вызовом в игру — до 5 с).</summary>
    public static readonly TimeSpan StopWait = TimeSpan.FromSeconds(7);

    private readonly object _lock = new();
    private readonly ProfileData _profile;
    private readonly Logger _logger;
    private readonly ILogger _log;
    private readonly GameProcess _game;
    private readonly GameRoots _roots;
    private readonly ClientLock? _clientLock;
    private readonly WorldMonitor _monitor;
    // Мир не читается при запущенном боте: загрузка карты — не беда, дольше — пишем. Сбой хода — пишем сразу
    private readonly TroubleTimer _worldTrouble = new(TimeSpan.FromSeconds(15));
    private readonly TroubleTimer _handlerTrouble = new(TimeSpan.Zero);
    private volatile SkillNames _skillNames = SkillNames.Empty;
    private volatile SkillIcons _skillIcons;
    private readonly SkillIcons? _ownSkills;
    // Справочник бафов нужен только окну (выбор бафа в условии) — читается при первом вопросе
    private readonly Lazy<BuffCatalog> _buffs;
    // Строки окон игры (шаблон «Вы говорите с …») — читаются при первом шёпоте
    private volatile UiStrings? _uiStrings;
    private RunningBot? _bot;
    private volatile ActionRunner? _runner;
    private LinkWatch? _watch;
    private LoginScreen? _screen;
    private Task _stopping = Task.CompletedTask;
    private readonly WorldRequests _requests;

    /// <summary>Что читать в снимок сверх обычного (окно просит задания в режиме «Выполнение квестов»).</summary>
    public WorldRequests Requests => _requests;
    private bool _disposed;

    private ClientConnection(GameProcess game, ClientLock? clientLock, ProfileData profile, Logger logger, GameRoots? roots = null, SkillIcons? skills = null)
    {
        _ownSkills = skills;
        _skillIcons = skills ?? SkillIcons.Empty;
        _game = game;
        _clientLock = clientLock;
        _profile = profile;
        _logger = logger;
        _log = logger.For(LogSources.Connection);
        if (clientLock is null)
            _log.Warning($"PID {game.Pid} уже подключён в другом окне — не запускайте двух ботов на один клиент");

        // База ищется в коде клиента — сразу, один раз на подключение
        _roots = roots ?? GameRoots.Find(game, game.MainModuleBase, profile);
        try
        {
            _log.Info($"База: [модуль + 0x{_roots.Pointer - game.MainModuleBase:X}]");
        }
        catch (MemoryAccessException e)
        {
            _log.Warning(e.Message);
        }
        var reader = new WorldReader(game, _roots, profile, id => _skillNames.Get(id), id => _skillIcons.KindOf(id));
        // Читатель — факты из памяти, трекер — то, что требует истории (застрявшая цель, кто напал)
        var tracker = new NpcTracker();
        _requests = reader.Requests;
        _monitor = new WorldMonitor(() => tracker.Track(reader.Read()), SnapshotPeriod);
        _monitor.Updated += world =>
        {
            _lastWorld = world;
            _worldTrouble.Over();
            WorldUpdated?.Invoke(world);
        };
        _monitor.Failed += message =>
        {
            // Без бота молчим: на экране входа персонажа и не должно быть
            if (Bot is null)
                _worldTrouble.Over();
            else if (_worldTrouble.Due(DateTime.UtcNow, "мир"))
                _log.Warning($"Бот запущен, но мир не читается уже {_worldTrouble.Lasts.TotalSeconds:0} с — жду: {message}");
            WorldFailed?.Invoke(message);
        };
        _monitor.HandlerFailed += e =>
        {
            var at = $"{e.TargetSite?.DeclaringType?.Name}.{e.TargetSite?.Name}";
            if (_handlerTrouble.Due(DateTime.UtcNow, at))
                _log.Error($"Сбой на снимке (мир читается): {e.Message} ({e.GetType().Name}, {at})");
        };
        _buffs = new Lazy<BuffCatalog>(LoadBuffs);
    }

    /// <summary>Открыть клиент для чтения. Снимки пойдут после <see cref="Start"/> — сначала подписаться на события.</summary>
    public static ClientConnection Open(int pid, ProfileData profile, Logger logger) => Open(pid, profile, logger, null, null);

    /// <summary>Для тестов: игра разложена в памяти самих тестов — где база и описания скиллов, говорят они, а не код клиента.</summary>
    internal static ClientConnection Open(int pid, ProfileData profile, Logger logger, GameRoots? roots, SkillIcons? skills)
    {
        var game = GameProcess.Open(pid);
        try
        {
            return new ClientConnection(game, ClientLock.TryTake(pid), profile, logger, roots, skills);
        }
        catch
        {
            game.Dispose();
            throw;
        }
    }

    public int Pid => _game.Pid;

    public bool HasExited => _game.HasExited;

    /// <summary>Снимок мира — из потока снимков.</summary>
    public event Action<WorldState>? WorldUpdated;

    /// <summary>Мир не прочитался — из потока снимков.</summary>
    public event Action<string>? WorldFailed;

    /// <summary>Что делает бот — из потока снимков.</summary>
    public event Action<string>? BotStatusChanged;

    /// <summary>Бот сам просит остановку (погиб, связь с окном игры потеряна) — из потока снимков, посреди хода: остановить не здесь.</summary>
    public event Action<string>? BotStopRequested;

    /// <summary>
    /// У игры кончается память — бот просит закрыть клиент и войти заново (<see cref="RunningBot.RestartRequested"/>). Из потока
    /// снимков, посреди хода: перезапускать не здесь.
    /// </summary>
    public event Action<string>? RestartRequested;

    /// <summary>
    /// Пока бот работает, персонаж выпал из игры (<see cref="LinkWatch"/>): разрыв связи, экран входа, клиент закрылся — из
    /// потока сторожа, один раз за запуск бота. Бот при этом не останавливается — решает окно.
    /// </summary>
    public event Action<string>? LinkLost;

    /// <summary>Последнее действие, которое бот послал игре; null — ещё ничего.</summary>
    public SentAction? LastSent => _runner?.LastSent;

    /// <summary>Иконки скиллов клиента; пока не загрузились (или их нет) — пусто.</summary>
    public SkillIcons SkillIcons => _skillIcons;

    private sealed record ClassSkillList(SkillIcons Icons, SkillNames Names, int Class, IReadOnlyList<Brain.Develop.TeachSkill> Skills);
    private volatile ClassSkillList? _classSkills;

    /// <summary>
    /// Все скиллы класса <paramref name="cls"/> — описания скиллов с этим классом (<see cref="SkillLearnOffsets.Class"/>), по номеру.
    /// Описания ещё не загружены или класс скилла на сервере не найден — пусто. Только чтение памяти.
    /// </summary>
    public IReadOnlyList<Brain.Develop.TeachSkill> SkillsOfClass(int cls)
    {
        var (icons, names) = (_skillIcons, _skillNames);
        if (_classSkills is { } cached && cached.Icons == icons && cached.Names == names && cached.Class == cls)
            return cached.Skills;
        var reader = new SkillNeedReader(_game, _profile.Skill.Learn);
        var skills = icons.Ids.Where(id => reader.ClassOf(icons.StubOf(id)) == cls).OrderBy(id => id)
            .Select(id => new Brain.Develop.TeachSkill(id, names.Get(id) ?? $"скилл {id}")).ToList();
        _classSkills = new ClassSkillList(icons, names, cls, skills);
        return skills;
    }

    /// <summary>Бафы и дебафы клиента (названия, иконки): читаются при первом вопросе; не прочитались — пусто.</summary>
    public BuffCatalog Buffs => _buffs.Value;

    private BuffCatalog LoadBuffs()
    {
        var buffs = BuffCatalog.Load(_game, _profile, out var problem);
        if (problem is not null)
            _log.Warning($"Бафы: {problem} (названий {buffs.All.Count}, иконок {buffs.IconCount})");
        else
            _log.Debug($"Бафы: названий {buffs.All.Count}, иконок {buffs.IconCount}");
        return buffs;
    }

    /// <summary>Текущий бот; null — не запущен.</summary>
    public RunningBot? Bot
    {
        get
        {
            lock (_lock)
                return _bot;
        }
    }

    /// <summary>Бот ещё останавливается (ждёт свой ход) — новый «Старт» пока нельзя.</summary>
    public bool IsStopping
    {
        get
        {
            lock (_lock)
                return !_stopping.IsCompleted;
        }
    }

    /// <summary>Начать читать мир и грузить названия и иконки скиллов.</summary>
    public void Start()
    {
        _monitor.Start();
        LoadSkillsInBackground();
    }

    /// <summary>Подготовленные квесты сервера клиента.</summary>
    public IReadOnlyList<Brain.Quests.PreparedQuest> Prepared => Brain.Quests.PreparedQuests.Embedded.For(_profile.Id);

    /// <summary>Изготовление у NPC на этом сервере проверено (номер услуги есть в профиле).</summary>
    public bool CanMake => _profile.Packets.MakeItemService != 0;

    /// <summary>
    /// Запустить бота. Основной способ вызовов не подключился — <see cref="StartStatus.WindowFailed"/>: спросить пользователя и,
    /// если согласен, позвать ещё раз с <see cref="CallTransport.Thread"/>. Сам на запасной не переходит.
    /// </summary>
    /// <param name="routeStart">Обход: с какой точки начинать (с 0).</param>
    /// <param name="stats">Статистика персонажа: куда бот пишет убийства, добычу, смерти; нет — не ведём.</param>
    /// <param name="gone">Блокнот ресурсов: что пропало у нас на глазах (обход ждёт появления у точки); нет — не ждём.</param>
    /// <param name="drainMark">Отметка «слив опыта идёт» персонажа (переживает перезапуск); нет — слив только по порогу.</param>
    /// <param name="alert">Куда писать «бот стоит, нужна помощь» (Telegram); нет — только в лог.</param>
    /// <param name="orders">Связь бота заданий с окном («не брать» по просьбе бота); нет — без неё.</param>
    /// <param name="queue">Очередь заданий персонажа (<see cref="Brain.QuestQueue"/>); нет — без очереди.</param>
    /// <param name="ownQueue">Очередь по нику: в клиент вошёл другой персонаж (<see cref="Brain.QuestGuide.OwnQueue"/>).</param>
    public StartResult StartBot(BotMode mode, BotSettings settings, int routeStart, CallTransport transport, IStatsSink? stats = null,
        Resources.IGoneResources? gone = null, Brain.IExpDrainMark? drainMark = null, Action<string>? alert = null,
        Func<DateTime, bool>? killedByPlayer = null, Brain.QuestOrders? orders = null, Brain.QuestQueue? queue = null,
        Func<string, Brain.QuestQueue>? ownQueue = null)
    {
        lock (_lock)
        {
            if (_bot is not null || !_stopping.IsCompleted)
                return new StartResult(StartStatus.Failed, "бот уже работает или ещё останавливается");
        }

        // Без очереди персонажа (ник ещё не прочитан) режим квестов пошёл бы по всем заданиям
        if (mode == BotMode.LevelUp && queue is null)
            return new StartResult(StartStatus.NotReady, "персонаж ещё не прочитан — нажмите «Старт» через пару секунд");

        var calls = GameCalls.Open(_game, _roots, _profile, transport, out var problem);
        if (calls is null)
            return new StartResult(transport == CallTransport.Window ? StartStatus.WindowFailed : StartStatus.Failed, problem);

        MapDriver? driver = null;
        try
        {
            foreach (var (name, why) in calls.Caller.Problems)
                _log.Warning($"Функция {name} недоступна: {why}");

            var map = _lastWorld?.Map;
            if (map is not null)
                _logger.For(LogSources.Brain).Info($"Карта: {map}");
            // Карта перса сейчас: не прочиталась (загрузка) — последняя известная
            var folder = map?.Folder ?? MapInfo.MainWorld;
            string MapNow() => folder = _lastWorld?.Map?.Folder ?? folder;
            var travel = Travel(folder);
            Func<uint, GearInfo?> gear = tid => Catalog().Shops.Wearable(tid);
            var skillNeeds = new SkillNeedReader(_game, _profile.Skill.Learn);
            var quests = (mode switch
            {
                BotMode.LevelUp => LoadQuestGuide() with
                {
                    Card = QuestCard, Mines = Mines, Gear = gear, RewardGear = _profile.RewardGear, Orders = orders ?? new Brain.QuestOrders(),
                    Chains = ChainsKnown ? Chains : null, ItemName = ItemName,
                    Makers = Makers, CanMake = CanMake,
                },
                // «Следовать»: только выбор награды по классу
                BotMode.Follow => new QuestGuide(GuidePoints.Empty) { Gear = gear, RewardGear = _profile.RewardGear },
                _ => new QuestGuide(GuidePoints.Empty),
            }) with
            {
                // Очередь и каталог — всем режимам: что нужно заданиям, не продают и не убирают в банк (QuestGuide.Kept)
                Queue = queue, OwnQueue = ownQueue, GroupQueue = queue is null ? null : Brain.QuestQueues.Shared.OfGroup, Prepared = Prepared, Journal = QuestJournal,
            };
            // Запас агра — из настроек мозга (их меняют на ходу); мозга ещё нет — из настроек запуска
            IBotRunner? made = null;
            // Водитель и сетка — у каждой карты свои: переход в подземелье и обратно (MapWay) идёт дальше на новой
            var way = new MapWay(quests.Points.Maps);
            driver = new MapDriver(MapNow, at => OpenDriver(Travel(at), calls.Caller, () => (made as BotBrain)?.AggroMargin ?? settings.Walk.AggroMargin));
            var runner = new ActionRunner(new GameControl(calls.Caller, new WindowKeys(_game.Pid), _requests, driver), _logger.For(LogSources.Actions));
            _runner = runner;
            var brain = made = BotModes.Create(mode, runner, _profile.Skills, settings, _logger.For(LogSources.Brain), _profile.GatherTools, routeStart,
                quests: quests, stats: stats, gone: gone,
                drainMark: drainMark, alert: alert, land: travel.Land, killedByPlayer: killedByPlayer, masters: TeleportMasters,
                catalog: () => Catalog().Catalog, rewardGear: _profile.RewardGear, vendors: Vendors,
                skillNeed: (skill, level) => skillNeeds.Read(_skillIcons.StubOf(skill), level), skillsOfClass: SkillsOfClass,
                mapWay: way, landNow: () => Travel(MapNow()).Land, townPoint: TownPoint, jumps: _jumps, teachers: Teachers);
            var memoryLog = _logger.For(LogSources.Memory);
            var inspector = new ProcessInspector(_game);
            var guard = new GameMemoryGuard(inspector.QueryFreeMemory, memoryLog);
            if (inspector.QueryFreeMemory() is FreeMemory free)
                memoryLog.Info($"Свободно у игры {free.TotalMb} МБ, кусок подряд {free.Largest / 1024} КБ");

            var bot = new RunningBot(_monitor, brain, calls, guard.Check, () => calls.Broken, _log, driver, map, way.Expects, alert);
            bot.StatusChanged += status => BotStatusChanged?.Invoke(status);
            // Новая карта — места бота и заданий на ней в очередь сетки
            bot.MapChanged += now => PrepareMap(Travel(now.Folder), mode, settings, mode == BotMode.LevelUp ? quests : null);
            bot.StopRequested += reason => BotStopRequested?.Invoke(reason);
            bot.RestartRequested += reason => RestartRequested?.Invoke(reason);
            lock (_lock)
                _bot = bot;
            bot.Start();
            WatchLink();
            PrepareMap(travel, mode, settings, mode == BotMode.LevelUp ? quests : null);
            return new StartResult(StartStatus.Started);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            driver?.Dispose();
            calls.Dispose();
            return new StartResult(StartStatus.Failed, e.Message);
        }
    }

    // Новый путь — один на карту подключения: сетка своя, земля, тела и воздух — общие на процесс (TravelKit)
    private readonly Dictionary<string, TravelKit> _travels = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Новый путь этого клиента на карте перса (по последнему снимку; не знаем карту — основной мир), открывается при первом вопросе:
    /// файлы карты из папки игры, сетка, водители. Файлов карты нет — водитель только напрямик (строка в лог один раз).
    /// </summary>
    public TravelKit Travel() => Travel(_lastWorld?.MapFolder ?? MapInfo.MainWorld);

    private TravelKit Travel(string map)
    {
        lock (_lock)
        {
            if (!_travels.TryGetValue(map, out var kit))
                _travels[map] = kit = TravelKit.Open(
                    new NavBuildJob { Server = _profile.Id, GameDirectory = Path.GetDirectoryName(_game.MainModulePath)!, Map = map },
                    _profile.GameFiles.Pck, BuilderExe(), _logger.For(LogSources.Brain).Info);
            return kit;
        }
    }

    // Строитель квадратов — этот же Notes.exe с --navmesh; другой процесс (тесты, Probe) строителем не запускаем
    private static string? BuilderExe()
        => System.Reflection.Assembly.GetEntryAssembly()?.Location is { } exe
           && string.Equals(Path.GetFileName(exe), "Notes.exe", StringComparison.OrdinalIgnoreCase)
            ? exe
            : null;

    /// <summary>
    /// Водитель на вызовы <paramref name="caller"/> (бот, агент): перс — своим читателем раз в 0,1 с (полётник — из последнего снимка),
    /// препятствия — из последнего снимка (<see cref="DriveWorldOf"/>). Команды — игре напрямую (<see cref="CallerDriveControl"/>).
    /// </summary>
    /// <param name="margin">Запас к агру мобов, как в настройках (водитель добавляет свой), м.</param>
    private Driver OpenDriver(TravelKit travel, IGameActions caller, Func<float> margin)
    {
        var log = _logger.For(LogSources.Brain);
        var reader = NewReader();
        var map = travel.Files?.Map;
        // Двери карты — запретные места для пути (не зайти в подземелье случайно), кроме той, куда идём
        var maps = Guide.Maps;
        var around = new DriveWorldOf { Doors = maps.Id(map ?? MapInfo.MainWorld) is { } id ? maps.DoorsOn(id).ToList() : [] };
        Driver? driver = null;
        DriveHost? Host()
        {
            // Перс уже на другой карте — координаты чужие: водитель этой карты стоит (команд не шлёт)
            if (map is not null && _lastWorld?.Map?.Folder is { } now && !string.Equals(now, map, StringComparison.OrdinalIgnoreCase))
                return null;
            try
            {
                return reader.ReadDriveHost(_lastWorld?.HasFlyer);
            }
            catch (Exception e) when (e is WorldNotReadyException or MemoryAccessException)
            {
                return null;
            }
        }
        DriveWorld? World()
        {
            if (_lastWorld is not { } world)
                return null;
            return driver?.State is { Done: false } state
                ? around.Read(world, state.Goal, margin() + Driver.AggroExtra, state.Near)
                : around.Read(world, null, margin() + Driver.AggroExtra);
        }
        driver = travel.Open(new CallerDriveControl(caller, log.Warning), Host, World);
        driver.Log += log.Info;
        return driver;
    }

    /// <summary>
    /// Остановить бота в фоне: он дождётся своего хода (вызов в игру — до 5 с) и закроет вызовы. Повторный вызов, пока
    /// остановка идёт, отдаёт ту же задачу. Не звать из хода бота с ожиданием — бот ждёт этот же ход.
    /// </summary>
    public Task StopBotAsync()
    {
        lock (_lock)
        {
            if (_bot is not { } bot)
                return _stopping;

            _bot = null;
            _watch?.Dispose();
            _watch = null;
            _stopping = Task.Run(bot.Dispose);
            return _stopping;
        }
    }

    /// <summary>
    /// Шёпот от этого персонажа (<see cref="GameCaller.PrivateChat"/>) — свои вызовы на время отправки, как у Probe: работает и
    /// при остановленном боте, и рядом с работающим (вызовы идут через один обработчик окна игры по очереди). Ждёт вызов — до
    /// 5 с: звать не из потока окна. Отправку не проверить. Строку «Вы говорите с Ник: текст» игра у отправителя сама не пишет
    /// (это делает окно чата) — бот дописывает её в чат так же, как окно чата (<see cref="GameCaller.AddChatMessage"/>); не
    /// вышло — шёпот всё равно ушёл, в лог — предупреждение.
    /// </summary>
    public CallResult Whisper(string nick, string text)
    {
        if (_disposed)
            return CallResult.Refused("отключено");
        try
        {
            using var calls = GameCalls.Open(_game, _roots, _profile, CallTransport.Window, out var problem);
            if (calls is null)
                return CallResult.Refused(problem);

            var sent = calls.Caller.PrivateChat(nick, text);
            if (sent.Ok)
            {
                // Шёпот уже ушёл: что бы ни случилось со строкой о нём — это не отказ
                try
                {
                    ShowWhisperSent(calls.Caller, nick, text);
                }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    _log.Warning($"Шёпот ушёл, но строку о нём в чат не дописать: {e.Message}");
                }
            }

            return sent;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            return CallResult.Refused(e.Message);
        }
    }

    /// <summary>
    /// Можно ли взять задания сейчас — проверка самой игры (<see cref="GameCaller.QuestChecks"/>): 0 — можно, иначе код причины.
    /// Ничего не шлёт серверу. Звать не из потока окна.
    /// </summary>
    public CallResult QuestChecks(IReadOnlyList<int> taskIds)
    {
        if (_disposed)
            return CallResult.Refused("отключено");
        try
        {
            using var calls = GameCalls.Open(_game, _roots, _profile, CallTransport.Window, out var problem);
            return calls is null ? CallResult.Refused(problem) : calls.Caller.QuestChecks(taskIds);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            return CallResult.Refused(e.Message);
        }
    }

    // «Вы говорите с Ник: текст» в чат отправителя — по шаблону из файла клиента
    private void ShowWhisperSent(GameCaller caller, string nick, string text)
    {
        if (_profile.Ui.WhisperSentText == 0 || !_profile.Functions.ContainsKey(GameFunctions.AddChatMessage))
            return;

        string? problem = null;
        _uiStrings ??= UiStrings.LoadFromGameDirectory(Path.GetDirectoryName(_game.MainModulePath)!, _profile.GameFiles.Pck,
            out problem);
        var template = _uiStrings?.Get(_profile.Ui.WhisperSentText);
        var line = template is null ? null : GameCaller.FormatChatLine(template, nick, text);
        var shown = line is not null ? caller.AddChatMessage(line, GameCaller.ChatChannelWhisper)
            : CallResult.Refused(problem ?? $"в {UiStrings.InGameFile} нет строки {_profile.Ui.WhisperSentText} «… %s … %s»");
        if (!shown.Ok)
            _log.Warning($"Шёпот ушёл, но строку о нём в чат не дописать: {shown.Details}");
    }

    /// <summary>Сторож связи — только пока бот работает и профиль знает окна клиента (иначе разрыв не увидеть).</summary>
    private void WatchLink()
    {
        if (!LoginScreen.Supported(_profile))
            return;

        var watch = new LinkWatch(() => !_game.HasExited, ReadScreen, _profile.LoginScreen.Disconnected);
        watch.Lost += reason => LinkLost?.Invoke(reason);
        lock (_lock)
        {
            // «Стоп» успел раньше — сторож не нужен
            if (_bot is null)
                return;
            _watch?.Dispose();
            _watch = watch;
        }

        watch.Start();
    }

    /// <summary>Экран клиента: мир, вход, окно-сообщение. Не прочитался — <see cref="LoginView.None"/>.</summary>
    public LoginView ReadScreen()
    {
        try
        {
            _screen ??= new LoginScreen(_game, _roots, _profile);
            return _screen.Read();
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            return LoginView.None;
        }
    }

    // Прокачка: места мобов, NPC и ресурсов — вшитый справочник и поверх него файл клиента
    // Пока только основной мир: на какой карте перс (подземелье), из памяти ещё не читаем
    private volatile WorldState? _lastWorld;
    private LiveNav? _liveScene;

    private QuestGuide LoadQuestGuide()
    {
        var directory = Path.GetDirectoryName(_game.MainModulePath)!;
        var points = GuidePoints.LoadFromGameDirectory(directory, _profile.GameFiles, out var problem, out var fromClient);
        if (problem is not null)
            _log.Warning($"Места мобов и NPC: {problem}, взяты из справочника бота ({points.Count})");
        else
            _log.Debug($"Места мобов и NPC: {points.Count}, из клиента {fromClient}");
        var hints = Brain.Quests.QuestHints.Default;
        if (hints.Problem is not null)
            _log.Warning($"Подсказки к заданиям: {hints.Problem} — иду по справочнику");
        return new QuestGuide(points, _profile.QuestScripts) { Hints = hints.For(_profile.Id) };
    }

    private void LoadSkillsInBackground()
    {
        var directory = Path.GetDirectoryName(_game.MainModulePath)!;
        var pck = _profile.GameFiles.Pck;
        Task.Run(() =>
        {
            var names = SkillNames.LoadFromGameDirectory(directory, pck, out var problem);
            _skillNames = names;
            if (problem is not null)
                _log.Warning("Названия скиллов: " + problem);
            else
                _log.Debug($"Названия скиллов: {names.Count}");

            if (_ownSkills is not null)
                return;
            try
            {
                var icons = SkillIcons.Load(_game, _profile, out problem);
                _skillIcons = icons;
                if (problem is not null)
                    _log.Warning("Иконки скиллов: " + problem);
                else
                    _log.Debug($"Иконки скиллов: {icons.Count}");
            }
            // Клиент закрылся посреди чтения — не беда, иконки не нужны
            catch (Exception e) when (e is MemoryAccessException or InvalidOperationException or Win32Exception)
            {
                _log.Debug("Иконки скиллов: " + e.Message);
            }
        });
    }

    /// <summary>
    /// Обработчик окна игры — один на все боты этого клиента (<see cref="Calls.WindowCallRunner"/>): «Стоп» его не снимает,
    /// снимаем при отключении. Только если метка клиента у нас: без метки на этом клиенте работает и бот другого окна —
    /// снимем обработчик, и тот встанет. Тогда оставляем: вреда нет, следующий «Старт» возьмёт его же.
    /// </summary>
    private void RemoveWindowHandler()
    {
        if (_clientLock is null)
        {
            _log.Debug("Обработчик окна игры оставляю: клиент подключён и в другом окне");
            return;
        }

        if (_game.HasExited)
            return;

        _log.Debug(GameCalls.RemoveWindowHandler(_game, out var details)
            ? "Обработчик окна игры снят"
            : "Обработчик окна игры не снят: " + details);
    }

    /// <summary>
    /// Отключиться. Сначала бот — ждём его остановку до <see cref="StopWait"/> (окно может замереть, если как раз идёт вызов
    /// в игру). Не дождались — закрываемся дальше: бот закроет свой дескриптор вызовов сам, когда его ход выйдет; закрытие
    /// дескриптора чтения посреди чтения безопасно (SafeHandle держит счётчик ссылок, следующее чтение просто не удастся).
    /// Остановился — снимаем обработчик окна игры (<see cref="RemoveWindowHandler"/>), не дождались — оставляем: бот ещё
    /// может быть посреди вызова через него.
    /// </summary>
    /// <summary>
    /// Отладка: живая 3D-картинка «как видит бот» (<see cref="LiveNav"/>) — адрес страницы; одна на подключение. Земля и сетка — нового
    /// пути (<see cref="Travel"/>), путь — водителя запущенного бота. null и причина — нет файлов карты.
    /// </summary>
    public string? LiveSceneUrl(out string? problem)
    {
        lock (_lock)
        {
            problem = null;
            if (_liveScene is not null)
                return _liveScene.Url;

            var travel = Travel();
            if (travel.Files is null || travel.Nav is null)
            {
                problem = travel.Problem ?? "нет карты места";
                return null;
            }
            // Карта — где перс сейчас: ушёл в подземелье — картинка за ним
            _liveScene = new LiveNav(() => Travel() is { Files: { } f, Nav: { } n } ? ((IMapGeometry, NavMap)?)(f, n) : null, () => Bot is { } bot
                ? new LiveNav.Now(_lastWorld, bot.Brain.Status, bot.Driver?.State)
                : new LiveNav.Now(_lastWorld, null, null));
            return _liveScene.Url;
        }
    }

    /// <summary>Картинка «как видит бот» включена (сервер слушает).</summary>
    public bool LiveSceneRunning
    {
        get
        {
            lock (_lock)
                return _liveScene is not null;
        }
    }

    /// <summary>Выключить картинку «как видит бот»: сервер перестаёт отвечать, страница пишет «бот не отвечает».</summary>
    public void StopLiveScene()
    {
        lock (_lock)
        {
            _liveScene?.Dispose();
            _liveScene = null;
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        lock (_lock)
            _prepareTimer?.Dispose();
        // Картинка спрашивает сетку — закрыть раньше неё
        _liveScene?.Dispose();
        if (StopBotAsync().Wait(StopWait))
        {
            RemoveWindowHandler();
            // Сетку — только когда бот встал: его водитель мог бы ещё спрашивать путь
            foreach (var travel in _travels.Values)
                travel.Dispose();
        }
        else
            _log.Warning($"Бот не остановился за {StopWait.TotalSeconds:0} с — отключаюсь, он закроет вызовы сам, когда закончит ход");
        _monitor.Dispose();
        _game.Dispose();
        _clientLock?.Dispose();
    }
}
