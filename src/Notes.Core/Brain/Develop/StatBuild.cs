using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.World;

namespace Notes.Core.Brain.Develop;

/// <summary>Характеристика: сила, ловкость, выносливость, интеллект.</summary>
public enum Stat { Strength, Agility, Vitality, Energy }

/// <summary>
/// Распределение очков — одно для всех классов: каждой характеристики столько, сколько требуют вещи класса (<see cref="StatFloor"/>:
/// на уровне L надевается любая вещь класса уровня ≤ L, требование будущей вещи набирается заранее), всё остальное — в выносливость.
/// </summary>
public static class StatBuild
{
    /// <summary>С чего начинает новый перс — по 5 в каждой.</summary>
    public const int Start = 5;

    /// <summary>Очков за уровень.</summary>
    public const int PerLevel = 5;

    /// <summary>Остаток после требований вещей.</summary>
    public const Stat Rest = Stat.Vitality;

    private static readonly Stat[] All = [Stat.Strength, Stat.Agility, Stat.Vitality, Stat.Energy];

    /// <summary>Своих очков (без вещей) вместе со свободными у перса уровня <paramref name="level"/>: 4 × 5 + 5 × (L − 1).</summary>
    public static int Total(int level) => 4 * Start + PerLevel * (level - 1);

    /// <summary>
    /// Свои характеристики: <paramref name="stats"/> (в игре — с вещами) минус свойства надетого «Сила +N»… (сломанное не даёт ничего).
    /// Свойства не прочитать (<paramref name="addons"/> null при свойствах у вещи) — null.
    /// </summary>
    public static HostStats? Own(HostStats stats, IEnumerable<InventoryItem> equipment, Func<InventoryItem, IEnumerable<string>>? addons)
    {
        int vitality = stats.Vitality, energy = stats.Energy, strength = stats.Strength, agility = stats.Agility;
        foreach (var item in equipment.Where(i => i.Addons.Count > 0 && !GearCompare.Broken(i)))
        {
            if (addons is null)
                return null;
            var bonus = GearCompare.Score(NoGear, addons(item));
            (vitality, energy, strength, agility) = (vitality - bonus.Vitality, energy - bonus.Energy, strength - bonus.Strength, agility - bonus.Agility);
        }
        return new HostStats(vitality, energy, strength, agility);
    }

    // Пустая вещь: от GearCompare.Score нужны только свойства
    private static readonly GearInfo NoGear = new(0, null, GearKind.Armor, -1);

    /// <summary>
    /// Сколько вложить из <paramref name="free"/> свободных очков при характеристиках <paramref name="now"/>: сначала до требований вещей
    /// <paramref name="floor"/> (<see cref="StatFloor.Stats"/>; не хватает на все — по порядку сила, ловкость, выносливость, интеллект),
    /// остаток — в выносливость.
    /// </summary>
    public static HostStats Plan(HostStats now, int free, HostStats floor)
    {
        if (free <= 0)
            return new HostStats(0, 0, 0, 0);
        var add = All.ToDictionary(s => s, _ => 0);
        foreach (var stat in All)
        {
            add[stat] = Math.Min(free, Math.Max(0, Of(floor, stat) - Of(now, stat)));
            free -= add[stat];
        }
        add[Rest] += free;
        return new HostStats(add[Stat.Vitality], add[Stat.Energy], add[Stat.Strength], add[Stat.Agility]);
    }

    public static int Of(HostStats stats, Stat stat) => stat switch
    {
        Stat.Strength => stats.Strength,
        Stat.Agility => stats.Agility,
        Stat.Vitality => stats.Vitality,
        _ => stats.Energy,
    };

    /// <summary>«сила +3, ловкость +1» — для лога и строки бота.</summary>
    public static string Text(HostStats add)
        => string.Join(", ", new[] { ("сила", add.Strength), ("ловкость", add.Agility), ("выносливость", add.Vitality), ("интеллект", add.Energy) }
            .Where(p => p.Item2 > 0).Select(p => $"{p.Item1} +{p.Item2}"));
}
