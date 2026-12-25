using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using Notes.Core.Actions;
using Notes.Core.Brain;
using Notes.Core.Brain.Develop;
using Notes.Core.Calls;
using Notes.Core.Control;
using Notes.Core.GameFiles;
using Notes.Core.Logging;
using Notes.Core.Profiles;
using Notes.Core.Travel;
using Notes.Core.World;

namespace Notes.Core.Session;

/// <summary>Чем кончилось действие агента: подтвердили ли снимки, что сработало, и подробности.</summary>
public sealed record AgentResult(bool Ok, string Text)
{
    /// <summary>Итог без названия действия и времени — для окна; null — как <see cref="Text"/>.</summary>
    public string? Reason { get; init; }
}

/// <summary>
/// Руки агента (команды извне — tools/Notes.Mcp): одно действие в игру с проверкой результата, путь водителем нового пути. Только
/// пока бот на этом клиенте стоит — иначе агент и бот дёргали бы перса наперебой. Свои вызовы на время действия, как у Probe.
/// Звать не из потока окна: ждут ответа игры секундами.
/// </summary>
public sealed partial class ClientConnection
{
    private readonly object _agentGate = new();
    // Справочник мест читается секунды — свой замок: не ждать, пока агент идёт
    private readonly object _guideGate = new();
    private GuidePoints? _guide;

    /// <summary>Последний снимок мира (раз в 250 мс); null — ещё не читали.</summary>
    public WorldState? LastWorld => _lastWorld;

    /// <summary>Таблицы профиля «оружие и броня какого класса» — для выбора награды задания по классу.</summary>
    public RewardGearData RewardGear => _profile.RewardGear;

    /// <summary>В профиле сервера есть журнал заданий; нет — журнал не читается никогда (<see cref="WorldState.Quests"/> всегда null).</summary>
    public bool QuestsKnown => _profile.Host.Quests != 0 && _profile.Quests.EntrySize != 0;

    /// <summary>Места мобов, NPC и ресурсов по tid (файл клиента поверх справочника бота) — читаются при первом вопросе.</summary>
    public GuidePoints Guide
    {
        get
        {
            lock (_guideGate)
                return _guide ??= LoadQuestGuide().Points;
        }
    }

    private ShopReader? _shops;
    private GearCatalog? _catalog;
    // Карточки заданий: свой читатель — номер → запись он запоминает при первой карточке
    private WorldReader? _cards;
    private MineSources? _mines;

    private readonly object _namesGate = new();
    private ShopReader? _names;

    /// <summary>Название предмета по tid из справочника игры; null — не знаем.</summary>
    public string? ItemName(uint tid)
    {
        // Свой читатель и свой замок: окно не ждёт, пока под общим замком грузятся справочник мест, ресурсы и алхимики; окно и мозг
        // спрашивают из разных потоков, а ShopReader запоминает названия в обычный словарь
        lock (_namesGate)
            return (_names ??= new ShopReader(_game, _roots, _profile)).Name(tid);
    }

    /// <summary>Карточка задания по номеру (<see cref="QuestCard"/>); null — нет такого или заданий нет в профиле.</summary>
    public QuestCard? QuestCard(int id)
    {
        lock (_guideGate)
        {
            var card = (_cards ??= NewReader()).ReadQuestCard(id);
            return card?.Category is { } category
                ? card with { Category = category.Named(GameStrings(), _profile.Quests.CategoryNames, _profile.Quests.CategoryColors) }
                : card;
        }
    }

    /// <summary>Журнал заданий сейчас, мимо снимка (в режимах без заданий снимок его не читает).</summary>
    public IReadOnlyList<QuestInfo>? QuestJournal()
    {
        lock (_guideGate)
            return (_cards ??= NewReader()).ReadQuests();
    }

    private bool _gameStringsTried;

