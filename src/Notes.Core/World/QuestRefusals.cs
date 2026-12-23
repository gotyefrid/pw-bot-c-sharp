using System.Collections.Generic;
using System.Linq;

namespace Notes.Core.World;

/// <summary>
/// Почему задание нельзя взять — по коду проверки игры (<see cref="Actions.IGameActions.QuestChecks"/>) и карточке задания. Коды
/// 3, 6, 7, 9, 12–15, 18, 21 сверены 11.12 на Comeback 1.4.6: проверка по всем 5256 заданиям у персонажа 11 ур. и сравнение с
/// требованиями в записях (Probe act quest-check all); остальные в игре не встречались. Незнакомый код — номером.
/// </summary>
public static class QuestRefusals
{
    public const uint Allowed = 0;
    /// <summary>Взято (или сегодня уже бралось) задание, с которым это несовместимо: у ежедневных — вариант соседнего уровня.</summary>
    public const uint Conflict = 23;

    /// <summary>
    /// «Никогда»: с этим кодом игра не даст задание и потом — уже сдано, уровень выше, пол, класс; культивация (14) — если ступень
    /// <paramref name="status"/> не ниже нужной (<see cref="QuestCard.NeedPeriod"/>: выше или другая ветка). В группе он помогает,
    /// строку очереди не держит. Остальное — «пока нельзя»: мал уровень, ступень ниже нужной или не прочитана — подрастёт.
    /// </summary>
    public static bool Never(uint code, int? status = null, QuestCard? card = null)
        => code is 6 or 8 or 12 or 13 || code == 14 && status is { } have && card?.NeedPeriod is > 0 and var need && have >= need;

    /// <summary>
    /// Ежедневный сегодня (или по уровню уже никогда) не взять: уже сдано, перерос, не его время, сегодня брали соседний уровень. Ждать
    /// нечего — строка подготовленного квеста закрывается.
    /// </summary>
    public static bool NotToday(uint code) => code is 6 or 8 or 21 or Conflict;

    /// <summary>Причина одной строкой; код 0 — null (можно взять). Подробности (какой уровень, какие задания) — из карточки, если она есть.</summary>
    public static string? Text(uint code, QuestCard? card = null) => code switch
    {
        Allowed => null,
        2 => "не задание верхнего уровня",
        3 => "уже взято",
        4 or 5 => "журнал заданий полон",
        6 => "уже сдано, повторить нельзя" + (card?.FrequencyText is { } often ? $" (можно {often})" : ""),
        7 => "мал уровень" + (card?.MinLevel is > 0 and var min ? $": нужен {min}" : ""),
        8 => "уровень выше нужного" + (card?.MaxLevel is > 0 and var max ? $": до {max}" : ""),
        9 => "нет нужных предметов" + List(card?.NeedItems?.Select(i => $"{i.Tid} ×{i.Need}")),
        10 => "мало репутации" + (card?.NeedReputation is > 0 and var rep ? $": нужно {rep}" : ""),
        11 => "нужен клан",
        12 => "не тот пол",
        13 => "не тот класс" + List(card?.Classes?.Select(c => PlayerClasses.Name(c) ?? c.ToString())),
        14 => "не та ступень культивации" + (card?.NeedPeriod is > 0 and var period ? $": нужна {period}" : ""),
        15 => "не сданы предыдущие задания" + List(card?.PreviousQuests?.Select(p => p.ToString())),
        16 => "задание уже взяли столько игроков, сколько можно",
        17 => "мало денег" + (card?.NeedMoney is > 0 and var money ? $": нужно {money}" : ""),
        18 => "подзадание: его выдаёт задание-родитель",
        19 => "брать должен лидер группы",
        20 => "не те участники группы",
        21 => "задание по расписанию — сейчас не его время",
        Conflict => "взято или сегодня уже сделано задание, с которым это несовместимо",
        24 => "брать нужно в определённой зоне",
        26 => "далеко от того, кто даёт",
        27 => "нет места для предметов, которые выдают",
        _ => $"игра не даёт (код {code})",
    };

    private static string List(IEnumerable<string>? items)
        => items?.ToList() is { Count: > 0 } list ? ": " + string.Join(", ", list) : "";
}
