using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.Brain.Quests;
using Notes.Core.Logging;
using Notes.Core.World;

namespace Notes.Core.Brain;

// Предмет задания продаёт NPC: дешёвое (QuestGoods) бот покупает сам — тем же походом, что камни (StoneErrand): ровно сколько не
// хватает, каждый себе; нет денег или места — строка ждёт с причиной, как подготовленный квест (_preparedWhy). Дорогое (и по той цене,
// что взял сервер, — Paid) — строка застряла с советом купить самому: предмет появился в сумке — продолжает
public sealed partial class QuestBehavior
{
    // Код проверки игры «нет нужных предметов» (QuestRefusals)
    private const uint NoItems = 9;
    private QuestGoods _goods = QuestGoods.None;
    private IReadOnlyList<Vendor>? _goodsOf;
    // Сколько сервер взял за штуку на деле: tid → монеты
    private readonly Dictionary<uint, int> _paid = [];
    // Покупка для задания, которое игра выдаёт сама (идти за ним не к кому): шага у него в плане нет
    private StoneErrand.Job? _loose;

    // Торговцев знаем из основного мира: в подземелье список пуст — помним прочитанный
    private QuestGoods GoodsNow(BrainContext c)
    {
        if (_queueRun is not null && c.Vendors?.Invoke(c.World) is { Count: > 0 } all && !ReferenceEquals(all, _goodsOf))
            (_goodsOf, _goods, _offers, _plan) = (all, new QuestGoods(all, _paid), null, null);
        return _goods;
    }

    // Чего из нужного нет в сумке — по самой сумке: число в журнале может отстать от покупки
    private static List<(uint Tid, int Need, int Lack)> Lacks(WorldState w, IEnumerable<QuestTarget>? needs)
        => (needs ?? []).GroupBy(n => n.Tid).Select(g => (Tid: g.Key, Need: g.Sum(n => n.Need)))
            .Select(n => (n.Tid, n.Need, Lack: n.Need - w.QuestItemCount(n.Tid) - w.Inventory.Where(i => i.Tid == n.Tid).Sum(i => i.Count)))
            .Where(n => n.Lack > 0).ToList();

    // Нужное, чтобы взять задание, бот может купить целиком (игра отказала только из-за предметов, уровень подходит) — берём его в план:
    // перед разговором купит
    private bool CanBuyToTake(BrainContext c, QuestInfo quest)
        => PreparedOf(quest.Id) is null && Card(quest.Id) is { NeedItems.Count: > 0 } card && !(card.MinLevel > c.World.Host.Level)
           && Lacks(c.World, card.NeedItems).All(n => _goods.Buys(n.Tid, n.Need));

    // Что купить заданиям очереди: поход (_stoneJobs) или почему пока нельзя (_preparedWhy). Вместе с ненужным не покупаем: чего-то
    // другого для задания взять негде — сначала скажет об этом
    private void Goods(BrainContext c, QuestPlan plan, IReadOnlyList<QuestInfo> journal)
    {
        _loose = null;
        if (_queueRun is not { } run)
            return;
        BoughtByPlayer(c, run, journal);
        TakeAdvice(c, run);
        foreach (var step in Firsts(plan))
        {
            var needs = step.Kind switch
            {
                QuestStepKind.Take => Card(step.Quest.Id)?.NeedItems,
                QuestStepKind.Do when step.Quest.Goal == QuestGoals.Collect && Taken(c, step.Quest) => step.Quest.Items,
                _ => null,
            };
            if (QueueLink(c, step.Quest) is not { } link || PreparedOf(link) is not null || QueueStuck(c, step.Quest))
                continue;
            if (Lacks(c.World, needs) is not { Count: > 0 } lacks)
            {
                if (Taken(c, step.Quest) && LacksNext(c, run, link) is { } next)
                    Buy(c, link, QuestPlanner.Title(step.Quest), next, c.World.Host.Position);
                continue;
            }
            var buy = lacks.Where(n => _goods.Buys(n.Tid, n.Need)).ToList();
            if (buy.Count == 0 || step.Kind == QuestStepKind.Do && lacks.Except(buy).Any(n => Mines(step.Quest, [new QuestTarget(n.Tid, n.Need, null)]).Count == 0))
                continue;
            // В группе — к торговцу у места шага: туда идут все
            var near = _task is { Step.Kind: QuestStepKind.Do } task && task.Step.Quest == step.Quest.Id ? task.At : c.World.Host.Position;
            Buy(c, link, QuestPlanner.Title(step.Quest), buy, near);
        }
    }

    private StoneErrand.Job? Buy(BrainContext c, int link, string title, List<(uint Tid, int Need, int Lack)> lacks, Position near)
    {
        // Выпили нужное заданию, а других банок так и нет: купим — выпьем снова
        if (lacks.Where(n => c.DrankKept.Contains(n.Tid)).Select(n => NameOf(n.Tid)).FirstOrDefault() is { } drunk
            && c.Spare(i => PotionPolicy.Fits(i, PotionKind.Hp) && i.Potion!.RequiredLevel <= c.World.Host.Level).Count == 0)
        {
            _preparedWhy[link] = $"{drunk} пришлось выпить: других банок HP нет — положите в сумку банки HP, тогда куплю для задания снова";
            return null;
        }
        var job = _stones.PlanGoods(c, _goods, link, title, lacks, near, _guide.ItemName, _preparedWhy);
        if (job is not null)
            _stoneJobs.Add(job);
        else if (_stones.NoVendor)
        {
            // Повтор — как у всего застрявшего: через QuestQueue.StuckRetry
            Stuck(c, link, $"купить {string.Join(", ", lacks.Select(n => NameOf(n.Tid)))} не у кого: торговца нет на месте или к нему не дойти{BuyYourself}", once: true);
            _queueRun!.Queue.WaitsBuyer(link, c.World.Host.Name);
        }
        return job;
    }

