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
/// <para>Защита денег: разговор без итога — ждём, пока в сумке что-то сменится, но не дольше <see cref="Settle"/>, и только потом
/// расчёт заново по сумке (опоздавший ответ сервера не вызовет вторую покупку); заказано за день больше полного набора нынешнего
/// варианта — строка встаёт; первая покупка дороже расчёта больше чем на 10 % — тоже. Учёт — у персонажа по ключу квеста
/// (<see cref="StoneLedger"/>).</para>
/// <para>Изготовление — одна команда на рецепт с полным числом: сервер делает камни по одному шагами таймера рецепта (замер 23.12:
/// первый через 0,3 с, следующие через 65 мс) и обрывает серию, если за это время придёт новая команда, ход или удар (следующее
/// дело в очереди кончает нынешнее без камня). Поэтому, пока камни не в сумке, ход держит разговор
/// (<see cref="NpcDeal"/>); сделано меньше (сумка полна, кончились материалы) — расчёт от сумки доделает остальное.</para>
/// </summary>
public sealed class StoneSupplyBehavior(QuestGuide guide) : IBehavior, IMultiStepBehavior
{
    /// <summary>Разговор без итога: ждать перемены в сумке не дольше этого — ответ сервера на покупку бывает поздним.</summary>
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
    // Разговор без итога: до каких пор ждать перемены в сумке и что в ней было (камни цепочек квеста)
    private DateTime _settleUntil;
    private string _settleBag = "";
    // Заказано за день, неудачи подряд и остановки — в учёте персонажа по ключу квеста (QuestGuide.Stones): переживают «Стоп/Старт»,
    // рост уровня и перезапуск окна
    private PreparedQuest? _dealQuest;
    private readonly HashSet<int> _absent = [];
    private readonly Dictionary<int, (DateTime At, string? Why)> _checks = [];
    // Покупка в пути: квест, деньги до, сколько ждали потратить — сверить после паузы
    private (PreparedQuest Quest, int Id, int Before, int Expected)? _price;
    private bool _priceChecked;

    public string Name => "камни";
    public string? InMiddle => _deal is not null ? "добываю камни" : null;
    public string? Status { get; private set; }

    public bool Tick(BrainContext c)
    {
        Status = null;
        if (_deal is not null)
            return c.Aggressor is not null ? Drop(c) : Deal(c);
        // Разговор без итога: ждём ответ сервера (перемену в сумке), держа ход — иначе задания решат, что делать нечего, и остановят бота
        if (c.Now < _settleUntil && Stones(c.World) == _settleBag)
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
            var day = guide.Stones.Today(quest.Key, c.Now);
            if (day.Blocked is { } blocked)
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
            // Сначала то, что не исправить деньгами: иначе игрок накопит монеты и только тогда узнает, что изготовления нет
            if (plan.Make.Count > 0 && !guide.CanMake)
            {
                Note(id, "изготовление камней на этом сервере ещё не проверено — положите камни в сумку сами");
                continue;
            }
            if (StoneSupply.Short(plan, w.Host.Money ?? 0, Free(w)) is { } shortage)
            {
                Note(id, shortage);
                continue;
            }
            // Предел — полный набор нынешнего варианта вместе с тем, что уже заказано сегодня (и на другом уровне)
            var full = craft.FullSet(items);
            if (day.Ordered + plan.BuyCount > full)
            {
                Block(c, quest, id, $"камни пропадают из сумки: куплено уже {day.Ordered} из {full} за сегодня — добычу остановил");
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
        var day = guide.Stones.Today(job.Quest.Key, c.Now);
        guide.Stones.Save(job.Quest.Key, day with { Ordered = day.Ordered + job.Plan.BuyCount });
        if (!_priceChecked)
            _price ??= (job.Quest, job.Id, c.World.Host.Money ?? 0, job.Plan.Coins);
        _dealQuest = job.Quest;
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
        _dealQuest = job.Quest;
        return Deal(c);
    }

    private bool Deal(BrainContext c)
    {
        var (id, quest) = (_deal!.Key, _dealQuest!);
        var day = guide.Stones.Today(quest.Key, c.Now);
        switch (_deal.Tick(c))
        {
            case DealStep.Done:
                if (day.Failures > 0)
                    guide.Stones.Save(quest.Key, day with { Failures = 0 });
                // Итог уже в сумке — дальше сразу
                Finish(c, wait: false);
                return true;
            case DealStep.Failed:
                var why = _deal.Failed ?? "не вышло";
                Finish(c, wait: true);
                c.Log.Warning($"Камни: {why} — пересчитаю по сумке");
                guide.Stones.Save(quest.Key, day = day with { Failures = day.Failures + 1 });
                if (day.Failures >= Failures)
                    Block(c, quest, id, $"добыть камни не вышло {Failures} раза подряд ({why})");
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
    }

    // Камни всех цепочек квестов с добычей в сумке — строкой: сменилась — сервер ответил
    private string Stones(WorldState w)
    {
        var tids = guide.Prepared.SelectMany(q => q.Craft?.Chains.SelectMany(ch => ch.Tids) ?? []).ToHashSet();
        return string.Join(",", w.Inventory.Where(i => tids.Contains(i.Tid)).GroupBy(i => i.Tid).OrderBy(g => g.Key).Select(g => $"{g.Key}:{g.Sum(i => i.Count)}"));
    }

    // Первая покупка: потрачено больше расчёта на 10 % — строка встаёт (цена не та, что в каталоге)
    private void CheckPrice(BrainContext c, (PreparedQuest Quest, int Id, int Before, int Expected) price)
    {
        _price = null;
        if (c.World.Host.Money is not { } now)
            return;
        var spent = price.Before - now;
        if (spent > price.Expected * PriceSlack)
            Block(c, price.Quest, price.Id, $"камни дороже расчёта: потрачено {StoneSupply.Coins(spent)} вместо {StoneSupply.Coins(price.Expected)}");
        // Сверяем первую покупку, которая прошла (деньги ушли): дальше цена известна; не прошла — сверим следующую
        _priceChecked = spent > 0;
    }

    private void Block(BrainContext c, PreparedQuest quest, int id, string why)
    {
        var day = guide.Stones.Today(quest.Key, c.Now);
        if (day.Blocked is not null)
            return;
        guide.Stones.Save(quest.Key, day with { Blocked = why });
        Note(id, why);
        c.Alarm($"stones-{quest.Key}", $"«{quest.Title}»: {why}");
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
        // Учёт за день (guide.Stones) не сбрасывается: предел трат и остановки живут весь день
        (_deal, _dealQuest, _trip, _settleUntil, _price, _priceChecked) = (null, null, null, default, null, false);
        _absent.Clear();
        _checks.Clear();
        guide.StoneNotes.Clear();
        Status = null;
    }
}
