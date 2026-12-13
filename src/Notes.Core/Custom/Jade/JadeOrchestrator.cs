using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;

namespace Notes.Core.Custom.Jade;

/// <summary>
/// Часы оркестратора. В бою — монотонные миллисекунды процесса и локальная дата,
/// в тестах — управляемые FakeClock. Сдвиг дня на часовой пояс сервера передаётся
/// параметром, чтобы ключ дня совпадал с серверным.
/// </summary>
public interface IClock
{
    ulong NowMs { get; }

    string DayText();

    string DayText(int offsetHours);
}

/// <summary>Боевые часы: Stopwatch для монотонного времени, локальная дата для дня.</summary>
public sealed class SystemJadeClock : IClock
{
    private readonly Stopwatch _watch = Stopwatch.StartNew();

    public ulong NowMs => (ulong)_watch.ElapsedMilliseconds;

    public string DayText()
    {
        return DayText(0);
    }

    public string DayText(int offsetHours)
    {
        return DateTime.Now.AddHours(offsetHours)
            .ToString("yyyyMMdd", CultureInfo.InvariantCulture);
    }
}

/// <summary>Вид отправленного действия. Ровно одно действие живёт до пост-условия.</summary>
public enum ActionKind : byte
{
    None = 0,
    MoveTo,
    Talk,
    ClickOption,
    OpenShop,
    BuyItem,
}

/// <summary>Пост-условие действия: чего ждём, прежде чем идти дальше.</summary>
public enum ExpectedKind : byte
{
    None = 0,
    NearPoint,
    DialogOpened,
    DialogChangedOrClosed,
    ShopReady,
    BagIncreased,
    BagDecreased,
}

/// <summary>Ожидаемый результат: точка, отпечаток окна, tid/количество.</summary>
public sealed class Expected
{
    public ExpectedKind Kind { get; set; }
    public Vec3 Point { get; set; }
    public float Radius { get; set; }
    public uint Tid { get; set; }
    public uint Count { get; set; }
    public ulong DialogFingerprint { get; set; }
}

/// <summary>Одно отправленное действие с дедлайном. Второго действия до пост-условия нет.</summary>
public sealed class PendingAction
{
    public ActionKind Kind { get; set; }
    public ulong Id { get; set; }
    public ulong SentAtMs { get; set; }
    public ulong DeadlineMs { get; set; }
    public Expected Expected { get; set; } = new();
    public bool Active { get; set; }
}

/// <summary>
/// Оркестратор автояшмы v2: перенос JadeOrchestrator из jade_quest.cpp. Один тик —
/// максимум одно действие; после отправки ждём пост-условие, по дедлайну — Resync.
/// Политика остаётся чистой (<see cref="JadePolicy.DecideAction"/>), здесь только
/// чтения, транзакции Probe/TakeQuest/Buy/Deliver/Claim, день/сессия и память.
/// Навигация и полёт не переносились: движение — один вызов <see cref="IJadeEngine.MoveTo"/>.
/// </summary>
public sealed class JadeOrchestrator
{
    private const uint NeedSession = 1u << 0;
    private const uint NeedPlayer = 1u << 1;
    private const uint NeedBag = 1u << 2;
    private const uint NeedQuest = 1u << 3;
    private const uint NeedWorld = 1u << 4;
    private const uint NeedMarket = 1u << 5;
    private const uint NeedDialog = 1u << 6;
    private const uint NeedShop = 1u << 7;

    private const ulong TxWatchdogMs = 45000;

    private const int ColorCount = JadeIds.ColorCount;

    private enum Tx : byte
    {
        None = 0,
        Probe,
        TakeQuest,
        Buy,
        Deliver,
        Claim,
    }

    private enum TxStep : byte
    {
        Start = 0,
        MoveToNpc,
        Talk,
        ReadDialog,
        ClickTaskMenu,
        ClickTaskRow,
        ClickConfirm,
        OpenShop,
        WaitShop,
        VerifyShop,
        Buy,
        WaitBag,
        VerifyTake,
        VerifyClaim,
        Finish,
    }

    private readonly IJadeEngine _engine;
    private readonly IJadeStateStore _store;
    private readonly Options _options;
    private readonly IClock _clock;

    private JadeShoppingPlan _plan = new();
    private JadeMemoryState _memory = new();
    private JadeSnapshot _snapshot = new();
    private PendingAction _pending = new();

    private bool _running;
    private Stage _stage = Stage.Idle;
    private string _status = "";
    private ulong _nowMs;
    private uint _epoch = 1;
    private ulong _notBeforeMs;
    private ulong _startedAtMs;
    private int _resyncStreak;
    private int _probeAttempts;
    private bool _probeAfterReward;
    private ulong _taskMenuClickedAtMs;
    private int _taskMenuClicks;

    private readonly List<NpcCandidate> _probeCandidates = new();
    private int _probeCandidateIndex;
    private ulong _probeCandidateSinceMs;
    private float _probeLastDistance = float.MaxValue;

    private SessionInfo _lastSession = new();
    private bool _haveSession;
    private uint _loadedRole;

    private Tx _tx = Tx.None;
    private TxStep _step = TxStep.Start;
    private int _txPhase;
    private Intent _txIntent = new();
    private uint _txNpcWid;
    private Vec3 _txNpcPoint;
    private bool _txNpcWalking;
    private ulong _txStartedAtMs;
    private ulong _txStageAtMs;
    private ulong _txNpcWaitSince;
    private ulong _talkSettleAtMs;
    private Vec3 _talkSettlePos;
    private ulong _lastTalkAtMs;
    private ulong _txDialogFingerprint;
    private uint _txOptionIndex;
    private uint _txBagBefore;
    private ShopItemView _txItem = new();
    private bool _probeCheckDelivery;
    private bool _reuseShop;
    private ulong _shopReuseWaitUntilMs;
    private int _talkRetries;
    private bool _shopCloseIssued;
    private int _shopCloseAttempts;
    private ulong _shopClosedAtMs;

    private ulong _txProgressAtMs;
    private Tx _txProgressTx = Tx.None;
    private TxStep _txProgressStep = TxStep.Start;
    private ulong _txProgressPendingId;
    private Vec3 _txProgressPos;
    private bool _txProgressPosKnown;
    private ulong _actionSequence;

    public JadeOrchestrator(IJadeEngine engine, IJadeStateStore store, Options options, IClock clock)
    {
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _snapshot.Options = _options;
    }

    public bool Running => _running;

    public Stage State => _stage;

    public string Status => _status;

    public int SessionEpoch => (int)_epoch;

    public int ResyncStreak => _resyncStreak;

    /// <summary>Уровень яшмы: из плана, иначе из уровня персонажа.</summary>
    public int JadeLevel
    {
        get
        {
            if (_plan.JadeLevel >= 1)
                return _plan.JadeLevel;
            if (_snapshot.Player.IsKnown && _snapshot.Player.Value.Level > 0)
                return (int)JadeIds.LevelForCharacterLevel(_snapshot.Player.Value.Level);
            return 0;
        }
    }

    /// <summary>Каких цветов не хватает в сумке: бит 0 — белая, ... бит 4 — жёлтая.</summary>
    public uint MissingMask
    {
        get
        {
            uint mask = 0;
            for (int color = 0; color < ColorCount; color++)
            {
                uint tid = TidForColor(_memory, _snapshot.Player.Value.Level, color);
                if (tid == 0 || BagCount(tid) == 0)
                    mask |= 1u << color;
            }
            return mask;
        }
    }

    internal JadeMemoryState Memory => _memory;

    internal JadeSnapshot Snapshot => _snapshot;

    public void SetShoppingPlan(JadeShoppingPlan plan)
    {
        _plan = plan ?? new JadeShoppingPlan();
        _memory.Plan = _plan;
    }

    public void Start()
    {
        _nowMs = _clock.NowMs;
        _running = true;
        _stage = Stage.Reconciling;
        _status = "запуск";
        _notBeforeMs = _nowMs + 300;
        _startedAtMs = _nowMs;
        _resyncStreak = 0;
        _probeAttempts = 0;
        _probeAfterReward = false;
        _taskMenuClickedAtMs = 0;
        _taskMenuClicks = 0;
        _shopClosedAtMs = 0;
        _shopCloseIssued = false;
        _shopCloseAttempts = 0;
        _shopReuseWaitUntilMs = 0;
        _talkRetries = 0;
        _memory.DeliveryPending = false;
        _memory.DeliveryBagBefore = 0;
        _memory.DeliveryStartedAtMs = 0;
        _txProgressAtMs = 0;
        _txProgressTx = Tx.None;
        _txProgressStep = TxStep.Start;
        _txProgressPendingId = 0;
        _txProgressPos = default;
        _txProgressPosKnown = false;
        _haveSession = false;
        _lastSession = new SessionInfo();
        _loadedRole = 0;
        _pending = new PendingAction();
        _tx = Tx.None;
        _step = TxStep.Start;
        _txPhase = 0;
        _txIntent = new Intent();
        _txBagBefore = 0;
        _txItem = new ShopItemView();
        _probeCheckDelivery = false;
        _probeCandidates.Clear();
        _probeCandidateIndex = 0;
        _probeCandidateSinceMs = 0;
        _probeLastDistance = float.MaxValue;
        _talkSettleAtMs = 0;

        JadeShoppingPlan plan = _plan;
        _memory = new JadeMemoryState
        {
            Plan = plan,
            DayKey = DayText(),
            Stage = Stage.Reconciling,
        };

        _snapshot = new JadeSnapshot
        {
            Options = _options,
            NowMs = _nowMs,
            DayKey = DayKey(),
            SessionEpoch = _epoch,
        };

        _engine.InvalidateCaches();
        _engine.AbortAction();
    }

    public void Stop()
    {
        _engine.AbortAction();
        CloseUi();
        _pending = new PendingAction();
        _tx = Tx.None;
        _probeAfterReward = false;
        _running = false;
        _stage = Stage.Idle;
        _status = "квест остановлен";
        _memory.Stage = _stage;
        SaveState();
    }

    /// <summary>
    /// Неблокирующий тик. Внутри нет Sleep: время только читается, ожидание —
    /// через notBefore и дедлайны действий.
    /// </summary>
    public void Update()
    {
        if (!_running)
            return;

        _nowMs = _clock.NowMs;
        _snapshot.NowMs = _nowMs;
        _snapshot.DayKey = DayKey();
        _snapshot.SessionEpoch = _epoch;
        _snapshot.Options = _options;

        Refresh(NeedSession, true);
        Refresh(NeedPlayer, false);
        ObserveMoveProgress();

        string today = DayText();
        if (_memory.DayKey != today)
            BeginNewDay(DayKey());

        if (_nowMs < _notBeforeMs)
            return;

        uint need = NeedBag | NeedQuest;
        switch (_tx)
        {
            case Tx.Probe:
            case Tx.TakeQuest:
            case Tx.Claim:
                need |= NeedWorld | NeedDialog;
                break;
            case Tx.Buy:
                need |= NeedMarket | NeedShop;
                break;
            case Tx.Deliver:
                need |= NeedWorld | NeedDialog | NeedBag;
                break;
            case Tx.None:
                need |= NeedWorld | NeedMarket | NeedDialog;
                break;
        }
        Refresh(need, false);

        // Сдача могла примениться, а окно подтверждения — не появиться. Уменьшение
        // суммы яшмы на 5 — достаточное доказательство, что квест сдан.
        if (_memory.DeliveryPending && _memory.DeliveryBagBefore >= ColorCount &&
            _snapshot.Player.IsKnown && BagComplete(_snapshot) &&
            JadeTotal(_snapshot, _memory, _snapshot.Player.Value.Level) + ColorCount <=
                _memory.DeliveryBagBefore)
        {
            ConfirmDelivered("яшма сдана — подтверждено уменьшением сумки");
            return;
        }

        // Сторожевой таймер транзакции: 45 с без смены шага, новой команды или
        // реального движения считаем зависанием и уходим в полный Resync.
        // Само движение учитывает ObserveMoveProgress().
        if (_tx != Tx.None && _nowMs - _txProgressAtMs >= TxWatchdogMs)
        {
            if (_tx == Tx.Buy && _step == TxStep.MoveToNpc)
            {
                // Движение к коту не идёт (обычно — модальная лавка). Пропускаем
                // кота, чтобы политика выбрала другого, а не долбила того же.
                _memory.RejectCat(_txIntent.CatRoleId, _nowMs, _options.ShopRejectTtlMs,
                    _epoch);
            }
            Resync("нет прогресса 45 с");
            return;
        }

        if (_pending.Active)
        {
            if (!CheckPending())
                return;
        }

        TickTx();
        if (_tx != Tx.None || _pending.Active || !_running)
            return;

        Intent intent = JadePolicy.DecideAction(_snapshot, _memory);
        Issue(intent);
    }

