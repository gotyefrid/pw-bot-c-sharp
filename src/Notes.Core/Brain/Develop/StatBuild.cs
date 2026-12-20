using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using Notes.Core.World;

namespace Notes.Core.Brain.Develop;

/// <summary>Характеристика: сила, ловкость, выносливость, интеллект (как в файле сценария).</summary>
public enum Stat { Strength, Agility, Vitality, Energy }

/// <summary>
/// Отрезок сценария с уровня <see cref="FromLevel"/>: за каждые <see cref="EveryLevels"/> уровней — <see cref="Points"/> очков в
/// характеристики (в порядке записи: этим порядком и догоняем), всё остальное — в <see cref="Rest"/> (null — остаток не тратим).
/// </summary>
public sealed record StatStep(int FromLevel, int EveryLevels, IReadOnlyList<(Stat Stat, int Points)> Points, Stat? Rest);

/// <summary>
/// Сценарий очков характеристик (stat-builds.jsonc): для класса <see cref="Class"/> (номер как в игре). Цель на уровне L по каждой
/// характеристике = база отрезка + ⌊очки × (L − fromLevel) / everyLevels⌋; база первого — 5 (как у нового перса), следующего — цели
/// прошлого на его fromLevel. Свободные очки — туда, где до цели не хватает, по порядку записи, цели набраны — в rest.
/// </summary>
public sealed record StatBuild(string Id, string Name, int Class, IReadOnlyList<StatStep> Steps)
{
    /// <summary>С чего начинает новый перс — по 5 в каждой.</summary>
    public const int Start = 5;

    /// <summary>Сценарий только «под вещи»: в steps ни одной характеристики с очками — цель только пол (<see cref="StatFloor"/>), остальное — в rest.</summary>
    public bool GearOnly => Steps.All(s => s.Points.All(p => p.Points == 0));

    /// <summary>Очков за уровень.</summary>
    public const int PerLevel = 5;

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

    /// <summary>Цели на уровне <paramref name="level"/> по характеристикам, у которых они есть (остальные — 5).</summary>
    public Dictionary<Stat, int> Targets(int level)
    {
        var targets = Enum.GetValues(typeof(Stat)).Cast<Stat>().ToDictionary(s => s, _ => Start);
        foreach (var (step, i) in Steps.Select((s, i) => (s, i)))
        {
            if (level < step.FromLevel)
                break;
            var upTo = i + 1 < Steps.Count ? Math.Min(level, Steps[i + 1].FromLevel) : level;
            foreach (var (stat, points) in step.Points)
                targets[stat] += points * (upTo - step.FromLevel) / step.EveryLevels;
        }
        return targets;
    }

