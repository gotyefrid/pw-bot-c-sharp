using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.Brain.Follow;
using Notes.Core.Brain.Quests;
using Notes.Core.Logging;
using Notes.Core.Travel;
using Notes.Core.World;

namespace Notes.Core.Brain;

/// <summary>
/// Добыча камней подготовленного квеста (<see cref="PreparedQuest.Craft"/>) — часть шага задания (<see cref="QuestBehavior"/>): дошла
/// очередь взять квест или отдать камни, а в сумке не всё (<see cref="PreparedQuests.Items"/>), — купить недостающие 1 ур. у торговца
/// одним разговором и изготовить старшие у алхимика, уровни снизу вверх, рецепт за рецептом в одном разговоре (<see cref="StoneSupply"/>,
/// пара NPC — <see cref="StoneRoute"/>, дорога — автопуть). Когда и для каких вариантов — решают задания.
/// <para>Вариантов сразу может быть два: старый взят на прошлом уровне и ещё просит камни, а игра даёт и новый. Камни — на оба одним
/// походом, старший камень из нужного старому не делаем; на оба не хватает денег или ячеек — сначала старому.</para>
/// <para>Не начинает: денег или свободных ячеек меньше расчёта, изготовление на сервере не проверено, NPC не знаем — причина в заметке
/// строки, ход у других строк. Состояния нет — каждый раз от сумки: после вылета, смерти или «Стоп» докупает только разницу.</para>
/// <para>Разговор без итога — ждём, пока в сумке что-то сменится, но не дольше <see cref="Settle"/>, и только потом расчёт заново по
/// сумке. Не вышло <see cref="Failures"/> раза подряд — строка застревает до «Повторить» или «Старт». Учёта трат нет: камни дёшевы,
/// редкая лишняя покупка (ответ опоздал ещё больше) не страшна.</para>
/// <para>Изготовление — одна команда на рецепт с полным числом: сервер делает камни по одному шагами таймера рецепта (замер 23.12:
/// первый через 0,3 с, следующие через 65 мс) и обрывает серию, если за это время придёт новая команда, ход или удар (следующее
/// дело в очереди кончает нынешнее без камня). Поэтому, пока камни не в сумке, ход держит разговор
/// (<see cref="NpcDeal"/>); сделано меньше (сумка полна, кончились материалы) — расчёт от сумки доделает остальное.</para>
/// <para>Тем же походом — и предмет обычного задания, который продаёт NPC (<see cref="PlanGoods"/>, <see cref="QuestGoods"/>): только
/// купить. Он бывает дорогим, поэтому деньги ушли, а предмета нет — второй раз не платим, строка застревает.</para>
/// </summary>
/// <param name="paid">Сколько монет ушло на деле за покупку для задания.</param>
/// <param name="gaveUp">Не вышло <see cref="Failures"/> раза подряд: что добывали и почему не вышло.</param>
public sealed class StoneErrand(QuestGuide guide, Action<BrainContext, StoneErrand.Job, string> gaveUp, Action<BrainContext, StoneErrand.Job, int>? paid = null)
{
    /// <summary>Разговор без итога: ждать перемены в сумке не дольше этого — ответ сервера на покупку бывает поздним.</summary>
    public static readonly TimeSpan Settle = TimeSpan.FromSeconds(5);
    // После своего разговора — столько держим ход, пока окно NPC открыто: закрывается оно не сразу, а задания при открытом окне решили бы,
    // что делать нечего. Не закрылось за CloseAgain — «закрыть» ещё раз
    private static readonly TimeSpan CloseWait = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan CloseAgain = TimeSpan.FromSeconds(1);
    // Поход к NPC — до стольких метров от его места: дальше его видно в снимке, подойдёт разговор
    private const float TripTolerance = 10f;
    // Разговоров без итога подряд на вариант — столько, и строка встаёт
    private const int Failures = 3;
    // Дешевле этого за всё нужное число — сразу всё, цену на одной штуке не проверяем
    private const int Cheap = 1000;