    // Строки окон игры — с диска один раз; не прочитались — больше не пробуем (карточки просят часто)
    private UiStrings? GameStrings()
    {
        if (!_gameStringsTried)
        {
            _gameStringsTried = true;
            string? problem = null;
            _uiStrings ??= UiStrings.LoadFromGameDirectory(Path.GetDirectoryName(_game.MainModulePath)!, _profile.GameFiles.Pck, out problem);
            if (problem is not null)
                _log.Warning($"Категории заданий без названий: {problem}");
        }
        return _uiStrings;
    }

    // Мастера всей карты (для пересадки): справочник не меняется — читаем раз; пусто (игра грузится) — в другой раз
    private List<TeleportMaster>? _allMasters;

    /// <summary>
    /// Мастера телепортации не дальше <see cref="TeleportPlan.MaxToMaster"/> от перса — и по файлу клиента
    /// (<see cref="TeleportWalk.Masters"/>), за ними — остальные мастера карты (<see cref="TeleportWalk.AllMasters"/>) для пересадки.
    /// </summary>
    public IReadOnlyList<TeleportMaster> TeleportMasters(WorldState world)
    {
        // Справочник мастеров — основного мира: в подземелье их нет
        if (world.MapFolder != MapInfo.MainWorld)
            return [];
        var guide = Guide;
        lock (_guideGate)
        {
            var reader = _cards ??= NewReader();
            var masters = TeleportWalk.Masters(world, world.Host.Position, guide, reader);
            if (_allMasters is null && world.Npcs.FirstOrDefault(n => n.Kind == NpcKind.Npc && n.Tid > 0)?.Tid is { } sample
                && TeleportWalk.AllMasters(guide, reader, sample) is { Count: > 0 } all)
                _allMasters = all;
            // Ближние уже в списке (у них место точнее и точки из снимка)
            masters.AddRange((_allMasters ?? []).Where(far => !masters.Any(m => m.Tid == far.Tid && m.At.HorizontalDistanceTo(far.At) < 50f)));
            return masters;
        }
    }

    // Куда с места перенесёт «в город»: файл областей читаем при первом вопросе (переносы в дальнем пути включены); на сервере не проверен — null
    private Func<Position, Position?>? TownPoint
        => _profile.GameFiles.TownAreas is not { Length: > 0 } file ? null : at =>
        {
            var areas = TownAreas.Of(Path.Combine(Path.GetDirectoryName(_game.MainModulePath)!, file));
            if (areas.Problem is { } problem && !_townsTold)
                _log.Warning($"Куда ведёт портал в город, не знаю: {problem} — без него");
            _townsTold = true;
            return areas.Town(at);
        };
    private bool _townsTold;
    // Мозг на каждый «Старт» новый, память о потраченных переносах — одна
    private readonly Brain.JumpMemory _jumps = new();

    // Торговцы всей карты (поход за банками): справочник не меняется — читаем раз; пусто (игра грузится) — в другой раз
    private List<Vendor>? _vendors;

    /// <summary>Торговцы карты по файлу клиента (торговец ли — по справочнику игры): куда идти за банками, когда рядом нет.</summary>
    public IReadOnlyList<Vendor> Vendors(WorldState world)
    {
        // Торговцы справочника — основного мира: из подземелья к ним не ходим
        if (world.MapFolder != MapInfo.MainWorld)
            return [];
        var guide = Guide;
        var shops = Catalog().Shops;
        lock (_guideGate)
        {
            if (_vendors is null && (world.Npcs.FirstOrDefault(n => n.Kind == NpcKind.Npc && n.Tid > 0)?.Tid ?? guide.Tids.FirstOrDefault(shops.IsNpc)) is > 0 and var sample)
            {
                var all = new List<Vendor>();
                foreach (var tid in guide.Tids)
                    if (shops.GoodsOf(tid, sample) is { Count: > 0 } goods)
                    {
                        var service = (int)shops.SellServiceOf(tid, sample);
                        all.AddRange(guide.WorldPlaces(tid).Select(at => new Vendor(tid, shops.Name((uint)tid), at, goods) { Service = service }));
                    }
                if (all.Count > 0)
                    _vendors = all;
            }
            return _vendors ?? [];
        }
    }

