using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Settings;
using Notes.Core.World;

namespace Notes.Core.Brain.Develop;

/// <summary>Цель «Своей раскачки» в окне: подходит (Doing), уже пройдена или перекрыта вложенным (Waiting), мешает (Problem).</summary>
public sealed record StatGoalLine(StatGoal Goal, string Text, DevelopNoteKind Kind);

/// <summary>Свои характеристики (без вещей) и свободные очки на уровне; в сумме — ровно <see cref="StatBuild.Total"/>.</summary>
public sealed record StatNow(int Level, HostStats Own, int Free);

/// <summary>
/// «Своя раскачка»: к каждому уровню-цели — столько, сколько задал игрок, требования вещей не в счёт. Каждая характеристика идёт по прямой
/// от начала (<see cref="StatStart"/>: уровень и свои характеристики, когда цели задали) к ближайшей цели, от неё — к следующей; вниз
/// округляем, поэтому лишнего не тратим и назад не ходим, а на уровне цели сходится точно. Отстал от прямой (пропустил уровни, бот стоял) —
/// догоняет; вложенное руками сверх прямой ждёт, пока прямая дойдёт. Тем же расчётом окно рисует график и таблицу.
/// </summary>
public sealed class StatPlan
{
    private const int MaxLevel = StatSheet.MaxLevel;
    private static readonly string[] Names = ["сила", "ловкость", "выносливость", "интеллект"];

    private readonly StatNow _now;
    // Начало и цели после него — опоры прямой
    private readonly List<(int Level, int[] Values)> _points;

    /// <summary>Строки целей — в том порядке, как заданы.</summary>
    public IReadOnlyList<StatGoalLine> Goals { get; }

    /// <summary>Почему по такому плану не вкладываем ничего; null — можно.</summary>
    public string? Problem { get; }

    /// <param name="start">Откуда прямая; null — от нынешнего.</param>
    public StatPlan(IReadOnlyList<StatGoal> goals, StatGoal? start, StatNow now)
    {
        _now = now;
        var own = Values(now.Own);
        var from = start?.Level ?? now.Level;
        _points = [(from, start is null ? own : Values(start.Stats))];
        bool Passed(StatGoal g) => g.Level < now.Level || g.Level <= from;

        var lines = goals.ToDictionary(g => g, g => new StatGoalLine(g, "уже пройден", DevelopNoteKind.Waiting));
        // Пройденные — только опоры прямой; невыполнимые и тогда не в счёт
        foreach (var g in goals.Where(g => Passed(g) && g.Level > from).OrderBy(g => g.Level))
        {
            if (Max(Values(g.Stats), _points[0].Values).Sum() <= StatBuild.Total(g.Level))
                _points.Add((g.Level, Values(g.Stats)));
        }
        var reached = own;
        foreach (var g in goals.Where(g => !Passed(g)).OrderBy(g => g.Level))
        {
            var want = Values(g.Stats);
            reached = Max(want, reached);
            var left = StatBuild.Total(g.Level) - reached.Sum();
            var above = Names.Select((n, i) => reached[i] > want[i] ? $"{n} уже {reached[i]}" : null).OfType<string>().ToList();
            lines[g] = g.Level > MaxLevel ? new(g, $"не выше {MaxLevel}-го", DevelopNoteKind.Problem)
                : goals.Count(o => o.Level == g.Level) > 1 ? new(g, "уровень повторяется", DevelopNoteKind.Problem)
                : left < 0 ? new(g, $"не хватает очков: {-left}", DevelopNoteKind.Problem)
                : above.Count > 0 ? new(g, string.Join(", ", above), DevelopNoteKind.Waiting)
                : new(g, left > 0 ? $"хватает, свободными останутся {left}" : "очков ровно хватает", DevelopNoteKind.Doing);
            _points.Add((g.Level, reached));
        }
        Goals = goals.Select(g => lines[g]).ToList();
        Problem = goals.Count == 0 ? "в своей раскачке нет ни одной цели"
            : Goals.Where(l => l.Kind == DevelopNoteKind.Problem).Select(l => $"своя раскачка, цель «к {l.Goal.Level}-му»: {l.Text}").FirstOrDefault();
        // Последняя цель позади: добираем только то, на что хватало бы и на её уровне
        if (_points.Count > 1 && _points[_points.Count - 1] is var last && last.Level < now.Level
            && Max(last.Values, own).Sum() > StatBuild.Total(last.Level))
            _points.RemoveRange(1, _points.Count - 1);
    }

    /// <summary>Впереди целей нет и до последней добрано — вкладывать больше нечего.</summary>
    public bool Done => _points[_points.Count - 1].Level <= _now.Level && Give(_now.Own, int.MaxValue, _now.Level) == Nothing;