    /// <summary>
    /// Реальное движение — тоже прогресс транзакции. Иначе долгий автопуть (&gt;45 с)
    /// выглядел бы зависанием и вызывал Resync. Сдвиг меньше 0.5 м движением не считается.
    /// </summary>
    private void ObserveMoveProgress()
    {
        bool txProgressed = _tx != _txProgressTx || _step != _txProgressStep ||
                            _pending.Id != _txProgressPendingId;
        if (txProgressed || _tx == Tx.None)
        {
            _txProgressAtMs = _nowMs;
            _txProgressTx = _tx;
            _txProgressStep = _step;
            _txProgressPendingId = _pending.Id;
            _txProgressPosKnown = _snapshot.Player.IsKnown;
            if (_snapshot.Player.IsKnown)
                _txProgressPos = _snapshot.Player.Value.Position;
            return;
        }

        if (!_snapshot.Player.IsKnown)
            return;

        Vec3 position = _snapshot.Player.Value.Position;
        if (!_txProgressPosKnown)
        {
            // Первая известная позиция в этом шаге: запоминаем и отсчитываем сторож
            // от неё, как moveProgress_.lastProgressAtMs в C++.
            _txProgressPos = position;
            _txProgressPosKnown = true;
            _txProgressAtMs = _nowMs;
            return;
        }

        if (_pending.Active && _pending.Kind == ActionKind.MoveTo &&
            MovedMoreThan(position, _txProgressPos, 0.5f))
        {
            _txProgressPos = position;
            _txProgressAtMs = _nowMs;
        }
    }

    /// <summary>Сдвиг по трём осям: при полёте/снижении меняется только высота.</summary>
    private static bool MovedMoreThan(Vec3 left, Vec3 right, float meters)
    {
        float dx = left.X - right.X;
        float dy = left.Y - right.Y;
        float dz = left.Z - right.Z;
        return dx * dx + dy * dy + dz * dz > meters * meters;
    }

    private ulong DayKey()
    {
        if (ulong.TryParse(DayText(), NumberStyles.None, CultureInfo.InvariantCulture,
                out ulong value))
        {
            return value;
        }
        return 0;
    }

    private string DayText()
    {
        return _clock.DayText(_options.ServerDayOffsetHours);
    }

    private void SetStage(Stage stage, string status)
    {
        _stage = stage;
        _memory.Stage = stage;
        _status = status;
    }

    private void Refresh(uint need, bool force)
    {
        if ((need & NeedSession) != 0)
            RefreshSession(force);
        if ((need & NeedPlayer) != 0)
            RefreshPlayer(force);
        if ((need & NeedBag) != 0)
            RefreshBag(force);
        if ((need & NeedQuest) != 0)
            RefreshQuest(force);
        if ((need & NeedWorld) != 0)
            RefreshWorld(force);
        if ((need & NeedMarket) != 0)
            RefreshMarket(force);
        if ((need & NeedDialog) != 0)
            RefreshDialog(force);
        if ((need & NeedShop) != 0)
            RefreshShop(force);
    }

    private void RefreshSession(bool force)
    {
        if (!_engine.ReadSessionInfo(out SessionInfo session, out _))
        {
            _snapshot.Session.IsKnown = false;
            _snapshot.Session.ObservedAtMs = _nowMs;
            _snapshot.Session.SessionEpoch = _epoch;
            return;
        }

        bool changed = !_haveSession || session.Pid != _lastSession.Pid ||
                       session.Host != _lastSession.Host ||
                       session.RoleId != _lastSession.RoleId ||
                       (!string.IsNullOrEmpty(session.Character) &&
                        !string.IsNullOrEmpty(_lastSession.Character) &&
                        session.Character != _lastSession.Character);

        _snapshot.Session.Value = CloneSession(session);
        _snapshot.Session.IsKnown = true;
        _snapshot.Session.ObservedAtMs = _nowMs;
        _snapshot.Session.SessionEpoch = _epoch;

        if (changed)
        {
            _lastSession = CloneSession(session);
            _haveSession = true;
            BeginNewSession(session);
        }
        else
        {
            _lastSession = CloneSession(session);
        }
        _ = force;
    }

    private void RefreshPlayer(bool force)
    {
        if (!force && _snapshot.Player.IsFresh(_nowMs, _options.PlayerTtlMs, _epoch))
            return;

        if (!_engine.ReadPlayer(out PlayerView player, out _) ||
            player.Level < 1 || player.Level > 200)
        {
            _snapshot.Player.IsKnown = false;
            _snapshot.Player.ObservedAtMs = _nowMs;
            _snapshot.Player.SessionEpoch = _epoch;
            return;
        }

        _snapshot.Player.Value = ClonePlayer(player);
        _snapshot.Player.IsKnown = true;
        _snapshot.Player.ObservedAtMs = _nowMs;
        _snapshot.Player.SessionEpoch = _epoch;

        int wantedLevel = (int)JadeIds.LevelForCharacterLevel(player.Level);
        if (wantedLevel != 0 && _plan.JadeLevel != wantedLevel)
        {
            // План из студии собран для другого уровня: tid берём из таблицы,
            // предложения считаем недействительными.
            _plan.JadeLevel = wantedLevel;
            _plan.Valid = false;
            for (int color = 0; color < ColorCount; color++)
            {
                _plan.Items[color].Tid = JadeIds.Tid(wantedLevel, (JadeColor)color);
                _plan.Items[color].Offers.Clear();
            }
            _memory.Plan = _plan;
        }
    }

    private void RefreshBag(bool force)
    {
        if (!force && _snapshot.Bag.IsFresh(_nowMs, _options.BagTtlMs, _epoch))
            return;

        if (!_engine.ReadBag(out BagView bag, out _) || !bag.Complete ||
            (bag.Capacity != 0 && bag.Items.Count > bag.Capacity))
        {
            _snapshot.Bag.IsKnown = false;
            _snapshot.Bag.ObservedAtMs = _nowMs;
            _snapshot.Bag.SessionEpoch = _epoch;
            return;
        }

        _snapshot.Bag.Value = CloneBag(bag);
        _snapshot.Bag.IsKnown = true;
        _snapshot.Bag.ObservedAtMs = _nowMs;
        _snapshot.Bag.SessionEpoch = _epoch;
    }

    private void RefreshQuest(bool force)
    {
        if (!force && _snapshot.Quest.IsFresh(_nowMs, _options.QuestTtlMs, _epoch))
            return;

        if (!_engine.ReadQuest(out QuestView quest, out _))
        {
            _snapshot.Quest.IsKnown = false;
            _snapshot.Quest.ObservedAtMs = _nowMs;
            _snapshot.Quest.SessionEpoch = _epoch;
            return;
        }

        _snapshot.Quest.Value = quest;
        _snapshot.Quest.IsKnown = true;
        _snapshot.Quest.ObservedAtMs = _nowMs;
        _snapshot.Quest.SessionEpoch = _epoch;
    }

    private void RefreshWorld(bool force)
    {
        if (!force && _snapshot.World.IsFresh(_nowMs, _options.WorldTtlMs, _epoch))
            return;
        if (!_snapshot.Player.IsKnown)
            return;

        var world = new WorldView();
        bool any = false;

        JadeNpc? start = JadeIds.StartNpcForLevel(_snapshot.Player.Value.Level);
        if (start != null)
        {
            if (_engine.FindNpcCandidates(start, out List<NpcCandidate> startCandidates, out _))
            {
                world.StartCandidates = startCandidates;
                any = true;
            }
        }

        JadeNpc? delivery = JadeIds.DeliveryNpcForLevel(_snapshot.Player.Value.Level);
        if (delivery != null)
        {
            if (_engine.FindNpcCandidates(delivery,
                    out List<NpcCandidate> deliveryCandidates, out _))
            {
                world.DeliveryCandidates = deliveryCandidates;
                any = true;
            }
        }

        if (!any)
        {
            _snapshot.World.IsKnown = false;
            _snapshot.World.ObservedAtMs = _nowMs;
            _snapshot.World.SessionEpoch = _epoch;
            return;
        }

        _snapshot.World.Value = world;
        _snapshot.World.IsKnown = true;
        _snapshot.World.ObservedAtMs = _nowMs;
        _snapshot.World.SessionEpoch = _epoch;
    }

    private void RefreshMarket(bool force)
    {
        if (!force && _snapshot.Market.IsFresh(_nowMs, _options.MarketTtlMs, _epoch))
            return;

        if (!_engine.ReadPlayerShops(out List<PlayerShopView> shops, out _))
        {
            _snapshot.Market.IsKnown = false;
            _snapshot.Market.ObservedAtMs = _nowMs;
            _snapshot.Market.SessionEpoch = _epoch;
            return;
        }

        _snapshot.Market.Value = new MarketView { Shops = shops };
        _snapshot.Market.IsKnown = true;
        _snapshot.Market.ObservedAtMs = _nowMs;
        _snapshot.Market.SessionEpoch = _epoch;
    }

    private void RefreshDialog(bool force)
    {
        if (!force && _snapshot.Dialog.IsFresh(_nowMs, _options.DialogTtlMs, _epoch))
            return;

        if (!_engine.ReadDialogView(out DialogView dialog, out _))
        {
            _snapshot.Dialog.IsKnown = false;
            _snapshot.Dialog.ObservedAtMs = _nowMs;
            _snapshot.Dialog.SessionEpoch = _epoch;
            return;
        }

        // «Закрыто» — валидное состояние, поэтому IsKnown=true и Open=false.
        _snapshot.Dialog.Value = dialog;
        _snapshot.Dialog.IsKnown = true;
        _snapshot.Dialog.ObservedAtMs = _nowMs;
        _snapshot.Dialog.SessionEpoch = _epoch;
    }

    private void RefreshShop(bool force)
    {
        // Читаем лавку только когда она реально нужна: при открытии/проверке или
        // при повторном использовании уже открытой лавки после покупки.
        bool shopRelevant = _step == TxStep.WaitShop || _step == TxStep.VerifyShop ||
                            (_pending.Active && _pending.Kind == ActionKind.OpenShop) ||
                            (_step == TxStep.WaitBag && _reuseShop);
        if (!shopRelevant)
        {
            _snapshot.Shop.IsKnown = false;
            return;
        }
        if (!force && _snapshot.Shop.IsFresh(_nowMs, _options.ShopTtlMs, _epoch))
            return;

        // После отправки открытия клиенту нужно время создать контейнер товаров.
        if (_pending.Active && _pending.Kind == ActionKind.OpenShop &&
            _nowMs - _pending.SentAtMs < _options.ShopOpenGraceMs)
        {
            _snapshot.Shop.IsKnown = false;
            _snapshot.Shop.ObservedAtMs = _nowMs;
            _snapshot.Shop.SessionEpoch = _epoch;
            return;
        }

        uint catRoleId = _txIntent.CatRoleId != 0 ? _txIntent.CatRoleId : _txIntent.CatWid;
        if (catRoleId == 0)
        {
            _snapshot.Shop.IsKnown = false;
            return;
        }

        if (!_engine.ReadShop(catRoleId, out OpenShopView shop, out _) ||
            shop.Items.Count == 0)
        {
            _snapshot.Shop.IsKnown = false;
            _snapshot.Shop.ObservedAtMs = _nowMs;
            _snapshot.Shop.SessionEpoch = _epoch;
            return;
        }

        _snapshot.Shop.Value = shop;
        _snapshot.Shop.IsKnown = true;
        _snapshot.Shop.ObservedAtMs = _nowMs;
        _snapshot.Shop.SessionEpoch = _epoch;
    }

    private void BeginNewSession(SessionInfo session)
    {
        _epoch++;
        _engine.InvalidateCaches();
        _engine.AbortAction();
        _pending = new PendingAction();
        _tx = Tx.None;
        _step = TxStep.Start;
        _txPhase = 0;
        _resyncStreak = 0;
        _probeAttempts = 0;
        _probeAfterReward = false;
        _taskMenuClickedAtMs = 0;
        _taskMenuClicks = 0;
        _shopClosedAtMs = 0;
        _shopCloseIssued = false;
        _shopCloseAttempts = 0;
        _shopReuseWaitUntilMs = 0;
        _talkRetries = 0;

        _memory.ClearRejects();
        _memory.AcceptPending = false;
        _memory.AcceptUnverified = 0;
        _memory.AcceptedProvisional = false;
        _memory.Reconciled = false;
        _memory.DeliveryPending = false;
        _memory.DeliveryBagBefore = 0;
        _memory.DeliveryStartedAtMs = 0;
        _memory.Stage = Stage.Reconciling;
        _stage = Stage.Reconciling;
        _notBeforeMs = _nowMs + 300;

        _snapshot.SessionEpoch = _epoch;
        _snapshot.Player = new Fact<PlayerView> { Value = new PlayerView() };
        _snapshot.Bag = new Fact<BagView> { Value = new BagView() };
        _snapshot.Quest = new Fact<QuestView>();
        _snapshot.World = new Fact<WorldView> { Value = new WorldView() };
        _snapshot.Market = new Fact<MarketView> { Value = new MarketView() };
        _snapshot.Dialog = new Fact<DialogView> { Value = new DialogView() };
        _snapshot.Shop = new Fact<OpenShopView> { Value = new OpenShopView() };

        _loadedRole = session.RoleId != 0 ? session.RoleId : session.Pid;
        LoadState();
    }