    /// <summary>
    /// Что добыть: варианты <paramref name="Ids"/>, которым не хватает камней, из всех <paramref name="Active"/>, которым они сейчас нужны
    /// (взятые — первыми), расчёт и пара NPC.
    /// </summary>
    public sealed record Job(PreparedQuest Quest, StoneCraft? Craft, IReadOnlyList<int> Active, IReadOnlyList<int> Ids, StonePlan Plan)
    {
        public int Id => Ids[0];
        /// <summary>О чём поход — для лога и окна: «камни» или «покупка».</summary>
        public string Word => Craft is null ? "покупка" : "камни";
        public StoneTrip? Trip { get; init; }
        /// <summary>Где камни будут готовы: у последнего NPC похода.</summary>
        public Position? ReadyAt => Trip?.Maker?.At ?? Trip?.Vendor?.At;
    }

    private NpcDeal? _deal;
    // Начатый поход: пару NPC выбираем, когда до камней дошла очередь, и держим до его конца (Forget)
    private (int Id, StoneTrip Trip)? _trip;
    // О каком походе уже написали в лог
    private StoneTrip? _told;
    // Разговор без итога: до каких пор ждать перемены в сумке и что в ней было (камни цепочек квеста)
    private DateTime _settleUntil;
    private string _settleBag = "";
    private DateTime _closeUntil;
    private DateTime _closeAt;
    private Job? _dealJob;
    // Деньги и предметы до покупки для задания; null — следить не за чем
    private (int Money, string Bag)? _before;
    // Разговоров без итога подряд — по ключу квеста
    private readonly Dictionary<string, int> _failed = [];
    // Покупка для задания, за которую деньги ещё не ушли: сколько их было. Первая убыль — настоящая цена
    private (Job Job, int Money)? _unpaid;
    // Кого из NPC нет на месте или не дойти — и когда попробовать снова
    private readonly Dictionary<int, DateTime> _absent = [];
    // Почему команда NPC (купить, изготовить) не ушла в игру — в причину неудачи
    private string? _unsent;

    /// <summary>Идёт разговор с торговцем или алхимиком: не перебивать.</summary>
    public bool Talking => _deal is not null;
    public string? Status { get; private set; }

    /// <summary>В последнем расчёте покупки купить не у кого: торговца нет на месте или к нему не дойти.</summary>
    public bool NoVendor { get; private set; }

    /// <summary>Начатое — до конца: разговор, закрыть окно, ждать ответа сервера. false — начатого нет, ход свободен.</summary>
    public bool Continue(BrainContext c)
    {
        Status = null;
        SeePayment(c);
        if (_deal is not null)
            return c.Aggressor is not null ? Drop(c) : Deal(c);
        // Мастер телепортации по дороге от торговца — уже другое окно
        if (c.World.NpcDialogOpen == true && c.Now < _closeUntil && c.Aggressor is null && !c.Teleport.Riding(c))
        {
            if (c.Now - _closeAt >= CloseAgain && c.Send(new NpcDialogCloseAction()) == SubmitStatus.Sent)
                _closeAt = c.Now;
            Status = $"{_dealJob?.Word}: закрываю окно NPC";
            return true;
        }
        // Разговор без итога: ждём ответ сервера (перемену в сумке), держа ход — иначе задания решат, что делать нечего, и остановят бота
        if (c.Now < _settleUntil && Stones(c.World) == _settleBag)
        {
            Status = $"{_dealJob?.Word}: жду ответа сервера";
            return true;
        }
        // Так и не ответил, а деньги ушли — второй раз не платим
        var lost = _before is { } was && Stones(c.World) == was.Bag && c.World.Host.Money < was.Money;
        (_settleUntil, _before) = (default, null);
        if (!lost)
            return false;
        gaveUp(c, _dealJob!, "деньги ушли, а купленного в сумке нет — проверьте в игре; не пришло — нажмите «Повторить» или «Старт»");
        return true;
    }

