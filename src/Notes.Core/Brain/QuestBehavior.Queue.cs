using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Logging;
using Notes.Core.World;

namespace Notes.Core.Brain;

// Очередь игрока (QuestQueue) в «Выполнении квестов»: что делать, что сделано, что застряло. Пустая очередь или бот в группе — всё
// как без неё
public sealed partial class QuestBehavior
{
    // Строка очереди сейчас: её цепочка (null — само задание) и звенья, которые ещё не сделаны (до звена, которое строку обрывает)
    private sealed record QueueRow(QuestQueueRow Row, QuestChain? Path, IReadOnlyList<int> Pending);

    // Очередь этого хода: место строки у звеньев (0 — верхняя) и строки; null — очереди нет или она не действует
    private sealed record QueueRun(QuestQueue Queue, IReadOnlyDictionary<int, int> Rank, IReadOnlyList<QueueRow> Rows);

    private QueueRun? _queueRun;
    // Сданные на прошлом снимке: «сделано» — только то, что видно два снимка подряд (пока клиент перезаходит, список бывает мусором)
    private HashSet<int> _donePrev = [];
    // Задания «по журналу» (повторяемые, дневные; на сервере без списка сданных — все): были в журнале — и с какого времени их нет
    private readonly Dictionary<int, DateTime?> _journalSeen = [];
    private readonly Dictionary<int, bool> _byJournal = [];
    // Звено в другой локации (название; null — в мире): обрывает строку-цепочку. Считается раз на номер
    private readonly Dictionary<int, string?> _linkWhere = [];
    // Звенья, которые бот пометил застрявшими: срок вышел или «Повторить» — снять и свои отсрочки
    private readonly HashSet<int> _stuckMarked = [];
    private int _retrySerial;
    // С какого времени по очереди делать нечего: дольше QueueIdleWait — стоп (сразу после сдачи следующее звено ещё не пришло)
    private DateTime? _queueIdleSince;
    // Сдаём всё готовое (набралось 5) — до нуля, через пересчёты плана после каждой сдачи
    private bool _flushing;
    // Пока клиент перезаходит или грузит карту, журнал читается пустым (объекта заданий ещё нет) — несколько секунд, а сторож связи
    // ждёт разрыв 5 с, прежде чем остановить бота: «пропало» засчитываем с запасом
    private static readonly TimeSpan JournalGone = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan QueueIdleWait = TimeSpan.FromSeconds(5);

    // Очередь действует: непустая, а бот не в группе (группа — как раньше)
    private QuestQueue? ActiveQueue(BrainContext c)
        => _guide.Queue is { State.Rows.Count: > 0 } queue && (_groups?.GroupOf(c.World.Host.Name) ?? "").Length == 0 ? queue : null;

    // Каждый ход: что сделано (строки уходят), звенья строк и их места, что застряло — по снимку и очереди
    private void QueueTick(BrainContext c, IReadOnlyList<QuestInfo> quests)
    {
        var queue = ActiveQueue(c);
        if (queue is null)
        {
            _queueRun = null;
            return;
        }
        var w = c.World;
        // Отсрочки, снятые игроком («Повторить», «Сделать первым»), и вышедший срок застрявшего — снять и у себя
        if (queue.Retried is var retry && retry.Serial != _retrySerial)
        {
            _retrySerial = retry.Serial;
            foreach (var id in retry.Ids)
                Release(id);
        }
        foreach (var id in _stuckMarked.Where(id => !queue.IsStuck(id, c.Now)).ToList())
        {
            _stuckMarked.Remove(id);
            Release(id);
        }

        var chains = _guide.Chains?.Invoke();
        var listed = w.QuestsDone?.Where(d => !d.Failed).Select(d => d.Id).ToHashSet();
        var done = listed?.Where(id => _donePrev.Contains(id) && chains?.Exists(id) != false && !ByJournal(id, false)).ToHashSet() ?? [];
        _donePrev = listed ?? [];
        WatchJournal(queue, quests, c.Now, listed is null);
        done.UnionWith(queue.DoneOnceIds);
        // Сделанный выбор (развилка, «одно из») — сданные вместе с взятыми
        var taken = quests.Select(q => q.Id).ToHashSet();
        var chosen = new HashSet<int>(done.Concat(taken));

        var rank = new Dictionary<int, int>();
        var rows = new List<QueueRow>();
        var notes = new Dictionary<int, string>();
        var state = queue.State;
        for (var i = 0; i < state.Rows.Count; i++)
        {
            var row = state.Rows[i];
            var path = row.Chain && chains is not null ? chains.Path(row.Id, w.Host.Class, chosen) : null;
            var pending = new List<int>();
            foreach (var id in (path?.Links ?? [row.Id]).Where(l => !done.Contains(l)))
            {
                // Звено в другой локации или в «не брать» обрывает цепочку; само задание строки игрок выбрал сам — делаем всегда
                if (id != row.Id && !taken.Contains(id) && LinkStop(c, id) is { } why)
                {
                    notes[row.Id] = $"дальше {why} — добавьте это звено отдельной строкой";
                    break;
                }
                pending.Add(id);
                if (!rank.ContainsKey(id))
                    rank[id] = i;
            }
            if (pending.Count == 0 && !notes.ContainsKey(row.Id))
            {
                if (path is { End: QuestChainEnd.Fork } fork)
                    notes[row.Id] = $"ждёт выбора игрока: дальше {string.Join(" или ", fork.Branches.Select(LinkTitle))}";
                // Цепочки ещё читаются — по одному заданию строку не закрываем
                else if (!(row.Chain && chains is null && _guide.Chains is not null))
                {
                    queue.Complete(row);
                    c.Log.Info($"Очередь: {LinkTitle(row.Id)} — сделано");
                    continue;
                }
            }
            rows.Add(new QueueRow(row, path, pending));
        }
        queue.Notes = notes;
        if (queue.State.Rows.Count == 0)
        {
            _queueRun = null;
            c.RequestStop($"Очередь пройдена: сделано строк {queue.DoneCount}");
            return;
        }
        _queueRun = new QueueRun(queue, rank, rows);
        foreach (var failed in w.QuestsDone?.Where(d => d.Failed && rank.ContainsKey(d.Id) && !queue.IsStuck(d.Id, c.Now)) ?? [])
            Stuck(c, failed.Id, "провалено");
    }

