using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.Brain;
using Notes.Core.Calls;
using Notes.Core.Logging;
using Notes.Core.Travel;
using Notes.Core.World;

namespace Notes.Core.Custom.Jade;

/// <summary>
/// Боевой мост <see cref="IJadeEngine"/> к боту: чтения берутся из снимка <see cref="WorldState"/>,
/// движение — <see cref="DriveAction"/> (водитель), разговор и пункты диалога — действиями игры,
/// лавка кота — пакетами <see cref="JadeRuntime"/>. Адресов и логики квеста здесь нет.
///
/// Контекст мозга выставляет <see cref="JadeBehavior"/> перед каждым Update. Без контекста
/// чтения и команды возвращают false с причиной: оркестратор живёт по тикам бота.
/// </summary>
public sealed class JadeEngine : JadeEngineBase
{
    // UI-координаты журнала заданий → мир. Коэффициенты — в JadeOffsets.Map, рядом
    // с остальными смещениями клиента: при обновлении игры менять там.
    private const float WorldScaleX = JadeOffsets.Map.WorldScaleX;
    private const float WorldOffsetX = JadeOffsets.Map.WorldOffsetX;
    private const float WorldScaleZ = JadeOffsets.Map.WorldScaleZ;
    private const float WorldOffsetZ = JadeOffsets.Map.WorldOffsetZ;

    // Копии одного NPC бывают в разных районах города: берём только те, что рядом
    // с табличной мировой точкой (как kWorldNpcSelectRadius в C++ 3.1).
    private const float NpcSelectRadius = 10.0f;

    // Как kDialogCloseSettleMs в C++ 3.1: после выбора пункта клиенту нужно время
    // перестроить окно, иначе следующий щелчок (подтверждение) пропадает.
    private const int DialogSettleMs = 1200;

    private readonly JadeRuntime _runtime;
    private readonly System.Diagnostics.Stopwatch _watch = System.Diagnostics.Stopwatch.StartNew();
    private DriveAction? _drive;
    private ulong _dialogReadyAtMs;
    private ulong _lastDialogFingerprint;

    public JadeEngine(JadeRuntime runtime)
    {
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
    }

    /// <summary>Контекст текущего тика; null — бот ещё не ходил.</summary>
    public BrainContext? Context { get; set; }

    public override bool ReadPlayer(out PlayerView player, out string error)
    {
        player = new PlayerView();
        if (!TryWorld(out BrainContext context, out WorldState world, out error))
            return false;
        if (world.Host.Address == 0)
        {
            error = "персонаж не в мире";
            return false;
        }

        HostState host = world.Host;
        player = new PlayerView
        {
            Host = host.Address,
            Level = host.Level,
            Position = ToVec3(host.Position),
            Environment = host.Flying == true ? PlayerEnvironment.Air
                : host.InWater == true ? PlayerEnvironment.Water
                : PlayerEnvironment.Ground,
        };
        _ = context;
        return true;
    }

    public override bool ReadInventory(out List<BagItemView> items, out string error)
    {
        items = new List<BagItemView>();
        if (!TryWorld(out _, out WorldState world, out error))
            return false;

        foreach (InventoryItem item in world.Inventory)
        {
            if (item.Count > 0)
                items.Add(new BagItemView(item.Tid, (uint)item.Count));
        }
        return true;
    }

    public override bool ReadBag(out BagView bag, out string error)
    {
        bag = new BagView();
        if (!TryWorld(out _, out WorldState world, out error))
            return false;
        if (!ReadInventory(out List<BagItemView> items, out error))
            return false;

        bag.Items = items;
        bag.Complete = true;
        bag.Capacity = world.InventorySlots > 0 ? (uint)world.InventorySlots : 0;
        return true;
    }

    public override bool ReadSessionInfo(out SessionInfo session, out string error)
    {
        session = new SessionInfo();
        if (!TryWorld(out _, out WorldState world, out error))
            return false;
        if (world.Host.Address == 0)
        {
            error = "персонаж не в мире";
            return false;
        }

        // WID персонажа хранит служебные старшие биты; RoleID для состояния — младшие 31.
        session = new SessionInfo
        {
            Host = world.Host.Address,
            RoleId = world.Host.Wid & 0x7FFFFFFF,
            Character = world.Host.Name ?? "",
        };
        return true;
    }

