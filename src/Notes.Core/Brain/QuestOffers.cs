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
    /// Проверка игры частями по <paramref name="size"/>, <paramref name="pause"/> — между ними: все кандидаты (до тысячи) разом — один
    /// вызов в главном потоке игры. <paramref name="ready"/> — перед каждой частью: персонаж вышел или грузится карта — дальше не спрашиваем.
    /// </summary>
    public static CallResult InParts(IReadOnlyList<int> ids, int size, Func<IReadOnlyList<int>, CallResult> check, Func<bool> ready, Action pause)
    {
        var codes = new List<uint>(ids.Count);
        for (var from = 0; from < ids.Count; from += size)
        {
            if (from > 0)
                pause();
            if (!ready())
                return CallResult.Refused("персонаж не в мире");
            var part = ids.Skip(from).Take(size).ToList();
            var answer = check(part);
            if (answer is not { Ok: true, Values: { } values })
                return answer;
            if (values.Count != part.Count)
                return CallResult.Refused("игра ответила не про все задания");
            codes.AddRange(values);
        }
        return CallResult.Done with { Values = codes };
    }

    /// <summary>
    /// Кандидаты по уровню (<see cref="WorldState.QuestCandidates"/>), которые разрешает проверка игры <paramref name="check"/>,
    /// кроме названий из «не брать». Проверка не вышла — сохранённый список игры (бывает устаревшим: выполненное ещё там),
    /// причина — в <paramref name="problem"/>. null — заданий не читали. <paramref name="refused"/> — куда сложить задания, которые игра
    /// не даёт (кроме «не брать»), с кодом причины (<see cref="QuestRefusals"/>).
    /// </summary>
    /// <param name="only">Очередь: проверять только эти задания (звенья строк; «не брать» не действует — их выбрал игрок) вместо
    /// кандидатов по уровню; проверка не вышла — те из них, что есть в сохранённом списке игры.</param>
    public static IReadOnlyList<QuestInfo>? Takeable(WorldState w, Func<IReadOnlyList<int>, CallResult> check, QuestSettings settings,
        out string? problem, List<(QuestInfo Quest, uint Code)>? refused = null, IReadOnlyList<QuestInfo>? only = null)
    {
        problem = null;
        if (only is not null)
        {
            if (only.Count == 0)
                return [];
            var asked = check(only.Select(q => q.Id).ToList());
            if (asked is { Ok: true, Values: { } answers } && answers.Count == only.Count)
            {
                refused?.AddRange(only.Select((q, i) => (q, answers[i])).Where(x => x.Item2 != 0));
                return only.Where((_, i) => answers[i] == 0).ToList();
            }
            problem = asked.Details;
            return only.Where(q => w.AvailableQuests?.Any(a => a.Id == q.Id) == true).ToList();
        }
        IEnumerable<QuestInfo>? takeable = w.AvailableQuests;
        if (w.QuestCandidates is { } candidates)
        {
            var result = check(candidates.Select(q => q.Id).ToList());
            if (result is { Ok: true, Values: { } codes } && codes.Count == candidates.Count)
            {
                takeable = candidates.Where((_, i) => codes[i] == 0);
                refused?.AddRange(candidates.Select((q, i) => (q, codes[i])).Where(x => x.Item2 != 0 && !settings.Skips(x.q.Name)));
            }
            else
                problem = result.Details;
        }
        return takeable?.Where(q => !settings.Skips(q.Name)).ToList();
    }
}
