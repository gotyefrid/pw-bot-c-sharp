using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Notes.Core.Custom.Jade;

/// <summary>
/// Чистая политика автояшмы v2: по снимку фактов и памяти автомата выбирает одно действие.
/// Не читает игру, не двигается и не спит. Перенос pwmt::jade::DecideAction из jade_quest.cpp.
/// </summary>
public static class JadePolicy
{
    private const ulong SessionTtlMs = 1000;

    /// <summary>
    /// Решение на текущий тик. Одинаковый снимок и память всегда дают одинаковый результат.
    /// </summary>
    public static Intent DecideAction(JadeSnapshot snapshot, JadeMemoryState memory)
    {
        Options options = snapshot.Options;
        ulong now = snapshot.NowMs;
        string today = snapshot.DayKey.ToString(CultureInfo.InvariantCulture);

        Intent wait = Wait(now + 250, "жду чтения персонажа/сессии");

        bool sessionReady = snapshot.Session.IsFresh(now, SessionTtlMs, snapshot.SessionEpoch);
        bool playerReady = snapshot.Player.IsFresh(now, options.PlayerTtlMs, snapshot.SessionEpoch);
        if (!sessionReady || !playerReady)
            return wait;

        int characterLevel = snapshot.Player.Value.Level;
        if (characterLevel < 1 || characterLevel > 200)
            return Blocked("уровень персонажа неправдоподобен: " +
                           characterLevel.ToString(CultureInfo.InvariantCulture));
        if (!JadeIds.QuestAvailable(characterLevel))
            return Blocked("квест «Безумный камень» доступен с 30 уровня");

        // Уровень яшмы 1..4: по нему выбирается абсолютный потолок цены. Если план
        // от котобазы ещё не пришёл (jadeLevel=0), выводим уровень из персонажа.
        int level = memory.Plan.JadeLevel;
        if (level < 1)
            level = (int)JadeIds.LevelForCharacterLevel(characterLevel);

        bool questReady = snapshot.Quest.IsFresh(now, options.QuestTtlMs, snapshot.SessionEpoch);
        bool questTrusted = questReady && snapshot.Quest.Value.Verified;
        bool bagReady = BagComplete(snapshot);
        bool dialogReady = snapshot.Dialog.IsFresh(now, options.DialogTtlMs,
                               snapshot.SessionEpoch) &&
                           snapshot.Dialog.Value.Open;

        // Награду за сегодняшнюю сдачу бот не забирает: по правилу сервера её
        // берут на следующий день («вчерашняя награда») или вручную игроком.
        // Проверка стоит до диалога: иначе открытое окно с наградой снова
        // отправит бота к Ду Жо в тот же день.
        if (memory.DeliveredDayKey == today && memory.RewardExpected &&
            !memory.RewardClaimedToday)
        {
            return Done("яшма сдана сегодня — награду забрать вручную или завтра");
        }

        // Точный диалог сильнее stale-записи трекера и памяти о вчерашней награде:
        // если в окне «Ценный камень», награда уже забрана и новый квест можно брать.
        if (dialogReady)
        {
            DialogView dialog = snapshot.Dialog.Value;
            if (FindKind(dialog, DialogKind.Reward) != null)
                return RewardOrDone(options, "в диалоге есть награда");
            if (FindKind(dialog, DialogKind.QuestOrReward) != null)
                return RewardOrDone(options, "в диалоге вчерашняя награда");
            if (FindKind(dialog, DialogKind.QuestOffer) != null)
                return Take("в диалоге предложение квеста");
        }

        // Вчерашняя награда важнее новой сверки: иначе после рестарта бот уйдёт
        // покупать яшму, так и не забрав награду.
        if (memory.RewardExpected && !memory.RewardClaimedToday)
            return RewardOrDone(options, "забираю вчерашнюю награду");

        // Durable-факты важнее повторной сверки: после успешной сдачи или
        // «выполнено сегодня» перезапуск не должен снова покупать яшму.
        if (memory.DeliveredDayKey == today)
            return Done(memory.RewardClaimedToday
                ? "квест выполнен сегодня — награда забрана"
                : "яшма сдана — награда ждёт");
        if (memory.CompletedDayKey == today)
            return Done("квест уже выполнен сегодня");

        // После рестарта durable-отметка accepted=1 остаётся, а reconciled
        // сбрасывается. Если в сумке уже все 5 яшм, не гоняем сверку по городу.
        if (!memory.Reconciled && memory.AcceptedProvisional &&
            AllJadesPresent(snapshot, memory, level))
        {
            return Deliver("5 яшм уже в сумке — сдаю после рестарта");
        }

        // P0-2: до первой сверки диалогом не верим ни трекеру, ни файлу, ни сумке.
        if (!memory.Reconciled)
            return EnsureQuestState("стартовая сверка состояния квеста");

        if (questTrusted)
        {
            switch (snapshot.Quest.Value.Phase)
            {
                case QuestPhase.Completed:
                    return Done("квест выполнен сегодня");
                case QuestPhase.FinalReady:
                    return RewardOrDone(options, "награда доступна");
                case QuestPhase.JadesDelivered:
                    // Награда появляется после сдачи; её забирает этот или следующий запуск.
                    return Done("яшма сдана — награда ждёт");
                case QuestPhase.Accepted:
                    if (!bagReady)
                        return Wait(now + 250, "сумка ещё не прочитана");
                    if (AllJadesPresent(snapshot, memory, level))
                        return Deliver("все 5 яшм собраны — сдаю");
                    return ChooseBuyIntent(snapshot, memory, level);
                case QuestPhase.None:
                case QuestPhase.Expired:
                    break;
            }
        }

        // Трекер не подтвердил фазу, но взятие уже подтверждено сменой диалога.
        // Продолжаем как с принятым квестом; список задач — финальная проверка.
        if (memory.AcceptedProvisional)
        {
            if (!bagReady)
                return Wait(now + 250, "сумка ещё не прочитана");
            if (AllJadesPresent(snapshot, memory, level))
                return Deliver("камни собраны — проверяю список задач");
            return ChooseBuyIntent(snapshot, memory, level);
        }

        if (dialogReady)
        {
            // Предохранитель: если список задач/диалог уже N раз не подтвердил
            // квест, не ходим по кругу «сдать → нет задания → сдать».
            if (memory.AcceptUnverified >= options.MaxAttempts)
                return Blocked("квест не подтверждён трекером и диалогом");

            // Награда уже забрана, а нового «Ценного камня» в окне нет: на сегодня
            // квест закрыт. Не покупаем яшму и не сдаём оставшиеся камни повторно.
            if (memory.RewardClaimedToday)
                return Done("квест уже выполнен сегодня");

            // Ни награды, ни предложения. Если все камни в сумке — единственный
            // безопасный способ проверить «квест взят» — список задач у торговца.
            if (AllJadesPresent(snapshot, memory, level))
                return Deliver("камни в сумке — проверяю список задач");

            if (memory.AcceptPending &&
                now - memory.AcceptPendingAtMs < options.AcceptConfirmMs)
            {
                return Wait(memory.AcceptPendingAtMs + options.AcceptConfirmMs,
                    "жду подтверждения взятия квеста");
            }

            return EnsureQuestState("проверяю состояние квеста у стартового NPC");
        }

        // Диалога нет — идём/говорим со стартовым NPC, ничего не покупая.
        return EnsureQuestState("читаю состояние квеста");
    }