    /// <summary>
    /// Купить предметы обычного задания <paramref name="id"/> (звено очереди): чего не хватает, у торговца ближе к <paramref name="near"/>;
    /// начатый поход держит своего. null — сейчас нельзя: почему — в <paramref name="note"/>. «Оставлять денег» не трогаем.
    /// </summary>
    public Job? PlanGoods(BrainContext c, QuestGoods goods, int id, string title, IReadOnlyList<(uint Tid, int Need, int Lack)> lacks, Position near,
        Func<uint, string?>? name, IDictionary<int, string> note)
    {
        NoVendor = false;
        var w = c.World;
        bool Absent(Vendor v) => AbsentNow(c, v.Tid);
        var going = _trip is { } known && known.Id == id ? known.Trip.Vendor : null;
        if (goods.Pick(lacks, near, v => Absent(v) || going is not null && !ReferenceEquals(v, going)) is not { } pick)
        {
            // Держались торговца, у которого остального нет, — выбрать заново
            if (going is not null)
                _trip = null;
            if (going is not null && goods.Pick(lacks, near, Absent) is { } other)
                pick = other;
            else
            {
                NoVendor = true;
                return null;
            }
        }
        // Настоящую цену покажет только покупка: нескольких недешёвых сначала берём по одному
        if (pick.Buy.Any(OneFirst))
            pick.Buy = pick.Buy.Select(b => OneFirst(b) ? b with { Count = 1 } : b).ToList();
        pick.Coins = pick.Buy.Sum(b => b.Count * goods.CostOf(pick.Vendor, b.Tid));
        bool OneFirst(StoneBuy b) => b.Count > 1 && !goods.Known(b.Tid) && b.Count * goods.CostOf(pick.Vendor, b.Tid) >= Cheap;
        var what = string.Join(", ", pick.Buy.Select(b => $"{(name?.Invoke(b.Tid) is { Length: > 0 } n ? $"«{n}»" : $"предмет {b.Tid}")}{(b.Count > 1 ? $" ×{b.Count}" : "")}"));
        var seller = $"{what} (продаёт {pick.Vendor.Name ?? $"NPC {pick.Vendor.Tid}"})";
        var keep = c.Settings.Develop.KeepMoney ?? DevelopBehavior.AutoKeepMoney(w.Host.Level);
        // shortcut: размер стопки не читаем — на каждый предмет без начатой стопки одна ячейка; не влезло — сервер откажет
        var slots = pick.Buy.Count(b => !w.Inventory.Any(i => i.Tid == b.Tid && i.MaxCount - i.Count >= b.Count));
        if (c.StrangeWindow >= BrainContext.StrangeWindowWait)
            note[id] = "открыто окно NPC — закройте его в игре";
        else if ((long)pick.Coins + keep > (w.Host.Money ?? 0))
            note[id] = $"купить {seller}: нужно {StoneSupply.Coins(pick.Coins)} монет сверх запаса {StoneSupply.Coins(keep)} («Оставлять денег»), есть {StoneSupply.Coins(w.Host.Money ?? 0)}";
        else if (slots > Free(w))
            note[id] = $"купить {seller}: нет места в сумке, нужно ячеек: {slots}, свободно: {Free(w)}";
        else
            return new Job(new PreparedQuest($"goods{id}", title, []), null, [id], [id], new StonePlan(pick.Buy, [], pick.Coins, slots, [])) { Trip = new StoneTrip(pick.Vendor, null) };
        return null;
    }

    /// <summary>
    /// Что добыть вариантам <paramref name="active"/> квеста. null — всё есть или сейчас нельзя: почему — в <paramref name="note"/> по
    /// номеру варианта.
    /// </summary>
    public Job? Plan(BrainContext c, PreparedQuest quest, IReadOnlyList<int> active, IDictionary<int, string> note)
    {
        if (Lack(c, quest, active, note) is not { } job)
            return null;
        // Чужое окно ждём недолго, потом строка отложена с причиной, пока его не закроют
        if (c.StrangeWindow >= BrainContext.StrangeWindowWait)
        {
            Note(note, job.Ids, "открыто окно NPC — закройте его в игре");
            return null;
        }
        var (buy, make) = (job.Plan.Buy.Count > 0, job.Plan.Make.Count > 0);
        var picked = _trip?.Trip;
        if (_trip is not { } known || known.Id != job.Id || buy && known.Trip.Vendor is null || !buy && make && known.Trip.Maker is null)
        {
            var w = c.World;
            var vendors = buy
                ? (c.Vendors?.Invoke(w) ?? []).Where(v => job.Craft!.Shops.Contains(v.Service) && job.Plan.Buy.All(b => v.Goods.Any(g => g.Tid == b.Tid))).ToList()
                : [];
            var makers = make ? guide.Makers?.Invoke(w, job.Craft!.MakeService) ?? [] : [];
            picked = StoneRoute.Pick(w.Host.Position, vendors, makers, QuestNpc(job.Id), buy, make, _absent.Keys.Where(t => AbsentNow(c, t)).ToList());
            if (picked is null)
            {
                Note(note, job.Ids, buy ? "не знаю торговца с камнями на этой карте" : "не знаю алхимика на этой карте");
                return null;
            }
        }
        return job with { Trip = picked };
    }