    /// <summary>Сколько вложить сейчас.</summary>
    public HostStats Add => Problem is null ? Give(_now.Own, _now.Free, _now.Level) : Nothing;

    /// <summary>«На 21-м вложу: сила +1, интеллект +2» — следующий шаг, когда сейчас вкладывать нечего.</summary>
    public string Next => $"На {_now.Level + 1}-м вложу: "
        + (StatBuild.Text(Give(_now.Own, _now.Free + StatBuild.PerLevel, _now.Level + 1)) is { Length: > 0 } text ? text : "ничего");

    /// <summary>Свои характеристики по уровням, от нынешнего (уже с тем, что вложу сейчас) до последней цели.</summary>
    public IReadOnlyList<(int Level, HostStats Stats)> Steps()
    {
        var steps = new List<(int, HostStats)>();
        if (Problem is not null)
            return steps;
        var (own, free) = (_now.Own, _now.Free);
        for (var level = _now.Level; level <= Math.Max(_now.Level, _points[_points.Count - 1].Level); level++)
        {
            var add = Give(own, free, level);
            own = Stats(Values(own).Zip(Values(add), (a, b) => a + b).ToArray());
            free += StatBuild.PerLevel - Values(add).Sum();
            steps.Add((level, own));
        }
        return steps;
    }

    // До прямой, по очку туда, где отстали сильнее: на всё может не хватить, если вкладывали руками
    private HostStats Give(HostStats own, int free, int level)
    {
        var gap = Line(level).Zip(Values(own), (to, now) => Math.Max(0, to - now)).ToArray();
        var add = new int[gap.Length];
        for (; free > 0 && gap.Max() > 0; free--)
        {
            var most = Array.IndexOf(gap, gap.Max());
            gap[most]--;
            add[most]++;
        }
        return Stats(add);
    }

    private int[] Line(int level)
    {
        var from = _points[0];
        foreach (var to in _points.Skip(1))
        {
            if (level <= to.Level)
            {
                return to.Values.Select((end, i) =>
                {
                    var begin = Math.Min(from.Values[i], end);
                    return begin + (end - begin) * (level - from.Level) / (to.Level - from.Level);
                }).ToArray();
            }
            from = to;
        }
        return _points.Count > 1 ? from.Values : new int[4];
    }

    /// <summary>
    /// Уровень, свои характеристики и свободные очки; null — ещё не прочитаны или не сходятся с уровнем (<see cref="StatBuild.Total"/>).
    /// </summary>
    public static StatNow? Now(WorldState? world, Func<InventoryItem, IEnumerable<string>>? addons)
        => world?.Host is { Stats: { } stats, StatPoints: { } free, Level: > 0 and var level }
            && StatBuild.Own(stats, world.Equipment, addons) is { } own && Values(own).Sum() + free == StatBuild.Total(level)
            ? new StatNow(level, own, free) : null;

    /// <summary>Запомненное начало прямой — для этих целей и этого персонажа; null — цели сменились, начинать заново.</summary>
    public static StatStart? StartOf(DevelopSettings settings, IReadOnlyList<StatGoal> goals, int level)
        => settings.StatStart is { } start && start.Goals == Key(goals) && start.Level <= level ? start : null;

    /// <summary>
    /// Начало прямой в настройках: цели новые — запомнить нынешнее, раскачка не своя — забыть. Живёт в файле персонажа: перезапуск прямую
    /// не меняет.
    /// </summary>
    public static void KeepStart(DevelopSettings settings, StatNow? now)
    {
        if (!settings.OwnPlan)
            settings.StatStart = null;
        else if (now is not null && settings.StatGoals.Count > 0 && StartOf(settings, settings.StatGoals, now.Level) is null)
        {
            settings.StatStart = new StatStart
            {
                Goals = Key(settings.StatGoals), Level = now.Level,
                Strength = now.Own.Strength, Agility = now.Own.Agility, Vitality = now.Own.Vitality, Energy = now.Own.Energy,
            };
        }
    }

    private static string Key(IEnumerable<StatGoal> goals)
        => string.Join("; ", StatGoal.Clean(goals).Select(g => $"{g.Level}: {g.Strength}/{g.Agility}/{g.Vitality}/{g.Energy}"));

    private static readonly HostStats Nothing = new(0, 0, 0, 0);

    // По порядку Names
    private static int[] Values(HostStats s) => [s.Strength, s.Agility, s.Vitality, s.Energy];

    private static HostStats Stats(int[] v) => new(v[2], v[3], v[0], v[1]);

    private static int[] Max(int[] a, int[] b) => a.Zip(b, Math.Max).ToArray();
}
