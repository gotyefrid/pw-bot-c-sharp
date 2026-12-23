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
/// Добыча камней подготовленного квеста до взятия (<see cref="PreparedQuest.Craft"/>): строка очереди, которую бот
/// возьмёт, а в сумке не всё (<see cref="PreparedQuests.Items"/>), — купить недостающие 1 ур. у торговца одним разговором и
/// изготовить старшие у алхимика, уровни снизу вверх, рецепт за рецептом в одном разговоре (<see cref="StoneSupply"/>, пара NPC —
/// <see cref="StoneRoute"/>, дорога — автопуть). Задания этот ход не берут: взять разрешит та же проверка сумки
/// (<see cref="QuestBehavior"/>), когда всё будет.
/// <para>Вариантов сразу может быть два: старый взят на прошлом уровне и ещё просит камни, а игра даёт и новый. Камни — на оба одним
/// походом, старший камень из нужного старому не делаем; на оба не хватает денег или ячеек — сначала старому.</para>
/// <para>Не начинает: игра квест сегодня не даёт, денег или свободных ячеек меньше расчёта, изготовление на сервере не проверено —
/// причина в заметке строки (<see cref="QuestGuide.StoneNotes"/>), задания идут дальше. Состояния нет — каждый раз от сумки: после
/// вылета, смерти или «Стоп» докупает только разницу.</para>
/// <para>Разговор без итога — ждём, пока в сумке что-то сменится, но не дольше <see cref="Settle"/>, и только потом расчёт заново по
/// сумке. Не вышло <see cref="Failures"/> раза подряд — строка встаёт с причиной до следующего «Старт». Учёта трат нет: камни дёшевы,
/// редкая лишняя покупка (ответ опоздал ещё больше) не страшна.</para>
/// <para>Изготовление — одна команда на рецепт с полным числом: сервер делает камни по одному шагами таймера рецепта (замер 23.12:
/// первый через 0,3 с, следующие через 65 мс) и обрывает серию, если за это время придёт новая команда, ход или удар (следующее
/// дело в очереди кончает нынешнее без камня). Поэтому, пока камни не в сумке, ход держит разговор
/// (<see cref="NpcDeal"/>); сделано меньше (сумка полна, кончились материалы) — расчёт от сумки доделает остальное.</para>
/// </summary>
/// <param name="inGroup">Персонаж в группе: там действует очередь группы, а камни кладёт игрок — не добываем.</param>
public sealed class StoneSupplyBehavior(QuestGuide guide, Func<BrainContext, bool>? inGroup = null) : IBehavior, IMultiStepBehavior
{
    /// <summary>Разговор без итога: ждать перемены в сумке не дольше этого — ответ сервера на покупку бывает поздним.</summary>
    public static readonly TimeSpan Settle = TimeSpan.FromSeconds(5);
    // После своего разговора — столько держим ход, пока окно NPC открыто: закрывается оно не сразу, а задания при открытом окне решили бы,
    // что делать нечего. Не закрылось за CloseAgain — «закрыть» ещё раз
    private static readonly TimeSpan CloseWait = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan CloseAgain = TimeSpan.FromSeconds(1);
    // Проверка игры «можно взять» — не чаще
    private static readonly TimeSpan CheckEvery = TimeSpan.FromSeconds(30);
    // Поход к NPC — до стольких метров от его места: дальше его видно в снимке, подойдёт разговор
    private const float TripTolerance = 10f;
    // Разговоров без итога подряд на вариант — столько, и строка встаёт
    private const int Failures = 3;

    private sealed record Job(PreparedQuest Quest, StoneCraft Craft, IReadOnlyList<int> Ids, StonePlan Plan)
    {
        public int Id => Ids[0];
    }

    private NpcDeal? _deal;
    private (int Id, StoneTrip Trip)? _trip;
    // Разговор без итога: до каких пор ждать перемены в сумке и что в ней было (камни цепочек квеста)
    private DateTime _settleUntil;
    private string _settleBag = "";
    private DateTime _closeUntil;
    private DateTime _closeAt;
    private PreparedQuest? _dealQuest;
    // Разговоров без итога подряд и последняя причина — по ключу квеста, до «Стоп»
    private readonly Dictionary<string, (int Count, string Why)> _failed = [];
    private readonly HashSet<int> _absent = [];
    private readonly Dictionary<int, (DateTime At, string? Why)> _checks = [];
    // При каком журнале спрашивали: сменился (сдали старый вариант) — игра могла начать давать новый, спросить сразу
    private string _checksJournal = "";

