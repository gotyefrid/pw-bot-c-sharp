using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Settings;
using Notes.Core.World;

namespace Notes.Core.Brain.Develop;

/// <summary>Что сейчас с очками: вкладываю, жду, мешает, не трогаю.</summary>
public enum DevelopNoteKind { Doing, Waiting, Problem, Idle }

/// <summary>Строка «почему не вкладываю» для окна (<see cref="DevelopBehavior.Note"/>).</summary>
public sealed record DevelopNote(string Text, DevelopNoteKind Kind);

/// <summary>
/// Характеристика в окне: <see cref="Game"/> — как в игре (с вещами), <see cref="Own"/> — свои, <see cref="Target"/> — по сценарию
/// (не ниже требований вещей, <see cref="StatFloor"/>) на уровне персонажа, <see cref="Add"/> — сколько бот вложит сейчас, <see cref="Final"/> — на <see cref="StatSheet.MaxLevel"/>-м.
/// Персонажа нет — Game, Own, Target, Add null.
/// </summary>
public sealed record StatLine(Stat Stat, string Name, int? Game, int? Own, int? Target, int? Add, int Final);

/// <summary>Строка таблицы «по уровням»: характеристики по сценарию на уровне <see cref="Level"/>.</summary>
public sealed record StatLevel(int Level, int Strength, int Agility, int Vitality, int Energy, bool Current)
{
    public int Total => Strength + Agility + Vitality + Energy;
}

/// <summary>
/// «Общее → Развитие» и окно «Подробнее»: как бот распределит очки — тем же расчётом, что и вкладывает
/// (<see cref="StatBuild.Plan"/>, <see cref="StatBuild.Own"/>). Только для показа: ничего не меняет.
/// </summary>
public sealed class StatSheet
{
    public const int MaxLevel = 105;
    private static readonly int[] TableLevels = [1, 10, 20, 30, 40, 50, 60, 70, 80, 90, 100, MaxLevel];
    private static readonly (Stat Stat, string Name)[] Names =
        [(Stat.Strength, "Сила"), (Stat.Agility, "Ловкость"), (Stat.Vitality, "Выносливость"), (Stat.Energy, "Интеллект")];

    /// <summary>Сценарий, по которому бот вкладывает; null — не знаем какой (<see cref="Problem"/>).</summary>
    public StatBuild? Build { get; private init; }
    /// <summary>«Вар стандарт» и откуда он: выбран или стандарт класса.</summary>
    public string Title { get; private init; } = "";
    /// <summary>Почему сценария нет; null — есть.</summary>
    public string? Problem { get; private init; }
    public IReadOnlyList<StatLine> Lines { get; private init; } = [];
    /// <summary>Уровень и свободные очки; null — персонаж не подключён.</summary>
    public int? Level { get; private init; }
    public int? Free { get; private init; }
    /// <summary>Свои не посчитать: свойства вещей не прочитать (каталог ещё не загружен).</summary>
    public bool OwnUnknown { get; private init; }
    /// <summary>«сила +3, ловкость +2» — сколько бот вложит из свободных сейчас; null — нечего или не знаем.</summary>
    public string? Next { get; private init; }
    /// <summary>Что даст следующий уровень по сценарию: «сила +3, ловкость +1, выносливость +1».</summary>
    public string? PerLevel { get; private init; }
    public IReadOnlyList<StatLevel> Levels { get; private init; } = [];
    public DevelopNote Note { get; private init; } = new("", DevelopNoteKind.Idle);

    /// <summary>Пол «под вещи», с которым считались цели (<see cref="StatFloor.None"/> — справочник вещей не прочитан).</summary>
    public StatFloor Floor { get; private init; } = StatFloor.None;

    /// <summary>
    /// Характеристики по сценарию на уровне <paramref name="level"/>: с нуля по <see cref="StatBuild.Plan"/>, как вкладывал бы бот (с полом
    /// <paramref name="floor"/> «под вещи»; null — только сценарий).
    /// </summary>
    public static HostStats Expected(StatBuild build, int level, StatFloor? floor = null)
    {
        var start = new HostStats(StatBuild.Start, StatBuild.Start, StatBuild.Start, StatBuild.Start);
        var add = build.Plan(level, start, StatBuild.Total(level) - 4 * StatBuild.Start, floor?.Stats(level));
        return new HostStats(start.Vitality + add.Vitality, start.Energy + add.Energy, start.Strength + add.Strength, start.Agility + add.Agility);
    }

