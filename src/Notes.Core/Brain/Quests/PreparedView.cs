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
    public static PreparedState State(PreparedQuest quest, bool on, WorldState? w, bool running, IReadOnlyDictionary<int, uint>? checks,
        IReadOnlyDictionary<int, string> notes, Func<uint, string?> itemName)
    {
        if (!on)
            return new("Выключен", PreparedTone.Off);
        if (w is null)
            return new("Нет связи с игрой", PreparedTone.Muted);
        if (PreparedQuests.Pick(quest, w.Quests, w.Host.Level) is not { } id)
            return new($"Квест для {quest.Levels}, у персонажа {w.Host.Level}", PreparedTone.Warn);
        notes.TryGetValue(id, out var note);
        if (PreparedQuests.Taken(quest, w.Quests) is not null)
            return new(running ? note ?? "Выполняется" : "Взят — «Старт» доделает", PreparedTone.Now);
        // Сначала ответ игры: сегодня недоступный квест камней не просит
        if (!running && checks?.TryGetValue(id, out var refused) == true && refused != 0)
            return new($"Сейчас нельзя взять: {QuestRefusals.Text(refused) ?? $"код {refused}"}", PreparedTone.Warn);
        if (PreparedQuests.Items(quest, id, w).Where(i => i.Missing).ToList() is { Count: > 0 } lack)
            return new("Не хватает: " + string.Join(", ", lack.Select(i => itemName(i.Tid) ?? $"предмет {i.Tid}")), PreparedTone.Warn,
                $"Положите в сумку: {quest.Hint}");
        if (running)
            return new(note ?? "В очереди", PreparedTone.Now);
        return checks?.ContainsKey(id) == true ? new("Можно сделать", PreparedTone.Good) : new("Предметы на месте", PreparedTone.Good);
    }
}
