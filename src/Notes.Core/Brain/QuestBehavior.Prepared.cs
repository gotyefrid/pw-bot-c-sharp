using System.Collections.Generic;
using System.Linq;
using Notes.Core.Brain.Quests;
using Notes.Core.Logging;
using Notes.Core.World;

namespace Notes.Core.Brain;

// Подготовленные квесты (публичная сборка, QuestGuide.Prepared): та же очередь и тот же движок, перед взятием — вариант по уровню и
// предметы в сумке. Не хватает — не берём и пишем, чего (заметка строки, итог очереди); это ожидание, а не «строка застряла»
public sealed partial class QuestBehavior
{
    // Почему подготовленный квест сейчас не взять — по номеру (заметка строки); пересчитывается перед каждым взятием
    private readonly Dictionary<int, string> _preparedWhy = [];

    private PreparedQuest? PreparedOf(int id) => _guide.Prepared.FirstOrDefault(q => q.VariantOf(id) is not null);

    // Строка подготовленного квеста, который ещё не взят, — на вариант нынешнего уровня: за поход перс мог вырасти, а на 41, 61 и 81
    // нужны другие камни
    private void PreparedRepick(BrainContext c, QuestQueue queue, IReadOnlyList<QuestInfo> journal)
    {
        if (_guide.Prepared.Count == 0)
            return;
        foreach (var row in queue.State.Rows)
            if (PreparedOf(row.Id) is { } quest && PreparedQuests.Pick(quest, journal, c.World.Host.Level) is { } id && id != row.Id)
            {
                queue.Replace(row.Id, id);
                c.Log.Info($"Очередь: {quest.Title} — вариант для {c.World.Host.Level} ур. (задание {id})");
            }
    }

    // Проверка перед взятием — одна, после ответа игры «можно взять»: вариант для уровня есть и предметы в сумке
    // (PreparedQuests.Items — список «есть / нужно»). Нет — не берём, почему — в заметку строки
    private bool PreparedReady(BrainContext c, int id)
    {
        // Взятый (камни могли уже уйти торговцу) — не проверяем
        if (PreparedOf(id) is not { } quest || PreparedQuests.Taken(quest, c.World.Quests) is not null)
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
        => _preparedWhy.Keys.Any(id => PreparedOf(id) is { } quest && quest.VariantAt(c.World.Host.Level) is not null
                                       && PreparedQuests.Items(quest, id, c.World).All(i => !i.Missing));
}
