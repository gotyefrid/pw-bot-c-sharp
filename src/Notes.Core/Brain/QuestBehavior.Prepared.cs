using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Brain.Quests;
using Notes.Core.Logging;
using Notes.Core.World;

namespace Notes.Core.Brain;

// Подготовленные квесты (QuestGuide.Prepared): та же очередь и тот же движок, перед взятием — вариант по уровню и предметы в сумке. Не
// хватает — добываем сами (StoneErrand), нельзя — ждём и пишем почему (заметка строки, итог очереди), ход у следующих строк; это
// ожидание, а не «строка застряла». В группе строка одна на все уровни (общий номер — PreparedQuest.Common, QuestFacts), предметы каждый
// добывает себе сам, а не хватает денег или места хоть одному — строка отложена у всех
public sealed partial class QuestBehavior
{
    // Почему вариант ждёт предметов — по номеру (заметка строки) и что добыть; каждый ход заново: появились деньги — оживает сам
    private readonly Dictionary<int, string> _preparedWhy = [];
    private readonly List<StoneErrand.Job> _stoneJobs = [];
    private readonly StoneErrand _stones;

    private PreparedQuest? PreparedOf(int id) => _guide.Prepared.FirstOrDefault(q => q.Has(id));

    // Звенья строк подготовленных квестов сейчас
    private Func<int, IReadOnlyList<int>?> PreparedLinks(BrainContext c) => PreparedQuests.Links(_guide.Prepared, c.World.Quests, c.World.Host.Level);

    // Взятый пропал из журнала не сдачей — похоже на перезаход: журнал ещё не прочитан
    private bool Lost(PreparedQuest quest) => quest.Ids.Any(q => _journalSeen.TryGetValue(q, out var gone) && gone is not null && !_handed.ContainsKey(q));

    // В группе: строку не держу, хожу со всеми и помогаю — уровень не для квеста (мал, перерос) или сегодня уже сделал. Взятое — держу
    private bool Helps(BrainContext c, PreparedQuest quest, IReadOnlyList<int> pending, ICollection<int> taken)
        => !pending.Any(taken.Contains) && !Lost(quest)
           && (quest.VariantAt(c.World.Host.Level) is null || _refusedCodes.TryGetValue(pending[pending.Count - 1], out var code) && QuestRefusals.NotToday(code));

    // Почему вариант подготовленного квеста сейчас не делаю (нет денег или места, застрял) — группе: строка отложена у всех
    private IEnumerable<QuestHold> PreparedHolds(BrainContext c)
        => _queueRun is not { } run ? [] : run.Rank.Keys.Where(id => _preparedWhy.ContainsKey(id) || PreparedOf(id) is not null).Select(id =>
            _preparedWhy.TryGetValue(id, out var lack) ? new QuestHold(id, NameOf(c, id), lack, null)
            : run.Queue.IsStuck(id, c.Now) && run.Queue.Stuck.TryGetValue(id, out var stuck)
                ? new QuestHold(id, NameOf(c, id), "застряло: " + stuck.Why.Replace($"у {c.World.Host.Name}: ", ""), stuck.Until) : null).OfType<QuestHold>();

    // Отказ «сегодня нельзя» держится столько — строка закрывается: сразу после сдачи прежнего уровня ответ игры ещё старый. Меньше
    // QueueIdleWait: сначала закрыть строку, потом решать, что очередь кончилась
    private static readonly TimeSpan NotTodaySure = TimeSpan.FromSeconds(3);
    // С какого времени игра отвечает «сегодня нельзя» — по номеру
    private readonly Dictionary<int, DateTime> _notToday = [];
    // Строки, закрытые в этот запуск без дела, и почему — для итога очереди
    private readonly List<string> _closed = [];