    // Учителя скиллов на всех картах: справочник не меняется — читаем раз; пусто (игра грузится) — в другой раз
    private List<SkillTeacher>? _teachers;

    /// <summary>Учителя скиллов по справочнику игры и файлу мест клиента, на всех картах: к кому идти учиться.</summary>
    public IReadOnlyList<SkillTeacher> Teachers(WorldState world)
    {
        var guide = Guide;
        var shops = Catalog().Shops;
        lock (_guideGate)
        {
            if (_teachers is null && world.Npcs.FirstOrDefault(n => n.Kind == NpcKind.Npc && n.Tid > 0)?.Tid is { } sample
                && new TeacherReader(_game, _roots, _profile).All(guide, shops, sample) is { Count: > 0 } all)
                _teachers = all;
            return _teachers ?? [];
        }
    }

    // NPC основного мира с услугой изготовления: услуга → места; справочник не меняется — читаем раз на услугу
    private readonly Dictionary<int, List<ServiceNpc>> _makers = [];

    /// <summary>NPC карты по файлу клиента с услугой изготовления <paramref name="service"/> (алхимики) — куда идти делать камни.</summary>
    public IReadOnlyList<ServiceNpc> Makers(WorldState world, int service)
    {
        if (world.MapFolder != MapInfo.MainWorld || service <= 0)
            return [];
        var guide = Guide;
        var shops = Catalog().Shops;
        lock (_guideGate)
        {
            if (!_makers.TryGetValue(service, out var all) && world.Npcs.FirstOrDefault(n => n.Kind == NpcKind.Npc && n.Tid > 0)?.Tid is { } sample)
            {
                all = guide.Tids.Where(tid => shops.MakeServiceOf(tid, sample) == service)
                    .SelectMany(tid => guide.WorldPlaces(tid).Select(at => new ServiceNpc(tid, shops.Name((uint)tid), at))).ToList();
                if (all.Count > 0)
                    _makers[service] = all;
            }
            return all ?? [];
        }
    }

    /// <summary>
    /// Места задания, ближайшие к <paramref name="from"/>, с карты перса по последнему снимку (<see cref="QuestPlaces"/>). Ресурсы
    /// читаются при первом вопросе.
    /// </summary>
    public IReadOnlyList<QuestPlace> QuestPlaces(QuestCard card, Position from) => World.QuestPlaces.Of(card, Guide, Mines(), from, _lastWorld?.MapFolder, _lastWorld?.Host.Level);

    // «Сделано» по журналу или по списку сданных (QuestQueue.ByJournal): номер → ответ; данные задания не меняются
    private readonly Dictionary<int, bool> _byJournal = [];

    /// <summary>
    /// Задание считается сделанным по журналу, а не по списку сданных (<see cref="Brain.QuestQueue.ByJournal"/>); запоминается по номеру:
    /// страница спрашивает про все сданные каждую секунду.
    /// </summary>
    public bool ByJournal(int id)
    {
        lock (_guideGate)
            if (_byJournal.TryGetValue(id, out var known))
                return known;
        // Карточки ещё нет (игра грузится) — не запоминаем: иначе повторяемое навсегда «сдано»
        if (QuestCard(id) is not { } card)
            return false;
        var by = Brain.QuestQueue.ByJournal(card);
        lock (_guideGate)
            _byJournal[id] = by;
        return by;
    }

    // Уровни для страницы: у задания (номер и верхнее) и у названия из «не брать»; данные заданий не меняются — читаем раз
    private readonly Dictionary<(int Id, int Root), QuestLevels> _levels = [];
    private readonly Dictionary<string, QuestLevels> _namedLevels = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Уровни задания для показа (<see cref="QuestLevels.Of(int, Func{int, QuestCard}, int)"/>); запоминаются по номеру.</summary>
    public QuestLevels Levels(int id, int root = 0)
    {
        lock (_levels)
            if (_levels.TryGetValue((id, root), out var known))
                return known;
        // Карточки ещё нет (игра грузится) — не запоминаем
        if (QuestCard(id) is not { } card)
            return QuestLevels.None;
        var levels = QuestLevels.Of(id, n => n == id ? card : QuestCard(n), root);
        lock (_levels)
            _levels[(id, root)] = levels;
        return levels;
    }

