using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.World;

namespace Notes.Core.Brain.Team;

/// <summary>Фаза шага «убить / собрать / дойти»: сначала все встают у места, потом работают. Шаги у NPC — сразу работа.</summary>
public enum TeamPhase
{
    Gather,
    Work,
}

/// <summary>
/// Общий шаг группы, который она делает (<see cref="TeamBoard.Step"/>): шаг с ролями, место (<see cref="At"/> — одно на всех, от него
/// меряют сбор и предел боя), фаза, с какого времени шаг, с какого времени кто-то пришёл к месту, с какого времени у места нет мобов цели.
/// </summary>
public sealed record TeamTask(string Group, TeamCandidate Candidate, Position At, TeamPhase Phase, DateTime Since)
{
    /// <summary>С какого времени сбор у этого места (начало шага или перенос места).</summary>
    public DateTime GatherSince { get; init; } = Since;
    /// <summary>Когда шаг последний раз спрашивали: давно — это шаг прошлого запуска.</summary>
    public DateTime Asked { get; init; } = Since;
    public DateTime? ArrivedSince { get; init; }
    public DateTime? EmptySince { get; init; }

    /// <summary>Сколько участников у места и сколько ждём (все, кроме «не может»).</summary>
    public int Arrived { get; init; }
    public int Expected { get; init; }

    public TeamStep Step => Candidate.Step;

    public TeamRole? RoleOf(string nick) => Candidate.Roles.FirstOrDefault(r => string.Equals(r.Nick, nick, StringComparison.OrdinalIgnoreCase));

    /// <summary>«сбор 2 из 3» / «работа».</summary>
    public string PhaseText => Phase == TeamPhase.Gather ? $"сбор {Arrived} из {Expected}" : "работа";
}

/// <summary>
/// Табло заданий: факты участников (<see cref="QuestFacts"/>, ключ — ник; состав и порядок группы — из <see cref="Group.GroupBoard"/>)
/// и общий шаг каждой группы. Одно на процесс (<see cref="Shared"/>), переживает перезаход вкладки.
/// Шаг «липкий»: его выбирает первый бот, который спросил (под замком), остальные получают тот же, пока он не закончен (у «нужных»
/// стадия ушла дальше или их не осталось). Сменить на другой можно только ради «пройти сейчас» или закреплённого лучше текущего и только
/// если у текущего не идёт лимит времени.
/// </summary>
public sealed class TeamBoard
{
    /// <summary>Факты старше этого — бот не в заданиях (остановлен, другой режим) или клиент не на связи.</summary>
    public static readonly TimeSpan Fresh = TimeSpan.FromSeconds(5);

    /// <summary>Предел боя группы от места шага, м (при 100 м зачёта пати и двух участниках по разные стороны места).</summary>
    public const float FightRadius = 40f;

    /// <summary>Сбор ждём не дольше — с прихода первого; опоздавший подойдёт и включится.</summary>
    public static readonly TimeSpan GatherWait = TimeSpan.FromMinutes(2);

    /// <summary>Столько никто не видит мобов цели у места — место переносится туда, где их ищет тот, чей это шаг.</summary>
    public static readonly TimeSpan EmptyWait = TimeSpan.FromSeconds(10);

    public static TeamBoard Shared { get; } = new();

    private readonly object _lock = new();
    private readonly Dictionary<string, QuestFacts> _facts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, TeamTask> _tasks = [];
    private readonly Dictionary<string, IReadOnlyCollection<int>> _waiting = [];

    public void Publish(QuestFacts facts)
    {
        if (facts.Nick.Length == 0)
            return;
        lock (_lock)
            _facts[facts.Nick] = facts;
    }

    /// <summary>Свежие факты персонажей <paramref name="nicks"/> в их порядке (порядок группы); у кого нет свежих — пропущены.</summary>
    public IReadOnlyList<QuestFacts> Of(IEnumerable<string> nicks, DateTime now)
    {
        lock (_lock)
            return nicks.Select(n => _facts.TryGetValue(n, out var f) && now - f.Time <= Fresh ? f : null).OfType<QuestFacts>().ToList();
    }

    /// <summary>Шаг, который группа делает сейчас; null — нет (меньше двух в заданиях, общих дел нет).</summary>
    public TeamTask? Current(string group)
    {
        lock (_lock)
            return _tasks.TryGetValue(group, out var task) ? task : null;
    }

