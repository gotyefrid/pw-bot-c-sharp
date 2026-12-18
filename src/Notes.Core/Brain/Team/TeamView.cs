using System;
using System.Linq;
using Notes.Core.Brain.Group;

namespace Notes.Core.Brain.Team;

/// <summary>
/// Прикидка общего шага группы для показа (вкладка «Группа» окна, страница, канал <c>group</c>): к виду группы
/// (<see cref="GroupView"/>, он о заданиях не знает) — строка шага и роль каждого участника. В заданиях меньше двух — без изменений.
/// </summary>
public static class TeamView
{
    public static GroupViewModel Add(GroupViewModel view, TeamBoard team, DateTime now)
    {
        var facts = team.Of(view.Members.Select(m => m.Nick), now);
        if (facts.Count < 2)
            return view;
        var step = TeamPlanner.Choose(facts).Step;
        return view with
        {
            Step = $"шаг (прикидка): {(step is null ? "общих дел нет" : $"{step.Step.What} ({step.Why})")}",
            Members = view.Members.Select(m => m with
            {
                Role = step?.Roles.FirstOrDefault(r => string.Equals(r.Nick, m.Nick, StringComparison.OrdinalIgnoreCase))?.Text
                       ?? (facts.Any(f => string.Equals(f.Nick, m.Nick, StringComparison.OrdinalIgnoreCase)) ? null : "бот не в заданиях"),
            }).ToList(),
        };
    }
}
