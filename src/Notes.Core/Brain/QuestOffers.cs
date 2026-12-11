using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Calls;
using Notes.Core.Settings;
using Notes.Core.World;

namespace Notes.Core.Brain;

/// <summary>Какие задания можно взять сейчас — как строит вкладку «Доступные» окно игры, без списка «не брать».</summary>
public static class QuestOffers
{
    /// <summary>
    /// Кандидаты по уровню (<see cref="WorldState.QuestCandidates"/>), которые разрешает проверка игры <paramref name="check"/>,
    /// кроме названий из «не брать». Проверка не вышла — сохранённый список игры (бывает устаревшим: выполненное ещё там),
    /// причина — в <paramref name="problem"/>. null — заданий не читали.
    /// </summary>
    public static IReadOnlyList<QuestInfo>? Takeable(WorldState w, Func<IReadOnlyList<int>, CallResult> check, QuestSettings settings,
        out string? problem)
    {
        problem = null;
        IEnumerable<QuestInfo>? takeable = w.AvailableQuests;
        if (w.QuestCandidates is { } candidates)
        {
            var result = check(candidates.Select(q => q.Id).ToList());
            if (result is { Ok: true, Values: { } codes } && codes.Count == candidates.Count)
                takeable = candidates.Where((_, i) => codes[i] == 0);
            else
                problem = result.Details;
        }
        return takeable?.Where(q => !settings.Skips(q.Name)).ToList();
    }
}