    /// <summary>
    /// Трекер яшмы в C#-боте не переносился. Поэтому журнал заданий даёт только
    /// «квест взят» (Accepted) без Verified: фазу подтверждает диалог и память
    /// оркестратора, а не догадка по названию.
    /// </summary>
    public override bool ReadQuest(out QuestView quest, out string error)
    {
        quest = new QuestView { Phase = QuestPhase.None, Verified = false };
        if (!TryWorld(out _, out WorldState world, out error))
            return false;
        if (world.Quests is null)
        {
            error = "журнал заданий не читается";
            return false;
        }

        // «Взят» — это активная дочерняя задача «Сила пяти элементов». Родитель
        // «Ценный камень» висит и после сдачи, а дочерняя «Лучшая награда» — уже
        // не сбор: по ней нельзя снова покупать яшму, её забирает Claim по диалогу.
        // Сданные/мгновенные задачи в журнал не попадают (WorldReader сверяет
        // шаблон записи), а Goal/Items отсекают чужие строки с похожим названием.
        foreach (QuestInfo entry in world.Quests)
        {
            if (!IsActiveJadeCollection(entry))
                continue;

            quest = new QuestView
            {
                Phase = QuestPhase.Accepted,
                Delivered = 0,
                Verified = false,
                JournalAccepted = true,
            };
            return true;
        }
        return true;
    }

    public override bool ReadPlayerShops(out List<PlayerShopView> shops, out string error)
    {
        shops = new List<PlayerShopView>();
        if (!TryWorld(out _, out WorldState world, out error))
            return false;
        shops = _runtime.ReadPlayerShops(world);
        return true;
    }

    public override bool FindNpcCandidates(JadeNpc npc, out List<NpcCandidate> candidates,
        out string error)
    {
        candidates = new List<NpcCandidate>();
        if (!TryWorld(out _, out WorldState world, out error))
            return false;
        if (npc is null || string.IsNullOrEmpty(npc.Name))
        {
            error = "NPC квеста не задан";
            return false;
        }

        Vec3 player = ToVec3(world.Host.Position);
        bool haveTable = TablePoint(npc, player.Y, out Vec3 table, out bool exactWorld);
        CollectNpcCandidates(world, npc.Name, player, candidates, exactOnly: true);
        if (candidates.Count == 0)
        {
            // Локализация клиента иногда называет того же NPC иначе («Кравец» →
            // «Портной»). Как fallback C++ 3.1: ищем по хвосту имени после первого
            // пробела, а табличная точка потом отсекает чужие копии.
            CollectNpcCandidates(world, npc.Name, player, candidates, exactOnly: false);
        }

        // Копию выбираем по близости к табличной точке, а не к игроку: иначе бот
        // подошёл бы к одноимённому NPC из другого района.
        if (haveTable)
        {
            candidates.Sort((left, right) =>
            {
                int byTable = left.Position.DistanceXZ(table)
                    .CompareTo(right.Position.DistanceXZ(table));
                return byTable != 0 ? byTable : left.Distance.CompareTo(right.Distance);
            });

            // Явная мировая точка проверена — рядом с ней и должна быть нужная копия.
            // UI-точка приблизительная: в C++ далёкую копию (>100 м) тоже отбрасывали,
            // но 10-метровый фильтр не применяли, иначе живой NPC уезжал бы в «не найден».
            if (exactWorld)
            {
                candidates.RemoveAll(candidate =>
                    candidate.Position.DistanceXZ(table) > NpcSelectRadius);
            }
            else if (candidates.Count > 0 &&
                     candidates[0].Position.DistanceXZ(table) > 100.0f)
            {
                candidates.Clear();
            }
            if (candidates.Count > 0)
                return true;

            // NPC ещё не попал в снимок мира: идём к табличной точке и ждём появления.
            candidates.Add(new NpcCandidate { Wid = 0, Position = table, Distance = player.DistanceXZ(table) });
            return true;
        }

        if (candidates.Count == 0)
        {
            error = "NPC \"" + npc.Name + "\" не найден в мире";
            return false;
        }

        candidates.Sort((left, right) => left.Distance.CompareTo(right.Distance));
        return true;
    }

