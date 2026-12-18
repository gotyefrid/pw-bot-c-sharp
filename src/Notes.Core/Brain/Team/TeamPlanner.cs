using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.World;

namespace Notes.Core.Brain.Team;

/// <summary>Почему шаг группы стоит на этом месте очереди — сверху вниз.</summary>
public enum TeamRow
{
    /// <summary>Взятое задание с идущим лимитом времени.</summary>
    Timed,
    /// <summary>«Пройти сейчас», затем закреплённые — у любого участника.</summary>
    Urgent,
    /// <summary>Кто-то задание уже сдал или перерос (код игры 6 или 8), а другому оно нужно.</summary>
    CatchUp,
    /// <summary>Общие и «боковые» (не тот класс, «не брать» у одного).</summary>
    Common,
    /// <summary>Кому-то игра его ещё не даёт: не сданы предыдущие (код 15).</summary>
    Ahead,
}

/// <summary>Роль участника в шаге группы.</summary>
public enum TeamRoleKind
{
    /// <summary>У него именно эта стадия этого задания — делает сам.</summary>
    Need,
    /// <summary>Задание у него есть, стадия уже дальше — ждёт рядом.</summary>
    Done,
    /// <summary>Задания у него нет (сдал раньше, не его класс, «не брать») — идёт рядом и помогает.</summary>
    Help,
    /// <summary>Отложено, не дали, журнал полон — ждёт у места.</summary>
    Cannot,
}

public sealed record TeamRole(string Nick, TeamRoleKind Kind, string? Why)
{
    public string Text => Kind switch
    {
        TeamRoleKind.Need => "нужен",
        TeamRoleKind.Done => "сделал",
        TeamRoleKind.Help => "помогает",
        _ => "не может",
    } + (Why is null ? "" : $" ({Why})");
}

/// <summary>Шаг группы: строка очереди, шаг из плана <see cref="Owner"/> (первого по группе из тех, кому он нужен), почему здесь, роли.</summary>
public sealed record TeamCandidate(TeamRow Row, TeamStep Step, string Owner, string Why, IReadOnlyList<TeamRole> Roles)
{
    /// <summary>«взять «Волки» (догоняем: Бета уже прошла) — Альфа нужен, Бета помогает (уже сдано…)».</summary>
    public string Text => $"{Step.What} ({Why}) — {string.Join(", ", Roles.Select(r => $"{r.Nick} {r.Text}"))}";
}

/// <summary>Очередь шагов группы (первый — шаг, который группа делала бы сейчас) и задания, которые группа не берёт, с причиной.</summary>
public sealed record TeamChoice(IReadOnlyList<TeamCandidate> Queue, IReadOnlyList<string> NotTaken)
{
    public TeamCandidate? Step => Queue.Count > 0 ? Queue[0] : null;
}

/// <summary>
/// Общий шаг группы — чистая функция фактов участников (<see cref="QuestFacts"/>, в порядке группы). Планировщик не переписан:
/// каждый участник строит свой план одиночки, группа выбирает между их готовыми шагами. По каждому заданию (подзадания — по
/// верхнему) берётся самая ранняя стадия среди участников (взять → выполнить → сдать): пока одному надо добить волков, остальные не
/// сдают. Порядок — <see cref="TeamRow"/>; кому мал уровень (код 7) — задание не берём. Внутри строки — шаг первого по группе
/// участника, которому он нужен, по порядку его плана.
/// </summary>
public static class TeamPlanner
{
    // Коды проверки игры «можно взять» (QuestRefusals): журнал полон, уже сдано, мал уровень, уровень выше, не сданы предыдущие
    private const uint JournalFull = 4, JournalFull2 = 5, Handed = 6, YoungLevel = 7, OldLevel = 8, NotYet = 15;