    public string Name => "камни";
    public string? InMiddle => _deal is not null ? "добываю камни" : null;
    public string? Status { get; private set; }

    public bool Tick(BrainContext c)
    {
        Status = null;
        if (_deal is not null)
            return c.Aggressor is not null ? Drop(c) : Deal(c);
        if (c.World.NpcDialogOpen == true && c.Now < _closeUntil && c.Aggressor is null)
        {
            if (c.Now - _closeAt >= CloseAgain && c.Send(new NpcDialogCloseAction()) == SubmitStatus.Sent)
                _closeAt = c.Now;
            Status = "камни: закрываю окно NPC";
            return true;
        }
        // Разговор без итога: ждём ответ сервера (перемену в сумке), держа ход — иначе задания решат, что делать нечего, и остановят бота
        if (c.Now < _settleUntil && Stones(c.World) == _settleBag)
        {
            Status = "камни: жду ответа сервера";
            return true;
        }
        if (c.Aggressor is not null || c.Fight.Busy || c.World.NpcDialogOpen == true || c.InMiddle is not null)
            return false;
        guide.StoneNotes.Clear();
        if (inGroup?.Invoke(c) == true)
            return false;
        if (Next(c) is not { } job)
        {
            _trip = null;
            return false;
        }
        return Go(c, job);
    }

    // Первый квест очереди, вариантам которого нужны камни и который можно добывать сейчас; остальным — заметка, почему нет
    private Job? Next(BrainContext c)
    {
        var w = c.World;
        if (guide.Queue is not { } queue || w.Quests is not { } journal)
            return null;
        foreach (var quest in queue.State.Rows.Select(r => guide.Prepared.FirstOrDefault(q => q.VariantOf(r.Id) is not null)).OfType<PreparedQuest>().Distinct())
        {
            if (quest.Craft is not { } craft)
                continue;
            var active = Active(c, quest, queue, journal);
            // Сначала на все варианты сразу; не вышло — без последнего (взятые — первыми)
            for (var n = active.Count; n > 0; n--)
            {
                var items = active.Take(n).SelectMany(id => PreparedQuests.Items(quest, id, w)).GroupBy(i => i.Tid)
                    .Select(g => g.First() with { Need = g.Sum(i => i.Need) }).ToList();
                var lack = items.Where(i => i.Missing).Select(i => i.Tid).ToHashSet();
                if (lack.Count == 0)
                    break;
                var ids = active.Take(n).Where(id => quest.VariantOf(id)!.Items.Any(lack.Contains)).ToList();
                if (_failed.TryGetValue(quest.Key, out var failed) && failed.Count >= Failures)
                {
                    Note(ids, GaveUp(failed.Why));
                    break;
                }
                var plan = StoneSupply.Plan(craft, items, w.Inventory);
                if (plan.Unknown.Count > 0)
                    continue;
                // Сначала то, что не исправить деньгами: иначе игрок накопит монеты и только тогда узнает, что изготовления нет
                if (plan.Make.Count > 0 && !guide.CanMake)
                    Note(ids, "изготовление камней на этом сервере ещё не проверено — положите камни в сумку сами");
                else if (StoneSupply.Short(plan, w.Host.Money ?? 0, Free(w)) is { } shortage)
                    Note(ids, shortage);
                else
                    return new Job(quest, craft, ids, plan);
            }
        }
        return null;
    }

    // Варианты квеста, которым сейчас нужны камни, по порядку очереди: взятые, пока их часть просит камни (отдал торговцу — ждём награду,
    // не докупаем), и вариант нынешнего уровня, если игра даёт его взять. Застрявшему не добываем, но лежащее ему бережём
    private List<int> Active(BrainContext c, PreparedQuest quest, QuestQueue queue, IReadOnlyList<QuestInfo> journal)
    {
        var level = c.World.Host.Level;
        var (taken, now) = (PreparedQuests.Taken(quest, journal), quest.VariantAt(level)?.IdAt(level));
        var active = new List<int>();
        var ids = string.Join(",", journal.Select(q => q.Id));
        if (ids != _checksJournal)
            _checks.Clear();
        _checksJournal = ids;
        foreach (var id in queue.State.Rows.Select(r => r.Id).Where(id => taken.Contains(id) || id == now))
        {
            var missing = PreparedQuests.Items(quest, id, c.World).Any(i => i.Missing);
            if (taken.Contains(id))
            {
                if (PreparedQuests.Asks(quest, id, journal) && !(missing && queue.IsStuck(id, c.Now)))
                    active.Add(id);
            }
            // Игра не даёт квест сегодня — ничего не покупаем
            else if (missing || active.Count > 0)
            {
                if (Check(c, id) is not { } refused)
                    active.Add(id);
                else if (missing)
                    Note([id], refused);
            }
        }
        return active;
    }

