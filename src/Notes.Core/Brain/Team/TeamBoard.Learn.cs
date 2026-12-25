using System;
using System.Collections.Generic;
using System.Linq;

namespace Notes.Core.Brain.Team;

/// <summary>
/// Учёба группы у учителей скиллов: группа идёт вся вместе и между шагами. Начатый шаг доделывает; следующий — «сдать» или идёт время —
/// сначала он. Поход ведёт развитие каждого (<see cref="DevelopBehavior"/>), табло говорит только «начали, город такой-то, закончили».
/// </summary>
public sealed partial class TeamBoard
{
    /// <summary>
    /// Предел на весь поход, все города: застрявший, погибший или с молчащим учителем дольше группу не держит. Дорога между городами с
    /// мастерами телепортации — минуты, пешком — до десяти.
    /// </summary>
    public static readonly TimeSpan LearnLimit = TimeSpan.FromMinutes(20);

    /// <summary>Поход сорвался — новый не раньше: между ними группа делает задания.</summary>
    public static readonly TimeSpan LearnPause = TimeSpan.FromMinutes(10);

    private readonly Dictionary<string, LearnTrip> _trips = [];
    // Чем кончился последний поход: который (Since), почему (null — все доучились) и до какого времени новый не начинаем
    private readonly Dictionary<string, (DateTime Trip, string? Why, DateTime Pause)> _tripEnds = [];
    // Походы, в которых никто ничего не выучил, — по ступеням
    private readonly Dictionary<(string Group, int Stage), int> _emptyTrips = [];

    /// <summary>Учёба, на которую группа идёт сейчас; null — нет (или её давно никто не спрашивал: прошлый запуск).</summary>
    public LearnTrip? Trip(string group, DateTime now)
    {
        lock (_lock)
            return _trips.TryGetValue(group, out var trip) && _runs.TryGetValue(group, out var run) && now - run.Last <= Fresh ? trip : null;
    }

    /// <summary>Город выбрал первый, кто спросил; остальным — его выбор. Возвращает поход, какой он сейчас на табло.</summary>
    public LearnTrip? ChooseCity(LearnTrip seen, LearnPlace city)
    {
        lock (_lock)
        {
            if (!_trips.TryGetValue(seen.Group, out var trip) || trip.Since != seen.Since || trip.City is not null)
                return trip;
            return _trips[seen.Group] = trip with { City = city };
        }
    }

    /// <summary>Участник выучил скилл: поход не пустой.</summary>
    public void LearnedSkill(string group)
    {
        lock (_lock)
            if (_trips.TryGetValue(group, out var trip))
                _trips[group] = trip with { Learned = true };
    }

    /// <summary>Поход, начатый в <paramref name="since"/>, группа закончила; <c>Why</c> — что сорвалось, null — ничего.</summary>
    public (bool Ended, string? Why) TripEnded(string group, DateTime since)
    {
        lock (_lock)
            return _tripEnds.TryGetValue(group, out var end) && end.Trip == since ? (true, end.Why) : (false, null);
    }

    /// <summary>Последняя учёба сорвалась и до какого времени новой нет; null — нет такого.</summary>
    public (string Why, DateTime Until)? LearnFailed(string group, DateTime now)
    {
        lock (_lock)
            return _tripEnds.TryGetValue(group, out var end) && end.Why is { } why && now < end.Pause ? (why, end.Pause) : null;
    }

    /// <summary>На этой ступени группа уже сходила впустую столько раз, сколько можно (<see cref="LearnErrand.MaxEmpty"/>).</summary>
    public bool LearnSpent(string group, int stage)
    {
        lock (_lock)
            return Spent(group, stage);
    }

    private bool Spent(string group, int stage) => _emptyTrips.TryGetValue((group, stage), out var empty) && empty >= LearnErrand.MaxEmpty;

    private void ForgetLearning(string group)
    {
        _trips.Remove(group);
        _tripEnds.Remove(group);
        foreach (var key in _emptyTrips.Keys.Where(k => k.Group == group).ToList())
            _emptyTrips.Remove(key);
    }

    private List<(string Nick, LearnNeed Need)> Needs(string group, IEnumerable<QuestFacts> members)
        => members.Where(m => m.Learn is { Places.Count: > 0 } need && !Spent(group, need.Stage)).Select(m => (m.Nick, m.Learn!)).ToList();

    // Идущий поход: дальше, следующий город или конец (null). members — все на связи, и погибшие, и отошедшие за банками: их ждём.
    // killed — участника убивают раз за разом: поход кончен, а не группа
    private LearnTrip? Learning(string group, IReadOnlyList<QuestFacts> members, string? killed, DateTime now)
    {
        if (!_trips.TryGetValue(group, out var trip))
            return null;
        var needs = Needs(group, members);
        if (killed is not null)
            return EndLearning(trip, now, $"{killed} — дальше не идём", spent: true);
        if (now - trip.Since >= LearnLimit)
            return EndLearning(trip, now, $"не уложились в {LearnLimit.TotalMinutes:0} мин, не закончили: {string.Join(", ", trip.Learners)}");
        if (trip.City is not { } city || !needs.Any(n => n.Need.Places.Any(p => city.Near(p.Map, p.At))))
        {
            var cities = LearnTrip.Cities(needs.Select(n => n.Need).ToList());
            if (cities.Count == 0)
                // Кто-то пропал со связи — поход не пустой: вернётся, и пойдём снова
                return EndLearning(trip, now, null, empty: trip.Learners.All(n => members.Any(m => string.Equals(m.Nick, n, StringComparison.OrdinalIgnoreCase))));
            trip = trip with { City = null, Choices = cities };
        }
        return _trips[group] = trip with { Learners = needs.Select(n => n.Nick).ToList(), Stages = trip.Stages.Union(needs.Select(n => n.Need.Stage)).ToList() };
    }

    private LearnTrip? EndLearning(LearnTrip trip, DateTime now, string? why, bool spent = false, bool empty = true)
    {
        var group = trip.Group;
        _trips.Remove(group);
        _tripEnds[group] = (trip.Since, why, why is null ? now : now + LearnPause);
        if (spent || empty && !trip.Learned)
            foreach (var stage in trip.Stages)
                _emptyTrips[(group, stage)] = spent ? LearnErrand.MaxEmpty : (_emptyTrips.TryGetValue((group, stage), out var was) ? was : 0) + 1;
        // Кого нет, ждём в этом городе, и «Ждать вылетевшего» — заново: пока группа училась, его никто не ждал
        if (trip.City is { } city)
            _lastNpc[group] = city.At;
        _lostSince.Remove(group);
        return null;
    }

    // Между шагами: кому-то пора — группа идёт учиться. next — шаг, который начали бы, top — первый в очереди
    private bool StartLearning(string group, IReadOnlyList<QuestFacts> members, DateTime now, params TeamCandidate?[] next)
    {
        if (next.Any(s => s is { Row: TeamRow.Timed } or { Step.Kind: QuestStepKind.TurnIn })
            || _tripEnds.TryGetValue(group, out var end) && now < end.Pause)
            return false;
        var needs = Needs(group, members);
        if (LearnTrip.Cities(needs.Select(n => n.Need).ToList()) is not { Count: > 0 } cities)
            return false;
        _trips[group] = new LearnTrip(group, now)
        {
            Choices = cities, Learners = needs.Select(n => n.Nick).ToList(), Stages = needs.Select(n => n.Need.Stage).Distinct().ToList(),
        };
        _tasks.Remove(group);
        return true;
    }
}
