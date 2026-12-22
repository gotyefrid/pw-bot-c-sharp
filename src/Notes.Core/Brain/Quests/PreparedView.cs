using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.World;

namespace Notes.Core.Brain.Quests;

/// <summary>Как показать строку квеста: выключен, хорошо, не хватает, идёт сейчас, нет данных.</summary>
public enum PreparedTone { Off, Good, Warn, Now, Muted }

/// <summary>Строка квеста во вкладке «Задания»: состояние словами, тон и подсказка (что положить в сумку).</summary>
public sealed record PreparedState(string Text, PreparedTone Tone, string? Hint = null);

/// <summary>
/// Что показать у подготовленного квеста во вкладке «Задания» публичной сборки. Решает по номерам, сумке, журналу, ответу игры
/// «можно взять» и заметкам очереди — не по тексту. «Сделан сегодня» пока не различаем: игра отвечает «нельзя» — «сейчас нельзя взять».
/// </summary>
public static class PreparedView
{
    /// <param name="checks">Ответ игры «можно взять» по номерам (0 — можно); null — не спрашивали (бот работает, нет связи).</param>
    /// <param name="notes">Заметки очереди по номеру строки — что пишет работающий бот.</param>
    /// <param name="canMake">Изготовление у NPC на сервере проверено: недостающие камни старше 1 ур. бот сделает сам.</param>
    public static PreparedState State(PreparedQuest quest, bool on, WorldState? w, bool running, IReadOnlyDictionary<int, uint>? checks,
        IReadOnlyDictionary<int, string> notes, Func<uint, string?> itemName, bool canMake = false)
    {
        if (!on)
            return new("Выключен", PreparedTone.Off);
        if (w is null)
            return new("Нет связи с игрой", PreparedTone.Muted);
        var level = w.Host.Level;
        var now = quest.VariantAt(level)?.IdAt(level);
        if (PreparedQuests.Taken(quest, w.Quests) is { Count: > 0 } taken)
            return new(Taken(quest, taken, taken.Contains(now ?? 0) ? null : now, running, checks, notes), PreparedTone.Now);
        if (now is not { } id)
            return new($"Квест для {quest.Levels}, у персонажа {level}", PreparedTone.Warn);
        notes.TryGetValue(id, out var note);
        // Сначала ответ игры: сегодня недоступный квест камней не просит
        if (!running && checks?.TryGetValue(id, out var refused) == true && refused != 0)
            return new($"Сейчас нельзя взять: {QuestRefusals.Text(refused) ?? $"код {refused}"}", PreparedTone.Warn);
        var items = PreparedQuests.Items(quest, id, w);
        if (items.Where(i => i.Missing).ToList() is { Count: > 0 } lack)
            return new("Не хватает: " + string.Join(", ", lack.Select(i => itemName(i.Tid) ?? $"предмет {i.Tid}")), PreparedTone.Warn,
                Supply(quest, items, w, canMake) ?? $"Положите в сумку: {quest.Hint}");
        if (running)
            return new(note ?? "В очереди", PreparedTone.Now);
        return checks?.ContainsKey(id) == true ? new($"Доступен на {level} ур.", PreparedTone.Good) : new("Предметы на месте", PreparedTone.Good);
    }

    // Взятые варианты (уровень — на котором взят) и вариант нынешнего уровня <now>, если он другой: «Взят на 79 ур. — «Старт» доделает.
    // На 81 ур. — после него»
    private static string Taken(PreparedQuest quest, IReadOnlyList<int> taken, int? now, bool running, IReadOnlyDictionary<int, uint>? checks,
        IReadOnlyDictionary<int, string> notes)
    {
        string? Note(int id) => notes.TryGetValue(id, out var note) ? note : null;
        if (running)
            return string.Join(". ", taken.Select(id => $"Взят на {quest.LevelOf(id)} ур.: {Note(id) ?? "выполняется"}")
                .Concat(now is { } id && Note(id) is { } next ? [$"На {quest.LevelOf(id)} ур.: {next}"] : []));
        var text = $"Взят на {string.Join(" и ", taken.Select(id => quest.LevelOf(id)))} ур. — «Старт» доделает";
        return now is not { } other || checks?.TryGetValue(other, out var code) != true ? text
            : $"{text}. На {quest.LevelOf(other)} ур. — " + code switch
            {
                QuestRefusals.Allowed => "тоже доступен",
                QuestRefusals.Conflict => "после него",
                _ => QuestRefusals.Text(code),
            };
    }

    // Добудет ли бот недостающее сам (StoneSupplyBehavior): что это стоит; null — нет (кладёт игрок)
    private static string? Supply(PreparedQuest quest, IReadOnlyList<PreparedItem> items, WorldState w, bool canMake)
    {
        if (quest.Craft is not { } craft || StoneSupply.Plan(craft, items, w.Inventory) is not { Unknown.Count: 0 } plan
            || plan.Make.Count > 0 && !canMake)
            return null;
        return $"Бот {(plan.Make.Count > 0 ? "купит и изготовит" : "купит")} сам: {StoneSupply.Coins(plan.Coins)} монет, " +
               $"свободных ячеек — {plan.Slots}";
    }
}