    // Проверка игры «можно взять» (раз в CheckEvery): null — можно; иначе почему нет
    private string? Check(BrainContext c, int id)
    {
        if (_checks.TryGetValue(id, out var known) && c.Now - known.At < CheckEvery)
            return known.Why;
        var asked = c.Executor.Control.Calls.QuestChecks([id]);
        var why = asked is { Ok: true, Values: { Count: 1 } values } && values[0] is var code
            ? code == 0 ? null : $"сейчас нельзя взять: {QuestRefusals.Text(code) ?? $"код {code}"} — камни не покупаю"
            : $"не проверить, даст ли игра квест ({asked.Details}) — камни не покупаю";
        _checks[id] = (c.Now, why);
        return why;
    }

    private bool Go(BrainContext c, Job job)
    {
        var w = c.World;
        var (buy, make) = (job.Plan.Buy.Count > 0, job.Plan.Make.Count > 0);
        if (_trip is not { } known || known.Id != job.Id || buy && known.Trip.Vendor is null || !buy && make && known.Trip.Maker is null)
        {
            var vendors = buy
                ? (c.Vendors?.Invoke(w) ?? []).Where(v => job.Craft.Shops.Contains(v.Service) && job.Plan.Buy.All(b => v.Goods.Any(g => g.Tid == b.Tid))).ToList()
                : [];
            var makers = make ? guide.Makers?.Invoke(w, job.Craft.MakeService) ?? [] : [];
            if (StoneRoute.Pick(w.Host.Position, vendors, makers, QuestNpc(job.Id), buy, make, _absent) is not { } trip)
            {
                Note(job.Ids, buy ? "не знаю торговца с камнями на этой карте" : "не знаю алхимика на этой карте");
                return false;
            }
            _trip = (job.Id, trip);
            c.Log.Info($"Камни для «{job.Quest.Title}»: купить {job.Plan.BuyCount} шт. ({StoneSupply.Coins(job.Plan.Coins)} монет), " +
                       $"изготовить {job.Plan.Make.Sum(m => m.Count)}; " +
                       string.Join(" → ", new[] { trip.Vendor?.Name, trip.Maker?.Name }.OfType<string>()));
        }
        var to = _trip!.Value.Trip;
        var (tid, name, at) = buy ? (to.Vendor!.Tid, to.Vendor.Name, to.Vendor.At) : (to.Maker!.Tid, to.Maker.Name, to.Maker.At);
        if (w.Npcs.Any(n => n.Kind == NpcKind.Npc && n.Tid == tid && n.Offset.Direct <= SellBehavior.VendorRange))
            return buy ? StartBuy(c, job, to.Vendor!) : StartMake(c, job, to.Maker!);
        if (at.HorizontalDistanceTo(w.Host.Position) <= TripTolerance)
        {
            c.Log.Warning($"Камни: {name} нет на месте — другая пара");
            (_trip, _) = (null, _absent.Add(tid));
            return false;
        }
        Status = $"камни: иду к {(buy ? "торговцу" : "алхимику")} {name}";
        Note(job.Ids, Status.Substring("камни: ".Length));
        return DriveWalk.To(c, at, new DriveOptions { Tolerance = TripTolerance, What = $"{(buy ? "торговцу" : "алхимику")} {name}" });
    }

    private bool StartBuy(BrainContext c, Job job, Vendor vendor)
    {
        var lines = job.Plan.Buy.Select(b => (b.Tid, vendor.Goods.First(g => g.Tid == b.Tid).Index, b.Count)).ToList();
        var want = lines.ToDictionary(l => l.Tid, l => Count(c.World, l.Tid) + l.Count);
        var text = $"{job.Plan.BuyCount} шт. ({StoneSupply.Coins(job.Plan.Coins)} монет)";
        _dealQuest = job.Quest;
        _deal = new NpcDeal(vendor.Tid, job.Id, $"купить камни у {vendor.Name}", () => new NpcBuyAction(lines, $"камни: {text}"),
            w => want.All(x => Count(w, x.Key) >= x.Value), $"Купил камни у {vendor.Name}: {text}", "продал камни", tries: 1);
        Note(job.Ids, $"покупаю камни: {text}");
        return Deal(c);
    }

