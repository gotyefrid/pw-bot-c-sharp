using System.Collections.Generic;
using System.Linq;

namespace Notes.Core.World;

/// <summary>
/// Почему задание нельзя взять — по коду проверки игры (<see cref="Actions.IGameActions.QuestChecks"/>) и карточке задания. Коды
/// сверены 11.12 на Comeback 1.4.6: проверка по всем 5256 заданиям у персонажа 11 ур. и сравнение с требованиями в записях
/// (Probe act quest-check all). Незнакомый код — номером.
/// </summary>
public static class QuestRefusals
{
    public const uint Allowed = 0;

    /// <summary>Причина одной строкой; код 0 — null (можно взять). Подробности (какой уровень, какие задания) — из карточки, если она есть.</summary>
    public static string? Text(uint code, QuestCard? card = null) => code switch
    {
        Allowed => null,
        3 => "уже взято",
        6 => "уже сдано, повторить нельзя",
        7 => "мал уровень" + (card?.MinLevel is > 0 and var min ? $": нужен {min}" : ""),
        9 => "нет нужных предметов" + List(card?.NeedItems?.Select(i => $"{i.Tid} ×{i.Need}")),
        12 => "не тот пол",
        13 => "не тот класс" + List(card?.Classes?.Select(c => PlayerClasses.Name(c) ?? c.ToString())),
        14 => "не та ступень культивации",
        15 => "не сданы предыдущие задания" + List(card?.PreviousQuests?.Select(p => p.ToString())),
        18 => "подзадание: его выдаёт задание-родитель",
        21 => "задание по расписанию — сейчас не его время",
        _ => $"игра не даёт (код {code})",
    };

    private static string List(IEnumerable<string>? items)
        => items?.ToList() is { Count: > 0 } list ? ": " + string.Join(", ", list) : "";
}