    private void BeginNewDay(ulong dayKey)
    {
        _epoch++;
        string today = dayKey.ToString(CultureInfo.InvariantCulture);

        JadeMemoryState memory = _memory;
        if (_options.PersistState && _loadedRole != 0)
        {
            memory = _store.Load(_loadedRole, dayKey);
            memory.Plan = _plan;
        }

        bool rewardFromYesterday = !string.IsNullOrEmpty(memory.DeliveredDayKey) &&
                                   memory.DeliveredDayKey != today &&
                                   !memory.RewardClaimedToday;

        memory.DayKey = today;
        memory.CompletedDayKey = "";
        memory.RewardClaimedToday = false;
        memory.RewardExpected = rewardFromYesterday;
        memory.AcceptPending = false;
        memory.AcceptUnverified = 0;
        memory.AcceptedProvisional = false;
        memory.Reconciled = false;
        memory.DeliveryPending = false;
        memory.DeliveryBagBefore = 0;
        memory.DeliveryStartedAtMs = 0;
        memory.ClearRejects();
        memory.WrongMarketCats = 0;
        memory.Stage = Stage.Reconciling;
        _memory = memory;
        _stage = Stage.Reconciling;
        _notBeforeMs = _nowMs + _options.ResyncCooldownMs;

        _engine.InvalidateCaches();
        _engine.AbortAction();
        _pending = new PendingAction();
        _tx = Tx.None;
        _step = TxStep.Start;
        _probeAttempts = 0;
        _probeAfterReward = false;
        _taskMenuClickedAtMs = 0;
        _taskMenuClicks = 0;
        _shopClosedAtMs = 0;
        _shopReuseWaitUntilMs = 0;
        _talkRetries = 0;

        _snapshot.SessionEpoch = _epoch;
        _snapshot.DayKey = dayKey;
        _snapshot.Player = new Fact<PlayerView> { Value = new PlayerView() };
        _snapshot.Bag = new Fact<BagView> { Value = new BagView() };
        _snapshot.Quest = new Fact<QuestView>();
        _snapshot.World = new Fact<WorldView> { Value = new WorldView() };
        _snapshot.Market = new Fact<MarketView> { Value = new MarketView() };
        _snapshot.Dialog = new Fact<DialogView> { Value = new DialogView() };
        _snapshot.Shop = new Fact<OpenShopView> { Value = new OpenShopView() };

        SaveState();
    }

    private void LoadState()
    {
        if (!_options.PersistState || _loadedRole == 0)
            return;

        JadeMemoryState loaded = _store.Load(_loadedRole, DayKey());
        loaded.Plan = _plan;
        loaded.Stage = Stage.Reconciling;
        // Сдача уже отправлялась до перезапуска. Монотонное время прежнего процесса
        // в файл не попадает, поэтому отсчёт подтверждения начинается заново —
        // как в C++ 3.1 на загрузке состояния. Иначе TaskListMissing считал бы
        // DeliveryStartedAtMs == 0 «клик ещё не уходил» и ждал вечно.
        if (loaded.DeliveryPending && loaded.DeliveryStartedAtMs == 0)
            loaded.DeliveryStartedAtMs = _nowMs;
        _memory = loaded;
        _stage = Stage.Reconciling;
        _memory.Stage = _stage;
    }

    private void SaveState()
    {
        if (!_options.PersistState || _loadedRole == 0)
            return;
        _memory.Stage = _stage;
        _store.Save(_loadedRole, _memory);
    }

    private void Issue(Intent intent)
    {
        uint txBit = intent.Kind switch
        {
            IntentKind.EnsureQuestState => 1u << 0,
            IntentKind.TakeQuest => 1u << 1,
            IntentKind.BuyJade => 1u << 2,
            IntentKind.DeliverJade => 1u << 3,
            IntentKind.ClaimReward => 1u << 4,
            _ => 0xFFFFFFFFu,
        };
        if ((txBit & _options.TxMask) == 0)
        {
            Done("этап выключен маской 0x" + _options.TxMask.ToString("X") +
                 ": следующий шаг — " + intent.Detail);
            return;
        }

        switch (intent.Kind)
        {
            case IntentKind.None:
                return;
            case IntentKind.Wait:
                _notBeforeMs = intent.UntilMs > _nowMs ? intent.UntilMs : _nowMs + 250;
                _status = intent.Detail;
                return;
            case IntentKind.Resync:
                Resync(intent.Detail);
                return;
            case IntentKind.EnsureQuestState:
                _probeAttempts++;
                if (_probeAttempts > _options.MaxAttempts)
                {
                    Blocked("не удалось определить состояние квеста за " +
                            _options.MaxAttempts.ToString(CultureInfo.InvariantCulture) +
                            " попыток");
                    return;
                }
                StartTx(Tx.Probe, intent);
                return;
            case IntentKind.TakeQuest:
                StartTx(Tx.TakeQuest, intent);
                return;
            case IntentKind.BuyJade:
                StartTx(Tx.Buy, intent);
                return;
            case IntentKind.DeliverJade:
                StartTx(Tx.Deliver, intent);
                return;
            case IntentKind.ClaimReward:
                StartTx(Tx.Claim, intent);
                return;
            case IntentKind.Done:
                Done(intent.Detail);
                return;
            case IntentKind.Blocked:
                Blocked(intent.Detail);
                return;
        }
    }

    private void StartTx(Tx tx, Intent intent)
    {
        _tx = tx;
        _step = TxStep.Start;
        _txPhase = 0;
        _txIntent = CopyIntent(intent);
        if (tx == Tx.Buy && _txIntent.CatRoleId == 0)
            _txIntent.CatRoleId = _txIntent.CatWid;

        _reuseShop = false;
        _shopReuseWaitUntilMs = 0;
        _talkRetries = 0;
        _shopCloseIssued = false;
        _shopCloseAttempts = 0;
        _txStartedAtMs = _nowMs;
        _txStageAtMs = _nowMs;
        _txNpcWaitSince = 0;
        _talkSettleAtMs = 0;
        _talkSettlePos = default;
        _txDialogFingerprint = 0;
        _txOptionIndex = 0;
        _txBagBefore = 0;
        _txItem = new ShopItemView();
        _probeCheckDelivery = false;
        _probeCandidates.Clear();
        _probeCandidateIndex = 0;
        _probeCandidateSinceMs = 0;
        _probeLastDistance = float.MaxValue;
        _pending = new PendingAction();

        switch (tx)
        {
            case Tx.Buy:
                SetStage(Stage.NeedsJades, intent.Detail);
                break;
            case Tx.Deliver:
                SetStage(Stage.ReadyToDeliver, intent.Detail);
                break;
            case Tx.TakeQuest:
                SetStage(Stage.NeedsQuest, intent.Detail);
                break;
            case Tx.Probe:
            case Tx.Claim:
                SetStage(Stage.Reconciling, intent.Detail);
                break;
            case Tx.None:
                break;
        }
    }

    private static Intent CopyIntent(Intent source)
    {
        return new Intent
        {
            Kind = source.Kind,
            Detail = source.Detail,
            CatRoleId = source.CatRoleId,
            CatWid = source.CatWid,
            CatAddress = source.CatAddress,
            CatName = source.CatName,
            CatPosition = source.CatPosition,
            Tid = source.Tid,
            MaxPrice = source.MaxPrice,
            ColorIndex = source.ColorIndex,
            UntilMs = source.UntilMs,
        };
    }

    private void TickTx()
    {
        switch (_tx)
        {
            case Tx.Probe:
                TickProbe();
                break;
            case Tx.TakeQuest:
                TickTakeQuest();
                break;
            case Tx.Buy:
                TickBuy();
                break;
            case Tx.Deliver:
                TickDeliver();
                break;
            case Tx.Claim:
                TickClaim();
                break;
            case Tx.None:
                break;
        }
    }

    private bool ResolveNpc(JadeNpc npc, out uint wid, out Vec3 point, out bool walking)
    {
        wid = 0;
        point = default;
        walking = false;
        if (npc == null)
            return false;

        RefreshWorld(true);
        if (!_snapshot.World.IsKnown)
            return false;

        JadeNpc? deliveryNpc = JadeIds.DeliveryNpcForLevel(_snapshot.Player.Value.Level);
        bool delivery = deliveryNpc != null &&
                        string.Equals(npc.Name, deliveryNpc.Name, StringComparison.Ordinal);
        List<NpcCandidate> candidates = delivery
            ? _snapshot.World.Value.DeliveryCandidates
            : _snapshot.World.Value.StartCandidates;

        // Порядок кандидатов задаёт движок: сначала ближайшая к табличной точке
        // копия, а не к персонажу. Берём первую не отклонённую копию.
        foreach (NpcCandidate candidate in candidates)
        {
            if (candidate.Wid != 0 && _memory.NpcRejected(candidate.Wid, _nowMs))
                continue;
            wid = candidate.Wid;
            point = candidate.Position;
            walking = candidate.Wid == 0;
            return true;
        }
        return false;
    }

    private bool ProbePrepareCandidates()
    {
        if (_probeCandidates.Count > 0)
        {
            bool onlySynthetic = true;
            foreach (NpcCandidate candidate in _probeCandidates)
            {
                if (candidate.Wid != 0)
                {
                    onlySynthetic = false;
                    break;
                }
            }
            if (!onlySynthetic)
                return true;

            bool liveAvailable = false;
            foreach (NpcCandidate candidate in _snapshot.World.Value.StartCandidates)
            {
                if (candidate.Wid != 0 && !_memory.NpcRejected(candidate.Wid, _nowMs))
                {
                    liveAvailable = true;
                    break;
                }
            }
            if (!liveAvailable)
                return true;

            // Живая копия появилась, пока шли к синтетической точке: пересобираем
            // список, чтобы подойти именно к NPC, а не стоять на табличной точке.
            _probeCandidates.Clear();
            _probeCandidateIndex = 0;
            _probeCandidateSinceMs = 0;
            _probeLastDistance = float.MaxValue;
        }

        RefreshWorld(true);
        if (!_snapshot.World.IsKnown)
            return false;

        _probeCandidateIndex = 0;
        const int maxCandidates = 4;
        foreach (NpcCandidate candidate in _snapshot.World.Value.StartCandidates)
        {
            if (candidate.Wid != 0 && _memory.NpcRejected(candidate.Wid, _nowMs))
                continue;
            _probeCandidates.Add(candidate);
            if (_probeCandidates.Count >= maxCandidates)
                break;
        }
        return _probeCandidates.Count > 0;
    }

    private bool ProbeResolveTarget(JadeNpc npc, out uint wid, out Vec3 point, out bool walking)
    {
        if (_probeCheckDelivery)
            return ResolveNpc(npc, out wid, out point, out walking);

        wid = 0;
        point = default;
        walking = false;
        if (!ProbePrepareCandidates())
            return false;

        while (_probeCandidateIndex < _probeCandidates.Count)
        {
            NpcCandidate candidate = _probeCandidates[_probeCandidateIndex];
            if (candidate.Wid != 0 && _memory.NpcRejected(candidate.Wid, _nowMs))
            {
                _probeCandidateIndex++;
                continue;
            }
            wid = candidate.Wid;
            point = candidate.Position;
            walking = candidate.Wid == 0;
            return true;
        }
        return false;
    }

    private bool ProbeAdvanceCandidate()
    {
        _probeCandidateIndex++;
        _probeCandidateSinceMs = 0;
        _probeLastDistance = float.MaxValue;
        _txNpcWid = 0;
        _txNpcPoint = default;
        _txNpcWalking = false;
        _txNpcWaitSince = 0;
        _step = TxStep.MoveToNpc;
        return _probeCandidateIndex < _probeCandidates.Count;
    }

    private void FinishProbeByBag()
    {
        RefreshBag(true);
        if (!_snapshot.Bag.IsKnown)
        {
            _status = "сумка ещё не прочитана";
            return;
        }

        _memory.AcceptPending = false;

        string today = _snapshot.DayKey.ToString(CultureInfo.InvariantCulture);
        if (_memory.DeliveredDayKey == today)
        {
            CloseUi();
            Done("яшма сдана — награда ждёт");
            return;
        }
        if (_memory.CompletedDayKey == today)
        {
            CloseUi();
            Done("квест уже выполнен сегодня");
            return;
        }

        // Трекер — единственный verified-источник фазы. Он сильнее и диалога,
        // и сумки: если трекер явно показывает активный квест, покупку можно
        // продолжать без похода к торговцу.
        RefreshQuest(true);
        bool trackerActive = _snapshot.Quest.IsKnown &&
                             (_snapshot.Quest.Value.Verified ||
                              _snapshot.Quest.Value.JournalAccepted) &&
                             _snapshot.Quest.Value.Phase == QuestPhase.Accepted;
        if (trackerActive)
        {
            _memory.AcceptedProvisional = true;
            _memory.Reconciled = true;
            _memory.AcceptUnverified = 0;
            _memory.CompletedDayKey = "";
            SaveState();
            CloseUi();
            FinishTx("трекер подтвердил активный квест — покупаю");
            return;
        }

        // Ни диалог, ни трекер не подтвердили квест. Сумка — не доказательство:
        // единственная безопасная проверка — список задач у NPC сдачи.
        if (!_probeCheckDelivery)
        {
            JadeNpc? delivery = JadeIds.DeliveryNpcForLevel(_snapshot.Player.Value.Level);
            _memory.Reconciled = true;
            _memory.AcceptedProvisional = false;
            _probeCheckDelivery = true;
            _probeCandidates.Clear();
            _probeCandidateIndex = 0;
            _probeCandidateSinceMs = 0;
            _probeLastDistance = float.MaxValue;
            _txNpcWid = 0;
            _txNpcPoint = default;
            _txNpcWalking = false;
            _txNpcWaitSince = 0;
            _txPhase = 0;
            _step = TxStep.MoveToNpc;
            _pending = new PendingAction();
            CloseUi();
            ClearDialogFact();
            _status = "проверяю список задач у NPC сдачи";
            _ = delivery;
            return;
        }

        Blocked("квест не подтверждён: список задач у NPC сдачи недоступен");
    }