    public static TeamChoice Choose(IReadOnlyList<QuestFacts> members)
    {
        var queue = new List<(TeamCandidate Candidate, int Rank, int Owner, int Index)>();
        var notTaken = new List<string>();
        foreach (var root in members.SelectMany(m => m.Steps).Select(s => s.Root).Distinct())
        {
            // shortcut: подзадания одного верхнего сравниваются только по виду шага, не по порядку в карточке — делать, когда пойдут
            // цепочки с подзаданиями «по очереди» у разных персонажей (часть 3б)
            var mine = members.Select(m => m.Steps.FirstOrDefault(s => s.Root == root)).ToList();
            var earliest = mine.OfType<TeamStep>().Min(s => s.Kind);
            var owner = mine.FindIndex(s => s?.Kind == earliest);
            var step = mine[owner]!;
            var needers = members.Where((_, i) => mine[i]?.Kind == earliest).Select(m => m.Nick).ToList();
            var urgent = members.SelectMany(m => m.Steps).Where(s => s.Root == root).Min(s => s.Urgent);

            List<string> Who(params uint[] codes)
                => members.Where(m => m.Refused.TryGetValue(root, out var code) && codes.Contains(code)).Select(m => m.Nick).ToList();
            static string Names(List<string> nicks, string one, string many) => $"{string.Join(", ", nicks)} {(nicks.Count == 1 ? one : many)}";

            TeamRow row;
            string why;
            // Лимит идёт у того, кто уже взял, даже если другой ещё не взял (его стадия раньше)
            if (mine.Any(s => s?.Timed == true))
                (row, why) = (TeamRow.Timed, "идёт время задания");
            else if (urgent is { } u)
                (row, why) = (TeamRow.Urgent, u == 0 ? "пройти сейчас" : "закреплено");
            else if (earliest == QuestStepKind.Take && Who(YoungLevel) is { Count: > 0 } young)
            {
                notTaken.Add($"{step.Title}: не по уровню для {string.Join(", ", young)}");
                continue;
            }
            else if (Who(Handed, OldLevel) is { Count: > 0 } past)
                (row, why) = (TeamRow.CatchUp, $"догоняем: {Names(past, "уже прошёл", "уже прошли")}");
            else if (Who(NotYet) is { Count: > 0 } behind)
                (row, why) = (TeamRow.Ahead, $"впереди: {Names(behind, "ещё не дошёл", "ещё не дошли")}");
            else
                (row, why) = (TeamRow.Common, needers.Count == members.Count ? "общее" : $"нужно: {string.Join(", ", needers)}");

            var candidate = new TeamCandidate(row, step, members[owner].Nick, why, Roles(members, step.Root, earliest));
            queue.Add((candidate, row == TeamRow.Urgent ? urgent ?? 0 : 0, owner, members[owner].Steps.ToList().IndexOf(step)));
        }

        return new TeamChoice(queue.OrderBy(q => q.Candidate.Row).ThenBy(q => q.Rank).ThenBy(q => q.Owner).ThenBy(q => q.Index)
            .Select(q => q.Candidate).ToList(), notTaken);
    }

    /// <summary>Роли участников в шаге: задание (верхнее) <paramref name="root"/>, стадия <paramref name="kind"/>.</summary>
    public static IReadOnlyList<TeamRole> Roles(IReadOnlyList<QuestFacts> members, int root, QuestStepKind kind)
        => members.Select(m =>
        {
            var step = m.Steps.FirstOrDefault(s => s.Root == root);
            uint? code = m.Refused.TryGetValue(root, out var c) ? c : null;
            if (step?.Kind == kind)
                return new TeamRole(m.Nick, TeamRoleKind.Need, null);
            if (m.Held.FirstOrDefault(h => h.Id == root || h.Id == step?.Quest) is { } held)
                return new TeamRole(m.Nick, TeamRoleKind.Cannot, held.Why);
            if (code is JournalFull or JournalFull2)
                return new TeamRole(m.Nick, TeamRoleKind.Cannot, QuestRefusals.Text(code.Value));
            if (step is not null || m.Journal.Contains(root))
                return new TeamRole(m.Nick, TeamRoleKind.Done, null);
            return new TeamRole(m.Nick, TeamRoleKind.Help, code is { } refused ? QuestRefusals.Text(refused) : null);
        }).ToList();
}
