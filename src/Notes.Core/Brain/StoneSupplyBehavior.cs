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
/// Добыча камней подготовленного квеста до взятия (<see cref="PreparedQuest.Craft"/>, публичная сборка): строка очереди, которую бот
/// возьмёт, а в сумке не всё (<see cref="PreparedQuests.Items"/>), — купить недостающие 1 ур. у торговца одним разговором и
/// изготовить старшие у алхимика, уровни снизу вверх, рецепт — разговором (<see cref="StoneSupply"/>, пара NPC —
/// <see cref="StoneRoute"/>, дорога — автопуть). Задания этот ход не берут: взять разрешит та же проверка сумки
/// (<see cref="QuestBehavior"/>), когда всё будет.
/// <para>Не начинает: игра квест сегодня не даёт, денег или свободных ячеек меньше расчёта, изготовление на сервере не проверено —
/// причина в заметке строки (<see cref="QuestGuide.StoneNotes"/>), задания идут дальше. Состояния нет — каждый раз от сумки: после
/// вылета, смерти или «Стоп» докупает только разницу.</para>
/// <para>Защита денег: после каждого разговора — пауза <see cref="Settle"/> и расчёт заново по сумке (опоздавший ответ сервера не
/// вызовет вторую покупку); заказано за «Старт» на вариант больше полного набора — строка встаёт; первая покупка дороже расчёта
/// больше чем на 10 % — тоже.</para>
/// </summary>
public sealed class StoneSupplyBehavior(QuestGuide guide) : IBehavior, IMultiStepBehavior
{
    /// <summary>После разговора — столько до нового расчёта: ответ сервера на покупку и изготовление бывает поздним.</summary>
    public static readonly TimeSpan Settle = TimeSpan.FromSeconds(5);
    // Проверка игры «можно взять» — не чаще
    private static readonly TimeSpan CheckEvery = TimeSpan.FromSeconds(30);
    // Поход к NPC — до стольких метров от его места: дальше его видно в снимке, подойдёт разговор
    private const float TripTolerance = 10f;
    // Разговоров без итога подряд на вариант — столько, и строка встаёт
    private const int Failures = 3;
    // Покупка дороже расчёта во столько раз — строка встаёт
    private const double PriceSlack = 1.1;

    private sealed record Job(PreparedQuest Quest, StoneCraft Craft, int Id, IReadOnlyList<PreparedItem> Items, StonePlan Plan);

    private NpcDeal? _deal;
    private (int Id, StoneTrip Trip)? _trip;
    private DateTime _settleUntil;
    // Заказано штук 1 ур. за этот «Старт» по варианту — до ответа сервера: опоздавший ответ не даст купить сверх полного набора
    private readonly Dictionary<int, int> _ordered = [];
    private readonly Dictionary<int, string> _blocked = [];
    private readonly Dictionary<int, int> _failures = [];
    private readonly HashSet<int> _absent = [];
    private readonly Dictionary<int, (DateTime At, string? Why)> _checks = [];
    // Покупка в пути: вариант, деньги до, сколько ждали потратить — сверить после паузы
    private (int Id, int Before, int Expected)? _price;
    private bool _priceChecked;

    public string Name => "камни";
    public string? InMiddle => _deal is not null ? "добываю камни" : null;
    public string? Status { get; private set; }

    public bool Tick(BrainContext c)
    {
        Status = null;
        if (_deal is not null)
            return c.Aggressor is not null ? Drop(c) : Deal(c);
        // После разговора ждём ответ сервера, держа ход: иначе задания решат, что делать нечего, и остановят бота
        if (c.Now < _settleUntil)
        {
            Status = "камни: жду ответа сервера";
            return true;
        }
        if (_price is { } price)
            CheckPrice(c, price);
        if (c.Aggressor is not null || c.Fight.Busy || c.World.NpcDialogOpen == true || c.InMiddle is not null)
            return false;
        guide.StoneNotes.Clear();
        if (Next(c) is not { } job)
        {
            _trip = null;
            return false;
        }
        return Go(c, job);
    }

    // Первая строка очереди, которой нужны камни и которую можно добывать сейчас; остальным — заметка, почему нет
    private Job? Next(BrainContext c)
    {
        var w = c.World;
        if (guide.Queue is not { } queue || w.Quests is not { } journal)
            return null;
        foreach (var row in queue.State.Rows)
        {
            if (guide.Prepared.FirstOrDefault(q => q.VariantOf(row.Id) is not null) is not { Craft: { } craft } quest)
                continue;
            var taken = PreparedQuests.Taken(quest, journal);
            if ((taken ?? PreparedQuests.Pick(quest, journal, w.Host.Level)) is not { } id)
                continue;
            var items = PreparedQuests.Items(quest, id, w);
            if (items.All(i => !i.Missing))
                continue;
            // Взят: камни нужны, только пока их просит нынешняя часть (отдал торговцу — ждём награду, не докупаем)
            if (taken is not null && !journal.Any(q => q.Items.Any(t => items.Any(i => i.Tid == t.Tid))))
                continue;
            if (_blocked.TryGetValue(id, out var blocked))
            {
                Note(id, blocked);
                continue;
            }
            // Игра не даёт квест сегодня — ничего не покупаем
            if (taken is null && Check(c, id) is { } refused)
            {
                Note(id, refused);
                continue;
            }
            var plan = StoneSupply.Plan(craft, items, w.Inventory);
            if (plan.Unknown.Count > 0)
                continue;
            if (StoneSupply.Short(plan, w.Host.Money ?? 0, Free(w)) is { } shortage)
            {
                Note(id, shortage);
                continue;
            }
            if (plan.Make.Count > 0 && !guide.CanMake)
            {
                Note(id, "изготовление камней на этом сервере ещё не проверено — положите камни в сумку сами");
                continue;
            }
            var full = craft.FullSet(items);
            var ordered = _ordered.TryGetValue(id, out var n) ? n : 0;
            if (ordered + plan.BuyCount > full)
            {
                Block(c, quest, id, $"камни пропадают из сумки: куплено уже {ordered} из {full} — добычу остановил");
                continue;
            }
            return new Job(quest, craft, id, items, plan);
        }
        return null;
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
                Note(job.Id, buy ? "не знаю торговца с камнями на этой карте" : "не знаю алхимика на этой карте");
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
        Note(job.Id, Status.Substring("камни: ".Length));
        return DriveWalk.To(c, at, new DriveOptions { Tolerance = TripTolerance, What = $"{(buy ? "торговцу" : "алхимику")} {name}" });
    }