    private void TaskListMissing(string reason)
    {
        // В списке задач нет яшмового задания. Квест не принят (или уже сдан):
        // покупать яшму нельзя, возвращаемся к стартовому NPC.
        if (_memory.DeliveryPending)
        {
            RefreshBag(true);
            if (_snapshot.Bag.IsKnown)
            {
                uint total = JadeTotal(_snapshot, _memory, _snapshot.Player.Value.Level);
                if (_memory.DeliveryBagBefore >= ColorCount &&
                    total + ColorCount <= _memory.DeliveryBagBefore)
                {
                    ConfirmDelivered("яшма сдана — подтверждено уменьшением сумки");
                    return;
                }
                if (_memory.DeliveryStartedAtMs != 0 &&
                    _nowMs - _memory.DeliveryStartedAtMs < _options.DeliverConfirmTimeoutMs)
                {
                    // Клик по строке уже уходил. Сервер мог применить сдачу, но
                    // сумка ещё не обновилась — не сбрасываем доказательство.
                    Resync("жду подтверждения сдачи по сумке");
                    return;
                }
            }
        }

        // Список задач у NPC сдачи не загрузился. Если 5 яшм уже лежат в сумке,
        // не сбрасываем состояние и не идём по кругу: пробуем сдачу.
        if (HasAllJades())
        {
            RefreshBag(true);
            if (_snapshot.Bag.IsKnown)
            {
                _memory.Reconciled = true;
                _memory.AcceptedProvisional = true;
                _memory.AcceptPending = false;
                _memory.AcceptUnverified = 0;
                CloseUi();
                ClearDialogFact();
                SaveState();
                FinishTx("список задач не загрузился — 5 яшм в сумке, пробую сдачу");
                return;
            }
        }

        CloseUi();
        ClearDialogFact();
        ClearQuestFact();
        _pending = new PendingAction();
        _memory.AcceptPending = false;
        _memory.AcceptedProvisional = false;
        _memory.DeliveryPending = false;
        _memory.DeliveryBagBefore = 0;
        _memory.DeliveryStartedAtMs = 0;
        _memory.AcceptUnverified++;
        SaveState();
        if (_memory.AcceptUnverified >= _options.MaxAttempts)
        {
            Blocked("в списке задач нет яшмового задания: квест не взят (" + reason + ")");
            return;
        }
        FinishTx("в списке задач нет яшмового задания — беру квест заново");
    }

    private bool SendMoveTo(Vec3 point, float radius, ExpectedKind expectedKind)
    {
        if (!_snapshot.Player.IsKnown)
        {
            _status = "позиция персонажа неизвестна";
            return false;
        }

        Vec3 player = _snapshot.Player.Value.Position;
        if (player.DistanceXZ(point) <= radius)
            return true;

        if (!_engine.MoveTo(point, radius, out string error))
        {
            Resync("движение не отправлено: " + error);
            return false;
        }

        _talkSettleAtMs = 0;
        _pending = new PendingAction
        {
            Kind = ActionKind.MoveTo,
            Id = ++_actionSequence,
            SentAtMs = _nowMs,
            DeadlineMs = _nowMs + _options.MoveTimeoutMs,
            Expected = new Expected
            {
                Kind = expectedKind,
                Point = point,
                Radius = radius,
            },
            Active = true,
        };
        _status = "иду к цели";
        return true;
    }

    private bool SendTalk(uint wid)
    {
        if (!_snapshot.Player.IsKnown)
        {
            _status = "позиция персонажа неизвестна";
            return false;
        }

        Vec3 pos = _snapshot.Player.Value.Position;
        if (_talkSettleAtMs == 0)
        {
            // Автопуть уже привёл в радиус, но персонаж может ещё скользить.
            // Гасим движение и ждём устойчивой позиции перед TalkNpc.
            _engine.StopMove();
            _talkSettlePos = pos;
            _talkSettleAtMs = _nowMs;
            _notBeforeMs = _nowMs + 350;
            _status = "останавливаюсь перед NPC";
            return false;
        }

        bool stillMoving = pos.DistanceXZ(_talkSettlePos) > 0.2f;
        if (_nowMs - _talkSettleAtMs < 400 || stillMoving)
        {
            if (stillMoving)
            {
                _talkSettlePos = pos;
                _talkSettleAtMs = _nowMs;
            }
            _notBeforeMs = _nowMs + 200;
            _status = "жду полной остановки перед NPC";
            return false;
        }
        _talkSettleAtMs = 0;

        if (!_engine.TalkNpc(wid, out string error))
        {
            if (error.StartsWith("settle:", StringComparison.Ordinal))
            {
                // Мягкий повтор: транзакция остаётся, полного Resync нет.
                _notBeforeMs = _nowMs + _options.TalkRetrySettleMs;
                _status = "жду, пока клиент закроет диалог";
                return false;
            }
            Resync("диалог не отправлен: " + error);
            return false;
        }

        _lastTalkAtMs = _nowMs;
        _pending = new PendingAction
        {
            Kind = ActionKind.Talk,
            Id = ++_actionSequence,
            SentAtMs = _nowMs,
            DeadlineMs = _nowMs + _options.TalkTimeoutMs,
            Expected = new Expected { Kind = ExpectedKind.DialogOpened },
            Active = true,
        };
        _status = "открываю диалог";
        return true;
    }

    private bool SendClick(uint index, ulong fingerprint, bool closeAllowed)
    {
        if (!_engine.SelectDialogOptionChecked(index, fingerprint, out string error))
        {
            // Окно ещё перестраивается после прошлого клика — мягкая пауза,
            // без полного Resync: шаг останется тем же.
            if (error.StartsWith("settle:", StringComparison.Ordinal))
            {
                _notBeforeMs = _nowMs + 300;
                _status = "жду готовности окна диалога";
                return false;
            }
            Resync("пункт диалога не выбран: " + error);
            return false;
        }

        _pending = new PendingAction
        {
            Kind = ActionKind.ClickOption,
            Id = ++_actionSequence,
            SentAtMs = _nowMs,
            DeadlineMs = _nowMs + _options.DialogChangeTimeoutMs,
            Expected = new Expected
            {
                Kind = ExpectedKind.DialogChangedOrClosed,
                DialogFingerprint = fingerprint,
            },
            Active = true,
        };
        _status = "выбираю пункт диалога " + index.ToString(CultureInfo.InvariantCulture) +
                  (closeAllowed ? "" : " (без закрытия)");
        return true;
    }

    private bool SendOpenShop(uint catRoleId)
    {
        if (!_engine.OpenPlayerShop(catRoleId, out string error))
        {
            // TTL-карантин, не вечный Reject.
            _memory.RejectCat(catRoleId, _nowMs, _options.ShopRejectTtlMs, _epoch);
            Resync("лавка не открыта: " + error);
            return false;
        }

        _pending = new PendingAction
        {
            Kind = ActionKind.OpenShop,
            Id = ++_actionSequence,
            SentAtMs = _nowMs,
            DeadlineMs = _nowMs + _options.ShopOpenTimeoutMs,
            Expected = new Expected { Kind = ExpectedKind.ShopReady },
            Active = true,
        };
        _status = "открываю лавку кота";
        return true;
    }

    private bool SendBuy(ShopItemView item)
    {
        string error;
        bool sent = _options.DirectBuy
            ? _engine.BuyJadeDirect(item.Tid, item.Slot, 1, item.Price, out error)
            : _engine.BuyItemFromPlayerShop(item, 1, out error);
        if (!sent)
        {
            Resync("покупка не отправлена: " + error);
            return false;
        }

        _pending = new PendingAction
        {
            Kind = ActionKind.BuyItem,
            Id = ++_actionSequence,
            SentAtMs = _nowMs,
            DeadlineMs = _nowMs + _options.BuyConfirmTimeoutMs,
            Expected = new Expected
            {
                Kind = ExpectedKind.BagIncreased,
                Tid = item.Tid,
                Count = _txBagBefore + 1,
            },
            Active = true,
        };
        _status = "покупаю яшму, жду изменения сумки";
        return true;
    }

    private void CloseUi()
    {
        _engine.CloseDialog(out _);
        _engine.ClosePlayerShop();
    }

    /// <summary>
    /// Клиент не выполняет автопуть, пока открыто окно лавки кота. Закрываем
    /// несколько раз с паузой; после третьей не блокируем квест навсегда, но
    /// и не двигаемся молча.
    /// </summary>
    private bool EnsureShopClosedForMove(string reason)
    {
        if (!_engine.ReadShopId(out uint shopId, out _) || shopId == 0)
        {
            _shopCloseIssued = false;
            _shopClosedAtMs = 0;
            _shopCloseAttempts = 0;
            return true;
        }

        bool visible = false;
        bool visibleKnown = _engine.ReadShopWindowOpen(out visible, out _);
        if (visibleKnown && !visible)
        {
            // shop id часто остаётся старым после закрытия. Перед движением один
            // раз всё равно шлём закрытие: если окна нет — это безвредно.
            if (_shopCloseAttempts == 0)
            {
                _engine.ClosePlayerShop();
                _shopCloseIssued = true;
                _shopClosedAtMs = _nowMs;
                _shopCloseAttempts = 1;
                _status = "закрываю окно лавки перед движением";
                return false;
            }
            if (_shopCloseIssued)
            {
                if (_nowMs - _shopClosedAtMs < _options.ShopCloseSettleMs)
                {
                    _status = "жду закрытия окна лавки";
                    return false;
                }
                _shopCloseIssued = false;
            }
            return true;
        }

        if (!_shopCloseIssued)
        {
            _engine.ClosePlayerShop();
            _shopCloseIssued = true;
            _shopClosedAtMs = _nowMs;
            _shopCloseAttempts = 1;
            _status = "закрываю лавку перед движением";
            return false;
        }
        if (_nowMs - _shopClosedAtMs < _options.ShopCloseSettleMs)
        {
            _status = "жду закрытия лавки";
            return false;
        }
        if (_shopCloseAttempts < 3)
        {
            _engine.ClosePlayerShop();
            _shopClosedAtMs = _nowMs;
            _shopCloseAttempts++;
            _status = "повторно закрываю лавку";
            return false;
        }
        if (visibleKnown)
        {
            Blocked("окно лавки не закрывается перед " + reason);
            return false;
        }
        _shopCloseIssued = false;
        _shopClosedAtMs = 0;
        _shopCloseAttempts = 0;
        return true;
    }

    private bool CheckPending()
    {
        if (!_pending.Active)
            return false;

        if (_nowMs >= _pending.DeadlineMs)
        {
            ExpirePending();
            return false;
        }

        bool ok = false;
        switch (_pending.Expected.Kind)
        {
            case ExpectedKind.NearPoint:
                RefreshPlayer(true);
                ok = _snapshot.Player.IsKnown &&
                     _snapshot.Player.Value.Position.DistanceXZ(_pending.Expected.Point) <=
                     _pending.Expected.Radius;
                break;
            case ExpectedKind.DialogOpened:
                RefreshDialog(true);
                ok = _snapshot.Dialog.IsKnown && _snapshot.Dialog.Value.Open &&
                     _snapshot.Dialog.Value.Options.Count > 0;
                if (ok)
                    _talkRetries = 0;
                break;
            case ExpectedKind.DialogChangedOrClosed:
                RefreshDialog(true);
                ok = _snapshot.Dialog.IsKnown &&
                     (!_snapshot.Dialog.Value.Open ||
                      _snapshot.Dialog.Value.Fingerprint != _pending.Expected.DialogFingerprint);
                break;
            case ExpectedKind.ShopReady:
                RefreshShop(true);
                ok = _snapshot.Shop.IsKnown && _snapshot.Shop.Value.Items.Count > 0 &&
                     _nowMs - _pending.SentAtMs >= 250;
                break;
            case ExpectedKind.BagIncreased:
                RefreshBag(true);
                ok = _snapshot.Bag.IsKnown &&
                     CountTid(_snapshot.Bag.Value.Items, _pending.Expected.Tid) >=
                     _pending.Expected.Count;
                break;
            case ExpectedKind.BagDecreased:
                RefreshBag(true);
                ok = _snapshot.Bag.IsKnown &&
                     JadeTotal(_snapshot, _memory, _snapshot.Player.Value.Level) + ColorCount <=
                     _pending.Expected.Count;
                break;
            case ExpectedKind.None:
                ok = true;
                break;
        }

        if (ok)
        {
            _pending.Active = false;
            _resyncStreak = 0;
        }
        return ok;
    }

    private void ExpirePending()
    {
        ActionKind kind = _pending.Kind;
        _pending.Active = false;
        if (kind == ActionKind.Talk && _talkRetries < 1)
        {
            // Диалог не открылся за talkTimeoutMs: почти всегда занятый клиент.
            // Мягкий повтор без CloseUi/Resync экономит круг «resync → подход».
            _talkRetries++;
            _pending = new PendingAction();
            _notBeforeMs = _nowMs + _options.TalkRetrySettleMs;
            _status = "повторяю разговор без resync";
            return;
        }
        if (kind == ActionKind.BuyItem || kind == ActionKind.OpenShop)
        {
            // Покупка/лавка не подтвердились: короткий TTL-карантин, политика
            // выберет следующего живого продавца.
            _memory.RejectCat(_txIntent.CatRoleId, _nowMs, _options.ShopRejectTtlMs, _epoch);
        }
        if (kind == ActionKind.OpenShop)
        {
            // Иначе старый shop id сломает открытие следующего кота.
            _engine.ClosePlayerShop();
        }
        Resync("истёк дедлайн действия " + ((int)kind).ToString(CultureInfo.InvariantCulture));
    }

