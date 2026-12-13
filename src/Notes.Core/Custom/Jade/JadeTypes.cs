using System.Collections.Generic;

namespace Notes.Core.Custom.Jade;

// Чистые типы автояшмы v2 — перенос pwmt/jade.hpp и pwmt::jade из jade_quest.hpp.
// Здесь нет ни памяти клиента, ни вызовов игры, ни WPF: только данные, с которыми
// работает политика. Оркестратор транзакций появится отдельно.

/// <summary>Цвет яшмы. Порядок совпадает с заданием «Безумный камень».</summary>
public enum JadeColor : byte
{
    White = 0,
    Green = 1,
    Red = 2,
    Black = 3,
    Yellow = 4,
}

/// <summary>Уровень яшмы 1..4; <see cref="None"/> — квест недоступен.</summary>
public enum JadeLevel
{
    None = 0,
    Level1 = 1,
    Level2 = 2,
    Level3 = 3,
    Level4 = 4,
}

/// <summary>Среда персонажа. Нужна будущему оркестратору для полёта и посадки.</summary>
public enum PlayerEnvironment : byte
{
    Unknown = 0,
    Ground,
    Air,
    Water,
}

/// <summary>Мировая точка: X вправо, Y вверх, Z вперёд.</summary>
public struct Vec3
{
    public Vec3(float x, float y, float z)
    {
        X = x;
        Y = y;
        Z = z;
    }

    public float X { get; set; }
    public float Y { get; set; }
    public float Z { get; set; }

    /// <summary>Горизонтальное расстояние; высота не учитывается.</summary>
    public float DistanceXZ(Vec3 other)
    {
        float dx = X - other.X;
        float dz = Z - other.Z;
        return (float)System.Math.Sqrt(dx * dx + dz * dz);
    }
}

/// <summary>Прочитанный персонаж.</summary>
public sealed class PlayerView
{
    public uint Host { get; set; }
    public int Level { get; set; }
    public Vec3 Position { get; set; }
    public PlayerEnvironment Environment { get; set; }
}

/// <summary>Фаза ежедневного квеста. Доверяем только <see cref="QuestView.Verified"/>.</summary>
public enum QuestPhase
{
    None = 0,
    Accepted = 1,
    JadesDelivered = 2,
    FinalReady = 3,
    Completed = 4,
    Expired = 5,
}

/// <summary>Прочитанное состояние квеста.</summary>
public struct QuestView
{
    public QuestPhase Phase { get; set; }
    public uint Delivered { get; set; }
    public uint WaitRemainingMs { get; set; }

    /// <summary>true — фазу прочитал клиент/трекер; false — догадка или «не знаю».</summary>
    public bool Verified { get; set; }

    /// <summary>
    /// Задание взято по явной строке журнала заданий (дочерняя «Сила пяти элементов»).
    /// Это не трекер и не Verified: оркестратор использует как provisional-доказательство.
    /// </summary>
    public bool JournalAccepted { get; set; }
}

/// <summary>Живой NPC, найденный движком по имени и мировым координатам.</summary>
public struct NpcCandidate
{
    public uint Wid { get; set; }
    public Vec3 Position { get; set; }
    public float Distance { get; set; }
}

/// <summary>NPC квеста. X/Z — координаты из журнала заданий (UI), не мировые.</summary>
public sealed class JadeNpc
{
    public JadeNpc(string name, float x, float z, float height = 0.0f,
        float worldX = 0.0f, float worldZ = 0.0f)
    {
        Name = name;
        X = x;
        Z = z;
        Height = height;
        WorldX = worldX;
        WorldZ = worldZ;
    }

    public string Name { get; }
    public float X { get; }
    public float Z { get; }
    public float Height { get; }

    /// <summary>Точные мировые координаты NPC; 0 — не заданы.</summary>
    public float WorldX { get; }

    public float WorldZ { get; }
}

/// <summary>Живая лавка игрока (кота).</summary>
public sealed class PlayerShopView
{
    /// <summary>0 — role id ещё не прочитан.</summary>
    public uint RoleId { get; set; }

    public uint Wid { get; set; }
    public uint Address { get; set; }
    public string Name { get; set; } = "";
    public Vec3 Position { get; set; }
    public bool InShopMode { get; set; }