    /// <summary>
    /// Сколько вложить из <paramref name="free"/> свободных очков при характеристиках <paramref name="now"/> на уровне
    /// <paramref name="level"/>: сначала до пола «под вещи» <paramref name="floor"/> (<see cref="StatFloor"/>: вещь своего уровня
    /// должна надеваться, даже если на сценарий не хватит), потом до целей текущего отрезка по порядку записи (потом прошлых; цель —
    /// не ниже пола), остаток — в rest.
    /// </summary>
    public HostStats Plan(int level, HostStats now, int free, HostStats? floor = null)
    {
        var step = Steps.LastOrDefault(s => s.FromLevel <= level);
        if (step is null || free <= 0)
            return new HostStats(0, 0, 0, 0);
        var targets = Targets(level);
        var add = new Dictionary<Stat, int>();
        int Get(Stat s) => add.TryGetValue(s, out var n) ? n : 0;
        void Give(Stat stat, int target)
        {
            var give = Math.Min(free, Math.Max(0, target - Of(now, stat) - Get(stat)));
            add[stat] = Get(stat) + give;
            free -= give;
        }
        var order = step.Points.Select(p => p.Stat).Concat(Steps.SelectMany(s => s.Points).Select(p => p.Stat)).Distinct().ToList();
        if (floor is not null)
        {
            foreach (var stat in order.Concat(Enum.GetValues(typeof(Stat)).Cast<Stat>()).Distinct())
                Give(stat, Of(floor, stat));
        }
        foreach (var stat in order)
            Give(stat, Math.Max(targets[stat], floor is null ? 0 : Of(floor, stat)));
        if (step.Rest is { } rest)
            add[rest] = Get(rest) + free;
        return new HostStats(Get(Stat.Vitality), Get(Stat.Energy), Get(Stat.Strength), Get(Stat.Agility));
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

/// <summary>
/// Сценарии очков: вшитый stat-builds.jsonc, а файл с тем же именем в папке builds рядом с ботом важнее (как профили). Испорченный
/// файл — сценариев нет, причина — в <see cref="Problem"/>.
/// </summary>
public sealed class StatBuilds
{
    public const string FileName = "stat-builds.jsonc";

    private static readonly Lazy<StatBuilds> Shared = new(() => Load(BuildFile.Folder));

    /// <summary>Сценарии бота (вшитые или из папки builds), читаются раз.</summary>
    public static StatBuilds Default => Shared.Value;

    public IReadOnlyList<StatBuild> All { get; }

    /// <summary>Почему сценариев нет (файл испорчен); null — прочитаны.</summary>
    public string? Problem { get; }

    private StatBuilds(IReadOnlyList<StatBuild> all, string? problem) => (All, Problem) = (all, problem);

    public StatBuild? Find(string id) => All.FirstOrDefault(b => b.Id == id);

    /// <summary>Стандартный сценарий класса — id «…-standard»; им бот вкладывает, когда сценарий не выбран.</summary>
    public StatBuild? Standard(int cls) => All.FirstOrDefault(b => b.Class == cls && b.Id.EndsWith("-standard", StringComparison.Ordinal));

    /// <summary>Из папки <paramref name="directory"/> (если там есть файл), иначе вшитые.</summary>
    public static StatBuilds Load(string? directory)
    {
        try
        {
            return Parse(BuildFile.Read(directory, FileName));
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            return new StatBuilds([], $"{FileName}: {e.Message}");
        }
    }

    public static StatBuilds Parse(string json)
    {
        try
        {
            var builds = new List<StatBuild>();
            foreach (var item in JArray.Parse(json).Children<JObject>())
                builds.Add(ParseBuild(item));
            if (builds.GroupBy(b => b.Id).FirstOrDefault(g => g.Count() > 1) is { } twice)
                throw new FormatException($"сценарий «{twice.Key}» дважды");
            return new StatBuilds(builds, null);
        }
        // Любое: поле не того типа — ArgumentException, слишком большое число — OverflowException; падать нельзя (Lazy запомнит)
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            return new StatBuilds([], $"{FileName}: {e.Message}");
        }
    }

    private static StatBuild ParseBuild(JObject o)
    {
        var id = (string?)o["id"] is { Length: > 0 } s ? s : throw new FormatException("у сценария нет id");
        var cls = (int?)o["class"] is >= 0 and <= 9 and var c ? c : throw new FormatException($"«{id}»: class — номер класса 0…9");
        var steps = new List<StatStep>();
        foreach (var step in (o["steps"] as JArray ?? throw new FormatException($"«{id}»: нет steps")).Children<JObject>())
        {
            var from = (int?)step["fromLevel"] ?? 1;
            var every = (int?)step["everyLevels"] ?? 1;
            if (from < 1 || every < 1 || steps.Count > 0 && from <= steps[steps.Count - 1].FromLevel)
                throw new FormatException($"«{id}»: fromLevel — по возрастанию с 1, everyLevels — с 1");
            var points = new List<(Stat, int)>();
            Stat? rest = null;
            foreach (var p in step.Properties())
            {
                if (p.Name is "fromLevel" or "everyLevels")
                    continue;
                if (p.Name == "rest")
                    rest = StatOf((string?)p.Value, id);
                else if ((int?)p.Value is >= 0 and var n)
                    points.Add((StatOf(p.Name, id), n));
                else
                    throw new FormatException($"«{id}»: {p.Name} — число очков");
            }
            steps.Add(new StatStep(from, every, points, rest));
        }
        if (steps.Count == 0)
            throw new FormatException($"«{id}»: steps пустой");
        return new StatBuild(id, (string?)o["name"] ?? id, cls, steps);
    }

    private static Stat StatOf(string? name, string id) => name switch
    {
        "strength" => Stat.Strength,
        "agility" => Stat.Agility,
        "vitality" => Stat.Vitality,
        "energy" => Stat.Energy,
        _ => throw new FormatException($"«{id}»: неизвестная характеристика «{name}» (strength, agility, vitality, energy)"),
    };
}

/// <summary>Файл сценариев: из папки builds рядом с ботом, если он там есть (важнее, как профили), иначе вшитый.</summary>
internal static class BuildFile
{
    public static string Folder => Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "builds");

    public static string Read(string? directory, string fileName)
    {
        var path = directory is null ? null : Path.Combine(directory, fileName);
        if (path is not null && File.Exists(path))
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            return new StreamReader(file).ReadToEnd();
        }
        using var stream = typeof(BuildFile).Assembly.GetManifestResourceStream("Notes.Core.Builds." + fileName)!;
        return new StreamReader(stream).ReadToEnd();
    }
}
