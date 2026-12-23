using System;
using System.Collections.Generic;
using System.Linq;

namespace Notes.Core.World;

/// <summary>
/// Уровни задания для показа игроку: от и до (0 — границы нет), подпись <see cref="Label"/> рядом с названием и порядок списков
/// (<see cref="Sort{T}"/>). Только показ: что можно взять, решает игра. В лог, Telegram и сохранённое не идёт.
/// </summary>
public readonly record struct QuestLevels(int Min, int Max)
{
    /// <summary>Границ нет (или не знаем задание).</summary>
    public static readonly QuestLevels None = default;

    // Предел уровня на серверах бота: «до 105», «до 150», «до 999» в записи — «без верхней границы»
    private const int Cap = 105;
    // «От 149», «от 150», «от 200» в записи — «обычным путём не взять» (выдаёт сервер, части чужих квестов), а не нужный уровень
    private const int NeverFrom = 149;

    /// <summary>Подпись после названия: «(21+)», «(21-55)», «(до 55)»; границ нет — null.</summary>
    public string? Label => (Min, Max) switch
    {
        (0, 0) => null,
        (0, _) => $"(до {Max})",
        (_, 0) => $"({Min}+)",
        _ => $"({Min}-{Max})",
    };

    /// <summary>Границы из записи задания без технических значений.</summary>
    public static QuestLevels Of(int min, int max)
    {
        min = min is > 0 and < NeverFrom ? min : 0;
        return new(min, max is > 0 and < Cap && max >= min ? max : 0);
    }

    /// <summary>
    /// Уровни задания <paramref name="id"/>; у подзадания без своих границ — ближайшего задания выше, у которого они есть: по ним его и
    /// берут. «От 1» у подзадания — заготовка, а не граница: важнее то, что выше.
    /// </summary>
    /// <param name="root">Верхнее задание, если известно (не на всех серверах в записи видно родителя); 0 — нет.</param>
    public static QuestLevels Of(int id, Func<int, QuestCard?> card, int root = 0)
    {
        var own = None;
        for (var (at, depth) = (id, 0); at != 0 && depth < 8; depth++)
        {
            var known = card(at);
            var levels = Of(known?.MinLevel ?? 0, known?.MaxLevel ?? 0);
            if (levels != None && levels != new QuestLevels(1, 0))
                return levels;
            if (own == None)
                own = levels;
            at = known?.Quest.ParentId is > 0 and var up ? up : at != root ? root : 0;
        }
        return own;
    }

    /// <summary>Список для показа: от низких к высоким — нижний уровень, верхний, название; без уровня — первыми.</summary>
    public static IEnumerable<T> Sort<T>(IEnumerable<T> items, Func<T, QuestLevels> levels, Func<T, string?> name)
        => items.Select(i => (Item: i, Levels: levels(i))).OrderBy(x => x.Levels.Min)
            // «21+» — после «21-55»: верхней границы нет
            .ThenBy(x => x.Levels is { Min: > 0, Max: 0 } ? int.MaxValue : x.Levels.Max)
            .ThenBy(x => name(x.Item) ?? "", StringComparer.CurrentCultureIgnoreCase).Select(x => x.Item);
}