    private void Resync(string reason)
    {
        _resyncStreak++;
        _pending = new PendingAction();
        _reuseShop = false;
        _shopReuseWaitUntilMs = 0;
        _talkRetries = 0;
        _shopClosedAtMs = 0;
        _shopCloseIssued = false;
        _shopCloseAttempts = 0;
        _tx = Tx.None;
        _step = TxStep.Start;
        _txPhase = 0;
        CloseUi();
        _engine.AbortAction();
        SetStage(Stage.Reconciling, "resync: " + reason);
        _notBeforeMs = _nowMs + _options.ResyncCooldownMs;
        if (_resyncStreak >= _options.MaxResyncs)
        {
            Blocked("слишком много resync подряд: " + reason);
        }
    }

    private void FinishTx(string status)
    {
        _pending = new PendingAction();
        _reuseShop = false;
        _shopReuseWaitUntilMs = 0;
        _talkRetries = 0;
        _shopClosedAtMs = 0;
        _shopCloseIssued = false;
        _shopCloseAttempts = 0;
        _tx = Tx.None;
        _step = TxStep.Start;
        _txPhase = 0;
        _resyncStreak = 0;
        SetStage(Stage.Reconciling, status);
        // CloseUi() только что отправил Escape: окно лавки закрывается асинхронно.
        _notBeforeMs = _nowMs + _options.ShopCloseSettleMs;
    }

    private void Done(string status)
    {
        _pending = new PendingAction();
        _tx = Tx.None;
        _probeAfterReward = false;
        _memory.DeliveryPending = false;
        _memory.DeliveryBagBefore = 0;
        _memory.DeliveryStartedAtMs = 0;
        _running = false;
        _stage = Stage.DoneToday;
        _memory.Stage = _stage;
        _status = status;
        SaveState();
    }

    private void ConfirmDelivered(string status)
    {
        _memory.DeliveredDayKey = _snapshot.DayKey.ToString(CultureInfo.InvariantCulture);
        _memory.DeliveredAtUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        _memory.RewardExpected = true;
        _memory.RewardClaimedToday = false;
        _memory.AcceptPending = false;
        _memory.AcceptUnverified = 0;
        _memory.AcceptedProvisional = false;
        _memory.DeliveryPending = false;
        _memory.DeliveryBagBefore = 0;
        _memory.DeliveryStartedAtMs = 0;
        CloseUi();
        SaveState();
        Done(status);
    }

    private void Blocked(string reason)
    {
        _pending = new PendingAction();
        _tx = Tx.None;
        _running = false;
        _stage = Stage.Blocked;
        _memory.Stage = _stage;
        _status = reason;
        SaveState();
    }

    // ── Транзакция: сверка состояния у стартового NPC ────────────────────────

    private void TickProbe()
    {
        JadeNpc? npc = _probeCheckDelivery
            ? JadeIds.DeliveryNpcForLevel(_snapshot.Player.Value.Level)
            : JadeIds.StartNpcForLevel(_snapshot.Player.Value.Level);
        if (npc == null)
        {
            Blocked(_probeCheckDelivery ? "NPC сдачи не задан" : "стартовый NPC не задан");
            return;
        }

        switch (_step)
        {
            case TxStep.Start:
                if (DialogFreshOpen)
                {
                    _step = TxStep.ReadDialog;
                    return;
                }
                _step = TxStep.MoveToNpc;
                return;

            case TxStep.MoveToNpc:
            {
                if (!EnsureShopClosedForMove("подхода к NPC"))
                    return;

                if (!ProbeResolveTarget(npc, out uint wid, out Vec3 point, out bool walking))
                {
                    _status = _probeCheckDelivery
                        ? "жду NPC сдачи для проверки списка задач"
                        : "жду появления стартового NPC";
                    _notBeforeMs = _nowMs + _options.RejectTtlMs;
                    if (!_probeCheckDelivery)
                        _tx = Tx.None;
                    return;
                }

                _txNpcWid = wid;
                _txNpcPoint = point;
                _txNpcWalking = walking;
                float npcDistance = _snapshot.Player.Value.Position.DistanceXZ(point);
                if (npcDistance <= _options.TalkRadius && !walking)
                {
                    _engine.StopMove();
                    _step = TxStep.Talk;
                    return;
                }

                if (!_probeCheckDelivery)
                {
                    if (_probeCandidateSinceMs == 0)
                    {
                        _probeCandidateSinceMs = _nowMs;
                        _probeLastDistance = float.MaxValue;
                    }
                    if (npcDistance < _probeLastDistance - 0.5f)
                    {
                        // Расстояние сокращается — это прогресс, таймаут заново.
                        _probeLastDistance = npcDistance;
                        _probeCandidateSinceMs = _nowMs;
                    }
                    ulong candidateTimeoutMs = npcDistance > 50.0f ? 30000UL : 6000UL;
                    bool timedOut = _nowMs - _probeCandidateSinceMs > candidateTimeoutMs &&
                                    npcDistance > _options.TalkRadius;
                    if (timedOut)
                    {
                        if (ProbeAdvanceCandidate())
                            return;
                        // Стартовый NPC ещё не достигнут: не угадываем этап по
                        // сумке, а повторяем подход к нему.
                        _probeCandidateIndex = 0;
                        _probeCandidateSinceMs = 0;
                        _probeLastDistance = float.MaxValue;
                        _status = "повторяю подход к стартовому NPC";
                        return;
                    }
                }

                if (walking)
                {
                    if (npcDistance > _options.TalkRadius)
                        _probeCandidateSinceMs = 0;
                    if (npcDistance <= _options.TalkRadius)
                    {
                        // Пришли в табличную точку, но NPC ещё не в снимке мира.
                        // Ждём появления настоящей копии, затем переразрешаем цель.
                        if (_probeCandidateSinceMs == 0)
                            _probeCandidateSinceMs = _nowMs;
                        _status = "на табличной точке — жду появления " + npc.Name;
                        if (_nowMs - _probeCandidateSinceMs < 2500)
                        {
                            _notBeforeMs = _nowMs + 250;
                            return;
                        }
                        _probeCandidates.Clear();
                        RefreshWorld(true);
                        if (ProbeResolveTarget(npc, out uint freshWid, out Vec3 freshPoint,
                                out bool freshWalking) && !freshWalking)
                        {
                            _txNpcWid = freshWid;
                            _txNpcPoint = freshPoint;
                            _txNpcWalking = false;
                            _probeCandidateSinceMs = 0;
                            _probeLastDistance = float.MaxValue;
                            _status = "NPC появился в мире — подхожу к " + npc.Name;
                        }
                        else
                        {
                            FinishProbeByBag();
                            return;
                        }
                    }
                }

                Vec3 approach = ApproachPoint(point,
                    _snapshot.Player.Value.Position, _options.TalkRadius);
                // Точка подхода уже сдвинута от NPC; ждём её с маленьким допуском,
                // иначе при 4.5–8 м до NPC ожидание «уже пришли» не двигает перса.
                SendMoveTo(approach, 1.0f, ExpectedKind.NearPoint);
                return;
            }

            case TxStep.Talk:
                if (DialogFreshOpen)
                {
                    _step = TxStep.ReadDialog;
                    return;
                }
                SendTalk(_txNpcWid);
                return;

            case TxStep.ReadDialog:
            {
                RefreshDialog(true);
                if (!_snapshot.Dialog.IsKnown || !_snapshot.Dialog.Value.Open)
                {
                    Resync(_probeCheckDelivery
                        ? "диалог NPC сдачи не открылся"
                        : "диалог стартового NPC не открылся");
                    return;
                }

                _memory.Reconciled = true;
                DialogView dialog = _snapshot.Dialog.Value;
                if (_probeCheckDelivery)
                {
                    if (_txPhase == 0)
                    {
                        DialogOption? task = FindKind(dialog, DialogKind.TaskMenu);
                        if (task == null)
                        {
                            CloseUi();
                            ClearDialogFact();
                            _probeCheckDelivery = false;
                            _memory.AcceptPending = false;
                            _memory.AcceptUnverified = 0;
                            SaveState();
                            Blocked("квест не активен: у NPC сдачи нет пункта «Задание»");
                            return;
                        }
                        _txOptionIndex = task.Index;
                        _txDialogFingerprint = dialog.Fingerprint;
                        if (!SendClick(_txOptionIndex, _txDialogFingerprint, false))
                            return;
                        _txPhase = 1;
                        _taskMenuClickedAtMs = _nowMs;
                        _taskMenuClicks = 0;
                        _step = TxStep.ClickTaskMenu;
                        return;
                    }
                    if (_txPhase == 1)
                    {
                        DialogOption? row = FindKind(dialog, DialogKind.TaskRowJade);
                        if (row != null)
                        {
                            CloseUi();
                            ClearDialogFact();
                            _probeCheckDelivery = false;
                            _memory.AcceptedProvisional = true;
                            _memory.AcceptPending = false;
                            _memory.AcceptUnverified = 0;
                            _memory.CompletedDayKey = "";
                            SaveState();
                            FinishTx("квест активен: в списке задач есть яшмовое задание");
                            return;
                        }
                        if (_nowMs - _taskMenuClickedAtMs < 3000)
                        {
                            _status = "жду загрузки списка задач";
                            _step = TxStep.ReadDialog;
                            return;
                        }
                        DialogOption? taskAgain = FindKind(dialog, DialogKind.TaskMenu);
                        if (taskAgain != null && _taskMenuClicks < 2)
                        {
                            _txOptionIndex = taskAgain.Index;
                            _txDialogFingerprint = dialog.Fingerprint;
                            if (!SendClick(_txOptionIndex, _txDialogFingerprint, false))
                                return;
                            _taskMenuClicks++;
                            _taskMenuClickedAtMs = _nowMs;
                            _step = TxStep.ClickTaskMenu;
                            return;
                        }
                        CloseUi();
                        ClearDialogFact();
                        _probeCheckDelivery = false;
                        _memory.AcceptPending = false;
                        SaveState();
                        TaskListMissing("источник: Probe");
                        return;
                    }
                    Resync("неожиданная фаза проверки списка задач");
                    return;
                }

                bool hasOffer = FindKind(dialog, DialogKind.QuestOffer) != null;
                bool hasReward = FindKind(dialog, DialogKind.Reward) != null ||
                                 FindKind(dialog, DialogKind.QuestOrReward) != null;
                bool hasTaskMenu = FindKind(dialog, DialogKind.TaskMenu) != null;
                if (!hasOffer && !hasReward && !hasTaskMenu)
                {
                    if (DialogStillLoading)
                    {
                        _status = "жду загрузки пунктов диалога";
                        _notBeforeMs = _nowMs + 250;
                        return;
                    }
                    if (_probeAfterReward)
                    {
                        _probeAfterReward = false;
                        ClearDialogFact();
                        _pending = new PendingAction();
                        Done("награда получена — нового квеста нет");
                        return;
                    }
                    // Вчерашняя награда уже забрана, а оффера нет: у активного
                    // квеста диалог содержит только «До встречи». Считаем квест
                    // активным и идём по сумке.
                    if (_memory.RewardClaimedToday)
                    {
                        _memory.AcceptedProvisional = true;
                        _memory.Reconciled = true;
                        _memory.AcceptPending = false;
                        _memory.AcceptUnverified = 0;
                        SaveState();
                        CloseUi();
                        ClearDialogFact();
                        _pending = new PendingAction();
                        FinishTx("квест активен: награда забрана, оффера нет");
                        return;
                    }
                    // Копий стартового NPC несколько. Пустой диалог у одной копии
                    // — не доказательство. Пробуем следующую, затем список задач.
                    if (_txNpcWid != 0)
                        _memory.RejectNpc(_txNpcWid, _nowMs, _options.RejectTtlMs, _epoch);
                    CloseUi();
                    ClearDialogFact();
                    _pending = new PendingAction();
                    if (ProbeAdvanceCandidate())
                        return;
                    FinishProbeByBag();
                    return;
                }

                FinishTx("состояние квеста прочитано");
                return;
            }

            case TxStep.ClickTaskMenu:
                _txPhase = 1;
                _step = TxStep.ReadDialog;
                return;

            default:
                _step = TxStep.ReadDialog;
                return;
        }
    }

    // ── Транзакция: взятие квеста ────────────────────────────────────────────

    private void SetTakeStep(TxStep next)
    {
        if (_step != next)
            _step = next;
    }