    /// <summary>shop id его лавки (0 — ещё не прочитан).</summary>
    public uint ShopId { get; set; }

    /// <summary>Сколько товаров в его лавке (0 — пусто или не прочитано).</summary>
    public uint ItemCount { get; set; }
}

/// <summary>Товар в открытой лавке игрока.</summary>
public sealed class ShopItemView
{
    public uint Tid { get; set; }
    public uint Price { get; set; }
    public uint Count { get; set; }
    public uint Slot { get; set; }

    /// <summary>false — слот не прочитан; покупка по такому товару запрещена.</summary>
    public bool SlotKnown { get; set; }
}

/// <summary>Прочитанная открытая лавка игрока.</summary>
public sealed class OpenShopView
{
    public uint CatWid { get; set; }
    public uint ShopId { get; set; }
    public List<ShopItemView> Items { get; set; } = new();
}

/// <summary>Ячейка сумки, нужная политике: tid и количество.</summary>
public struct BagItemView
{
    public BagItemView(uint tid, uint count)
    {
        Tid = tid;
        Count = count;
    }

    public uint Tid { get; set; }
    public uint Count { get; set; }
}

/// <summary>Прочитанная сумка. <see cref="Complete"/> — чтение дошло до конца.</summary>
public sealed class BagView
{
    public bool Complete { get; set; }
    public uint Capacity { get; set; }
    public List<BagItemView> Items { get; set; } = new();
}

/// <summary>Сведения о сессии клиента. Смена host/role/character начинает новый epoch.</summary>
public sealed class SessionInfo
{
    public uint Pid { get; set; }
    public uint RoleId { get; set; }
    public uint Host { get; set; }
    public uint Base { get; set; }
    public uint Session { get; set; }
    public uint World { get; set; }
    public string Character { get; set; } = "";
}

/// <summary>Вид пункта диалога. Решения принимаются по виду и хэшу, не по подстроке.</summary>
public enum DialogKind : byte
{
    Unknown = 0,
    QuestOffer,
    Reward,
    QuestOrReward,
    TaskMenu,
    TaskRowJade,
    Confirm,
    Decline,
    Farewell,
    /// <summary>Финальное подтверждение страницы награды («Ну не скажи»); не трогать в Take/Deliver.</summary>
    RewardConfirm,
}

/// <summary>Пункт диалога.</summary>
public sealed class DialogOption
{
    public uint Index { get; set; }
    public ulong TextHash { get; set; }
    public DialogKind Kind { get; set; }

    /// <summary>Текст только для лога; решения — по <see cref="Kind"/> и <see cref="TextHash"/>.</summary>
    public string Text { get; set; } = "";
}

/// <summary>Открытое окно диалога и его отпечаток.</summary>
public sealed class DialogView
{
    public bool Open { get; set; }
    public uint WindowId { get; set; }

    /// <summary>1 — диалог NPC, 2 — список задач и т.п.</summary>
    public uint WindowKind { get; set; }

    public ulong Fingerprint { get; set; }
    public List<DialogOption> Options { get; set; } = new();
}

/// <summary>Крупный этап автомата.</summary>
public enum Stage
{
    Idle = 0,
    Reconciling = 1,
    NeedsQuest = 2,
    NeedsJades = 3,
    ReadyToDeliver = 4,
    DoneToday = 5,
    Blocked = 6,
}

/// <summary>Решение чистой политики.</summary>
public enum IntentKind : byte
{
    None = 0,
    Wait,
    Resync,
    EnsureQuestState,
    TakeQuest,
    BuyJade,
    DeliverJade,
    ClaimReward,
    Done,
    Blocked,
}

/// <summary>Одно действие политики. Для <see cref="IntentKind.BuyJade"/> заполняются поля кота и товара.</summary>
public sealed class Intent
{
    public IntentKind Kind { get; set; }
    public string Detail { get; set; } = "";

    // BuyJade.
    public uint CatRoleId { get; set; }
    public uint CatWid { get; set; }
    public uint CatAddress { get; set; }
    public string CatName { get; set; } = "";
    public Vec3 CatPosition { get; set; }
    public uint Tid { get; set; }
    public uint MaxPrice { get; set; }
    public int ColorIndex { get; set; } = -1;

