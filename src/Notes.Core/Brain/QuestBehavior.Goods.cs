using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Brain.Quests;
using Notes.Core.Logging;
using Notes.Core.World;

namespace Notes.Core.Brain;

// Предмет задания продаёт NPC: дешёвое (QuestGoods) бот покупает сам — тем же походом, что камни (StoneErrand): ровно сколько не
// хватает, каждый себе; нет денег или места — строка ждёт с причиной, как подготовленный квест (_preparedWhy). Дорогое — строка
// застряла с советом купить самому: предмет появился в сумке — продолжает
public sealed partial class QuestBehavior
{
    // Код проверки игры «нет нужных предметов» (QuestRefusals)
    private const uint NoItems = 9;
    private QuestGoods _goods = QuestGoods.None;
    private IReadOnlyList<Vendor>? _goodsOf;

    // Торговцев знаем из основного мира: в подземелье список пуст — помним прочитанный
    private QuestGoods GoodsNow(BrainContext c)
    {
        if (_queueRun is not null && c.Vendors?.Invoke(c.World) is { Count: > 0 } all && !ReferenceEquals(all, _goodsOf))
            (_goodsOf, _goods, _offers, _plan) = (all, new QuestGoods(all), null, null);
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
            if (needs is not { Count: > 0 } || QueueLink(c, step.Quest) is not { } link || PreparedOf(link) is not null || QueueStuck(c, step.Quest)
                || Lacks(c.World, needs) is not { Count: > 0 } lacks)
                continue;
            var buy = lacks.Where(n => _goods.Buys(n.Tid, n.Need)).ToList();
            if (buy.Count == 0 || step.Kind == QuestStepKind.Do && lacks.Except(buy).Any(n => Mines(step.Quest, [new QuestTarget(n.Tid, n.Need, null)]).Count == 0))
                continue;
            // В группе — к торговцу у места шага: туда идут все
            var near = _task is { Step.Kind: QuestStepKind.Do } task && task.Step.Quest == step.Quest.Id ? task.At : c.World.Host.Position;
            if (_stones.PlanGoods(c, _goods, link, QuestPlanner.Title(step.Quest), buy, near, _guide.ItemName, _preparedWhy) is { } job)
                _stoneJobs.Add(job);
        }
    }

    // Игра не даёт взять без предмета, а сам бот его не купит — совет вместо «нет нужных предметов»
    private void TakeAdvice(BrainContext c, QueueRun run)
    {
        foreach (var id in _refusedCodes.Where(r => r.Value == NoItems && run.Rank.ContainsKey(r.Key) && PreparedOf(r.Key) is null).Select(r => r.Key))
            if (Lacks(c.World, Card(id)?.NeedItems).Select(n => _goods.Advice(n.Tid, n.Lack, NameOf(n.Tid))).OfType<string>().ToList() is { Count: > 0 } advice)
                _preparedWhy[id] = $"чтобы взять, {string.Join("; ", advice)}{BuyYourself}";
    }

    private const string BuyYourself = " — купите сами, бот продолжит";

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
