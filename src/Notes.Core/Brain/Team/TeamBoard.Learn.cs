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

    /// <summary>
    /// Кто шёл учиться и пропал с табло, остаётся в походе столько: пока грузится карта, ходов у него нет. Дольше — поход кончается без
    /// него, и пустым ему не считается.
    /// </summary>
    public static readonly TimeSpan LearnKeep = TimeSpan.FromSeconds(60);

    private readonly Dictionary<string, LearnTrip> _trips = [];
    // Чем кончился последний поход: который (Since), почему (null — все доучились), до какого времени новый не начинаем и кому он пустой
    private readonly Dictionary<string, (DateTime Trip, string? Why, DateTime Pause, IReadOnlyCollection<string> Empty)> _tripEnds = [];
    // Пустые походы участника на ступени: пределы у каждого свои
    private readonly Dictionary<(string Group, string Nick, int Stage), int> _emptyTrips = [];

    /// <summary>Учёба, на которую группа идёт сейчас; null — нет (или её давно никто не спрашивал: прошлый запуск).</summary>
    public LearnTrip? Trip(string group, DateTime now) => Trip(group, now, LearnKeep);

    /// <summary>Учёба для показа: группу остановили — её сразу нет, хотя поход ещё помним (<see cref="LearnKeep"/>).</summary>
    public LearnTrip? ShownTrip(string group, DateTime now) => Trip(group, now, Fresh);

    private LearnTrip? Trip(string group, DateTime now, TimeSpan keep)
    {
        lock (_lock)
            return _trips.TryGetValue(group, out var trip) && _runs.TryGetValue(group, out var run) && now - run.Last <= keep ? trip : null;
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

    /// <summary>Участник выучил скилл: ему поход не пустой.</summary>
    public void LearnedSkill(string group, string nick)
    {
        lock (_lock)
            if (_trips.TryGetValue(group, out var trip) && trip.Went.TryGetValue(nick, out var went) && !went.Learned)
                _trips[group] = trip with { Went = Set(trip.Went, nick, (went.Stage, true)) };
    }

    /// <summary>
    /// Поход, начатый в <paramref name="since"/>, группа закончила; <c>Why</c> — что сорвалось, null — ничего; <c>Empty</c> — участнику
    /// он в счёт пустых (пропадал со связи — нет).
    /// </summary>
    public (bool Ended, string? Why, bool Empty) TripEnded(string group, DateTime since, string nick)
    {
        lock (_lock)
            return _tripEnds.TryGetValue(group, out var end) && end.Trip == since
                ? (true, end.Why, end.Empty.Contains(nick, StringComparer.OrdinalIgnoreCase)) : (false, null, false);
    }

    /// <summary>Последняя учёба сорвалась и до какого времени новой нет; null — нет такого.</summary>
    public (string Why, DateTime Until)? LearnFailed(string group, DateTime now)
    {
        lock (_lock)
            return _tripEnds.TryGetValue(group, out var end) && end.Why is { } why && now < end.Pause ? (why, end.Pause) : null;
    }

    /// <summary>На этой ступени участник уже сходил с группой впустую столько раз, сколько можно (<see cref="LearnErrand.MaxEmpty"/>).</summary>
    public bool LearnSpent(string group, string nick, int stage)
    {
        lock (_lock)
            return Spent(group, nick, stage);
    }

    /// <summary>«Стоп» у участника: после «Старт» его пустые походы — с нуля, как у одиночки.</summary>
    public void ForgetLearner(string nick)
    {
        lock (_lock)
            foreach (var key in _emptyTrips.Keys.Where(k => k.Nick == nick.ToLowerInvariant()).ToList())
                _emptyTrips.Remove(key);
    }

    private bool Spent(string group, string nick, int stage) => Empty(group, nick, stage) >= LearnErrand.MaxEmpty;

    private int Empty(string group, string nick, int stage) => _emptyTrips.TryGetValue((group, nick.ToLowerInvariant(), stage), out var empty) ? empty : 0;

    private static Dictionary<string, (int Stage, bool Learned)> Set(IReadOnlyDictionary<string, (int Stage, bool Learned)> went, string nick, (int, bool) value)
        => new(went.ToDictionary(w => w.Key, w => w.Value), StringComparer.OrdinalIgnoreCase) { [nick] = value };

    private void ForgetLearning(string group)
    {
        _trips.Remove(group);
        _tripEnds.Remove(group);
        foreach (var key in _emptyTrips.Keys.Where(k => k.Group == group).ToList())
            _emptyTrips.Remove(key);
    }

    private List<(string Nick, LearnNeed Need)> Needs(string group, IEnumerable<QuestFacts> members)
        => members.Where(m => m.Learn is { Places.Count: > 0 } need && !Spent(group, m.Nick, need.Stage)).Select(m => (m.Nick, m.Learn!)).ToList();

    // Идущий поход: дальше, следующий город или конец (null). members — все, кто был на табло не дольше LearnKeep назад: и погибшие, и
    // отошедшие за банками, и грузящие карту — их ждём. killed — участника убивают раз за разом: поход кончен, а не группа
    private LearnTrip? Learning(string group, IReadOnlyList<QuestFacts> members, (string Nick, string Why)? killed, DateTime now)
    {
        if (!_trips.TryGetValue(group, out var trip))
            return null;
        if (killed is { } dead)
        {
            // Шёл учиться — на этой ступени ему хватит, остальным поход не в счёт; провожал — в счёт тем, кто шёл: иначе водили бы его без конца
            var learner = trip.Went.TryGetValue(dead.Nick, out var his);
            if (learner)
                _emptyTrips[(group, dead.Nick.ToLowerInvariant(), his.Stage)] = LearnErrand.MaxEmpty;
            return EndLearning(trip, learner ? [] : members, now, $"{dead.Why} — дальше не идём");
        }
        if (now - trip.Since >= LearnLimit)
            return EndLearning(trip, members, now, $"не уложились в {LearnLimit.TotalMinutes:0} мин, не закончили: {string.Join(", ", trip.Learners)}");
        var needs = Needs(group, members);
        if (trip.City is not { } city || !needs.Any(n => n.Need.Places.Any(p => city.Near(p.Map, p.At))))
        {
            var cities = LearnTrip.Cities(needs.Select(n => n.Need).ToList());
            if (cities.Count == 0)
                return EndLearning(trip, members, now, null);
            trip = trip with { City = null, Choices = cities };
        }
        return _trips[group] = Going(trip, needs);
    }

    private static LearnTrip Going(LearnTrip trip, List<(string Nick, LearnNeed Need)> needs)
        => trip with
        {
            Learners = needs.Select(n => n.Nick).ToList(),
            Went = needs.Aggregate(trip.Went, (went, n) => went.TryGetValue(n.Nick, out var was) && was.Stage == n.Need.Stage ? went
                : Set(went, n.Nick, (n.Need.Stage, was.Learned))),
        };

    // Пустой поход — тем, кто шёл, ничего не выучил и сейчас на табло: кто пропал со связи, пойдёт снова
    private LearnTrip? EndLearning(LearnTrip trip, IReadOnlyList<QuestFacts> members, DateTime now, string? why)
    {
        var group = trip.Group;
        var empty = trip.Went.Where(w => !w.Value.Learned
            && members.Any(m => now - m.Time <= Fresh && string.Equals(m.Nick, w.Key, StringComparison.OrdinalIgnoreCase))).ToList();
        foreach (var e in empty)
            _emptyTrips[(group, e.Key.ToLowerInvariant(), e.Value.Stage)] = Empty(group, e.Key, e.Value.Stage) + 1;
        _trips.Remove(group);
        _tripEnds[group] = (trip.Since, why, why is null ? now : now + LearnPause, empty.Select(e => e.Key).ToList());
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
            || _tripEnds.TryGetValue(group, out var end) && now < end.Pause
            // Один в заданиях — общего шага нет, а время задания идёт
            || members.Count < 2 && members.Any(m => m.Steps.Any(s => s.Timed)))
            return false;
        var needs = Needs(group, members);
        if (LearnTrip.Cities(needs.Select(n => n.Need).ToList()) is not { Count: > 0 } cities)
            return false;
        _trips[group] = Going(new LearnTrip(group, now) { Choices = cities }, needs);
        _tasks.Remove(group);
        return true;
    }
}