    private static Intent ChooseBuyIntent(JadeSnapshot snapshot, JadeMemoryState memory, int level)
    {
        Intent wait = Wait(snapshot.NowMs + 500, "жду обновления рынка яшмы");

        if (!snapshot.Market.IsFresh(snapshot.NowMs, snapshot.Options.MarketTtlMs,
                snapshot.SessionEpoch))
        {
            return wait;
        }
        if (memory.WrongMarketCats >= 5)
        {
            return Blocked("котобаза не соответствует рынку: " +
                           memory.WrongMarketCats.ToString(CultureInfo.InvariantCulture) +
                           " лавок без нужной яшмы — обновите план");
        }

        List<PlayerShopView> shops = snapshot.Market.Value.Shops;
        if (!BagComplete(snapshot))
        {
            wait.Detail = "сумка ещё не прочитана";
            return wait;
        }

        uint roleSeed = snapshot.Session.Value.RoleId != 0
            ? snapshot.Session.Value.RoleId
            : snapshot.Session.Value.Pid;

        int jadeLevel = memory.Plan.JadeLevel;
        if (jadeLevel < 1 || jadeLevel > JadeIds.LevelCount)
            jadeLevel = level;
        if (jadeLevel < 1 || jadeLevel > JadeIds.LevelCount)
            jadeLevel = (int)JadeIds.LevelForCharacterLevel(level);

        bool playerKnown = snapshot.Player.IsKnown;
        Vec3 player = snapshot.Player.Value.Position;
        var offered = new List<BuyCandidate>();
        var fallback = new List<BuyCandidate>();
        var disabledMissing = new List<int>();
        bool hasNeededColor = false;
        int fallbackColor = -1;

        for (int color = 0; color < JadeIds.ColorCount; color++)
        {
            uint tid = TidForColor(memory, jadeLevel, color);
            if (tid == 0 || CountTid(snapshot.Bag.Value.Items, tid) != 0)
                continue;

            // Выключенный цвет нельзя докупить, а квест требует все 5. Покупать
            // остальные цвета при этом бессмысленно: сначала пусть игрок включит цвет.
            if ((snapshot.Options.AllowedColorMask & (1u << color)) == 0)
            {
                disabledMissing.Add(color);
                continue;
            }

            JadeItemPlan item = memory.Plan.Items[color];
            uint cap = PriceCapFor(snapshot.Options, item, jadeLevel);
            if (cap == 0)
                continue; // рынка нет или потолок не задан — не покупаем

            hasNeededColor = true;
            if (fallbackColor < 0)
                fallbackColor = color;

            foreach (PlayerShopView shop in shops)
            {
                if (shop.Wid == 0 || IsCatRejected(memory, CatKey(shop), snapshot.NowMs))
                    continue;

                bool matches = false;
                foreach (JadeOffer offer in item.Offers)
                {
                    if (offer.Price > cap)
                        continue;

                    bool sameById = offer.CatWid != 0 && offer.CatWid == shop.Wid;
                    bool sameByName = SameShopName(offer.Owner, shop.Name);
                    if (!sameById && !sameByName)
                        continue;

                    // wid не уникален: при совпадении wid имя владельца важнее.
                    if (sameById && offer.Owner.Length != 0 && !sameByName)
                        continue;

                    matches = true;
                    break;
                }

                float distance = playerKnown
                    ? player.DistanceXZ(shop.Position)
                    : float.MaxValue;
                if (matches)
                    offered.Add(new BuyCandidate(shop, color, tid, cap, distance));

                // Резерв: любой живой кот, но только для первого нужного цвета.
                // Состав лавки проверит транзакция покупки и отклонит кота по TTL.
                if (color == fallbackColor)
                    fallback.Add(new BuyCandidate(shop, color, tid, cap, distance));
            }
        }

        if (disabledMissing.Count > 0)
        {
            var names = new System.Text.StringBuilder();
            foreach (int color in disabledMissing)
            {
                if (names.Length > 0)
                    names.Append(", ");
                names.Append(JadeIds.ColorName((JadeColor)color));
            }
            return Blocked("в сумке нет яшмы: " + names +
                           " — покупка этого цвета выключена в настройках, а квест требует все 5");
        }

        float arrive = snapshot.Options.CatArriveRadius;
        if (TryChoosePreferred(offered, roleSeed, arrive, memory, out BuyCandidate? chosen) ||
            TryChoosePreferred(fallback, roleSeed, arrive, memory, out chosen))
        {
            return MakeBuyIntent(chosen!, jadeLevel);
        }

        if (!hasNeededColor)
        {
            // hasNeededColor == false бывает в двух случаях: все яшмы уже в сумке
            // либо нужные цвета есть, но цен нет. Нельзя писать «все яшмы в сумке»
            // во втором случае — это скрывает, что бот не купил яшму.
            Intent done = Wait(snapshot.NowMs + 1000,
                AllJadesPresent(snapshot, memory, level)
                    ? "все яшмы уже в сумке"
                    : "нужна яшма, но нет цен (обнови план/рынок)");
            return done;
        }

        // Котов нет или все отклонены по TTL — ждём ближайшего истечения,
        // а не отправляем их в вечный чёрный список.
        ulong until = memory.EarliestCatExpiry(snapshot.NowMs);
        if (until <= snapshot.NowMs)
            until = snapshot.NowMs + 1000;
        wait.UntilMs = until;
        wait.Detail = "жду, пока истечёт TTL отклонённых котов";
        return wait;
    }