    // Чего не хватает вариантам и как это получить: сначала на все сразу; не вышло — без последнего (взятые — первыми)
    private Job? Lack(BrainContext c, PreparedQuest quest, IReadOnlyList<int> active, IDictionary<int, string> note)
    {
        var w = c.World;
        if (quest.Craft is not { } craft)
            return null;
        for (var n = active.Count; n > 0; n--)
        {
            var items = active.Take(n).SelectMany(id => PreparedQuests.Items(quest, id, w)).GroupBy(i => i.Tid)
                .Select(g => g.First() with { Need = g.Sum(i => i.Need) }).ToList();
            var lack = items.Where(i => i.Missing).Select(i => i.Tid).ToHashSet();
            if (lack.Count == 0)
                return null;
            var ids = active.Take(n).Where(id => quest.VariantOf(id)!.Items.Any(lack.Contains)).ToList();
            var plan = StoneSupply.Plan(craft, items, w.Inventory);
            if (plan.Unknown.Count > 0)
                continue;
            // Сначала то, что не исправить деньгами: иначе игрок накопит монеты и только тогда узнает, что изготовления нет
            if (plan.Make.Count > 0 && !guide.CanMake)
                Note(note, ids, "изготовление камней на этом сервере ещё не проверено — положите камни в сумку сами");
            else if (StoneSupply.Short(plan, w.Host.Money ?? 0, Free(w)) is { } shortage)
                Note(note, ids, shortage);
            else
                return new Job(quest, craft, active, ids, plan);
        }
        return null;
    }

    /// <summary>Шаг уже не за камнями: в следующий раз пара NPC — от нового места.</summary>
    public void Forget() => _trip = null;

    /// <summary>Добывать: идти к NPC и говорить с ним. false — сейчас не до того (бой, открыто чужое окно).</summary>
    public bool Go(BrainContext c, Job job)
    {
        var w = c.World;
        if (c.Aggressor is not null || c.Fight.Busy)
        {
            Status = $"{job.Word}: жду, пока закончится бой";
            return false;
        }
        // Окно мастера, к которому привёл автопуть, — своё
        if (w.NpcDialogOpen == true && !c.Teleport.Riding(c))
        {
            Status = $"{job.Word}: открыто окно NPC, жду, пока его закроют";
            return false;
        }
        var buy = job.Plan.Buy.Count > 0;
        _trip = (job.Id, job.Trip!);
        if (job.Trip != _told)
        {
            _told = job.Trip;
            c.Log.Info($"{(job.Craft is null ? "Покупка" : "Камни")} для «{job.Quest.Title.Trim('«', '»')}»: купить {job.Plan.BuyCount} шт. ({StoneSupply.Coins(job.Plan.Coins)} монет), " +
                       (job.Craft is null ? "" : $"изготовить {job.Plan.Make.Sum(m => m.Count)}; ") +
                       string.Join(" → ", new[] { job.Trip!.Vendor?.Name, job.Trip.Maker?.Name }.OfType<string>()));
        }
        var to = job.Trip!;
        var (tid, name, at) = buy ? (to.Vendor!.Tid, to.Vendor.Name, to.Vendor.At) : (to.Maker!.Tid, to.Maker.Name, to.Maker.At);
        if (w.Npcs.Any(n => n.Kind == NpcKind.Npc && n.Tid == tid && n.Offset.Direct <= SellBehavior.VendorRange))
        {
            // Пришли раньше, чем автопуть договорил с мастером: его окно закрыть, иначе попросим не того
            c.Teleport.Cancel(c, $"{name} уже рядом", "говорю с ним");
            if (w.NpcDialogOpen == true)
            {
                Status = $"{job.Word}: закрывается окно мастера телепортации";
                return true;
            }
            return buy ? StartBuy(c, job, to.Vendor!) : StartMake(c, job, to.Maker!);
        }
        // Торговцы — основного мира: из подземелья автопуть выведет через дверь
        var away = w.MapFolder != MapInfo.MainWorld;
        if (!away && at.HorizontalDistanceTo(w.Host.Position) <= TripTolerance)
        {
            c.Log.Warning($"{Capital(job)}: {name} нет на месте — {(job.Craft is null ? "другой торговец" : "другая пара")}");
            (_trip, _absent[tid]) = (null, c.Now + QuestQueue.StuckRetry);
            return true;
        }
        Status = $"{job.Word}: иду к {(buy ? "торговцу" : "алхимику")} {name}";
        return DriveWalk.To(c, at, new DriveOptions { Tolerance = TripTolerance, What = $"{(buy ? "торговцу" : "алхимику")} {name}", Map = away ? GameFiles.GameMaps.WorldId : null });
    }