    /// <summary>Wait: до какого монотонного времени ничего не делать.</summary>
    public ulong UntilMs { get; set; }
}

/// <summary>Временно отклонённый кот или NPC. Вечного чёрного списка нет — только TTL.</summary>
public sealed class RejectedEntity
{
    public uint Id { get; set; }
    public ulong ExpiresAtMs { get; set; }
    public uint SessionEpoch { get; set; }
}

/// <summary>Память автомата, переживающая ресинк и (позже) перезапуск через файл.</summary>
public sealed class JadeMemoryState
{
    public Stage Stage { get; set; }
    public JadeShoppingPlan Plan { get; set; } = new();

    public string DayKey { get; set; } = "";
    public string CompletedDayKey { get; set; } = "";
    public string DeliveredDayKey { get; set; } = "";
    public long DeliveredAtUnix { get; set; }
    public bool RewardExpected { get; set; }
    public bool RewardClaimedToday { get; set; }

    public bool AcceptPending { get; set; }
    public ulong AcceptPendingAtMs { get; set; }
    public int AcceptUnverified { get; set; }

    /// <summary>Клик по «Ценному камню» прошёл, но трекер недоступен. Перед сдачей нужен список задач.</summary>
    public bool AcceptedProvisional { get; set; }

    /// <summary>Была ли сверка диалогом в этой сессии/дне. До неё покупки запрещены.</summary>
    public bool Reconciled { get; set; }

    /// <summary>Сдача отправлена кликами, но сервер ещё не подтвердил уменьшение яшмы.</summary>
    public bool DeliveryPending { get; set; }

    public uint DeliveryBagBefore { get; set; }
    public ulong DeliveryStartedAtMs { get; set; }

    public List<RejectedEntity> RejectedCats { get; } = new();
    public List<RejectedEntity> RejectedNpcs { get; } = new();

    /// <summary>Коты, у которых чтение лавки подтвердило нужную яшму: выбираются первыми.</summary>
    public List<uint> VerifiedCatRoles { get; } = new();

    /// <summary>Сколько лавок подряд прочитано без нужной яшмы (устаревший план).</summary>
    public int WrongMarketCats { get; set; }

    public bool CatRejected(uint catKey, ulong nowMs)
    {
        foreach (RejectedEntity entity in RejectedCats)
        {
            if (entity.Id == catKey)
                return nowMs < entity.ExpiresAtMs;
        }
        return false;
    }

    public bool NpcRejected(uint wid, ulong nowMs)
    {
        foreach (RejectedEntity entity in RejectedNpcs)
        {
            if (entity.Id == wid)
                return nowMs < entity.ExpiresAtMs;
        }
        return false;
    }

    public void RejectCat(uint catKey, ulong nowMs, ulong ttlMs, uint epoch)
    {
        if (catKey == 0)
            return;

        foreach (RejectedEntity entity in RejectedCats)
        {
            if (entity.Id == catKey)
            {
                entity.ExpiresAtMs = nowMs + ttlMs;
                entity.SessionEpoch = epoch;
                return;
            }
        }
        RejectedCats.Add(new RejectedEntity
        {
            Id = catKey,
            ExpiresAtMs = nowMs + ttlMs,
            SessionEpoch = epoch,
        });
    }

    public void RejectNpc(uint wid, ulong nowMs, ulong ttlMs, uint epoch)
    {
        if (wid == 0)
            return;

        foreach (RejectedEntity entity in RejectedNpcs)
        {
            if (entity.Id == wid)
            {
                entity.ExpiresAtMs = nowMs + ttlMs;
                entity.SessionEpoch = epoch;
                return;
            }
        }
        RejectedNpcs.Add(new RejectedEntity
        {
            Id = wid,
            ExpiresAtMs = nowMs + ttlMs,
            SessionEpoch = epoch,
        });
    }

    /// <summary>Ближайшее истечение TTL отклонённых котов; <paramref name="nowMs"/>, если ждать нечего.</summary>
    public ulong EarliestCatExpiry(ulong nowMs)
    {
        ulong earliest = nowMs;
        bool have = false;
        foreach (RejectedEntity entity in RejectedCats)
        {
            if (entity.ExpiresAtMs <= nowMs)
                continue;
            if (!have || entity.ExpiresAtMs < earliest)
            {
                earliest = entity.ExpiresAtMs;
                have = true;
            }
        }
        return have ? earliest : nowMs;
    }