    private static Intent MakeBuyIntent(BuyCandidate candidate, int jadeLevel)
    {
        PlayerShopView shop = candidate.Shop;
        return new Intent
        {
            Kind = IntentKind.BuyJade,
            CatRoleId = CatKey(shop),
            CatWid = shop.Wid,
            CatAddress = shop.Address,
            CatName = shop.Name,
            CatPosition = shop.Position,
            Tid = candidate.Tid,
            ColorIndex = candidate.Color,
            MaxPrice = candidate.Cap,
            Detail = "Покупаю " + JadeIds.ColorAccusative((JadeColor)candidate.Color) +
                     " яшму " + jadeLevel.ToString(CultureInfo.InvariantCulture) +
                     " ур. у «" + shop.Name + "»",
        };
    }

    private static bool TryChoosePreferred(List<BuyCandidate> candidates, uint roleSeed,
        float arrive, JadeMemoryState memory, out BuyCandidate? chosen)
    {
        chosen = null;
        if (candidates.Count == 0)
            return false;

        List<BuyCandidate> sorted = candidates
            .OrderBy(candidate => candidate,
                Comparer<BuyCandidate>.Create((left, right) =>
                    ComparePreference(left, right, memory, arrive)))
            .ToList();

        int tied = 1;
        while (tied < sorted.Count &&
               ComparePreference(sorted[0], sorted[tied], memory, arrive) == 0 &&
               ComparePreference(sorted[tied], sorted[0], memory, arrive) == 0)
        {
            tied++;
        }

        chosen = sorted[(int)(roleSeed % (uint)tied)];
        return true;
    }

