using System;
using System.Linq;
using Notes.Core.Brain.Group;

namespace Notes.Core.Brain.Team;

/// <summary>
/// Общий шаг группы для показа (вкладка «Группа» окна, страница, канал <c>group</c>): к виду группы
/// (<see cref="GroupView"/>, он о заданиях не знает) — строка шага и роль каждого участника. Шаг, который группа делает (с табло),
/// с фазой; его нет — прикидка. В заданиях меньше двух — без изменений, а группа остановилась (делать нечего, кроме роста младших) —
/// почему.
/// </summary>
public static class TeamView
{
    public static GroupViewModel Add(GroupViewModel view, TeamBoard team, DateTime now)
    {
        var facts = team.Of(view.Members.Select(m => m.Nick), now);
        if (facts.Count < 2)
            return team.Stopped(view.Id.ToString()) is { } stopped ? view with { Step = $"группа остановлена: {stopped}" } : view;
        var task = team.Current(view.Id.ToString());
        var step = task?.Candidate ?? TeamPlanner.Choose(facts).Step;
        return view with
        {
            Step = task is not null ? $"шаг: {step!.Step.What} ({step.Why}) — {task.PhaseText}"
                : $"шаг (прикидка): {(step is null ? "общих дел нет" : $"{step.Step.What} ({step.Why})")}",
            Members = view.Members.Select(m => m with
            {
                Role = step?.Roles.FirstOrDefault(r => string.Equals(r.Nick, m.Nick, StringComparison.OrdinalIgnoreCase))?.Text
                       ?? (facts.Any(f => string.Equals(f.Nick, m.Nick, StringComparison.OrdinalIgnoreCase)) ? null : "бот не в заданиях"),
            }).ToList(),
        };
    }
}