    private bool StartBuy(BrainContext c, Job job, Vendor vendor)
    {
        var lines = job.Plan.Buy.Select(b => (b.Tid, vendor.Goods.First(g => g.Tid == b.Tid).Index, b.Count)).ToList();
        var want = lines.ToDictionary(l => l.Tid, l => Count(c.World, l.Tid) + l.Count);
        var text = $"{job.Plan.BuyCount} шт. ({StoneSupply.Coins(job.Plan.Coins)} монет)";
        _dealJob = job;
        _before = job.Craft is null && c.World.Host.Money is { } money ? (money, Stones(c.World)) : null;
        _unpaid = _before is { } had ? (job, had.Money) : null;
        var goods = job.Craft is null ? "нужное заданию" : "камни";
        _deal = new NpcDeal(vendor.Tid, job.Id, $"купить {goods} у {vendor.Name}", () => new NpcBuyAction(lines, $"{job.Word}: {text}"),
            w => want.All(x => Count(w, x.Key) >= x.Value), $"Купил {goods} у {vendor.Name}: {text}", $"продал {goods}", tries: 1);
        return Deal(c);
    }

    // Деньги убыли в первый раз после просьбы — это плата; снимок денег бывает позже снимка сумки, ждём и после разговора (Settle)
    private void SeePayment(BrainContext c)
    {
        if (_unpaid is not { } was)
            return;
        if (_deal is null && c.Now - _closeAt > Settle)
            _unpaid = null;
        else if (c.World.Host.Money is { } money && money < was.Money)
        {
            _unpaid = null;
            paid?.Invoke(c, was.Job, was.Money - money);
        }
    }

    private bool AbsentNow(BrainContext c, int tid) => _absent.TryGetValue(tid, out var until) && c.Now < until;

    private bool StartMake(BrainContext c, Job job, ServiceNpc maker)
    {
        var ask = MakeAsk(c, job, maker);
        _deal = new NpcDeal(maker.Tid, job.Id, ask.What, ask.Request, ask.Done, ask.DoneLog, "изготовил камни", tries: 1, next: after => NextMake(after, job, maker));
        _dealJob = job;
        return Deal(c);
    }

    private static NpcAsk MakeAsk(BrainContext c, Job job, ServiceNpc maker)
    {
        var step = job.Plan.Make[0];
        var want = Count(c.World, step.To) + step.Count;
        var text = $"рецепт {step.Recipe} ×{step.Count}";
        return new NpcAsk($"изготовить у {maker.Name}: {text}", () => new NpcMakeItemAction(step.Recipe, step.Count, step.To, $"изготовить {text}"),
            w => Count(w, step.To) >= want, $"Изготовил у {maker.Name}: {text}");
    }

    // Рецепт готов — следующий в том же разговоре, по расчёту от сумки; делать нечего или нужен другой NPC — null, окно закрываем
    private NpcAsk? NextMake(BrainContext c, Job made, ServiceNpc maker)
    {
        _failed.Remove(made.Quest.Key);
        return Lack(c, made.Quest, made.Active, new Dictionary<int, string>()) is { Plan: { Buy.Count: 0, Make.Count: > 0 } } job ? MakeAsk(c, job, maker) : null;
    }