    private readonly HashSet<(int Id, int Root)> _levelsAsked = [];

    /// <summary>То же для окна: ещё не прочитаны — читаются в фоне (чтение ждёт справочник, окну ждать нельзя), пока — «границ нет».</summary>
    public QuestLevels LevelsLater(int id, int root)
    {
        lock (_levels)
        {
            if (_levels.TryGetValue((id, root), out var known) || !_levelsAsked.Add((id, root)))
                return known;
        }
        System.Threading.Tasks.Task.Run(() =>
        {
            try
            {
                Levels(id, root);
            }
            finally
            {
                lock (_levels)
                    _levelsAsked.Remove((id, root));
            }
        });
        return QuestLevels.None;
    }

    /// <summary>Уровни заданий по названиям (<see cref="WorldReader.ReadQuestLevels"/>): список игры обходим только ради новых названий.</summary>
    public Func<string, QuestLevels> LevelsByName(IEnumerable<string> names)
    {
        lock (_namedLevels)
        {
            var unknown = names.Where(n => !_namedLevels.ContainsKey(n)).ToList();
            if (unknown.Count > 0 && NewReader().ReadQuestLevels(unknown) is { } read)
                foreach (var name in unknown)
                    _namedLevels[name] = read.TryGetValue(name, out var levels) ? levels : QuestLevels.None;
        }
        return name =>
        {
            lock (_namedLevels)
                return _namedLevels.TryGetValue(name, out var levels) ? levels : QuestLevels.None;
        };
    }

    // Где задание (из мира — от перса не зависит): номер → ответ
    private readonly Dictionary<int, QuestWhere> _where = [];

    /// <summary>Где задание целиком — в мире, в другой локации или место не знаем (<see cref="World.QuestPlaces.Where"/>); считается раз на номер.</summary>
    public QuestWhere Where(QuestCard card)
    {
        var guide = Guide;
        var mines = Mines();
        lock (_guideGate)
            if (_where.TryGetValue(card.Quest.Id, out var known))
                return known;
        var where = World.QuestPlaces.Where(card, QuestCard, guide, mines);
        lock (_guideGate)
            _where[card.Quest.Id] = where;
        return where;
    }

    /// <summary>На этом сервере есть полная таблица заданий — цепочки читаются (<see cref="Chains"/>).</summary>
    public bool ChainsKnown => _profile.Quests.Table != 0;

    private QuestChainsWatch? _chains;

    /// <summary>
    /// Цепочки заданий по полной таблице игры (<see cref="World.QuestChains"/>); таблица ещё не готова (<see cref="QuestChainsWatch"/>)
    /// или на этом сервере её нет (<see cref="ChainsKnown"/>) — null.
    /// </summary>
    public QuestChains? Chains()
    {
        if (!ChainsKnown)
            return null;
        lock (_guideGate)
        {
            if (_chains is null)
            {
                var reader = NewReader();
                _chains = new QuestChainsWatch(reader.QuestTableStamp, () => NewReader().ReadQuestLinks() is { Count: > 0 } links ? new QuestChains(links) : null,
                    ForgetQuests, () => DateTime.UtcNow, load => System.Threading.Tasks.Task.Run(load));
            }
        }
        return _chains.Current();
    }

    // Таблица заданий стала другой (догрузилась, вход заново): посчитанное по прежней — по неполным карточкам — забыть
    private void ForgetQuests()
    {
        lock (_guideGate)
        {
            _byJournal.Clear();
            _where.Clear();
        }
        lock (_levels)
            _levels.Clear();
        lock (_namedLevels)
            _namedLevels.Clear();
        _log.Info("Список заданий игры прочитан");
    }