    private bool StartBuy(BrainContext c, Job job, Vendor vendor)
    {
        var lines = job.Plan.Buy.Select(b => (b.Tid, vendor.Goods.First(g => g.Tid == b.Tid).Index, b.Count)).ToList();
        var want = lines.ToDictionary(l => l.Tid, l => Count(c.World, l.Tid) + l.Count);
        var text = $"{job.Plan.BuyCount} шт. ({StoneSupply.Coins(job.Plan.Coins)} монет)";
        // Заказано — до отправки: если ответ опоздает, расчёт по сумке не купит сверх полного набора
        _ordered[job.Id] = (_ordered.TryGetValue(job.Id, out var n) ? n : 0) + job.Plan.BuyCount;
        if (!_priceChecked)
            _price ??= (job.Id, c.World.Host.Money ?? 0, job.Plan.Coins);
        _deal = new NpcDeal(vendor.Tid, job.Id, $"купить камни у {vendor.Name}", () => new NpcBuyAction(lines, $"камни: {text}"),
            w => want.All(x => Count(w, x.Key) >= x.Value), $"Купил камни у {vendor.Name}: {text}", "продал камни", tries: 1);
        Note(job.Id, $"покупаю камни: {text}");
        return Deal(c);
    }

    private bool StartMake(BrainContext c, Job job, ServiceNpc maker)
    {
        var step = job.Plan.Make[0];
        var want = Count(c.World, step.To) + step.Count;
        var text = $"рецепт {step.Recipe} ×{step.Count}";
        _deal = new NpcDeal(maker.Tid, job.Id, $"изготовить у {maker.Name}: {text}", () => new NpcMakeItemAction(step.Recipe, step.Count, step.To, $"изготовить {text}"),
            w => Count(w, step.To) >= want, $"Изготовил у {maker.Name}: {text}", "изготовил камни", tries: 1);
        Note(job.Id, $"изготавливаю камни у {maker.Name}");
        return Deal(c);
    }

    private bool Deal(BrainContext c)
    {
        var id = _deal!.Key;
        switch (_deal.Tick(c))
        {
            case DealStep.Done:
                _failures.Remove(id);
                Finish(c);
                return true;
            case DealStep.Failed:
                var why = _deal.Failed ?? "не вышло";
                Finish(c);
                c.Log.Warning($"Камни: {why} — пересчитаю по сумке");
                if ((_failures[id] = (_failures.TryGetValue(id, out var n) ? n : 0) + 1) >= Failures
                    && guide.Prepared.FirstOrDefault(q => q.VariantOf(id) is not null) is { } quest)
                    Block(c, quest, id, $"добыть камни не вышло {Failures} раза подряд ({why})");
                return true;
            default:
                Status = $"камни: {_deal.What}";
                return true;
        }
    }

    // Разговор кончен: пауза — потом расчёт заново по сумке
    private void Finish(BrainContext c) => (_deal, _settleUntil) = (null, c.Now + Settle);

    // Первая покупка: потрачено больше расчёта на 10 % — строка встаёт (цена не та, что в каталоге)
    private void CheckPrice(BrainContext c, (int Id, int Before, int Expected) price)
    {
        if (c.World.Host.Money is not { } now)
            return;
        var spent = price.Before - now;
        if (spent > price.Expected * PriceSlack && guide.Prepared.FirstOrDefault(q => q.VariantOf(price.Id) is not null) is { } quest)
            Block(c, quest, price.Id, $"камни дороже расчёта: потрачено {StoneSupply.Coins(spent)} вместо {StoneSupply.Coins(price.Expected)}");
        // Сверяем одну, первую покупку: дальше цена известна
        (_price, _priceChecked) = (null, true);
    }

    private void Block(BrainContext c, PreparedQuest quest, int id, string why)
    {
        if (_blocked.ContainsKey(id))
            return;
        _blocked[id] = why;
        Note(id, why);
        c.Alarm($"stones-{id}", $"«{quest.Title}»: {why}");
    }

    private void Note(int id, string text) => guide.StoneNotes[id] = text;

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
        Finish(c);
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
        (_deal, _trip, _settleUntil, _price, _priceChecked) = (null, null, default, null, false);
        _ordered.Clear();
        _blocked.Clear();
        _failures.Clear();
        _absent.Clear();
        _checks.Clear();
        guide.StoneNotes.Clear();
        Status = null;
    }
}