    /// <param name="world">Снимок персонажа; null — не подключён (только сценарий и таблица).</param>
    /// <param name="addons">Свойства вещи текстом (каталог игры); null — ещё не загружен.</param>
    /// <param name="running">Бот запущен.</param>
    /// <param name="behaviorNote">Строка от <see cref="DevelopBehavior"/>; null — в этом режиме развития нет.</param>
    /// <param name="gear">Всё оружие, броня и украшения справочника (<see cref="GearCatalog.All"/>); null — пол «под вещи» не считаем.</param>
    /// <param name="classGear">Что носит класс (профиль сервера).</param>
    public static StatSheet Make(StatBuilds builds, DevelopSettings settings, WorldState? world, Func<InventoryItem, IEnumerable<string>>? addons,
        bool running, DevelopNote? behaviorNote, IReadOnlyList<GearInfo>? gear = null, Profiles.RewardGearData? classGear = null)
    {
        var host = world?.Host;
        var id = settings.StatBuild;
        StatBuild? build;
        string? problem = null;
        if (id.Length > 0)
        {
            build = builds.Find(id);
            if (build is null)
                problem = builds.Problem ?? $"сценария «{id}» нет в файле";
            else if (host?.Class is { } cls && cls != build.Class)
                problem = $"сценарий «{build.Name}» для другого класса — не вкладываю";
        }
        else if (host?.Class is { } cls)
        {
            build = builds.Standard(cls);
            if (build is null)
                problem = builds.Problem ?? "стандартного сценария класса нет";
        }
        else
        {
            build = null;
            problem = "сценарий не выбран — стандарт класса покажу, когда подключится персонаж";
        }

        var note = !settings.AutoStats ? new DevelopNote("Очки не трогаю — распределяете сами", DevelopNoteKind.Idle)
            : !running ? new DevelopNote("Бот стоит — очки вкладываю только в работе («Выполнение квестов», «Бить мобов»)", DevelopNoteKind.Idle)
            : behaviorNote ?? new DevelopNote("В этом режиме очки не вкладываю — только в «Выполнении квестов» и «Бить мобов»", DevelopNoteKind.Idle);
        if (build is null)
            return new StatSheet { Problem = problem, Note = note };

        var level = host is { Level: > 0 } ? host.Level : (int?)null;
        var floor = StatFloor.For(gear, host?.Class == build.Class ? build.Class : null, classGear);
        if (problem is null && build.GearOnly && !floor.Known)
            problem = GearUnknown;
        var final = Expected(build, MaxLevel, floor);
        var target = level is { } l ? Expected(build, l, floor) : null;
        var game = level is not null ? host!.Stats : null;
        var own = game is null ? null : StatBuild.Own(game, world!.Equipment, addons);
        var free = level is not null ? host!.StatPoints : null;
        // Сценарий другого класса бот не вкладывает — и «вложу» не показываем
        var invests = problem is null && own is not null && free is not null;
        var add = invests && free > 0 && level is { } at ? build.Plan(at, own!, free!.Value, floor.Stats(at)) : null;

        var levels = TableLevels.Concat(level is { } me && !TableLevels.Contains(me) ? [me] : []).OrderBy(n => n)
            .Select(n =>
            {
                var s = Expected(build, n, floor);
                return new StatLevel(n, s.Strength, s.Agility, s.Vitality, s.Energy, n == level);
            })
            .ToList();
        var nextLevel = Math.Min(level ?? 1, MaxLevel - 1);
        return new StatSheet
        {
            Build = build,
            Floor = floor,
            Title = id.Length > 0 ? $"«{build.Name}»" : $"«{build.Name}» — стандарт класса",
            Problem = problem,
            Level = level,
            Free = free,
            OwnUnknown = game is not null && own is null,
            Lines = Names.Select(n => new StatLine(n.Stat, n.Name, Of(game, n.Stat), Of(own, n.Stat), Of(target, n.Stat),
                invests ? Of(add, n.Stat) ?? 0 : null, StatBuild.Of(final, n.Stat))).ToList(),
            Next = add is null ? null : StatBuild.Text(add) is { Length: > 0 } text ? text + DevelopBehavior.GearNote(floor, build, level!.Value, add) : null,
            PerLevel = StatBuild.Text(Minus(Expected(build, nextLevel + 1, floor), Expected(build, nextLevel, floor))) is { Length: > 0 } step ? step : null,
            Levels = levels,
            Note = note,
        };
    }

    /// <summary>Стандарт «под вещи» без требований вещей класса — вкладывать не по чему.</summary>
    public const string GearUnknown = "требования вещей класса ещё не прочитаны (или на этом сервере бот не знает, какие вещи носит класс)"
        + " — по стандарту «под вещи» не вкладываю; выберите другой сценарий или вкладывайте сами";

    private static int? Of(HostStats? stats, Stat stat) => stats is null ? null : StatBuild.Of(stats, stat);

    private static HostStats Minus(HostStats a, HostStats b)
        => new(a.Vitality - b.Vitality, a.Energy - b.Energy, a.Strength - b.Strength, a.Agility - b.Agility);
}