    // Следующее звено игра выдаст сама, как только кончится это, но только с предметами в сумке — купить их заранее. null — не нужно
    // (или купить можно не всё)
    private List<(uint Tid, int Need, int Lack)>? LacksNext(BrainContext c, QueueRun run, int link)
    {
        var after = run.Rows.Select(r => r.Pending.SkipWhile(id => id != link).Skip(1).FirstOrDefault());
        foreach (var id in after.Append(Card(link)?.Award?.NextQuest ?? 0).Where(id => id != 0 && run.Rank.ContainsKey(id)).Distinct())
            if (!run.Queue.IsStuck(id, c.Now) && Card(id) is { Quest.GiverNpc: 0, NeedItems.Count: > 0 } card && c.World.Quests?.Any(q => q.Id == id) != true
                && CanBuyToTake(c, card.Quest) && Lacks(c.World, card.NeedItems) is { Count: > 0 } lacks)
                return lacks;
        return null;
    }

    // Сколько сервер взял за покупку. Больше расчёта — дальше считаем по этой цене: и предел QuestGoods.Limit, и запас денег
    private void Paid(BrainContext c, StoneErrand.Job job, int spent)
    {
        foreach (var (tid, price) in job.Plan.Buy.Select(b => (b.Tid, (long)_goods.CostOf(job.Trip!.Vendor!, b.Tid))).ToList())
            _paid[tid] = (int)Math.Min(int.MaxValue, (price * spent + job.Plan.Coins - 1) / job.Plan.Coins);
        if (spent <= job.Plan.Coins)
            return;
        c.Log.Warning($"Покупка для «{job.Quest.Title.Trim('«', '»')}»: взяли {StoneSupply.Coins(spent)} монет, по расчёту {StoneSupply.Coins(job.Plan.Coins)} — дальше считаю по настоящей цене");
        (_offers, _plan) = (null, null);
    }

    // Игра не даёт взять без предмета, а сам бот его не купит — совет вместо «нет нужных предметов»
    private void TakeAdvice(BrainContext c, QueueRun run)
    {
        foreach (var id in _refusedCodes.Where(r => r.Value == NoItems && run.Rank.ContainsKey(r.Key) && PreparedOf(r.Key) is null).Select(r => r.Key).ToList())
        {
            // Игра выдаёт его сама: взять не у кого — покупаем отдельно. В группе — нет: покупают заранее, до конца прошлого звена
            if (run.Group.Length == 0 && Card(id) is { Quest.GiverNpc: 0 } card && !run.Queue.IsStuck(id, c.Now) && CanBuyToTake(c, card.Quest)
                && Lacks(c.World, card.NeedItems) is { Count: > 0 } lacks)
                _loose ??= Buy(c, id, QuestPlanner.Title(card.Quest), lacks, c.World.Host.Position);
            else if (Lacks(c.World, Card(id)?.NeedItems).Select(n => _goods.Advice(n.Tid, n.Lack, NameOf(n.Tid))).OfType<string>().ToList() is { Count: > 0 } advice)
                _preparedWhy[id] = $"чтобы взять, {string.Join("; ", advice)}{BuyYourself}";
        }
    }

    private const string BuyYourself = QuestStuck.BuyYourself;

    private string NameOf(uint tid) => _guide.ItemName?.Invoke(tid) is { Length: > 0 } name ? $"«{name}»" : $"предмет {tid}";

    // Застряло на «купите сами» (или не вышло купить), а у игрока всё уже в сумке — снова в работе
    private void BoughtByPlayer(BrainContext c, QueueRun run, IReadOnlyList<QuestInfo> journal)
    {
        foreach (var id in run.Queue.Stuck.Where(s => s.Value.Buyer == c.World.Host.Name).Select(s => s.Key).ToList())
            if (journal.Where(q => q.Items.Count > 0 && QueueLink(c, q) == id).ToList() is { Count: > 0 } quests
                    ? quests.All(q => Lacks(c.World, q.Items).Count == 0)
                    : Card(id)?.NeedItems is { Count: > 0 } needs && Lacks(c.World, needs).Count == 0)
            {
                run.Queue.Bought(id);
                c.Log.Info($"Очередь: {ShownTitle(id)} — нужное уже в сумке, продолжаю");
            }
    }

    // Копать нечего: что из этого продают NPC — совет купить, остальное — «не знаю, где взять»
    private bool NoSource(BrainContext c, QuestInfo quest, List<QuestTarget> items)
    {
        var w = c.World;
        var advice = items.Select(i => _goods.Advice(i.Tid, i.Need - w.QuestItemHave(i), NameOf(i.Tid))).OfType<string>().ToList();
        var unknown = items.Where(i => _goods.Advice(i.Tid, 1, "") is null).Select(i => $"{NameOf(i.Tid)} {w.QuestItemHave(i)}/{i.Need}").ToList();
        var why = string.Join("; ", advice.Concat(unknown.Count == 0 ? [] : [$"не знаю, где взять {string.Join(", ", unknown)}: ресурса с ним нет в справочнике"]));
        if (advice.Count > 0)
            why += BuyYourself;
        var link = QueueLink(c, quest);
        StopOrStuck(c, quest, $"Задание {QuestPlanner.Title(quest)}: {why} — останавливаюсь", why);
        if (link is { } stuck)
            _queueRun!.Queue.WaitsBuyer(stuck, w.Host.Name);
        return true;
    }
}