    // Ответ игры «можно взять» для страницы: по какому журналу, уровню и списку заданий спрашивали, ответ; идёт ли проверка
    private Tuple<string, IReadOnlyDictionary<int, uint>>? _pageChecks;
    private System.Threading.Tasks.Task? _pageChecking;
    private DateTime _pageCheckedAt;
    // Не чаще: шесть окон со страницей не должны дёргать игру каждую секунду
    private static readonly TimeSpan PageCheckGap = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Можно ли взять задания <paramref name="ids"/> — ответ игры для страницы, пока бот стоит (у работающего бота проверяет он сам: null).
    /// Спрашивает в фоне и редко: заново — только при смене журнала, уровня или списка, не чаще раза в 10 с. Пока ответа нет — прошлый
    /// (по другому журналу) или null.
    /// </summary>
    public IReadOnlyDictionary<int, uint>? PageChecks(IReadOnlyList<int> ids)
    {
        if (Bot is not null || _lastWorld is not { Quests: { } journal } w || ids.Count == 0)
            return null;
        var key = $"{w.Host.Level}|{string.Join(",", journal.Select(q => q.Id))}|{string.Join(",", ids.OrderBy(i => i))}";
        lock (_guideGate)
        {
            if (_pageChecks?.Item1 != key && _pageChecking is not { IsCompleted: false } && DateTime.UtcNow - _pageCheckedAt >= PageCheckGap && InWorld(w))
            {
                _pageCheckedAt = DateTime.UtcNow;
                var asked = ids.ToList();
                _pageChecking = System.Threading.Tasks.Task.Run(() =>
                {
                    var answer = QuestChecks(asked);
                    IReadOnlyDictionary<int, uint> codes = answer is { Ok: true, Values: { } values } && values.Count == asked.Count
                        ? asked.Select((id, i) => (id, values[i])).ToDictionary(x => x.id, x => x.Item2)
                        : new Dictionary<int, uint>();
                    lock (_guideGate)
                        _pageChecks = Tuple.Create(key, codes);
                });
            }
            return _pageChecks?.Item2;
        }
    }

    // Проверка «можно взять» всех кандидатов идёт частями: сколько вызов держит главный поток игры, не измерено — берём с запасом (сама игра
    // раз в несколько секунд обходит всех разом)
    private const int OfferPart = 50;
    private static readonly TimeSpan OfferPause = TimeSpan.FromMilliseconds(100);
    private PageOffers? _pageOffers;

    // Последнее чтение мира удалось и свежее, персонаж и карта те же: не выбор персонажа и не загрузка карты (LastWorld там остаётся прежним)
    private bool InWorld(WorldState w) => !_disposed && _monitor.Last is { } last && DateTime.UtcNow - last.Time < TimeSpan.FromSeconds(2)
                                          && last.Host.Wid == w.Host.Wid && last.MapFolder == w.MapFolder;

    /// <summary>
    /// <see cref="QuestChecks"/> для всех кандидатов снимка <paramref name="w"/> — частями с паузами (тысяча заданий — около 2 с) и только пока
    /// его персонаж в мире. Можно и рядом с работающим ботом: вызовы идут через обработчик окна игры по очереди. Звать не из потока окна.
    /// </summary>
    public CallResult QuestChecksGently(WorldState w, IReadOnlyList<int> taskIds)
    {
        if (!InWorld(w))
            return CallResult.Refused("персонаж не в мире");
        try
        {
            using var calls = GameCalls.Open(_game, _roots, _profile, CallTransport.Window, out var problem);
            return calls is null ? CallResult.Refused(problem)
                : QuestOffers.InParts(taskIds, OfferPart, calls.Caller.QuestChecks, () => InWorld(w), () => Thread.Sleep(OfferPause));
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            return CallResult.Refused(e.Message);
        }
    }