    private static int ComparePreference(BuyCandidate left, BuyCandidate right,
        JadeMemoryState memory, float arrive)
    {
        bool leftVerified = memory.CatVerified(left.Shop.RoleId);
        bool rightVerified = memory.CatVerified(right.Shop.RoleId);
        if (leftVerified != rightVerified)
            return leftVerified ? -1 : 1;

        bool leftNear = left.Distance <= arrive;
        bool rightNear = right.Distance <= arrive;
        if (leftNear != rightNear)
            return leftNear ? -1 : 1;

        return left.Distance.CompareTo(right.Distance);
    }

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

        // Правдоподобие: число занятых ячеек не может превышать ёмкость.
        if (bag.Capacity != 0 && bag.Items.Count > bag.Capacity)
            return false;
        return true;
    }

    private static bool AllJadesPresent(JadeSnapshot snapshot, JadeMemoryState memory, int level)
    {
        if (!BagComplete(snapshot))
            return false;

        for (int color = 0; color < JadeIds.ColorCount; color++)
        {
            uint tid = TidForColor(memory, level, color);
            if (tid == 0 || CountTid(snapshot.Bag.Value.Items, tid) == 0)
                return false;
        }
        return true;
    }

    private static uint TidForColor(JadeMemoryState memory, int level, int colorIndex)
    {
        if (colorIndex < 0 || colorIndex >= JadeIds.ColorCount)
            return 0;
        uint planned = memory.Plan.Items[colorIndex].Tid;
        if (planned != 0)
            return planned;
        return JadeIds.Tid(level, (JadeColor)colorIndex);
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

    private static DialogOption? FindKind(DialogView dialog, DialogKind kind)
    {
        foreach (DialogOption option in dialog.Options)
        {
            if (option.Kind == kind)
                return option;
        }
        return null;
    }

    private static uint CatKey(PlayerShopView shop)
    {
        return shop.RoleId != 0 ? shop.RoleId : shop.Wid;
    }

    private static bool IsCatRejected(JadeMemoryState memory, uint catKey, ulong nowMs)
    {
        return memory.CatRejected(catKey, nowMs);
    }

    private static bool SameShopName(string left, string right)
    {
        if (left.Length == 0 || right.Length == 0)
            return false;
        return JadeDialog.NormalizeDialogText(left) == JadeDialog.NormalizeDialogText(right);
    }

    private static Intent Wait(ulong untilMs, string detail)
    {
        return new Intent { Kind = IntentKind.Wait, UntilMs = untilMs, Detail = detail };
    }

    private static Intent Done(string detail)
    {
        return new Intent { Kind = IntentKind.Done, Detail = detail };
    }

    private static Intent Blocked(string detail)
    {
        return new Intent { Kind = IntentKind.Blocked, Detail = detail };
    }

    private static Intent EnsureQuestState(string detail)
    {
        return new Intent { Kind = IntentKind.EnsureQuestState, Detail = detail };
    }

    private static Intent Take(string detail)
    {
        return new Intent { Kind = IntentKind.TakeQuest, Detail = detail };
    }

    private static Intent Deliver(string detail)
    {
        return new Intent { Kind = IntentKind.DeliverJade, Detail = detail };
    }

    private static Intent Claim(string detail)
    {
        return new Intent { Kind = IntentKind.ClaimReward, Detail = detail };
    }

    /// <summary>Награда по настройке: забрать или честно завершить день без клика.</summary>
    private static Intent RewardOrDone(Options options, string claimDetail)
    {
        return options.ClaimReward
            ? Claim(claimDetail)
            : Done("награда не забрана — по настройке");
    }

    private sealed class BuyCandidate
    {
        public BuyCandidate(PlayerShopView shop, int color, uint tid, uint cap, float distance)
        {
            Shop = shop;
            Color = color;
            Tid = tid;
            Cap = cap;
            Distance = distance;
        }

        public PlayerShopView Shop { get; }
        public int Color { get; }
        public uint Tid { get; }
        public uint Cap { get; }
        public float Distance { get; }
    }
}