    // Сделано «по журналу»: задание было в журнале, а теперь его нет JournalGone (одно пустое чтение — не в счёт)
    private void WatchJournal(QuestQueue queue, IReadOnlyList<QuestInfo> quests, DateTime now, bool noList)
    {
        foreach (var q in quests.Where(q => q.ParentId == 0 && ByJournal(q.Id, noList)))
            _journalSeen[q.Id] = null;
        foreach (var id in _journalSeen.Keys.Where(id => quests.All(q => q.Id != id)).ToList())
        {
            var since = _journalSeen[id] ??= now;
            if (now - since < JournalGone)
                continue;
            _journalSeen.Remove(id);
            queue.MarkDoneOnce(id);
        }
    }

    // Игра не пишет задание в сданные (дневные, повторяемые) или списка сданных нет — «сделано» по журналу
    private bool ByJournal(int id, bool noList)
    {
        if (noList)
            return true;
        // Карточки нет (задание выдаёт сервер) — тоже запоминаем: иначе поиск записи в памяти клиента на каждом ходу
        if (!_byJournal.TryGetValue(id, out var by))
            _byJournal[id] = by = Card(id) is { } card && (card.RecordsDone == false || card.Frequency is > 0 || card.CanRedo == true);
        return by;
    }

    // Почему звено обрывает строку-цепочку: в «не брать» или в другой локации; null — не обрывает
    private string? LinkStop(BrainContext c, int id)
    {
        if (Card(id) is not { } card)
            return null;
        if (c.Settings.Quests.Skips(card.Quest.Name))
            return $"звено {QuestPlanner.Title(card.Quest)} в «не брать»";
        if (!_linkWhere.TryGetValue(id, out var where))
            _linkWhere[id] = where = QuestPlaces.Where(card, Card, _guide.Points, _guide.Mines?.Invoke() ?? MineSources.Empty).Elsewhere;
        return where is null ? null : $"звено {QuestPlanner.Title(card.Quest)} в другой локации ({where})";
    }

    private string LinkTitle(int id) => Card(id)?.Quest is { } q ? QuestPlanner.Title(q) : $"задание {id}";

    // Звено очереди, к которому относится задание (само или родитель); не из очереди — null
    private int? QueueLink(BrainContext c, QuestInfo quest)
    {
        if (_queueRun is not { } run)
            return null;
        for (var (q, depth) = (quest, 0); q is not null && depth < 8; depth++)
        {
            if (run.Rank.ContainsKey(q.Id))
                return q.Id;
            q = q.ParentId == 0 ? null : ParentOf(c, q.ParentId);
        }
        return null;
    }

    private int? QueueRank(BrainContext c, QuestInfo quest) => QueueLink(c, quest) is { } link ? _queueRun!.Rank[link] : null;

    private bool QueueStuck(BrainContext c, QuestInfo quest) => QueueLink(c, quest) is { } link && _queueRun!.Queue.IsStuck(link, c.Now);

    // Сдачу сейчас нельзя (отложена, застряла) — не в счёт «5 готовых»
    private bool TurnInHeld(BrainContext c, QuestInfo quest) => Later(c, quest.Id) || _blocked.ContainsKey(quest.Id) || QueueStuck(c, quest);

    // Звено застряло: строка ждёт повтора (QuestQueue.StuckRetry; с третьего раза — «Повторить»), бот идёт к следующей
    private void Stuck(BrainContext c, int link, string why)
    {
        var stuck = _queueRun!.Queue.MarkStuck(link, why, c.Now);
        _stuckMarked.Add(link);
        c.Log.Warning($"Очередь: {LinkTitle(link)} застряло — {why}; "
                      + (stuck.Until is { } until ? $"повтор в {until.ToLocalTime():HH:mm}" : $"{stuck.Tries} раза подряд — только по «Повторить»")
                      + ", иду к следующему");
        (_plan, _offers) = (null, null);
    }