    private static void CollectNpcCandidates(WorldState world, string wanted, Vec3 player,
        List<NpcCandidate> candidates, bool exactOnly)
    {
        string tail = wanted;
        int space = wanted.IndexOf(' ');
        if (space >= 0 && space + 1 < wanted.Length)
            tail = wanted.Substring(space + 1);

        foreach (NpcInfo info in world.Npcs)
        {
            if (info.Kind != NpcKind.Npc)
                continue;

            bool match = exactOnly
                ? string.Equals(info.Name, wanted, StringComparison.Ordinal)
                : tail.Length > 0 && info.Name.Length > 0 &&
                  (info.Name.IndexOf(tail, StringComparison.Ordinal) >= 0 ||
                   tail.IndexOf(info.Name, StringComparison.Ordinal) >= 0);
            if (!match)
                continue;

            Vec3 position = ToVec3(info.Position);
            candidates.Add(new NpcCandidate
            {
                Wid = info.Wid,
                Position = position,
                Distance = player.DistanceXZ(position),
            });
        }
    }

    public override bool MoveTo(Vec3 point, float arriveRadius, out string error)
    {
        error = "";
        if (!TryWorld(out BrainContext context, out WorldState world, out error))
            return false;
        if (world.Host.Address == 0)
        {
            error = "персонаж не в мире";
            return false;
        }

        // Точка подхода уже сдвинута оркестратором на радиус разговора; водителю
        // достаточно встать на неё с допуском 0,5 м, чтобы до NPC осталось меньше
        // TalkRadius. Прошлый поход этого же поведения занимает слот движения:
        // без Forget Submit вернул бы «уже ждёт» и новая цель не ушла бы водителю.
        StopMove();

        bool air = world.Host.Flying == true;
        DriveOptions options = DriveWalk.Options(context, "автояшма", air: air) with
        {
            Tolerance = 0.5f,
        };
        _ = arriveRadius;
        var drive = new DriveAction(ToPosition(point), options);
        if (!context.Submit(drive))
        {
            error = "движение не отправлено: тело занято";
            return false;
        }

        _drive = drive;
        return true;
    }

    public override void StopMove()
    {
        // Forget не требует хозяина хода: «Стоп» может прийти и между тиками.
        if (Context is { } context && _drive is { } drive)
            context.Forget(drive);
        _drive = null;
    }

    public override bool IsFlying => Context?.World.Host.Flying == true;

    public override bool TalkNpc(uint wid, out string error)
    {
        error = "";
        if (!TryWorld(out BrainContext context, out _, out error))
            return false;
        if (wid == 0)
        {
            error = "wid NPC не задан";
            return false;
        }

        // Оркестратор уже подвёл к NPC: нужен «привет» (NpcHello), как в Probe
        // act npc-hello. TalkToAction — подход игрой для далёкой цели, рядом он
        // не открывает окно, если NPC не выбран целью.
        StopMove();
        if (!context.Submit(new NpcHelloAction(wid)))
        {
            error = "разговор не отправлен: тело занято";
            return false;
        }
        return true;
    }

    public override bool SelectDialogOption(uint index, out string error)
    {
        error = "";
        if (!TryWorld(out BrainContext context, out WorldState world, out error))
            return false;
        if (index > int.MaxValue)
        {
            error = "номер пункта диалога вне диапазона";
            return false;
        }

        string text = "";
        if (world.NpcTalk is { } talk && index < (uint)talk.Options.Count)
            text = talk.Options[(int)index];
        else if (_runtime.ReadDialog(out DialogView raw, out _) &&
                 index < (uint)raw.Options.Count)
            text = raw.Options[(int)index].Text;
        if (!context.Submit(new JadeDialogChooseAction((int)index, text)))
        {
            error = "пункт диалога не выбран: окно закрыто или тело занято";
            return false;
        }
        return true;
    }

    /// <summary>
    /// Клик по пункту с проверкой отпечатка и паузой после прошлого клика: окно
    /// успевает перестроиться, и подтверждение не уходит в ещё не готовый список.
    /// </summary>
    public override bool SelectDialogOptionChecked(uint index, ulong fingerprint,
        out string error)
    {
        ulong now = (ulong)_watch.ElapsedMilliseconds;
        if (now < _dialogReadyAtMs)
        {
            error = "settle: окно диалога ещё перестраивается";
            return false;
        }

        if (!ReadDialogView(out DialogView dialog, out error))
            return false;
        if (!dialog.Open)
        {
            error = "окно диалога закрыто перед кликом";
            return false;
        }
        if (dialog.Fingerprint != fingerprint)
        {
            error = "диалог изменился между чтением и кликом";
            return false;
        }
        if (!SelectDialogOption(index, out error))
            return false;

        _dialogReadyAtMs = now + DialogSettleMs;
        return true;
    }