    public void ClearRejects()
    {
        RejectedCats.Clear();
        RejectedNpcs.Clear();
    }

    public bool CatVerified(uint roleId)
    {
        foreach (uint id in VerifiedCatRoles)
        {
            if (id == roleId)
                return true;
        }
        return false;
    }

    public void NoteVerifiedCat(uint roleId)
    {
        if (!CatVerified(roleId))
            VerifiedCatRoles.Add(roleId);
    }
}

/// <summary>Предложение кота из котобазы. Координаты — UI/карта, не мировые.</summary>
public sealed class JadeOffer
{
    public uint CatId { get; set; }
    public uint CatWid { get; set; }
    public string Title { get; set; } = "";
    public string Owner { get; set; } = "";
    public float X { get; set; }
    public float Z { get; set; }
    public uint Tid { get; set; }
    public uint Price { get; set; }
    public uint Count { get; set; }
}

/// <summary>План по одному цвету: рыночный потолок и подходящие предложения.</summary>
public sealed class JadeItemPlan
{
    public JadeColor Color { get; set; }
    public uint Tid { get; set; }
    public uint AvgPrice { get; set; }
    public int Chosen { get; set; } = -1;
    public List<JadeOffer> Offers { get; } = new();
}

/// <summary>План покупки яшмы на день. Строится котобазой (следующая сессия).</summary>
public sealed class JadeShoppingPlan
{
    public int CharacterLevel { get; set; }
    public int JadeLevel { get; set; }
    public bool Valid { get; set; }
    public JadeItemPlan[] Items { get; } = CreateItems();

    private static JadeItemPlan[] CreateItems()
    {
        var items = new JadeItemPlan[JadeIds.ColorCount];
        for (int index = 0; index < items.Length; index++)
            items[index] = new JadeItemPlan { Color = (JadeColor)index };
        return items;
    }
}

/// <summary>
/// Факт о клиенте: значение, источник и время наблюдения. Политика принимает решение
/// только по свежему факту той же сессии. Аналог pwmt::jade::Fact.
/// </summary>
public sealed class Fact<T>
{
    public T Value { get; set; } = default!;
    public bool IsKnown { get; set; }
    public ulong ObservedAtMs { get; set; }
    public uint SessionEpoch { get; set; }

    public bool IsFresh(ulong nowMs, ulong ttlMs, uint epoch)
    {
        return IsKnown && SessionEpoch == epoch && nowMs >= ObservedAtMs &&
               nowMs - ObservedAtMs <= ttlMs;
    }
}

/// <summary>Настройки таймингов и допусков политики. Значения перенесены из C++ Options.</summary>
public sealed class Options
{
    // TTL фактов. Тяжёлые структуры читаются не каждый тик.
    public ulong PlayerTtlMs { get; set; } = 250;
    public ulong BagTtlMs { get; set; } = 600;
    public ulong QuestTtlMs { get; set; } = 1200;
    public ulong WorldTtlMs { get; set; } = 700;
    public ulong MarketTtlMs { get; set; } = 1200;
    public ulong DialogTtlMs { get; set; } = 250;
    public ulong ShopTtlMs { get; set; } = 500;

    // Все дедлайны — реальные миллисекунды.
    public ulong MoveTimeoutMs { get; set; } = 180000;
    public ulong TalkTimeoutMs { get; set; } = 8000;
    public ulong TalkRetrySettleMs { get; set; } = 1500;
    public ulong DialogChangeTimeoutMs { get; set; } = 6000;
    public ulong ShopOpenTimeoutMs { get; set; } = 30000;
    public ulong BuyConfirmTimeoutMs { get; set; } = 10000;
    public ulong DeliverConfirmTimeoutMs { get; set; } = 10000;
    public ulong AcceptConfirmMs { get; set; } = 4000;
    public ulong RewardConfirmMs { get; set; } = 3000;
    public ulong ResyncCooldownMs { get; set; } = 2500;