    private void TickTakeQuest()
    {
        _probeAfterReward = false;
        JadeNpc? npc = JadeIds.StartNpcForLevel(_snapshot.Player.Value.Level);
        if (npc == null)
        {
            Blocked("стартовый NPC не задан");
            return;
        }

        switch (_step)
        {
            case TxStep.Start:
                if (DialogFreshOpen)
                {
                    SetTakeStep(TxStep.ReadDialog);
                    _txPhase = 0;
                    return;
                }
                SetTakeStep(TxStep.MoveToNpc);
                return;

            case TxStep.MoveToNpc:
            {
                if (!EnsureShopClosedForMove("подхода к NPC"))
                    return;

                if (!ResolveNpc(npc, out uint wid, out Vec3 point, out bool walking))
                {
                    _status = "жду стартового NPC";
                    _notBeforeMs = _nowMs + _options.RejectTtlMs;
                    _tx = Tx.None;
                    return;
                }

                _txNpcWid = wid;
                _txNpcPoint = point;
                _txNpcWalking = walking;
                float npcDistance = _snapshot.Player.Value.Position.DistanceXZ(point);
                if (npcDistance <= _options.TalkRadius && !walking)
                {
                    _engine.StopMove();
                    SetTakeStep(TxStep.Talk);
                    return;
                }

                if (walking && npcDistance <= _options.TalkRadius)
                {
                    if (_txNpcWaitSince == 0)
                        _txNpcWaitSince = _nowMs;
                    _status = "на табличной точке — жду появления " + npc.Name;
                    if (_nowMs - _txNpcWaitSince < 2500)
                    {
                        _notBeforeMs = _nowMs + 250;
                        return;
                    }
                    if (ResolveNpc(npc, out uint freshWid, out Vec3 freshPoint,
                            out bool freshWalking) && !freshWalking)
                    {
                        _txNpcWid = freshWid;
                        _txNpcPoint = freshPoint;
                        _txNpcWalking = false;
                        _status = "NPC появился в мире — подхожу к " + npc.Name;
                    }
                    else
                    {
                        Resync("NPC не появился у табличной точки: " + npc.Name);
                        return;
                    }
                }

                Vec3 approach = ApproachPoint(point,
                    _snapshot.Player.Value.Position, _options.TalkRadius);
                // Точка подхода уже сдвинута от NPC; ждём её с маленьким допуском,
                // иначе при 4.5–8 м до NPC ожидание «уже пришли» не двигает перса.
                SendMoveTo(approach, 1.0f, ExpectedKind.NearPoint);
                return;
            }

            case TxStep.Talk:
                if (DialogFreshOpen)
                {
                    SetTakeStep(TxStep.ReadDialog);
                    _txPhase = 0;
                    return;
                }
                SendTalk(_txNpcWid);
                return;

            case TxStep.ReadDialog:
            {
                RefreshDialog(true);
                if (!_snapshot.Dialog.IsKnown || !_snapshot.Dialog.Value.Open)
                {
                    Resync("диалог закрылся во время взятия");
                    return;
                }

                _memory.Reconciled = true;
                DialogView dialog = _snapshot.Dialog.Value;
                if (_txPhase == 0)
                {
                    DialogOption? offer = FindKind(dialog, DialogKind.QuestOffer);
                    if (offer == null)
                    {
                        if (DialogStillLoading)
                        {
                            _status = "жду загрузки предложения квеста";
                            _notBeforeMs = _nowMs + 250;
                            return;
                        }
                        // Копия NPC может быть не той (другой уровень/район).
                        if (_txNpcWid != 0)
                        {
                            _memory.RejectNpc(_txNpcWid, _nowMs, _options.RejectTtlMs,
                                _epoch);
                        }
                        CloseUi();
                        ClearDialogFact();
                        FinishTx("в диалоге нет точного пункта взятия");
                        return;
                    }
                    _txOptionIndex = offer.Index;
                    _txDialogFingerprint = dialog.Fingerprint;
                    if (!SendClick(_txOptionIndex, _txDialogFingerprint, false))
                        return;
                    _txPhase = 1;
                    SetTakeStep(TxStep.ClickTaskMenu);
                    return;
                }
                if (_txPhase == 1)
                {
                    DialogOption? confirm = FindKind(dialog, DialogKind.Confirm);
                    if (confirm == null)
                    {
                        // Окно могло закрыться сразу после выбора — проверим трекер.
                        _txPhase = 2;
                        SetTakeStep(TxStep.VerifyTake);
                        _txStageAtMs = _nowMs;
                        return;
                    }
                    _txOptionIndex = confirm.Index;
                    _txDialogFingerprint = dialog.Fingerprint;
                    if (!SendClick(_txOptionIndex, _txDialogFingerprint, true))
                        return;
                    _txPhase = 2;
                    SetTakeStep(TxStep.ClickConfirm);
                    return;
                }
                Resync("неожиданная фаза диалога взятия");
                return;
            }

            case TxStep.ClickTaskMenu:
                _txPhase = 1;
                SetTakeStep(TxStep.ReadDialog);
                return;

            case TxStep.ClickConfirm:
                _txPhase = 2;
                SetTakeStep(TxStep.VerifyTake);
                _txStageAtMs = _nowMs;
                return;

            case TxStep.VerifyTake:
            {
                if (_nowMs - _txStageAtMs < _options.AcceptConfirmMs)
                {
                    _status = "жду подтверждения взятия квеста";
                    return;
                }
                RefreshQuest(true);
                if (_snapshot.Quest.IsKnown && _snapshot.Quest.Value.Verified &&
                    (_snapshot.Quest.Value.Phase == QuestPhase.Accepted ||
                     _snapshot.Quest.Value.Phase == QuestPhase.JadesDelivered))
                {
                    _memory.AcceptPending = false;
                    _memory.AcceptUnverified = 0;
                    _memory.AcceptedProvisional = false;
                    _memory.CompletedDayKey = "";
                    _probeAttempts = 0;
                    SaveState();
                    FinishTx("квест подтверждён трекером");
                    return;
                }
                RefreshDialog(true);
                if (_snapshot.Dialog.IsKnown && _snapshot.Dialog.Value.Open &&
                    FindKind(_snapshot.Dialog.Value, DialogKind.QuestOffer) != null)
                {
                    Resync("взятие не применилось: пункт квеста остался");
                    return;
                }
                // Диалог закрылся/пункт исчез после точного клика, но трекер
                // молчит. Считаем взятие предварительным: идём покупать, а
                // сдачу подтвердит список задач/сумка.
                _memory.AcceptPending = false;
                _memory.AcceptedProvisional = true;
                _memory.CompletedDayKey = "";
                SaveState();
                FinishTx("взятие по диалогу (трекер недоступен) — продолжаю");
                return;
            }

            default:
                Resync("неизвестный шаг взятия");
                return;
        }
    }

    // ── Транзакция: покупка яшмы ─────────────────────────────────────────────

    private void TickBuy()
    {
        switch (_step)
        {
            case TxStep.Start:
                if (_txIntent.CatRoleId == 0)
                {
                    FinishTx("кот не выбран");
                    return;
                }
                if (_snapshot.Dialog.IsKnown && _snapshot.Dialog.Value.Open)
                    CloseUi();
                _shopClosedAtMs = 0;
                _step = TxStep.MoveToNpc;
                return;

            case TxStep.MoveToNpc:
            {
                if (!EnsureShopClosedForMove("движения к коту"))
                    return;

                if (!_snapshot.Player.IsKnown)
                {
                    _status = "позиция персонажа неизвестна";
                    return;
                }

                if (_snapshot.Player.Value.Position.DistanceXZ(_txIntent.CatPosition) <=
                    _options.CatArriveRadius)
                {
                    _engine.StopMove();
                    _step = TxStep.OpenShop;
                    return;
                }

                Vec3 approach = ApproachPoint(_txIntent.CatPosition,
                    _snapshot.Player.Value.Position, _options.CatArriveRadius);
                SendMoveTo(approach, _options.CatArriveRadius, ExpectedKind.NearPoint);
                return;
            }

            case TxStep.OpenShop:
            {
                float catDistance = _snapshot.Player.IsKnown
                    ? _snapshot.Player.Value.Position.DistanceXZ(_txIntent.CatPosition)
                    : 0.0f;
                if (catDistance > _options.CatArriveRadius + 0.5f)
                {
                    // Персонажа оттолкнуло/отвело: сначала снова подходим.
                    _step = TxStep.MoveToNpc;
                    _shopClosedAtMs = 0;
                    _shopCloseIssued = false;
                    return;
                }
                if (_shopClosedAtMs != 0)
                {
                    if (_nowMs - _shopClosedAtMs < _options.ShopCloseSettleMs)
                    {
                        _status = "жду закрытия старой лавки";
                        return;
                    }
                    _shopClosedAtMs = 0;
                }

                bool shopIdRead = _engine.ReadShopId(out uint currentShopId, out _);
                if (!_shopCloseIssued && shopIdRead && currentShopId != 0)
                {
                    // Закрываем только реально открытую лавку. Если shop id == 0,
                    // Escape не нужен: пакет закрытия мог погасить новую лавку.
                    _engine.ClosePlayerShop();
                    _shopCloseIssued = true;
                    _shopClosedAtMs = _nowMs;
                    _status = "закрываю старую лавку";
                    return;
                }

                if (!SendOpenShop(_txIntent.CatRoleId))
                    return;
                _step = TxStep.WaitShop;
                return;
            }

            case TxStep.WaitShop:
                _step = TxStep.VerifyShop;
                return;

            case TxStep.VerifyShop:
            {
                if (_txIntent.MaxPrice == 0)
                {
                    _memory.RejectCat(_txIntent.CatRoleId, _nowMs, _options.ShopRejectTtlMs,
                        _epoch);
                    CloseUi();
                    FinishTx("нет потолка цены — покупка отменена");
                    return;
                }

                RefreshShop(true);
                if (!_snapshot.Shop.IsKnown || _snapshot.Shop.Value.Items.Count == 0)
                {
                    // После покупки в той же лавке чтение сначала видит изменившееся
                    // количество. Не отправляем кота в карантин на первом снимке.
                    if (_nowMs < _shopReuseWaitUntilMs)
                    {
                        _status = "жду стабилизации лавки";
                        return;
                    }
                    _memory.RejectCat(_txIntent.CatRoleId, _nowMs, _options.ShopRejectTtlMs,
                        _epoch);
                    CloseUi();
                    FinishTx("лавка кота не прочитана — беру другого");
                    return;
                }
                _shopReuseWaitUntilMs = 0;

                ShopItemView? cheapest = null;
                foreach (ShopItemView item in _snapshot.Shop.Value.Items)
                {
                    if (item.Tid != _txIntent.Tid || item.Count == 0 || !item.SlotKnown ||
                        item.Price == 0)
                    {
                        continue;
                    }
                    if (item.Price <= _txIntent.MaxPrice &&
                        (cheapest == null || item.Price < cheapest.Price))
                    {
                        cheapest = item;
                    }
                }

                if (cheapest == null)
                {
                    _memory.WrongMarketCats++;
                    _memory.RejectCat(_txIntent.CatRoleId, _nowMs,
                        _options.DataMismatchRejectTtlMs, _epoch);
                    CloseUi();
                    FinishTx("в лавке нет нужной яшмы по цене не выше " +
                             _txIntent.MaxPrice.ToString(CultureInfo.InvariantCulture));
                    return;
                }

                _txItem = new ShopItemView
                {
                    Tid = cheapest.Tid,
                    Price = cheapest.Price,
                    Count = cheapest.Count,
                    Slot = cheapest.Slot,
                    SlotKnown = cheapest.SlotKnown,
                };
                _memory.NoteVerifiedCat(_txIntent.CatRoleId);
                RefreshBag(true);
                _txBagBefore = CountTid(_snapshot.Bag.Value.Items, _txItem.Tid);
                _step = TxStep.Buy;
                return;
            }

            case TxStep.Buy:
                if (!SendBuy(_txItem))
                    return;
                _step = TxStep.WaitBag;
                return;

            case TxStep.WaitBag:
                if (_reuseShop)
                {
                    WaitBagInReusedShop();
                    return;
                }

                RefreshBag(true);
                if (_snapshot.Bag.IsKnown &&
                    CountTid(_snapshot.Bag.Value.Items, _txItem.Tid) > _txBagBefore)
                {
                    _resyncStreak = 0;
                    SaveState();
                    _reuseShop = true;
                    _shopReuseWaitUntilMs = _nowMs + _options.ShopReuseGraceMs;
                    _status = "ищу следующую яшму в этой лавке";
                    return;
                }
                // Сумка не подтвердила покупку: короткий TTL, чтобы быстро
                // перейти к следующему коту.
                _memory.RejectCat(_txIntent.CatRoleId, _nowMs, _options.ShopRejectTtlMs,
                    _epoch);
                Resync("сумка не подтвердила покупку");
                return;

            default:
                Resync("неизвестный шаг покупки");
                return;
        }
    }