    public override bool CloseDialog(out string error)
    {
        error = "";
        if (Context is null)
        {
            error = "движку не передан контекст мозга";
            return false;
        }

        if (Context.Owner is not null)
        {
            if (!Context.Submit(new NpcDialogCloseAction()))
            {
                error = "окно NPC не закрыто: тело занято";
                return false;
            }
            return true;
        }

        // Вне хода поведения действия отправлять некому — закрываем напрямую.
        CallResult result = Context.Executor.Control.Calls.NpcDialogClose();
        if (!result.Ok)
        {
            error = result.Details.Length > 0 ? result.Details : "окно NPC не закрыто";
            return false;
        }
        return true;
    }

    /// <summary>
    /// Окно NPC: на pwclassic136 в C#-профиле нет `npcTalk`, поэтому читаем тем же
    /// разбором CDlgNPC, что C++ 3.1 (`JadeRuntime.ReadDialog`). Закрытое окно —
    /// валидное состояние, как в базовом движке.
    /// </summary>
    public override bool ReadDialogView(out DialogView dialog, out string error)
    {
        if (_runtime.ReadDialog(out dialog, out error))
        {
            if (dialog.Fingerprint != _lastDialogFingerprint)
            {
                _lastDialogFingerprint = dialog.Fingerprint;
                Context?.Log.Debug("Автояшма: диалог 0x" + dialog.WindowId.ToString("X8") +
                                   ", вариантов " + dialog.Options.Count + ", отпечаток 0x" +
                                   dialog.Fingerprint.ToString("X16"));
            }
            return true;
        }

        if (_lastDialogFingerprint != 0)
        {
            _lastDialogFingerprint = 0;
            Context?.Log.Debug("Автояшма: окно диалога закрыто (" + error + ")");
        }
        dialog = new DialogView { Open = false };
        error = "";
        return true;
    }

    public override bool ReadDialogOptions(out List<string> options, out string error)
    {
        options = new List<string>();
        if (!_runtime.ReadDialog(out DialogView dialog, out error))
            return false;

        foreach (DialogOption option in dialog.Options)
            options.Add(option.Text);
        return true;
    }

    public override bool OpenPlayerShop(uint catRoleId, out string error)
        => _runtime.Open(catRoleId, out error);

    public override bool ReadOpenShop(uint catRoleId, out OpenShopView shop, out string error)
    {
        shop = new OpenShopView();
        if (!TryWorld(out _, out WorldState world, out error))
            return false;
        if (world.Host.Address == 0)
        {
            error = "персонаж не в мире";
            return false;
        }
        return _runtime.ReadOpenShop(world.Host.Address, catRoleId, out shop, out error);
    }

    public override bool BuyItemFromPlayerShop(ShopItemView item, uint count, out string error)
        => BuyJadeDirect(item.Tid, item.Slot, count, item.Price, out error);

    public override bool BuyJadeDirect(uint tid, uint slot, uint count, uint price, out string error)
    {
        error = "";
        if (count != 1)
        {
            error = "покупаю только по одной яшме";
            return false;
        }
        uint shopId = _runtime.LastShopId;
        if (shopId == 0)
        {
            error = "лавка ещё не прочитана";
            return false;
        }
        return _runtime.Buy(shopId, slot, tid, price, out error);
    }

    public override void ClosePlayerShop()
    {
        _runtime.Close(out _);
    }

    public override bool ReadShopId(out uint shopId, out string error)
        => _runtime.ReadShopId(out shopId, out error);

    /// <summary>
    /// Окно лавки по vtable CDlgBoothElse в C#-боте не искали. false — «неизвестно»,
    /// и оркестратор опирается на shop id и повторное закрытие.
    /// </summary>
    public override bool ReadShopWindowOpen(out bool open, out string error)
    {
        open = false;
        error = "";
        return false;
    }