    private bool StartMake(BrainContext c, Job job, ServiceNpc maker)
    {
        var ask = MakeAsk(c, job, maker);
        _deal = new NpcDeal(maker.Tid, job.Id, ask.What, ask.Request, ask.Done, ask.DoneLog, "изготовил камни", tries: 1, next: after => NextMake(after, job, maker));
        Note(job.Ids, $"изготавливаю камни у {maker.Name}");
        _dealQuest = job.Quest;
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
        return Next(c) is { Plan: { Buy.Count: 0, Make.Count: > 0 } } job && job.Quest == made.Quest ? MakeAsk(c, job, maker) : null;
    }

    private bool Deal(BrainContext c)
    {
        var quest = _dealQuest!;
        switch (_deal!.Tick(c))
        {
            case DealStep.Done:
                _failed.Remove(quest.Key);
                // Итог уже в сумке — дальше сразу
                Finish(c, wait: false);
                return true;
            case DealStep.Failed:
                var why = _deal.Failed ?? "не вышло";
                Finish(c, wait: true);
                c.Log.Warning($"Камни: {why} — пересчитаю по сумке");
                var count = _failed.TryGetValue(quest.Key, out var known) ? known.Count + 1 : 1;
                _failed[quest.Key] = (count, why);
                if (count >= Failures)
                    c.Alarm($"stones-{quest.Key}", $"«{quest.Title}»: {GaveUp(why)}");
                return true;
            default:
                Status = $"камни: {_deal.What}";
                return true;
        }
    }

    // Разговор кончен: пауза — потом расчёт заново по сумке
    private void Finish(BrainContext c, bool wait)
    {
        _settleBag = wait ? Stones(c.World) : "";
        (_deal, _settleUntil) = (null, wait ? c.Now + Settle : default);
        (_closeAt, _closeUntil) = (c.Now, c.Now + CloseWait);
    }

    // Камни всех цепочек квестов с добычей в сумке — строкой: сменилась — сервер ответил
    private string Stones(WorldState w)
    {
        var tids = guide.Prepared.SelectMany(q => q.Craft?.Chains.SelectMany(ch => ch.Tids) ?? []).ToHashSet();
        return string.Join(",", w.Inventory.Where(i => tids.Contains(i.Tid)).GroupBy(i => i.Tid).OrderBy(g => g.Key).Select(g => $"{g.Key}:{g.Sum(i => i.Count)}"));
    }

    private static string GaveUp(string why) => $"добыть камни не вышло {Failures} раза подряд ({why}) — нажмите «Старт», чтобы попробовать ещё";

    private void Note(IEnumerable<int> ids, string text)
    {
        foreach (var id in ids)
            guide.StoneNotes[id] = text;
    }

    // Где NPC, который даёт задание (последний отрезок дороги); null — не знаем
    private Position? QuestNpc(int id)
        => guide.Card?.Invoke(id)?.Quest.GiverNpc is > 0 and var npc && guide.Points.WorldPlaces((int)npc) is { Count: > 0 } places ? places[0] : null;

    // Напали: разговор бросаем, окно закрываем; продолжим от сумки после боя
    private bool Drop(BrainContext c)
    {
        c.Log.Info("Напали — добычу камней прерываю");
        DriveWalk.Forget(c);
        if (c.World.NpcDialogOpen == true)
            c.Send(new NpcDialogCloseAction());
        Finish(c, wait: true);
        return false;
    }

    public void OnOutcome(BrainContext c, ActionOutcome outcome)
    {
        // Водитель не довёл до NPC — другая пара
        if (outcome is { Action: DriveAction drive, Status: ActionStatus.Rejected } && _trip is { } trip
            && (trip.Trip.Vendor?.At == drive.Goal || trip.Trip.Maker?.At == drive.Goal))
        {
            _absent.Add(trip.Trip.Vendor?.At == drive.Goal ? trip.Trip.Vendor.Tid : trip.Trip.Maker!.Tid);
            _trip = null;
            c.Log.Warning($"Камни: не дойти до NPC ({outcome.Details}) — другая пара");
        }
    }

    private static int Free(WorldState w) => Math.Max(0, w.InventorySlots - w.Inventory.Count);

    private static int Count(WorldState w, uint tid) => w.Inventory.Where(i => i.Tid == tid).Sum(i => i.Count);

    public void Reset()
    {
        (_deal, _dealQuest, _trip, _settleUntil, _closeUntil) = (null, null, null, default, default);
        _failed.Clear();
        _absent.Clear();
        _checks.Clear();
        guide.StoneNotes.Clear();
        Status = null;
    }
}