    private bool Deal(BrainContext c)
    {
        var job = _dealJob!;
        switch (_deal!.Tick(c))
        {
            case DealStep.Done:
                _failed.Remove(job.Quest.Key);
                // Итог уже в сумке — дальше сразу
                _before = null;
                Finish(c, wait: false);
                return true;
            case DealStep.Failed:
                var why = (_deal.Failed ?? "не вышло") + (_unsent is null ? "" : $": {_unsent}");
                Finish(c, wait: true);
                c.Log.Warning($"{Capital(job)}: {why} — пересчитаю по сумке");
                var count = _failed[job.Quest.Key] = _failed.TryGetValue(job.Quest.Key, out var known) ? known + 1 : 1;
                if (count >= Failures)
                {
                    _failed.Remove(job.Quest.Key);
                    gaveUp(c, job, $"{(job.Craft is null ? "купить нужное" : "добыть камни")} не вышло {Failures} раза подряд ({why}) — нажмите «Повторить» или «Старт»");
                }
                return true;
            default:
                Status = $"{job.Word}: {_deal.What}";
                return true;
        }
    }

    // Разговор кончен: пауза — потом расчёт заново по сумке
    private void Finish(BrainContext c, bool wait)
    {
        _settleBag = wait ? Stones(c.World) : "";
        (_deal, _unsent, _settleUntil) = (null, null, wait ? c.Now + Settle : default);
        (_closeAt, _closeUntil) = (c.Now, c.Now + CloseWait);
    }

    private static string Capital(Job job) => job.Craft is null ? "Покупка" : "Камни";

    // Камни всех цепочек квестов с добычей и то, что покупали, в сумке — строкой: сменилась — сервер ответил
    private string Stones(WorldState w)
    {
        var tids = guide.Prepared.SelectMany(q => q.Craft?.Chains.SelectMany(ch => ch.Tids) ?? []).Concat(_dealJob?.Plan.Buy.Select(b => b.Tid) ?? []).ToHashSet();
        return string.Join(",", w.Inventory.Where(i => tids.Contains(i.Tid)).GroupBy(i => i.Tid).OrderBy(g => g.Key).Select(g => $"{g.Key}:{g.Sum(i => i.Count)}"));
    }

    private static void Note(IDictionary<int, string> note, IEnumerable<int> ids, string text)
    {
        foreach (var id in ids)
            note[id] = text;
    }

    // Места NPC, который даёт задание (последний отрезок дороги); пусто — не знаем
    private IReadOnlyList<Position> QuestNpc(int id)
        => guide.Card?.Invoke(id)?.Quest.GiverNpc is > 0 and var npc ? guide.Points.WorldPlaces((int)npc) : [];

    // Напали: разговор бросаем, окно закрываем; продолжим от сумки после боя
    private bool Drop(BrainContext c)
    {
        c.Log.Info($"Напали — {(_dealJob is { Craft: null } ? "покупку" : "добычу камней")} прерываю");
        DriveWalk.Forget(c);
        if (c.World.NpcDialogOpen == true)
            c.Send(new NpcDialogCloseAction());
        Finish(c, wait: true);
        return false;
    }

    /// <summary>Итог похода к торговцу или алхимику; false — не наш.</summary>
    public bool OnOutcome(BrainContext c, ActionOutcome outcome)
    {
        if (outcome is { Action: NpcMakeItemAction or NpcBuyAction, Status: ActionStatus.Failed })
            _unsent = outcome.Details;
        // Водитель не довёл до NPC — другая пара
        if (c.Flight.GaveUp(outcome) is { } drive && _trip is { } trip
            && (trip.Trip.Vendor?.At == drive.Goal || trip.Trip.Maker?.At == drive.Goal))
        {
            _absent[trip.Trip.Vendor?.At == drive.Goal ? trip.Trip.Vendor.Tid : trip.Trip.Maker!.Tid] = c.Now + QuestQueue.StuckRetry;
            _trip = null;
            c.Log.Warning($"Не дойти до NPC за нужным заданию ({outcome.Details}) — ищу другого");
            return true;
        }
        return false;
    }

    private static int Free(WorldState w) => Math.Max(0, w.InventorySlots - w.Inventory.Count);

    private static int Count(WorldState w, uint tid) => w.Inventory.Where(i => i.Tid == tid).Sum(i => i.Count);

    public void Reset()
    {
        (_deal, _dealJob, _trip, _unsent, _settleUntil, _closeUntil, _before, _unpaid, NoVendor) = (null, null, null, null, default, default, null, null, false);
        _failed.Clear();
        _absent.Clear();
        _told = null;
        Status = null;
    }
}