    public override void InvalidateCaches()
    {
        _runtime.Reset();
        _drive = null;
    }

    public override void AbortAction()
    {
        StopMove();
        if (Context is { } context)
        {
            if (context.Owner is not null)
                context.Submit(new NpcDialogCloseAction());
            else
                context.Executor.Control.Calls.NpcDialogClose();
        }
        _runtime.Close(out _);
    }

    // ── Чистые преобразования: проверяются тестами без бота ─────────────────

    /// <summary>Позиция снимка (X, высота, Y) → мировые координаты яшмы (X, вверх, Z).</summary>
    internal static Vec3 ToVec3(Position position)
        => new(position.X, position.Height, position.Y);

    internal static Position ToPosition(Vec3 point)
        => new(point.X, point.Y, point.Z);

    /// <summary>Табличная мировая точка NPC: явная worldX/worldZ или UI-точка журнала.</summary>
    internal static bool TablePoint(JadeNpc npc, float height, out Vec3 point)
        => TablePoint(npc, height, out point, out _);

    /// <summary>То же, но ещё говорит, была ли точка явной мировой или пересчитана из UI.</summary>
    internal static bool TablePoint(JadeNpc npc, float height, out Vec3 point,
        out bool exactWorld)
    {
        point = default;
        exactWorld = false;
        if (npc is null)
            return false;
        if (npc.WorldX != 0.0f && npc.WorldZ != 0.0f)
        {
            point = new Vec3(npc.WorldX, height, npc.WorldZ);
            exactWorld = true;
            return true;
        }
        if (npc.X == 0.0f && npc.Z == 0.0f)
            return false;

        point = new Vec3(
            WorldScaleX * npc.X + WorldOffsetX,
            height,
            WorldScaleZ * npc.Z + WorldOffsetZ);
        return true;
    }

    internal static bool IsJadeQuestName(string? name)
    {
        string normalized = JadeDialog.NormalizeDialogText(name);
        if (normalized.Length == 0)
            return false;

        DialogKind kind = JadeDialog.ClassifyDialogText(normalized);
        if (kind is DialogKind.QuestOffer or DialogKind.TaskRowJade)
            return true;

        return normalized.IndexOf("камень", StringComparison.OrdinalIgnoreCase) >= 0 &&
               (normalized.IndexOf("безумн", StringComparison.OrdinalIgnoreCase) >= 0 ||
                normalized.IndexOf("ценн", StringComparison.OrdinalIgnoreCase) >= 0);
    }

    /// <summary>
    /// Активный сбор «Силы пяти элементов»: имя из журнала, цель — не разговор/убийство
    /// и не мгновенное задание. Если прогресс целей прочитан, среди них должна быть яшма.
    /// Сданное задание в журнале не остаётся (WorldReader сверяет шаблон записи), поэтому
    /// Verified здесь всё равно false — фазу подтверждает диалог/список задач.
    /// </summary>
    internal static bool IsActiveJadeCollection(QuestInfo entry)
    {
        string name = JadeDialog.NormalizeDialogText(entry.Name);
        bool named = name.IndexOf("сила пяти элементов", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     JadeDialog.ClassifyDialogText(name) == DialogKind.TaskRowJade;
        if (!named)
            return false;

        if (entry.Goal is QuestGoals.Parts or QuestGoals.Kill or QuestGoals.Talk or QuestGoals.Instant)
            return false;

        if (entry.Items.Count > 0)
            return entry.Items.Any(target => IsJadeTid(target.Tid));
        return true;
    }

    private static bool IsJadeTid(uint tid)
    {
        if (tid == 0)
            return false;
        for (int level = 1; level <= JadeIds.LevelCount; level++)
            for (int color = 0; color < JadeIds.ColorCount; color++)
                if (JadeIds.Tid(level, (JadeColor)color) == tid)
                    return true;
        return false;
    }

    private bool TryWorld(out BrainContext context, out WorldState world, out string error)
    {
        context = Context!;
        world = null!;
        error = "";
        if (Context is not { } current)
        {
            error = "движку не передан контекст мозга";
            return false;
        }
        if (current.World is null)
        {
            error = "снимок мира ещё не пришёл";
            return false;
        }

        context = current;
        world = current.World;
        return true;
    }
}