    /// <summary>Пауза после «привета»: клиент успевает добавить строки задания/награды. 0 — не ждать (тесты).</summary>
    public ulong DialogSettleMs { get; set; }
    public ulong RejectTtlMs { get; set; } = 10000;
    public ulong ShopRejectTtlMs { get; set; } = 20000;
    public ulong DataMismatchRejectTtlMs { get; set; } = 600000;
    public ulong ShopOpenGraceMs { get; set; } = 1000;
    public ulong ShopCloseSettleMs { get; set; } = 500;
    public ulong ShopReuseGraceMs { get; set; } = 2000;
    public ulong SessionWarmupMs { get; set; } = 6000;
    public ulong MaxWaitMs { get; set; } = 30000;
    public int ServerDayOffsetHours { get; set; }

    /// <summary>Абсолютный потолок цены по уровням яшмы 1..4.</summary>
    public uint[] MaxPriceByLevel { get; set; } = JadeIds.CreateDefaultMaxPriceByLevel();

    /// <summary>
    /// Маска цветов, которые разрешено покупать: бит 0 — белая, ... бит 4 — жёлтая.
    /// 0x1F — все. Сдача по-прежнему требует все 5 цветов: выключенный цвет, которого
    /// нет в сумке, останавливает режим с понятной причиной, а не покупается молча.
    /// </summary>
    public uint AllowedColorMask { get; set; } = 0x1Fu;

    /// <summary>Забирать награду после сдачи. false — день завершается без клика по награде.</summary>
    public bool ClaimReward { get; set; } = true;

    /// <summary>Как часто перечитывать котобазу, минут. 0 — значение по умолчанию (5).</summary>
    public int MarketRefreshMinutes { get; set; } = 5;

    /// <summary>Устарело и не используется: пустой диалог стартового NPC не доказывает активный квест.</summary>
    public bool AssumeQuestActiveWhenStartNpcEmpty { get; set; } = true;

    public float ArriveRadius { get; set; } = 2.5f;
    public float TalkRadius { get; set; } = 4.5f;
    public float CatArriveRadius { get; set; } = 4.5f;
    public float AirTalkHeight { get; set; } = 15.0f;
    public float FlyNpcDistanceM { get; set; } = 2000.0f;
    public float LandNpcDistanceM { get; set; } = 5.0f;
    public float FlyAltitude { get; set; } = 78.0f;
    public ulong FlyTimeoutMs { get; set; } = 1800000;

    /// <summary>Маска разрешённых транзакций для ступенчатого живого прогона. 0xFFFFFFFF — все.</summary>
    public uint TxMask { get; set; } = 0xFFFFFFFFu;

    public int MaxAttempts { get; set; } = 5;
    public int MaxResyncs { get; set; } = 20;
    public bool DirectBuy { get; set; } = true;
    public bool PersistState { get; set; } = true;
}

/// <summary>Живые NPC и лавки вокруг персонажа.</summary>
public sealed class WorldView
{
    public List<NpcCandidate> StartCandidates { get; set; } = new();
    public List<NpcCandidate> DeliveryCandidates { get; set; } = new();
    public List<PlayerShopView> Shops { get; set; } = new();
}

/// <summary>Живые лавки игроков (рынок яшмы).</summary>
public sealed class MarketView
{
    public List<PlayerShopView> Shops { get; set; } = new();
}

/// <summary>Снимок всех фактов на один тик. Время — монотонные миллисекунды процесса.</summary>
public sealed class JadeSnapshot
{
    public ulong NowMs { get; set; }
    public ulong DayKey { get; set; }
    public uint SessionEpoch { get; set; }
    public Options Options { get; set; } = new();

    public Fact<SessionInfo> Session { get; set; } = new() { Value = new SessionInfo() };
    public Fact<PlayerView> Player { get; set; } = new() { Value = new PlayerView() };
    public Fact<BagView> Bag { get; set; } = new() { Value = new BagView() };
    public Fact<QuestView> Quest { get; set; } = new();
    public Fact<WorldView> World { get; set; } = new() { Value = new WorldView() };
    public Fact<DialogView> Dialog { get; set; } = new() { Value = new DialogView() };
    public Fact<MarketView> Market { get; set; } = new() { Value = new MarketView() };
    public Fact<OpenShopView> Shop { get; set; } = new() { Value = new OpenShopView() };
}