    /// <summary>
    /// Снимок для страницы заданий: «Доступные» — по проверке игры (<see cref="PageOffers"/>), и при стоящем, и при работающем боте; пока
    /// ответа нет — прежние.
    /// </summary>
    public WorldState WithOffers(WorldState w)
    {
        PageOffers offers;
        lock (_guideGate)
            offers = _pageOffers ??= new PageOffers(QuestChecksGently, ByJournal, WithTimeLimit, () => DateTime.UtcNow,
                ask => System.Threading.Tasks.Task.Run(ask),
                why => _log.Info($"Страница заданий: игра не ответила, что можно взять ({why}), — «Доступные» прежние, спрошу снова"));
        return w with { AvailableQuests = offers.Of(w) };
    }

    private QuestInfo WithTimeLimit(QuestInfo quest)
    {
        lock (_guideGate)
            return (_cards ??= NewReader()).WithTimeLimitInside(quest);
    }

    /// <summary>Какие ресурсы дают предметы заданий (<see cref="MineSources"/>) — читается при первом вопросе.</summary>
    public MineSources Mines()
    {
        var guide = Guide;
        lock (_guideGate)
            return _mines ??= MineSources.Read(_game, _roots, _profile, guide.Tids);
    }

    /// <summary>Сделки с торговцем рядом (купить, продать, заменить надетое лучшим) — действиями агента.</summary>
    public ShopDeal Shop()
    {
        var read = AgentReader();
        var (shops, catalog) = Catalog();
        return new ShopDeal(Act, read, shops, catalog);
    }

    /// <summary>
    /// Справочник игры для снимка агента: названия по tid, оружие и броня (награды заданий, сумка) против надетого, ценные вещи.
    /// </summary>
    public AgentLookup Lookup()
    {
        var (shops, catalog) = Catalog();
        return new AgentLookup(shops.Name, (tid, world) => GearCompare.Of(tid, world, catalog))
        {
            Card = QuestCard,
            Places = QuestPlaces,
            Catalog = catalog,
        };
    }

    /// <summary>
    /// Справочник для сравнения вещей с надетым и защиты ценного (<see cref="GearCatalog"/>): один на подключение — в нём и
    /// вещи, снятые ботом при замене.
    /// </summary>
    public GearCatalog GearCatalog() => Catalog().Catalog;

    // Справочник вещей, тексты свойств и цвета названий — читаются при первом вопросе
    private (ShopReader Shops, GearCatalog Catalog) Catalog()
    {
        lock (_guideGate)
        {
            _shops ??= new ShopReader(_game, _roots, _profile);
            _catalog ??= World.GearCatalog.FromGame(_shops, System.IO.Path.GetDirectoryName(_game.MainModulePath)!, _profile.GameFiles);
            return (_shops, _catalog);
        }
    }

    /// <summary>
    /// Разговор с NPC и задания с проверкой по снимкам — действиями агента. Задания с этого момента читаются в каждый снимок.
    /// </summary>
    public QuestDeal Quests()
    {
        _requests.Quests = true;
        return new QuestDeal(Act, FreshWorld);
    }