    private void WaitBagInReusedShop()
    {
        // Лавка осталась открытой после покупки. Дожидаемся стабильного снимка
        // без Sleep и ищем в ней следующий нужный цвет.
        RefreshShop(true);
        if (!_snapshot.Shop.IsKnown || _snapshot.Shop.Value.Items.Count == 0)
        {
            if (_nowMs < _shopReuseWaitUntilMs)
            {
                _status = "жду стабилизации лавки";
                return;
            }
            _reuseShop = false;
            _shopReuseWaitUntilMs = 0;
            _memory.RejectCat(_txIntent.CatRoleId, _nowMs, _options.ShopRejectTtlMs, _epoch);
            CloseUi();
            FinishTx("лавка не стабилизировалась после покупки");
            return;
        }

        RefreshBag(true);
        ShopItemView? next = null;
        int nextColor = -1;
        uint nextCap = 0;
        int level = JadeLevel;
        for (int color = 0; color < ColorCount; color++)
        {
            uint tid = TidForColor(_memory, _snapshot.Player.Value.Level, color);
            if (tid == 0 || !_snapshot.Bag.IsKnown ||
                CountTid(_snapshot.Bag.Value.Items, tid) != 0)
            {
                continue;
            }
            // В открытой лавке действует та же маска цветов, что и в политике:
            // выключенный цвет не докупаем даже по пути.
            if ((_options.AllowedColorMask & (1u << color)) == 0)
                continue;
            uint cap = PriceCapFor(_options, _memory.Plan.Items[color], level);
            if (cap == 0)
                continue;

            foreach (ShopItemView item in _snapshot.Shop.Value.Items)
            {
                if (item.Tid != tid || item.Count == 0 || !item.SlotKnown ||
                    item.Price == 0 || item.Price > cap)
                {
                    continue;
                }
                if (next == null || item.Price < next.Price)
                {
                    next = item;
                    nextColor = color;
                    nextCap = cap;
                }
            }
            if (next != null)
                break;
        }

        if (next != null)
        {
            string nextAction = "Беру " + JadeIds.ColorAccusative((JadeColor)nextColor) +
                                " яшму " + JadeLevel.ToString(CultureInfo.InvariantCulture) +
                                " ур. в этой же лавке";
            _txIntent.Tid = next.Tid;
            _txIntent.ColorIndex = nextColor;
            _txIntent.MaxPrice = nextCap;
            _txIntent.Detail = nextAction;
            _reuseShop = false;
            _step = TxStep.VerifyShop;
            return;
        }

        _reuseShop = false;
        _shopReuseWaitUntilMs = 0;
        CloseUi();
        FinishTx("в этой лавке больше нет нужных яшм");
    }

    // ── Транзакция: сдача яшмы ───────────────────────────────────────────────

    private void TickDeliver()
    {
        JadeNpc? npc = JadeIds.DeliveryNpcForLevel(_snapshot.Player.Value.Level);
        if (npc == null)
        {
            Blocked("не задан промежуточный NPC");
            return;
        }

        switch (_step)
        {
            case TxStep.Start:
                RefreshBag(true);
                if (!_snapshot.Bag.IsKnown)
                {
                    Resync("сумка не прочитана — сдача отложена");
                    return;
                }
                if (!HasAllJades())
                {
                    uint total = JadeTotal(_snapshot, _memory, _snapshot.Player.Value.Level);
                    if (_memory.DeliveryPending &&
                        _memory.DeliveryBagBefore >= ColorCount &&
                        total + ColorCount <= _memory.DeliveryBagBefore)
                    {
                        // Клики сдачи уже уходили, яшмы из сумки исчезли: сервер
                        // принял сдачу, окно подтверждения мы не поймали.
                        ConfirmDelivered("яшма сдана — подтверждено исчезновением из сумки");
                        return;
                    }
                    if (_snapshot.Bag.Value.Items.Count == 0 &&
                        _snapshot.Bag.Value.Capacity > 0 && !_memory.DeliveryPending)
                    {
                        Resync("сумка подозрительно пуста — перечитываю");
                        return;
                    }
                    Blocked("сдача без 5 яшм запрещена");
                    return;
                }
                if (_memory.DeliveryPending)
                {
                    // Предыдущая попытка ещё может примениться на сервере. Сумму
                    // до кликов обновим ниже.
                    _memory.DeliveryBagBefore =
                        JadeTotal(_snapshot, _memory, _snapshot.Player.Value.Level);
                }
                _txBagBefore = JadeTotal(_snapshot, _memory, _snapshot.Player.Value.Level);
                if (DialogFreshOpen)
                {
                    _step = TxStep.ReadDialog;
                    _txPhase = 0;
                    return;
                }
                _step = TxStep.MoveToNpc;
                return;

            case TxStep.MoveToNpc:
            {
                if (!EnsureShopClosedForMove("сдачи"))
                    return;

                if (!ResolveNpc(npc, out uint wid, out Vec3 point, out bool walking))
                {
                    _status = "жду торговца";
                    _notBeforeMs = _nowMs + _options.RejectTtlMs;
                    _tx = Tx.None;
                    return;
                }
                _txNpcWid = wid;
                _txNpcPoint = point;
                _txNpcWalking = walking;
                float npcDistance = _snapshot.Player.Value.Position.DistanceXZ(point);
                if (npcDistance <= _options.TalkRadius && !walking)
                {
                    _engine.StopMove();
                    _step = TxStep.Talk;
                    return;
                }

                if (walking && npcDistance <= _options.TalkRadius)
                {
                    if (_txNpcWaitSince == 0)
                        _txNpcWaitSince = _nowMs;
                    if (_nowMs - _txNpcWaitSince > 15000)
                    {
                        Resync("торговец не появился в снимке мира");
                        return;
                    }
                    _status = "жду появления " + npc.Name;
                    _notBeforeMs = _nowMs + 500;
                    return;
                }

                Vec3 approach = ApproachPoint(point,
                    _snapshot.Player.Value.Position, _options.TalkRadius);
                // Точка подхода уже сдвинута от NPC; ждём её с маленьким допуском,
                // иначе при 4.5–8 м до NPC ожидание «уже пришли» не двигает перса.
                SendMoveTo(approach, 1.0f, ExpectedKind.NearPoint);
                return;
            }

            case TxStep.Talk:
                if (DialogFreshOpen)
                {
                    _step = TxStep.ReadDialog;
                    _txPhase = 0;
                    return;
                }
                SendTalk(_txNpcWid);
                return;

            case TxStep.ReadDialog:
            {
                RefreshDialog(true);
                if (!_snapshot.Dialog.IsKnown || !_snapshot.Dialog.Value.Open)
                {
                    Resync("диалог торговца закрылся");
                    return;
                }

                _memory.Reconciled = true;
                DialogView dialog = _snapshot.Dialog.Value;
                if (_txPhase == 0)
                {
                    DialogOption? task = FindKind(dialog, DialogKind.TaskMenu);
                    if (task == null)
                    {
                        if (DialogStillLoading)
                        {
                            _status = "жду загрузки пункта «Задание»";
                            _notBeforeMs = _nowMs + 250;
                            return;
                        }
                        _memory.AcceptUnverified++;
                        _memory.AcceptedProvisional = false;
                        CloseUi();
                        ClearDialogFact();
                        SaveState();
                        FinishTx("в диалоге нет точного пункта «Задание»");
                        return;
                    }
                    _txOptionIndex = task.Index;
                    _txDialogFingerprint = dialog.Fingerprint;
                    if (!SendClick(_txOptionIndex, _txDialogFingerprint, false))
                        return;
                    _txPhase = 1;
                    _taskMenuClickedAtMs = _nowMs;
                    _taskMenuClicks = 0;
                    _step = TxStep.ClickTaskMenu;
                    return;
                }
                if (_txPhase == 1)
                {
                    DialogOption? row = FindKind(dialog, DialogKind.TaskRowJade);
                    if (row == null)
                    {
                        // После клика по «Заданию» список приходит не мгновенно:
                        // несколько тиков окно ещё показывает старые пункты.
                        if (_nowMs - _taskMenuClickedAtMs < 3000)
                        {
                            _status = "жду загрузки списка задач";
                            _step = TxStep.ReadDialog;
                            return;
                        }
                        DialogOption? taskAgain = FindKind(dialog, DialogKind.TaskMenu);
                        if (taskAgain != null && _taskMenuClicks < 2)
                        {
                            _txOptionIndex = taskAgain.Index;
                            _txDialogFingerprint = dialog.Fingerprint;
                            if (!SendClick(_txOptionIndex, _txDialogFingerprint, false))
                                return;
                            _taskMenuClicks++;
                            _taskMenuClickedAtMs = _nowMs;
                            _step = TxStep.ClickTaskMenu;
                            return;
                        }

                        RefreshBag(true);
                        if (!_snapshot.Bag.IsKnown)
                        {
                            Resync("сумка не прочитана — сдача не подтверждена");
                            return;
                        }
                        uint total = JadeTotal(_snapshot, _memory,
                            _snapshot.Player.Value.Level);
                        if (_memory.DeliveryPending &&
                            _memory.DeliveryBagBefore >= ColorCount &&
                            total + ColorCount <= _memory.DeliveryBagBefore)
                        {
                            ConfirmDelivered(
                                "яшма ушла после клика по заданию — сдача подтверждена");
                            return;
                        }
                        if (total + ColorCount <= _txBagBefore)
                        {
                            ConfirmDelivered(
                                "яшма ушла во время списка задач — сдача подтверждена");
                            return;
                        }
                        TaskListMissing("сдача");
                        return;
                    }

                    _txBagBefore = JadeTotal(_snapshot, _memory,
                        _snapshot.Player.Value.Level);
                    _txOptionIndex = row.Index;
                    _txDialogFingerprint = dialog.Fingerprint;
                    if (!SendClick(_txOptionIndex, _txDialogFingerprint, false))
                        return;
                    _txPhase = 2;
                    _txStageAtMs = _nowMs;
                    _step = TxStep.ClickTaskRow;
                    if (!_memory.DeliveryPending)
                        _memory.DeliveryStartedAtMs = _nowMs;
                    _memory.DeliveryPending = true;
                    _memory.DeliveryBagBefore = _txBagBefore;
                    SaveState();
                    return;
                }
                if (_txPhase == 2)
                {
                    DialogOption? confirm = FindKind(dialog, DialogKind.Confirm);
                    if (confirm == null)
                    {
                        // Живой клиент показывает подтверждение сдачи не сразу:
                        // между списком задач и окном «Хорошо» окно NPC успевает
                        // на миг закрыться. Ждём весь срок подтверждения, а не 2 с.
                        if (_nowMs - _txStageAtMs < _options.DeliverConfirmTimeoutMs)
                        {
                            _status = "жду окна подтверждения сдачи";
                            _step = TxStep.ReadDialog;
                            return;
                        }
                        RefreshBag(true);
                        if (_snapshot.Bag.IsKnown)
                        {
                            uint total = JadeTotal(_snapshot, _memory,
                                _snapshot.Player.Value.Level);
                            if (_memory.DeliveryPending &&
                                _memory.DeliveryBagBefore >= ColorCount &&
                                total + ColorCount <= _memory.DeliveryBagBefore)
                            {
                                ConfirmDelivered(
                                    "яшма сдана — подтверждение не появилось, сумка опустела");
                                return;
                            }
                            if (_txBagBefore >= ColorCount &&
                                total + ColorCount <= _txBagBefore)
                            {
                                ConfirmDelivered(
                                    "яшма сдана — подтверждение не появилось, сумка опустела");
                                return;
                            }
                        }
                        Resync("нет точного пункта подтверждения сдачи");
                        return;
                    }

                    if (_txBagBefore == 0)
                    {
                        _txBagBefore = JadeTotal(_snapshot, _memory,
                            _snapshot.Player.Value.Level);
                    }
                    _txOptionIndex = confirm.Index;
                    _txDialogFingerprint = dialog.Fingerprint;
                    if (!SendClick(_txOptionIndex, _txDialogFingerprint, true))
                        return;
                    _txPhase = 3;
                    _step = TxStep.ClickConfirm;
                    if (!_memory.DeliveryPending)
                        _memory.DeliveryStartedAtMs = _nowMs;
                    _memory.DeliveryPending = true;
                    _memory.DeliveryBagBefore = _txBagBefore;
                    SaveState();
                    // Ждём не смену окна, а уменьшение суммы яшмы.
                    _pending.Expected.Kind = ExpectedKind.BagDecreased;
                    _pending.Expected.Count = _txBagBefore;
                    return;
                }
                Resync("неожиданная фаза диалога сдачи");
                return;
            }

            case TxStep.ClickTaskMenu:
                _txPhase = 1;
                _step = TxStep.ReadDialog;
                return;

            case TxStep.ClickTaskRow:
                _txPhase = 2;
                _step = TxStep.ReadDialog;
                return;

            case TxStep.ClickConfirm:
                _txPhase = 3;
                _step = TxStep.WaitBag;
                return;

            case TxStep.WaitBag:
                RefreshBag(true);
                if (_snapshot.Bag.IsKnown &&
                    JadeTotal(_snapshot, _memory, _snapshot.Player.Value.Level) +
                        ColorCount <= _txBagBefore)
                {
                    ConfirmDelivered("яшма сдана — награда ждёт");
                    return;
                }
                Resync("яшма не ушла из сумки — сдача не подтверждена");
                return;

            default:
                Resync("неизвестный шаг сдачи");
                return;
        }
    }

    // ── Транзакция: получение награды ────────────────────────────────────────

