using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.World;

namespace Notes.Core.Brain.Team;

/// <summary>
/// Готовый шаг плана участника (тот, что он сделал бы сейчас): вид, задание (<see cref="Title"/> — как в логе), верхнее задание
/// цепочки (<see cref="Root"/>: по нему сравниваются подзадания), место (null — где угодно или не знаем), идёт ли лимит времени
/// взятого задания, место среди важных (0 — «пройти сейчас», 1… — закреплённые, null — обычное).
/// </summary>
public sealed record TeamStep(QuestStepKind Kind, int Quest, string Title, int Root, Position? At, bool Timed, int? Urgent)
{
    public string What => Kind switch
    {
        QuestStepKind.Take => $"взять {Title}",
        QuestStepKind.TurnIn => $"сдать {Title}",
        _ => $"выполнить {Title}",
    };
}

/// <summary>
/// Что у участника с заданиями — для общего шага группы (<see cref="TeamPlanner"/>): кто он и где, готовые шаги его плана по
/// порядку, журнал (номера заданий), что игра не даёт и с каким кодом (<see cref="QuestRefusals"/>), что отложено или не берётся
/// (причина — та же, что в логе), что делает сейчас. Кладёт его бот заданий (<see cref="QuestBehavior"/>) каждый ход, Probe — без бота.
/// </summary>
public sealed record QuestFacts(string Nick, DateTime Time, int Level, int? Class, Position Position, bool Alive, IReadOnlyList<TeamStep> Steps,
    IReadOnlyList<int> Journal, IReadOnlyDictionary<int, uint> Refused, IReadOnlyList<QuestHold> Held, string? Doing)
{
    // Глубже цепочки заданий не бывают
    private const int ParentDepth = 8;

    /// <summary>
    /// Факты со снимка <paramref name="w"/>: <paramref name="ready"/> — шаги плана, которые можно делать сейчас (по порядку плана),
    /// <paramref name="urgent"/> — место задания среди важных по правилам персонажа (<see cref="QuestRules.Urgent"/>).
    /// </summary>
    public static QuestFacts Of(WorldState w, IEnumerable<QuestPlanStep> ready, IReadOnlyDictionary<int, uint> refused, IReadOnlyList<QuestHold> held,
        Func<QuestInfo, int?> urgent, string? doing)
    {
        var journal = w.Quests ?? [];
        int RootOf(QuestInfo q)
        {
            for (var depth = 0; q.ParentId != 0 && depth < ParentDepth && journal.FirstOrDefault(p => p.Id == q.ParentId) is { } parent; depth++)
                q = parent;
            return q.Id;
        }

        var steps = ready.Select(s => new TeamStep(s.Kind, s.Quest.Id, QuestPlanner.Title(s.Quest), RootOf(s.Quest), s.Place?.At,
            journal.Any(q => q.Id == s.Quest.Id) && (s.Quest.TimeLimit > 0 || s.Quest.TimeLimitInside > 0), urgent(s.Quest))).ToList();
        return new QuestFacts(w.Host.Name, w.Time, w.Host.Level, w.Host.Class, w.Host.Position, !w.Host.IsDead, steps,
            journal.Select(q => q.Id).ToList(), refused, held, doing);
    }
}

/// <summary>
/// Табло заданий: последние факты каждого персонажа (<see cref="QuestFacts"/>) по нику. Одно на процесс (<see cref="Shared"/>), рядом
/// с <see cref="Follow.LeaderBoard"/> и <see cref="Group.GroupBoard"/>: состав группы — у <see cref="Group.GroupBoard"/>, табло о
/// группах не знает. Свежие (<see cref="Fresh"/>) факты — у тех, чей бот сейчас в «Выполнении квестов». Потокобезопасно.
/// </summary>
public sealed class TeamBoard
{
    /// <summary>Факты старше этого — бот не в заданиях (остановлен, другой режим) или клиент не на связи.</summary>
    public static readonly TimeSpan Fresh = TimeSpan.FromSeconds(5);

    public static TeamBoard Shared { get; } = new();

    private readonly object _lock = new();
    private readonly Dictionary<string, QuestFacts> _facts = new(StringComparer.OrdinalIgnoreCase);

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
}