    // Снимок, начатый после вызова (снимки раз в 250 мс): после действия не смотреть на мир, прочитанный до него. Снимков нет
    // (поток стоит) — свой, без заданий
    private WorldState FreshWorld()
    {
        var since = DateTime.UtcNow;
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < TimeSpan.FromSeconds(2))
        {
            if (_lastWorld is { } world && world.Time >= since)
                return world;
            Thread.Sleep(50);
        }
        return AgentReader()();
    }

    /// <summary>Действие в игру и ожидание подтверждения по снимкам (у действия свой срок).</summary>
    public AgentResult Act(GameAction action)
    {
        lock (_agentGate)
        {
            if (Refusal() is { } refused)
                return refused;

            var read = AgentReader();
            using var calls = GameCalls.Open(_game, _roots, _profile, CallTransport.Window, out var problem);
            if (calls is null)
                return new AgentResult(false, $"вызовы не подключились: {problem}");

            var runner = new ActionRunner(new GameControl(calls.Caller), _logger.For(Logging.LogSources.Window));
            var world = read();
            var submit = runner.Submit(new ActionOwner("агент"), action, world);
            if (!submit.Sent)
                return new AgentResult(false, $"не отправлено: {submit.Outcome?.Details ?? submit.Busy}") { Reason = submit.Outcome?.Details ?? submit.Busy };

            var clock = Stopwatch.StartNew();
            while (clock.Elapsed < action.Timeout + TimeSpan.FromSeconds(1))
            {
                Thread.Sleep(200);
                if (runner.Update(read()).FirstOrDefault() is { } outcome)
                    return new AgentResult(outcome.Status == ActionStatus.Confirmed, outcome.ToString()) { Reason = outcome.Details };
            }
            return new AgentResult(false, $"{action.Name}: нет ответа за {clock.Elapsed.TotalSeconds:0} с") { Reason = "игра не ответила" };
        }
    }

    /// <summary>Отправленные очки без ответа: одно на подключение, «Стоп» и «Старт» не сбрасывают.</summary>
    public StatHold StatHold { get; } = new();

    // Бой, разговор с NPC или ходов у бота нет (грузится карта) — дольше не ждём
    private static readonly TimeSpan InvestWait = TimeSpan.FromSeconds(10);

    /// <summary>
    /// «Вложить сейчас»: очки <paramref name="add"/>, посчитанные для <paramref name="from"/>. Бот работает — его исполнителем
    /// (<see cref="Brain.Develop.StatOrderBehavior"/>), стоит — сами. Ждёт ответа игры: звать не из потока окна.
    /// </summary>
    public AgentResult Invest(HostStats add, HostState from)
    {
        var action = new AddStatsAction(add.Vitality, add.Energy, add.Strength, add.Agility, from, StatHold);
        if (Bot?.Brain.Part<Brain.Develop.StatOrderBehavior>() is not { } orders)
        {
            var result = Act(action);
            return result with { Text = result.Reason ?? result.Text };
        }
        var order = orders.Order(action);
        if (!order.Wait(InvestWait))
            orders.Cancel("бот занят или игра не отвечает");
        return order.Result;
    }

    /// <summary>
    /// Идти водителем нового пути в точку мира, не дольше <paramref name="limit"/> (в воздухе — лететь). <paramref name="teleport"/> —
    /// если до цели далеко и мастер телепортации рядом переносит заметно ближе к ней (<see cref="TeleportPlan"/>), сначала к нему и
    /// телепорт. <paramref name="costs"/> — цены пути по настройкам «Автопуть» вкладки (прыжки, напрямик ли, пока строится карта); нет —
    /// без прыжков. Водитель пошёл напрямик — ответ говорит об этом.
    /// </summary>
    public AgentResult Go(Position goal, TimeSpan limit, float? mobMargin = null, CancellationToken cancel = default, bool teleport = false,
        NavCosts? costs = null)
    {
        using var move = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        _move = move;
        try
        {
            return GoLocked(goal, limit, mobMargin, move.Token, teleport, costs ?? new NavCosts());
        }
        finally
        {
            Interlocked.CompareExchange(ref _move, null, move);
        }
    }

    /// <summary>Остановить «идти» агента (если идёт): перс встаёт на месте. false — никто не шёл.</summary>
    public bool StopMove()
    {
        if (Volatile.Read(ref _move) is not { } move)
            return false;
        try
        {
            move.Cancel();
            return true;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
    }

    private CancellationTokenSource? _move;

    private AgentResult GoLocked(Position goal, TimeSpan limit, float? mobMargin, CancellationToken cancel, bool teleport, NavCosts costs)
    {
        lock (_agentGate)
        {
            if (Refusal() is { } refused)
                return refused;
            var travel = Travel();
            var reader = NewReader();
            var read = Tracked(reader);
            var flying = read().Host.Flying == true;
            if (flying && travel.Air is null)
                return new AgentResult(false, $"перс в воздухе, а карты места нет — не веду: {travel.Problem}");

            using var calls = GameCalls.Open(_game, _roots, _profile, CallTransport.Window, out var problem);
            if (calls is null)
                return new AgentResult(false, $"вызовы не подключились: {problem}");

            var clock = Stopwatch.StartNew();
            var log = _logger.For(LogSources.Window);
            using var driver = OpenDriver(travel, calls.Caller, () => mobMargin ?? 0);
            // «Нет сетки — иду напрямик» водитель пишет в лог при начале и раз в 30 с — в ответ агенту одной фразой
            var direct = false;
            driver.Log += line => direct |= line.StartsWith("Автопуть не работает", StringComparison.Ordinal);
            // В воздухе — только лётом (как Probe nav go)
            var options = new DriveOptions
            {
                AvoidAggro = mobMargin is not null, AggroMargin = mobMargin ?? 0, Air = flying ? new AirCosts() : null,
                Costs = costs,
            };
            GoResult Walk(Position to, TimeSpan left, CancellationToken c, string what)
            {
                var state = driver.Run(to, options with { What = what }, left, c);
                var at = read().Host.Position;
                var arrived = state.Status == DriveStatus.Arrived;
                var text = arrived
                    ? $"дошёл за {clock.Elapsed.TotalSeconds:0.0} с: {TeleportWalk.Fmt(at)}"
                    : $"не дошёл: {(state.Reason.Length > 0 ? state.Reason : "остановлено")}: {TeleportWalk.Fmt(at)}";
                return new GoResult(arrived, text, at);
            }
            var before = teleport
                ? new TeleportWalk((to, left, c) => Walk(to, left, c, "мастеру телепортации"), reader, read, Guide, Act, log.Info,
                        log.Warning, _teleportRefused, (from, to) => Estimate(driver, from, to, flying))
                    .Run(goal, limit, cancel)
                : null;
            var rest = limit - clock.Elapsed;
            if (rest <= TimeSpan.Zero || cancel.IsCancellationRequested)
                return new AgentResult(false, $"{before}; дальше не успел: {TeleportWalk.Fmt(read().Host.Position)}");
            var result = Walk(goal, rest, cancel, "точке агента");
            var text = before is null ? result.Text : $"{before}; {result.Text}";
            var straight = travel.Problem is null ? "нет сетки — шёл напрямик (карта места строится)" : "нет карты места — шёл напрямик";
            return new AgentResult(result.Arrived, direct ? $"{straight}; {text}" : text);
        }
    }

    // Без телепорта — секунды по оценке водителя (как пойдём: в воздухе — лётом, иначе пешком); ждём её не дольше EstimateWait
    private static float? Estimate(Driver driver, Position from, Position to, bool flying)
    {
        var task = driver.Estimate(from, to);
        if (!task.Wait(EstimateWait) || task.Status != System.Threading.Tasks.TaskStatus.RanToCompletion)
            return null;
        return flying ? task.Result.Air : task.Result.Ground;
    }

    private static readonly TimeSpan EstimateWait = TimeSpan.FromSeconds(3);

    // Точки телепорта, куда мастер не перенёс (не открыта игроком, уровень): больше не просим, пока клиент подключён
    private readonly HashSet<int> _teleportRefused = [];

    // Агент не трогает перса, которого ведёт бот
    private AgentResult? Refusal()
    {
        if (_disposed)
            return new AgentResult(false, "отключено");
        lock (_lock)
            return _bot is not null ? new AgentResult(false, "на этом клиенте работает бот — сначала стоп") : null;
    }

    // Свой читатель: снимок раз в 250 мс для прыжков и подтверждений редок, читаем сами, когда нужно
    private Func<WorldState> AgentReader() => Tracked(NewReader());

    private WorldReader NewReader() => new(_game, _roots, _profile, id => _skillNames.Get(id), id => _skillIcons.KindOf(id));

    private static Func<WorldState> Tracked(WorldReader reader)
    {
        var tracker = new NpcTracker();
        return () => tracker.Track(reader.Read());
    }
}
