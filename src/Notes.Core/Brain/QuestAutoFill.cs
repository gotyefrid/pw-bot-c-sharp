using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Control;
using Notes.Core.Settings;
using Notes.Core.World;

namespace Notes.Core.Brain;

/// <summary>Задание, которое автосбор не взял: номер, название и почему — короткой строкой для страницы.</summary>
public sealed record QuestSkip(int Id, string Name, string Why);

/// <summary>Что собрал автосбор: строки по порядку и что пропустил.</summary>
public sealed record QuestFill(IReadOnlyList<QuestQueueRow> Rows, IReadOnlyList<QuestSkip> Skipped);

/// <summary>Последний автосбор (для страницы): когда, сколько строк добавил и что не взял.</summary>
public sealed record QuestGather(DateTime At, int Added, IReadOnlyList<QuestSkip> Skipped);

/// <summary>
/// «Собрать автоматически»: один прогон имеющегося планировщика (взятые и те, что можно взять) — строки в порядке первого появления
/// задания в плане; подзадание — строкой своего задания верхнего уровня; звено цепочки — всей цепочкой. Не берёт: «не брать», цель,
/// которую бот не умеет, другую локацию (цель или NPC), место неизвестно, застрявшее окончательно; уже в очереди — мимо, без причины.
/// </summary>
public static class QuestAutoFill
{
    /// <param name="plan">План без очереди: взятые и доступные (как без правил игрока).</param>
    /// <param name="why">Почему задание не берём (<see cref="Why"/>); null — берём.</param>
    /// <param name="chainOf">Звенья цепочки задания (одно — не в цепочке).</param>
    /// <param name="inQueue">Номера звеньев, уже стоящих в очереди.</param>
    public static QuestFill Fill(QuestPlan plan, Func<QuestInfo, string?> why, Func<int, IReadOnlyList<int>> chainOf, ICollection<int> inQueue,
        Func<int, QuestInfo?> parent)
    {
        var rows = new List<QuestQueueRow>();
        var skipped = new List<QuestSkip>();
        var covered = new HashSet<int>(inQueue);
        var seen = new HashSet<int>();
        foreach (var step in plan.Steps)
        {
            var quest = step.Quest.ParentId != 0 && parent(step.Quest.ParentId) is { } top ? top : step.Quest;
            if (!seen.Add(quest.Id) || covered.Contains(quest.Id))
                continue;
            if (why(quest) is { } reason)
            {
                skipped.Add(new QuestSkip(quest.Id, QuestPlanner.Title(quest), reason));
                continue;
            }
            var links = chainOf(quest.Id);
            rows.Add(new QuestQueueRow(quest.Id, links.Count > 1));
            covered.UnionWith(links);
        }
        return new QuestFill(rows, skipped);
    }

    /// <summary>
    /// Почему автосбор не берёт задание: «не брать», цель не умеет, другая локация (по всему заданию, с NPC), место неизвестно,
    /// застряло окончательно. null — берёт.
    /// </summary>
    public static string? Why(QuestInfo quest, QuestSettings rules, QuestWhere? where, bool stuckForever)
        => rules.Skips(quest.Name) ? "в «не брать»"
            : QuestRules.CannotDo(quest, rules) is { } cannot ? cannot
            : where?.Elsewhere is { } map ? $"другая локация: {map}"
            : where?.Unknown == true ? "место неизвестно"
            : stuckForever ? "застряло трижды — только по «Повторить»"
            : null;

    /// <summary>
    /// Собрать и дописать в конец очереди: строки, которые очередь не приняла (успели добавить), — мимо. Итог — в
    /// <see cref="QuestQueue.Gathered"/>. Сколько строк добавлено.
    /// </summary>
    public static int Gather(QuestQueue queue, QuestFill fill, Func<QuestQueueRow, IReadOnlyList<int>> links, Func<int, string> title, DateTime now)
    {
        var added = 0;
        foreach (var row in fill.Rows)
        {
            try
            {
                queue.Add(row.Id, row.Chain, links, title);
                added++;
            }
            catch (ControlException)
            {
                // Уже в очереди (другая страница добавила) — мимо
            }
        }
        queue.Gathered = new QuestGather(now, added, fill.Skipped);
        return added;
    }

    /// <summary>Итог автосбора одной строкой: сколько добавлено и сколько не взято по каким причинам.</summary>
    public static string Text(QuestGather gather)
    {
        var why = gather.Skipped.GroupBy(s => s.Why.StartsWith("другая локация") ? "другая локация" : s.Why)
            .Select(g => $"{g.Key} — {g.Count()}").ToList();
        return (gather.Added > 0 ? $"Собрано строк: {gather.Added}" : "Собрать нечего")
               + (why.Count > 0 ? $"; не взяты: {string.Join(", ", why)}" : "");
    }
}