    private void TickClaim()
    {
        JadeNpc? npc = JadeIds.StartNpcForLevel(_snapshot.Player.Value.Level);
        if (npc == null)
        {
            Blocked("стартовый NPC не задан");
            return;
        }

        switch (_step)
        {
            case TxStep.Start:
                if (DialogFreshOpen)
                {
                    _step = TxStep.ReadDialog;
                    _txPhase = 0;
                    return;
                }
                _step = TxStep.MoveToNpc;
                return;

            case TxStep.MoveToNpc:
            {
                if (!EnsureShopClosedForMove("получения награды"))
                    return;

                if (!ResolveNpc(npc, out uint wid, out Vec3 point, out bool walking))
                {
                    _status = "жду стартового NPC";
                    _notBeforeMs = _nowMs + _options.RejectTtlMs;
                    _tx = Tx.None;
                    return;
                }
                _txNpcWid = wid;
                _txNpcPoint = point;
                _txNpcWalking = walking;
                float npcDistance = _snapshot.Player.Value.Position.DistanceXZ(point);
                if (npcDistance <= _options.TalkRadius && !walking)
                {
                    _engine.StopMove();
                    _step = TxStep.Talk;
                    return;
                }

                if (walking && npcDistance <= _options.TalkRadius)
                {
                    if (_txNpcWaitSince == 0)
                        _txNpcWaitSince = _nowMs;
                    if (_nowMs - _txNpcWaitSince > 15000)
                    {
                        Resync("NPC не появился в снимке мира");
                        return;
                    }
                    _status = "жду появления " + npc.Name;
                    _notBeforeMs = _nowMs + 500;
                    return;
                }

                Vec3 approach = ApproachPoint(point,
                    _snapshot.Player.Value.Position, _options.TalkRadius);
                // Точка подхода уже сдвинута от NPC; ждём её с маленьким допуском,
                // иначе при 4.5–8 м до NPC ожидание «уже пришли» не двигает перса.
                SendMoveTo(approach, 1.0f, ExpectedKind.NearPoint);
                return;
            }

            case TxStep.Talk:
                if (DialogFreshOpen)
                {
                    _step = TxStep.ReadDialog;
                    _txPhase = 0;
                    return;
                }
                SendTalk(_txNpcWid);
                return;

            case TxStep.ReadDialog:
            {
                RefreshDialog(true);
                if (!_snapshot.Dialog.IsKnown)
                {
                    Resync("диалог награды не читается");
                    return;
                }
                if (_snapshot.Dialog.Value.Open)
                    _memory.Reconciled = true;

                DialogView dialog = _snapshot.Dialog.Value;
                if (_txPhase == 0)
                {
                    DialogOption? reward = FindKind(dialog, DialogKind.Reward);
                    if (reward == null)
                        reward = FindKind(dialog, DialogKind.QuestOrReward);
                    if (reward == null)
                    {
                        if (DialogStillLoading)
                        {
                            _status = "жду загрузки пункта награды";
                            _notBeforeMs = _nowMs + 250;
                            return;
                        }
                        RefreshQuest(true);
                        bool completed = _snapshot.Quest.IsKnown &&
                                         _snapshot.Quest.Value.Verified &&
                                         (_snapshot.Quest.Value.Phase == QuestPhase.Completed ||
                                          _snapshot.Quest.Value.Phase == QuestPhase.None);
                        if (completed)
                        {
                            _memory.CompletedDayKey =
                                _snapshot.DayKey.ToString(CultureInfo.InvariantCulture);
                            _memory.RewardExpected = false;
                            _memory.RewardClaimedToday = true;
                            SaveState();
                            Done("награда уже получена");
                            return;
                        }
                        // Окно закрылось/пункта нет — это НЕ доказательство выдачи.
                        if (_txNpcWid != 0)
                        {
                            // Возможно, одноимённая копия без награды.
                            _memory.RejectNpc(_txNpcWid, _nowMs, _options.RejectTtlMs,
                                _epoch);
                        }
                        _status = "пункта награды пока нет";
                        // Окно этой копии не закрываем молча: иначе следующий заход
                        // снова прочитает его и никогда не дойдёт до другой копии.
                        CloseUi();
                        ClearDialogFact();
                        _tx = Tx.None;
                        _step = TxStep.Start;
                        _notBeforeMs = _nowMs + _options.ResyncCooldownMs;
                        return;
                    }
                    _txOptionIndex = reward.Index;
                    _txDialogFingerprint = dialog.Fingerprint;
                    if (!SendClick(_txOptionIndex, _txDialogFingerprint, true))
                        return;
                    _txPhase = 1;
                    _step = TxStep.ClickTaskMenu;
                    return;
                }
                if (_txPhase == 1)
                {
                    DialogOption? confirm = FindConfirm(dialog);
                    if (confirm != null)
                    {
                        _txOptionIndex = confirm.Index;
                        _txDialogFingerprint = dialog.Fingerprint;
                        if (!SendClick(_txOptionIndex, _txDialogFingerprint, true))
                            return;
                        _txPhase = 2;
                        _step = TxStep.ClickConfirm;
                        return;
                    }
                    _txPhase = 2;
                    _step = TxStep.VerifyClaim;
                    _txStageAtMs = _nowMs;
                    return;
                }
                Resync("неожиданная фаза диалога награды");
                return;
            }

            case TxStep.ClickTaskMenu:
                _txPhase = 1;
                _step = TxStep.ReadDialog;
                return;

            case TxStep.ClickConfirm:
                _txPhase = 2;
                _step = TxStep.VerifyClaim;
                _txStageAtMs = _nowMs;
                return;

            case TxStep.VerifyClaim:
            {
                if (_nowMs - _txStageAtMs < _options.RewardConfirmMs)
                {
                    _status = "проверяю выдачу награды";
                    return;
                }
                RefreshDialog(true);
                if (_snapshot.Dialog.IsKnown && _snapshot.Dialog.Value.Open)
                {
                    DialogOption? still =
                        FindKind(_snapshot.Dialog.Value, DialogKind.Reward);
                    if (still == null)
                        still = FindKind(_snapshot.Dialog.Value, DialogKind.QuestOrReward);
                    if (still != null)
                    {
                        Resync("пункт награды остался в окне");
                        return;
                    }
                    // Поздняя страница-подтверждение: не отмечаем успех, пока её
                    // не закрыли.
                    DialogOption? confirm =
                        FindConfirm(_snapshot.Dialog.Value);
                    if (confirm != null)
                    {
                        _txOptionIndex = confirm.Index;
                        _txDialogFingerprint = _snapshot.Dialog.Value.Fingerprint;
                        if (!SendClick(_txOptionIndex, _txDialogFingerprint, true))
                            return;
                        _txPhase = 2;
                        _step = TxStep.ClickConfirm;
                        return;
                    }
                }

                RefreshQuest(true);
                _memory.RewardExpected = false;
                _memory.RewardClaimedToday = true;
                _memory.AcceptPending = false;
                _memory.AcceptUnverified = 0;
                _memory.AcceptedProvisional = false;
                _memory.CompletedDayKey = "";
                _memory.Reconciled = false;
                _probeAfterReward = true;
                CloseUi();
                _tx = Tx.None;
                _step = TxStep.Start;
                _resyncStreak = 0;
                SetStage(Stage.Reconciling, "награда получена — проверяю новый квест");
                _notBeforeMs = _nowMs + 5000;
                SaveState();
                return;
            }

            default:
                Resync("неизвестный шаг награды");
                return;
        }
    }

    // ── Вспомогательные методы ───────────────────────────────────────────────

    private bool DialogFreshOpen =>
        _snapshot.Dialog.IsFresh(_nowMs, _options.DialogTtlMs, _epoch) &&
        _snapshot.Dialog.Value.Open;

    // Клиент сначала показывает один пункт «До встречи», а строку задания/награды
    // добавляет через мгновение. В это окно нельзя решать «предложения нет».
    private bool DialogStillLoading =>
        _options.DialogSettleMs > 0 && _lastTalkAtMs != 0 &&
        _nowMs - _lastTalkAtMs < _options.DialogSettleMs;

    private bool HasAllJades()
    {
        return AllJadesPresent(_snapshot, _memory, JadeLevel);
    }

    private uint BagCount(uint tid)
    {
        if (!_snapshot.Bag.IsKnown)
            return 0;
        return CountTid(_snapshot.Bag.Value.Items, tid);
    }

    private static uint CountTid(List<BagItemView> items, uint tid)
    {
        uint total = 0;
        foreach (BagItemView item in items)
        {
            if (item.Tid == tid)
                total += item.Count;
        }
        return total;
    }

    private static uint TidForColor(JadeMemoryState memory, int level, int colorIndex)
    {
        if (colorIndex < 0 || colorIndex >= ColorCount)
            return 0;
        uint planned = memory.Plan.Items[colorIndex].Tid;
        if (planned != 0)
            return planned;
        return JadeIds.Tid(level, (JadeColor)colorIndex);
    }

    private static bool BagComplete(JadeSnapshot snapshot)
    {
        if (!snapshot.Bag.IsFresh(snapshot.NowMs, snapshot.Options.BagTtlMs,
                snapshot.SessionEpoch))
        {
            return false;
        }
        BagView bag = snapshot.Bag.Value;
        if (!bag.Complete)
            return false;
        if (bag.Capacity != 0 && bag.Items.Count > bag.Capacity)
            return false;
        return true;
    }

    private static bool AllJadesPresent(JadeSnapshot snapshot, JadeMemoryState memory, int level)
    {
        if (!BagComplete(snapshot))
            return false;
        for (int color = 0; color < ColorCount; color++)
        {
            uint tid = TidForColor(memory, level, color);
            if (tid == 0 || CountTid(snapshot.Bag.Value.Items, tid) == 0)
                return false;
        }
        return true;
    }

    private static uint JadeTotal(JadeSnapshot snapshot, JadeMemoryState memory, int level)
    {
        if (!BagComplete(snapshot))
            return 0;
        uint total = 0;
        for (int color = 0; color < ColorCount; color++)
        {
            uint tid = TidForColor(memory, level, color);
            if (tid != 0)
                total += CountTid(snapshot.Bag.Value.Items, tid);
        }
        return total;
    }

    private static DialogOption? FindKind(DialogView dialog, DialogKind kind)
    {
        foreach (DialogOption option in dialog.Options)
        {
            if (option.Kind == kind)
                return option;
        }
        return null;
    }

    // Подтверждение награды: обычное «Хорошо» или финальное «Ну не скажи».
    private static DialogOption? FindConfirm(DialogView dialog)
        => FindKind(dialog, DialogKind.Confirm) ?? FindKind(dialog, DialogKind.RewardConfirm);

    private static uint PriceCapFor(Options options, JadeItemPlan item, int jadeLevel)
    {
        uint cap = item.AvgPrice;
        if (cap == 0)
            return 0;
        if (jadeLevel >= 1 && jadeLevel <= options.MaxPriceByLevel.Length)
        {
            uint absolute = options.MaxPriceByLevel[jadeLevel - 1];
            if (absolute != 0 && cap > absolute)
                cap = absolute;
        }
        return cap;
    }

    private static Vec3 ApproachPoint(Vec3 point, Vec3 player, float radius)
    {
        Vec3 approach = point;
        float dx = player.X - point.X;
        float dz = player.Z - point.Z;
        float len = (float)Math.Sqrt(dx * dx + dz * dz);
        if (len > radius)
        {
            float stop = radius * 0.8f;
            approach.X = point.X + dx / len * stop;
            approach.Z = point.Z + dz / len * stop;
        }
        return approach;
    }

    private void ClearDialogFact()
    {
        _snapshot.Dialog = new Fact<DialogView> { Value = new DialogView() };
    }

    private void ClearQuestFact()
    {
        _snapshot.Quest = new Fact<QuestView>();
    }

    private static SessionInfo CloneSession(SessionInfo session)
    {
        return new SessionInfo
        {
            Pid = session.Pid,
            RoleId = session.RoleId,
            Host = session.Host,
            Base = session.Base,
            Session = session.Session,
            World = session.World,
            Character = session.Character,
        };
    }

    private static PlayerView ClonePlayer(PlayerView player)
    {
        return new PlayerView
        {
            Host = player.Host,
            Level = player.Level,
            Position = player.Position,
            Environment = player.Environment,
        };
    }

    private static BagView CloneBag(BagView bag)
    {
        return new BagView
        {
            Complete = bag.Complete,
            Capacity = bag.Capacity,
            Items = new List<BagItemView>(bag.Items),
        };
    }

    // ── Тестовые хуки. В боевом коде не используются ─────────────────────────

    internal void SeedMemoryForTest(JadeMemoryState memory)
    {
        _memory = memory ?? new JadeMemoryState();
        _memory.Plan = _plan;
        _pending = new PendingAction();
        _tx = Tx.None;
        _step = TxStep.Start;
        _stage = _memory.Stage;
        _memory.Stage = _stage;
        _notBeforeMs = 0;
    }

    internal void StartDeliverForTest()
    {
        _tx = Tx.Deliver;
        _step = TxStep.Start;
        _txPhase = 0;
        _txIntent = new Intent();
        _txStartedAtMs = _nowMs;
        _txStageAtMs = _nowMs;
    }

    internal void StartProbeDeliveryForTest()
    {
        _tx = Tx.Probe;
        _step = TxStep.Start;
        _txPhase = 0;
        _probeCheckDelivery = true;
        _probeCandidates.Clear();
        _probeCandidateIndex = 0;
        _probeCandidateSinceMs = 0;
        _probeLastDistance = float.MaxValue;
        _txNpcWid = 0;
        _txNpcWaitSince = 0;
        _txStartedAtMs = _nowMs;
        _txStageAtMs = _nowMs;
        _taskMenuClickedAtMs = 0;
        _taskMenuClicks = 0;
    }
}
