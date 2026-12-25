using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.World;

namespace Notes.Core.Brain.Team;

/// <summary>Место учителя скиллов; <paramref name="Count"/> — скольким готовым скиллам персонажа он учит.</summary>
public sealed record LearnPlace(string Name, int Map, Position At, int Count)
{
    /// <summary>Город — всё в стольких метрах: учителя всех классов стоят в городе рядом.</summary>
    public const float CityRadius = 250f;

    /// <summary>В том же городе.</summary>
    public bool Near(int map, Position at) => map == Map && at.HorizontalDistanceTo(At) <= CityRadius;
}

/// <summary>
/// Участнику пора учиться, и есть на что: ступень (<paramref name="Stage"/> — уровень, на котором учёба наступила) и у каких учителей
/// (<paramref name="Places"/>: до кого не дошёл — уже без них). null в фактах — не пора, копит или занят.
/// </summary>
public sealed record LearnNeed(int Stage, IReadOnlyList<LearnPlace> Places);

/// <summary>
/// Учёба группы (<see cref="TeamBoard.Trip"/>): все идут в один город (<see cref="City"/>; null — первый спросивший ещё выбирает из
/// <see cref="Choices"/>), кому пора — учатся у своих учителей, остальные ждут там же. Больше здесь учить некого — следующий город.
/// </summary>
public sealed record LearnTrip(string Group, DateTime Since)
{
    public LearnPlace? City { get; init; }
    /// <summary>Лучшие города: где есть учителя для наибольшего числа участников.</summary>
    public IReadOnlyList<LearnPlace> Choices { get; init; } = [];
    /// <summary>Кто ещё не доучился.</summary>
    public IReadOnlyList<string> Learners { get; init; } = [];
    /// <summary>Кто шёл учиться (и уже доучился), на какой ступени и выучил ли что-то в этом походе.</summary>
    public IReadOnlyDictionary<string, (int Stage, bool Learned)> Went { get; init; } = new Dictionary<string, (int, bool)>(StringComparer.OrdinalIgnoreCase);

    public string Text => $"учёба — {(City is null ? "выбираю город" : $"город, где {City.Name}")}; учатся: {string.Join(", ", Learners)}";

    /// <summary>
    /// Города, где научат наибольшему числу участников; из равных — где у них больше готовых скиллов. Равных несколько — выбирает время
    /// пути (<see cref="LearnErrand.Quickest"/>).
    /// </summary>
    public static IReadOnlyList<LearnPlace> Cities(IReadOnlyList<LearnNeed> needs)
    {
        var all = needs.SelectMany(n => n.Places).GroupBy(p => (p.Map, p.At)).Select(g => g.First()).Select(p =>
        {
            var best = needs.Select(n => n.Places.Where(x => p.Near(x.Map, x.At)).Select(x => x.Count).DefaultIfEmpty().Max()).ToList();
            return (Place: p, Members: best.Count(b => b > 0), Skills: best.Sum());
        }).ToList();
        if (all.Count == 0)
            return [];
        var top = all.Max(x => (x.Members, x.Skills));
        return all.Where(x => (x.Members, x.Skills) == top).Select(x => x.Place).ToList();
    }
}
