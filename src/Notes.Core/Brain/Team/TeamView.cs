using System;
using System.Linq;
using Notes.Core.Brain.Group;

namespace Notes.Core.Brain.Team;

/// <summary>
/// Общий шаг группы для показа (вкладка «Группа» окна, страница, канал <c>group</c>): к виду группы
/// (<see cref="GroupView"/>, он о заданиях не знает) — строка шага и роль каждого участника. Шаг, который группа делает (с табло),
/// с фазой; группа ждёт выпавших — кого и до какого времени; группа остановилась (делать нечего, кроме роста младших) — почему; иначе
/// прикидка. Выпавший — «выпал: причина» и ждём ли его. В заданиях меньше двух и никого не ждём — без изменений.
/// </summary>
public static class TeamView
{
    /// <param name="reviver">Кто воскрешает погибшего (ник); null — никто.</param>
    /// <param name="scope">«Задания группы» — для прикидки шага.</param>
    public static GroupViewModel Add(GroupViewModel view, TeamBoard team, DateTime now, Func<string, string?>? reviver = null, TeamScope scope = TeamScope.Any)
    {
        var group = view.Id.ToString();
        var facts = team.Of(view.Members.Select(m => m.Nick), now).Where(f => f.Alive).ToList();
        var hold = team.Hold(group);
        if (facts.Count < 2 && hold is null)
            return team.Stopped(group) is { } stopped ? view with { Step = $"группа остановлена: {stopped}" } : view;
        var task = team.Current(group);
        var lost = team.Lost(group).Select(l => l.Reviving(reviver?.Invoke(l.Nick))).ToList();
        var step = task?.Candidate ?? (hold is null ? TeamPlanner.Choose(facts, scope, team.Started(group)).Step : null);
        return view with
        {
            Step = task is not null ? $"шаг: {step!.Step.What} ({step.Why}) — {task.PhaseText}"
                : hold is { Joining: true } ? "жду, пока все войдут в задания"
                : hold is not null ? $"жду выпавших до {hold.Until.ToLocalTime():HH:mm} — новый шаг не начинаю"
                : $"шаг (прикидка): {(step is null ? "общих дел нет" : $"{step.Step.What} ({step.Why})")}",
            Members = view.Members.Select(m => m with
            {
                Role = lost.FirstOrDefault(l => string.Equals(l.Nick, m.Nick, StringComparison.OrdinalIgnoreCase)) is { } gone
                    ? gone.Text(now)
                    : step?.Roles.FirstOrDefault(r => string.Equals(r.Nick, m.Nick, StringComparison.OrdinalIgnoreCase))?.Text
                       ?? (facts.Any(f => string.Equals(f.Nick, m.Nick, StringComparison.OrdinalIgnoreCase)) ? null : "бот не в заданиях"),
            }).ToList(),
        };
    }
}
