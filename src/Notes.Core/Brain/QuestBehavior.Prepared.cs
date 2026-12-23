using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Brain.Quests;
using Notes.Core.Logging;
using Notes.Core.World;

namespace Notes.Core.Brain;

// Подготовленные квесты (QuestGuide.Prepared), пока только без группы: та же очередь и тот же движок, перед взятием — вариант по уровню и
// предметы в сумке. Не хватает — не берём и пишем, чего (заметка строки, итог очереди); это ожидание, а не «строка застряла»
public sealed partial class QuestBehavior
{
    // Почему подготовленный квест сейчас не взять — по номеру (заметка строки); пересчитывается перед каждым взятием
    private readonly Dictionary<int, string> _preparedWhy = [];

    private PreparedQuest? PreparedOf(BrainContext c, int id)
        => GroupKey(c).Length > 0 ? null : _guide.Prepared.FirstOrDefault(q => q.VariantOf(id) is not null);

    // Звенья строк подготовленных квестов сейчас; в группе — как обычные задания
    private Func<int, IReadOnlyList<int>?>? PreparedLinks(BrainContext c)
        => GroupKey(c).Length > 0 ? null : PreparedQuests.Links(_guide.Prepared, c.World.Quests, c.World.Host.Level);

    // Варианты, которые видели взятыми в этот запуск: сданный заново в очередь не ставим
    private readonly HashSet<int> _preparedTaken = [];

    // Строки подготовленного квеста: сначала взятые варианты (любого уровня), за ними — вариант нынешнего уровня. Перс мог вырасти на
    // ходу, а на 41, 61 и 81 нужны другие камни: не взятая строка меняется, у взятой появляется вторая
    private void PreparedRepick(BrainContext c, QuestQueue queue, IReadOnlyList<QuestInfo> journal)
    {
        if (_guide.Prepared.Count == 0)
            return;
        var level = c.World.Host.Level;
        foreach (var quest in queue.State.Rows.Select(r => PreparedOf(c, r.Id)).OfType<PreparedQuest>().Distinct().ToList())
        {
            string Title(int id) => $"{quest.Title}, {quest.LevelOf(id)} ур.";
            var taken = PreparedQuests.Taken(quest, journal);
            _preparedTaken.UnionWith(taken);
            foreach (var id in taken.Where(id => queue.State.Rows.All(r => r.Id != id)))
            {
                queue.MakeFirst(id, false, r => [r.Id], Title);
                c.Log.Info($"Очередь: {Title(id)} — уже взят, сначала он (задание {id})");
            }
            if (quest.VariantAt(level)?.IdAt(level) is not { } now || _preparedTaken.Contains(now) || queue.State.Rows.Any(r => r.Id == now))
                continue;
            if (queue.State.Rows.FirstOrDefault(r => quest.VariantOf(r.Id) is not null && !_preparedTaken.Contains(r.Id)) is { } row)
                queue.Replace(row.Id, now);
            else
                queue.Add(now, false, r => [r.Id], Title);
            c.Log.Info($"Очередь: {Title(now)} (задание {now})");
        }
    }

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
        // Взятый пропал из журнала не сдачей — похоже на перезаход: журнал ещё не прочитан
        var lost = quest.Ids.Any(q => _journalSeen.TryGetValue(q, out var gone) && gone is not null && !_handed.ContainsKey(q));
        if (lost || pending.Any(taken.Contains) || !_refusedCodes.TryGetValue(id, out var code) || !QuestRefusals.NotToday(code))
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

    // Проверка перед взятием — одна, после ответа игры «можно взять»: вариант для уровня есть и предметы в сумке
    // (PreparedQuests.Items — список «есть / нужно»). Нет — не берём, почему — в заметку строки
    private bool PreparedReady(BrainContext c, int id)
    {
        // Взятый (камни могли уже уйти торговцу) — не проверяем
        if (PreparedOf(c, id) is not { } quest || PreparedQuests.Taken(quest, c.World.Quests).Contains(id))
            return true;
        if (quest.VariantAt(c.World.Host.Level) is null)
            _preparedWhy[id] = $"квест для {quest.Levels}, у персонажа {c.World.Host.Level}";
        else if (PreparedQuests.Items(quest, id, c.World).Where(i => i.Missing).ToList() is { Count: > 0 } lack)
            _preparedWhy[id] = _guide.StoneNotes.TryGetValue(id, out var supply) ? supply
                : "не хватает: " + string.Join(", ", lack.Select(i => _guide.ItemName?.Invoke(i.Tid) ?? $"предмет {i.Tid}"));
        return !_preparedWhy.ContainsKey(id);
    }

    // Не хватало предметов, а теперь все в сумке (добыл сам, положил игрок) — «можно взять» спросить заново: ответ «не хватает» запомнен
    private bool PreparedArrived(BrainContext c)
        => _preparedWhy.Keys.Any(id => PreparedOf(c, id) is { } quest && quest.VariantAt(c.World.Host.Level) is not null
                                       && PreparedQuests.Items(quest, id, c.World).All(i => !i.Missing));
}