    /// <summary>
    /// Общий шаг группы <paramref name="group"/> по свежим фактам участников <paramref name="members"/> (порядок группы): прежний, пока
    /// не закончен, иначе — первый из очереди <see cref="TeamPlanner.Choose"/>. Меньше двух участников — null (каждый сам, как одиночка).
    /// <paramref name="gather"/> — радиус сбора группы, м.
    /// </summary>
    public TeamTask? Step(string group, IReadOnlyList<QuestFacts> members, int gather, DateTime now)
    {
        lock (_lock)
        {
            var choice = members.Count < 2 ? null : TeamPlanner.Choose(members);
            _waiting[group] = choice?.Waiting ?? [];
            if (choice?.Step is not { } top)
            {
                _tasks.Remove(group);
                return null;
            }

            // Шаг, который давно никто не спрашивал, — от прошлого запуска: начинаем заново (со сбором)
            if (_tasks.TryGetValue(group, out var task) && now - task.Asked > Fresh)
                task = null;
            // Тот же шаг (задание и стадия) ещё в очереди — не закончен
            var same = task is null ? null
                : choice.Queue.FirstOrDefault(q => q.Step.Root == task.Step.Root && TeamStep.Compare(q.Step, task.Step) == 0);
            if (same is null || (!task!.Candidate.Hold && top != same && top.Row <= TeamRow.Urgent && (top.Row, top.Rank).CompareTo((same.Row, same.Rank)) < 0))
                task = Start(group, top, members, now);
            else
                task = task with { Candidate = same };

            task = Advance(task with { Asked = now }, members, gather, now);
            _tasks[group] = task;
            return task;
        }
    }

    /// <summary>Задания (ключи), которые группа ждёт или не берёт (<see cref="TeamChoice.Waiting"/>) — по последнему <see cref="Step"/>.</summary>
    public IReadOnlyCollection<int> Waiting(string group)
    {
        lock (_lock)
            return _waiting.TryGetValue(group, out var waiting) ? waiting : [];
    }

    private static TeamTask Start(string group, TeamCandidate candidate, IReadOnlyList<QuestFacts> members, DateTime now)
    {
        var at = candidate.Step.At ?? Owner(candidate, members)?.Position ?? members[0].Position;
        var phase = candidate.Step.Kind == QuestStepKind.Do ? TeamPhase.Gather : TeamPhase.Work;
        return new TeamTask(group, candidate, at, phase, now);
    }

    private static QuestFacts? Owner(TeamCandidate candidate, IReadOnlyList<QuestFacts> members)
        => members.FirstOrDefault(m => string.Equals(m.Nick, candidate.Owner, StringComparison.OrdinalIgnoreCase));

    // Фаза: сбор — пока все (кроме «не может») не встали у места или GatherWait с прихода первого (никто не дошёл — 2 × GatherWait
    // с начала сбора); работа — место пустое EmptyWait,
    // место переносится к тому, чей шаг, и снова сбор
    private static TeamTask Advance(TeamTask task, IReadOnlyList<QuestFacts> members, int gather, DateTime now)
    {
        var expected = members.Where(m => task.RoleOf(m.Nick)?.Kind != TeamRoleKind.Cannot).ToList();
        var arrived = expected.Count(m => m.Position.HorizontalDistanceTo(task.At) <= gather);
        task = task with { Arrived = arrived, Expected = expected.Count };

        if (task.Phase == TeamPhase.Gather)
        {
            if (arrived > 0)
                task = task with { ArrivedSince = task.ArrivedSince ?? now };
            return arrived >= expected.Count || (task.ArrivedSince is { } first && now - first >= GatherWait) || now - task.GatherSince >= TimeSpan.FromTicks(2 * GatherWait.Ticks)
                ? task with { Phase = TeamPhase.Work, EmptySince = null }
                : task;
        }

        var targets = task.Step.Targets;
        if (task.Step.Kind != QuestStepKind.Do || targets.Count == 0)
            return task;
        var seen = members.Any(m => m.Mobs.Any(b => targets.Contains(b.Tid) && b.Position.DistanceTo(task.At) <= FightRadius));
        if (seen)
            return task.EmptySince is null ? task : task with { EmptySince = null };
        if (task.EmptySince is not { } empty)
            return task with { EmptySince = now };
        // Место переезжает туда, куда пошёл искать тот, чей шаг (точка «где водятся», QuestFacts.Seeking), — сразу целиком, а не за ним
        // по пути: иначе каждые EmptyWait снова сбор и группа ползёт рывками. Куда идёт, не знаем — к нему самому
        if (now - empty < EmptyWait || Owner(task.Candidate, members) is not { } owner)
            return task;
        var next = owner.Seeking ?? owner.Position;
        if (next.HorizontalDistanceTo(task.At) <= gather)
            return task;
        return task with { At = next, Phase = TeamPhase.Gather, GatherSince = now, ArrivedSince = null, EmptySince = null };
    }
}
