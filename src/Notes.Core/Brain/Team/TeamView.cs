using System;
using System.Linq;
using Notes.Core.Brain.Group;
using Notes.Core.World;

namespace Notes.Core.Brain.Team;

/// <summary>
/// Общий шаг группы для показа (вкладка «Группа» окна, страница, канал <c>group</c>): к виду группы
/// (<see cref="GroupView"/>, он о заданиях не знает) — строка шага и роль каждого участника. Шаг, который группа делает (с табло),
/// с фазой; группа ждёт выпавших — кого и до какого времени; группа остановилась (делать нечего, кроме роста младших) — почему; иначе
/// прикидка. Выпавший — «выпал: причина» и ждём ли его. В заданиях меньше двух и никого не ждём — без изменений.
/// </summary>
public static class TeamView
{
    /// <summary>Очередь группы пуста — что будет при «Старт».</summary>
    public const string EmptyQueue = "очередь группы пуста — после «Старт» группа сразу встанет, ничего не сдавая";

    /// <summary>Очередь есть, а шага по ней прикидка не нашла.</summary>
    public const string NothingInQueue = "по очереди группе делать нечего";

    /// <param name="reviver">Кто воскрешает погибшего (ник); null — никто.</param>
    /// <param name="scope">«Задания группы» — для прикидки шага.</param>
    /// <param name="queue">Очередь группы: прикидка шага — по ней (<see cref="TeamPlanner.Choose"/> с <c>queued</c>); null — без очереди.</param>
    public static GroupViewModel Add(GroupViewModel view, TeamBoard team, DateTime now, Func<string, string?>? reviver = null, TeamScope scope = TeamScope.Any,
        QuestQueue? queue = null)
    {
        var group = view.Id.ToString();
        var facts = team.Of(view.Members.Select(m => m.Nick), now).Where(f => f.Alive).ToList();
        var hold = team.Hold(group);
        var trip = team.ShownTrip(group, now);
        if (facts.Count < 2 && hold is null && trip is null)
            return team.Stopped(group) is { } stopped ? view with { Step = $"группа остановлена: {stopped}" }
                // Боты стоят — шага не прикинуть (планы участников считает страница), но что в очереди — видно
                : queue is { State.Rows.Count: var rows } ? view with { Step = rows == 0 ? EmptyQueue : $"в очереди группы строк: {rows} — после «Старт» группа пойдёт по ней сверху" }
                : view;
        var task = team.Current(group);
        var lost = team.Lost(group).Select(l => l.Reviving(reviver?.Invoke(l.Nick))).ToList();
        var step = task?.Candidate ?? (hold is null && trip is null ? TeamPlanner.Choose(facts, scope, team.Started(group), queue is not null).Step : null);
        return view with
        {
            StepQuest = task is not null || hold is null && trip is null && queue is not { State.Rows.Count: 0 } ? step?.Step : null,
            Step = (task is not null ? $"шаг: {step!.Step.What} ({step.Why}) — {task.PhaseText}"
                : trip is not null ? trip.Text
                : hold is { Joining: true } ? "жду, пока все войдут в задания"
                : hold is not null ? $"жду выпавших до {hold.Until.ToLocalTime():HH:mm} — новый шаг не начинаю"
                : queue is { State.Rows.Count: 0 } ? EmptyQueue
                : $"шаг (прикидка): {(step is null ? queue is null ? "общих дел нет" : TeamPlanner.ChoiceWait(facts) ?? NothingInQueue : $"{step.Step.What} ({step.Why})")}")
                + (team.LearnFailed(group, now) is { } failed ? $"; учёба сорвалась: {failed.Why}" : ""),
            Members = view.Members.Select(m => m with
            {
                Role = lost.FirstOrDefault(l => string.Equals(l.Nick, m.Nick, StringComparison.OrdinalIgnoreCase)) is { } gone
                    ? gone.Text(now)
                    : step?.Roles.FirstOrDefault(r => string.Equals(r.Nick, m.Nick, StringComparison.OrdinalIgnoreCase))?.Text
                       ?? (facts.Any(f => string.Equals(f.Nick, m.Nick, StringComparison.OrdinalIgnoreCase)) ? null : "бот не в заданиях"),
            }).ToList(),
        };
    }

    /// <summary>Строка шага для окна: уровень квеста сразу после названия; агенту и в журнал идёт <see cref="GroupViewModel.Step"/> без него.</summary>
    public static string StepText(GroupViewModel view, QuestLevels levels)
        => view is { Step: { } text, StepQuest.Title: var title } && levels.Label is { } label && text.IndexOf(title, StringComparison.Ordinal) is >= 0 and var at
            ? text.Insert(at + title.Length, " " + label) : view.Step ?? "";
}