    // Остановка из-за одного задания: из очереди — строка застряла, бот идёт дальше; иначе — стоп, как без очереди
    private bool StopOrStuck(BrainContext c, QuestInfo quest, string stop, string why)
    {
        if (QueueLink(c, quest) is not { } link)
            return c.RequestStop(stop);
        Stuck(c, link, why);
        return true;
    }

    // То же по номеру задания (взять — номер предложения, сдать — взятого)
    private bool StopOrStuck(BrainContext c, int task, string stop, string why)
    {
        if (QueueLinkOf(c, task) is not { } link)
            return c.RequestStop(stop);
        Stuck(c, link, why);
        return true;
    }

    // Звено очереди по номеру задания: взятое — по нему и родителям, нет в журнале — само звено; не из очереди — null
    private int? QueueLinkOf(BrainContext c, int task)
        => c.World.Quests?.FirstOrDefault(q => q.Id == task) is { } quest ? QueueLink(c, quest)
            : _queueRun?.Rank.ContainsKey(task) == true ? task : null;

    // Отсрочки бота у звена — снять: оно снова в работе
    private void Release(int id)
    {
        _later.Remove(id);
        _blocked.Remove(id);
        _refused.Remove(id);
        (_plan, _offers) = (null, null);
    }

    // Задания, которые проверять «можно взять»: несделанные звенья строк, кроме взятых и застрявших
    private List<QuestInfo> QueueOffers(BrainContext c)
    {
        var run = _queueRun!;
        return run.Rank.Keys.Where(id => c.World.Quests?.Any(q => q.Id == id) != true && !run.Queue.IsStuck(id, c.Now))
            .Select(id => Card(id)?.Quest).OfType<QuestInfo>().ToList();
    }

    // Почему строка ждёт, если в плане у неё нет ни одного шага: застряло, игра не даёт (мал уровень, журнал полон…), ждёт выбора
    // игрока (вариант «одно из» или ветка развилки не выбраны), придёт само после прошлого звена
    private void QueueNotes(BrainContext c, QuestPlan plan)
    {
        if (_queueRun is not { } run)
            return;
        var notes = run.Queue.Notes.ToDictionary(n => n.Key, n => n.Value);
        var planned = plan.Steps.Select(s => QueueLink(c, s.Quest)).OfType<int>().ToHashSet();
        foreach (var (row, path, pending) in run.Rows.Where(r => r.Pending.Count > 0 && !notes.ContainsKey(r.Row.Id)))
        {
            if (pending.Any(planned.Contains))
                continue;
            var id = pending[0];
            var code = _refusedCodes.TryGetValue(id, out var refused) ? refused : (uint?)null;
            notes[row.Id] = run.Queue.Stuck.TryGetValue(id, out var stuck) && run.Queue.IsStuck(id, c.Now) ? $"застряло: {stuck.Why}"
                : c.World.Quests?.Any(q => q.Id == id) == true ? $"{LinkTitle(id)} взято — жду"
                : code is not (null or 15) ? $"{LinkTitle(id)}: {QuestRefusals.Text(code.Value, Card(id))}"
                : path is { Side.Count: > 0 } ? $"ждёт выбора игрока: {string.Join(", ", path.Side.Select(LinkTitle))}"
                : code is 15 ? $"{LinkTitle(id)}: {QuestRefusals.Text(15, Card(id))}"
                : $"{LinkTitle(id)} придёт само после прошлого звена";
        }
        run.Queue.Notes = notes;
    }

    // По очереди делать нечего: застрявшее ждёт повтора по времени или взятое засчитается само — ждём; иначе стоп с итогом. Сразу
    // после сдачи следующее звено может ещё не прийти — стоп только после QueueIdleWait
    private bool QueueIdle(BrainContext c, IReadOnlyList<QuestInfo> quests)
    {
        var run = _queueRun!;
        if (Status is not null)
        {
            _queueIdleSince = null;
            return false;
        }
        var retry = run.Rank.Keys.Select(id => run.Queue.Stuck.TryGetValue(id, out var s) ? s.Until : null).Where(u => u > c.Now).Min();
        if (retry is { } at)
        {
            Status = $"очередь: делать нечего — жду повтора застрявшего в {at.ToLocalTime():HH:mm}";
            _queueIdleSince = null;
            return false;
        }
        _queueIdleSince ??= c.Now;
        if (c.Now - _queueIdleSince < QueueIdleWait)
        {
            Status = "очередь: смотрю, что дальше";
            return false;
        }
        var notes = run.Queue.Notes;
        var left = run.Queue.State.Rows.Select(r => $"{LinkTitle(r.Id)} — {(notes.TryGetValue(r.Id, out var note) ? note : "делать нечего")}");
        return c.RequestStop($"Очередь: делать больше нечего (сделано строк {run.Queue.DoneCount}); ждут: {string.Join("; ", left)}");
    }

    private void QueueReset()
    {
        _queueRun = null;
        _donePrev = [];
        _journalSeen.Clear();
        _byJournal.Clear();
        _linkWhere.Clear();
        _stuckMarked.Clear();
        _queueIdleSince = null;
        _flushing = false;
    }
}