    // Строку подготовленного квеста закрыть: ничего не взято, а нынешний уровень игра сегодня не даст (спрашиваем ещё раз). null — рано
    private string? ClosedToday(BrainContext c, PreparedQuest quest, IReadOnlyList<int> pending, ICollection<int> taken)
    {
        var id = pending[pending.Count - 1];
        if (Lost(quest) || pending.Any(taken.Contains) || !_refusedCodes.TryGetValue(id, out var code) || !QuestRefusals.NotToday(code))
        {
            _notToday.Remove(id);
            return null;
        }
        if (!_notToday.TryGetValue(id, out var since))
            _notToday[id] = since = c.Now;
        if (c.Now - since < NotTodaySure)
            return null;
        _notToday.Remove(id);
        if (c.Executor.Control.Calls.QuestChecks([id]) is { Ok: true, Values: { Count: 1 } now } && QuestRefusals.NotToday(now[0]))
            return QuestRefusals.Text(now[0], Card(id));
        (_offers, _plan) = (null, null);
        return null;
    }

    // Кому из вариантов строк не хватает предметов: добывать можно (_stoneJobs) или ждать (_preparedWhy). Варианты строки — взятые, пока
    // их часть просит предметы (отдал торговцу — ждём награду, не докупаем), и тот, который игра даёт взять
    private void Stones(BrainContext c, QuestPlan plan, IReadOnlyList<QuestInfo> journal)
    {
        _preparedWhy.Clear();
        _stoneJobs.Clear();
        foreach (var row in _queueRun?.Rows ?? [])
        {
            if (PreparedOf(row.Row.Id) is not { Chain: null } quest)
                continue;
            var taken = PreparedQuests.Taken(quest, journal);
            var (active, missing) = (new List<int>(), new List<int>());
            foreach (var id in row.Pending)
            {
                if (taken.Contains(id) ? !PreparedQuests.Asks(quest, id, journal) : plan.Steps.All(s => s.Kind != QuestStepKind.Take || s.Quest.Id != id))
                    continue;
                var lacks = PreparedQuests.Items(quest, id, c.World).Any(i => i.Missing);
                // Застрявшему не добываем, но лежащее ему бережём
                if (lacks && _queueRun!.Queue.IsStuck(id, c.Now))
                    continue;
                if (lacks || taken.Contains(id) || active.Count > 0)
                    active.Add(id);
                if (lacks)
                    missing.Add(id);
            }
            if (missing.Count == 0)
                continue;
            if (_stones.Plan(c, quest, active, _preparedWhy) is { } job)
                _stoneJobs.Add(job);
            foreach (var id in missing)
                if (_stoneJobs.Any(j => j.Ids.Contains(id)))
                    _preparedWhy.Remove(id);
                else if (!_preparedWhy.ContainsKey(id))
                    _preparedWhy[id] = "не хватает: " + string.Join(", ", PreparedQuests.Items(quest, id, c.World).Where(i => i.Missing)
                        .Select(i => _guide.ItemName?.Invoke(i.Tid) ?? $"предмет {i.Tid}"));
        }
    }

    // Добыть не вышло несколько раз подряд: строка застряла до «Повторить» или «Старт»
    private void StonesGaveUp(BrainContext c, StoneErrand.Job job, string why)
    {
        foreach (var id in job.Ids)
        {
            _queueRun?.Queue.MarkStuckUntilStart(id, why);
            if (job.Craft is null)
                _queueRun?.Queue.WaitsBuyer(id, c.World.Host.Name);
            _stuckMarked.Add(id);
        }
        _plan = null;
        c.Alarm($"stones-{job.Quest.Key}", $"«{job.Quest.Title.Trim('«', '»')}»: {why}");
    }

    // Задание — вариант (или его часть), который ждёт предметов: его шаг не делаем
    private bool WaitsStones(BrainContext c, QuestInfo quest)
        => _preparedWhy.Count > 0 && QueueLink(c, quest) is { } link && _preparedWhy.ContainsKey(link);

    // Для шага взять или отдать сначала добыть камни; null — всё есть
    private StoneErrand.Job? StonesFor(BrainContext c, QuestPlanStep step)
        => _stoneJobs.Count > 0 && QueueLink(c, step.Quest) is { } link
            ? _stoneJobs.FirstOrDefault(j => j.Ids.Contains(link)) : null;
}
