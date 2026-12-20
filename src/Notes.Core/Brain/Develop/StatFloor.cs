using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Profiles;
using Notes.Core.World;

namespace Notes.Core.Brain.Develop;

/// <summary>
/// Требование «под вещи»: характеристика <see cref="Stat"/> не меньше <see cref="Value"/> — из-за вещи <see cref="Gear"/>. Уровень
/// вещи выше уровня перса — набираем заранее: на её уровне очков на прыжок требования не хватит (вложенное не вынуть).
/// </summary>
public sealed record StatNeed(Stat Stat, int Value, GearInfo Gear)
{
    /// <summary>Сколько вещь требует сама (у набора заранее <see cref="Value"/> меньше).</summary>
    public int Required => StatFloor.Required(Gear, Stat);
}

/// <summary>
/// Пол очков «под вещи»: на уровне L по каждой характеристике — наибольшее требование среди вещей справочника, которые класс носит
/// (<see cref="QuestRewards.Suits"/>: оружие своей группы, броня своего вида или для всех, украшения) и которые можно надеть на L
/// (уровень вещи не выше L). Требование, которое прыгает быстрее 5 очков за уровень, набирается заранее (<see cref="StatNeed"/>).
/// Цель бота — наибольшее из сценария и пола; очков на всё не хватает — сначала пол (<see cref="StatBuild.Plan"/>). Стандарт класса без
/// очков в steps (<see cref="StatBuild.GearOnly"/>) — только пол, остальное — в rest.
/// <para>
/// Вещь «под другую раскачку» не в счёт: ей нужна характеристика, которой не требует почти ни одна вещь класса (меньше
/// <see cref="MainShare"/> вещей с требованиями) — у лучника лук с выносливостью 92 на 30-м, броня с интеллектом 89 на 70-м: ради
/// неё пришлось бы забрать очки у главных характеристик. И редкая вещь с завышенными требованиями: требует больше, чем
/// (1 + <see cref="Above"/>) × обычное для вещей того же вида (оружие той же группы, броня того же подтипа) ±<see cref="PeerLevels"/>
/// уровня, + <see cref="AboveExtra"/> (на малых числах не резать по 1–2 очкам); обычное — медиана «требование / уровень» по разным
/// требованиям вида (одинаковые требования — одна вещь в разных заточках, «★», «★★», «★★★»), у которых эта характеристика есть.
/// Так на 1.4.6 у лучника отсеяны лук 25-го с ловкостью 89 (обычно около 75), луки 80-го и 90-го с 287 и 297 (обычно 242 и 270),
/// шлемы с силой 84 на 70-м и 105–115 на 85–95-м: ради одной такой вещи пришлось бы десятки уровней набирать заранее в ущерб
/// выносливости. Что носит класс, не знаем (сервер без списков) — пола нет.
/// </para>
/// </summary>
public sealed class StatFloor
{
    /// <summary>Выше уровня пол не считаем.</summary>
    public const int MaxLevel = StatSheet.MaxLevel;

    /// <summary>Вещи того же вида не дальше стольких уровней — для «обычного» требования.</summary>
    public const int PeerLevels = 3;

    /// <summary>Завышено: требование больше обычного в 1 + Above раз и ещё на <see cref="AboveExtra"/>.</summary>
    public const double Above = 0.1;

    public const int AboveExtra = 2;

    /// <summary>Характеристика своя классу, если её требует хотя бы такая доля вещей класса с требованиями.</summary>
    public const double MainShare = 0.1;

    private static readonly Stat[] All = [Stat.Strength, Stat.Agility, Stat.Vitality, Stat.Energy];

    /// <summary>Пола нет: цель — только сценарий.</summary>
    public static readonly StatFloor None = new(null, []);

    // [уровень][характеристика] — требование на этом уровне (с набором заранее); null у всего массива — пола нет
    private readonly StatNeed?[][]? _needs;

    private StatFloor(StatNeed?[][]? needs, IReadOnlyList<GearInfo> skipped) => (_needs, Skipped) = (needs, skipped);

    /// <summary>Есть ли пол (справочник прочитан и известно, что носит класс).</summary>
    public bool Known => _needs is not null;

    /// <summary>Вещи класса «под другую раскачку» — не в счёт (для Probe).</summary>
    public IReadOnlyList<GearInfo> Skipped { get; }

    /// <param name="gear">Всё оружие, броня и украшения справочника (<see cref="ShopReader.AllGear"/>).</param>
    /// <param name="cls">Класс персонажа (номер как в игре).</param>
    /// <param name="data">Что носит класс (<see cref="ProfileData.RewardGear"/>).</param>
    public static StatFloor Make(IEnumerable<GearInfo> gear, int cls, RewardGearData data)
    {
        var suits = gear.Where(g => g.Level <= MaxLevel && QuestRewards.Suits(g, cls, data) == true).ToList();
        if (suits.Count == 0)
            return None;
        var needing = suits.Where(g => All.Any(s => Required(g, s) > StatBuild.Start)).ToList();
        var main = All.Where(s => needing.Count(g => Required(g, s) > StatBuild.Start) >= MainShare * needing.Count).ToHashSet();
        var kinds = suits.Where(g => g.Level > 0).ToLookup(g => (g.Kind, g.Group));
        // Обычное требование на уровне вещи: медиана «требование / уровень» разных требований вида рядом по уровню
        double Usual(GearInfo g, Stat s) => g.Level * Median(kinds[(g.Kind, g.Group)]
            .Where(p => Math.Abs(p.Level - g.Level) <= PeerLevels && Required(p, s) > StatBuild.Start)
            .Select(p => (p.Level, p.SubType, Required(p, s))).Distinct().Select(p => (double)p.Item3 / p.Level));
        bool Ordinary(GearInfo g) => g.Level == 0 || All.All(s => Required(g, s) <= StatBuild.Start || Required(g, s) <= (1 + Above) * Usual(g, s) + AboveExtra);
        bool Fits(GearInfo g) => All.All(s => main.Contains(s) || Required(g, s) <= StatBuild.Start) && Ordinary(g);

        // Наибольшее требование среди вещей не выше уровня; равные — вещь с названием (у части записей названия нет или мусор)
        var byLevel = suits.Where(Fits).ToLookup(g => g.Level);
        var floor = new StatNeed?[MaxLevel + 1][];
        var best = new StatNeed?[All.Length];
        for (var level = 0; level <= MaxLevel; level++)
        {
            foreach (var g in byLevel[level].OrderBy(g => g.Tid))
            {
                for (var i = 0; i < All.Length; i++)
                {
                    var value = Required(g, All[i]);
                    if (value > StatBuild.Start && (best[i] is not { } b || value > b.Value || value == b.Value && Unnamed(b.Gear) && !Unnamed(g)))
                        best[i] = new StatNeed(All[i], value, g);
                }
            }
            floor[level] = (StatNeed?[])best.Clone();
        }

        // С конца: требование следующего уровня, до которого не дотянуться 5 очками, — набирать уже на этом (больший разрыв — первым)
        var needs = new StatNeed?[MaxLevel + 1][];
        needs[MaxLevel] = floor[MaxLevel];
        for (var level = MaxLevel - 1; level >= 0; level--)
        {
            var next = needs[level + 1];
            var now = (StatNeed?[])floor[level].Clone();
            // gap — сколько не добрать 5 очками следующего уровня: столько набрать уже сейчас
            var gap = All.Select((_, i) => Math.Max(0, Value(next[i]) - Value(now[i]))).ToArray();
            for (var left = StatBuild.PerLevel; left > 0 && gap.Any(d => d > 0); left--)
                gap[Array.IndexOf(gap, gap.Max())]--;
            for (var i = 0; i < All.Length; i++)
            {
                if (gap[i] > 0)
                    now[i] = next[i]! with { Value = Value(now[i]) + gap[i] };
            }
            needs[level] = now;
        }
        return new StatFloor(needs, suits.Where(g => !Fits(g)).ToList());
    }

    private static double Median(IEnumerable<double> values)
    {
        var sorted = values.OrderBy(v => v).ToList();
        return sorted.Count == 0 ? 0 : sorted.Count % 2 == 1 ? sorted[sorted.Count / 2] : (sorted[sorted.Count / 2 - 1] + sorted[sorted.Count / 2]) / 2.0;
    }

    private static int Value(StatNeed? need) => need?.Value ?? StatBuild.Start;

    // Последний пол: окно и мозг спрашивают с одними и теми же справочником и классом — считать раз
    private static (IReadOnlyList<GearInfo> Gear, int Class, RewardGearData Data, StatFloor Floor)? _last;

    /// <summary>
    /// Пол для класса (<see cref="Make"/>), посчитанный раз на тот же справочник; справочник не прочитан или класса нет — <see cref="None"/>.
    /// </summary>
    public static StatFloor For(IReadOnlyList<GearInfo>? gear, int? cls, RewardGearData? data)
    {
        if (gear is not { Count: > 0 } || cls is not { } c || data is null)
            return None;
        if (_last is { } last && ReferenceEquals(last.Gear, gear) && last.Class == c && ReferenceEquals(last.Data, data))
            return last.Floor;
        var floor = Make(gear, c, data);
        _last = (gear, c, data, floor);
        return floor;
    }

    /// <summary>Требования на уровне <paramref name="level"/> — только те, что выше начальных 5.</summary>
    public IReadOnlyList<StatNeed> At(int level)
        => _needs is null ? [] : _needs[Math.Max(0, Math.Min(level, MaxLevel))].OfType<StatNeed>().Where(n => n.Value > StatBuild.Start).ToList();

    /// <summary>Пол на уровне <paramref name="level"/> характеристиками (без требований — 5); null — пола нет.</summary>
    public HostStats? Stats(int level)
    {
        if (_needs is null)
            return null;
        var needs = At(level);
        int Of(Stat s) => needs.FirstOrDefault(n => n.Stat == s)?.Value ?? StatBuild.Start;
        return new HostStats(Of(Stat.Vitality), Of(Stat.Energy), Of(Stat.Strength), Of(Stat.Agility));
    }

    /// <summary>Требования выше сценария на уровне <paramref name="level"/>: из-за них бот вкладывает не по сценарию.</summary>
    public IReadOnlyList<StatNeed> Over(StatBuild build, int level)
    {
        var plain = StatSheet.Expected(build, level);
        return At(level).Where(n => n.Value > StatBuild.Of(plain, n.Stat)).ToList();
    }

    /// <summary>
    /// «ловкость до 62 («Лук» 20-го ур.)» или «ловкость до 240 (заранее: «Лук» 80-го ур. потребует 287)» — для окна и лога;
    /// <paramref name="level"/> — уровень перса.
    /// </summary>
    public static string Text(IEnumerable<StatNeed> needs, int level)
        => string.Join(", ", needs.Select(n => n.Gear.Level > level
            ? $"{StatName(n.Stat)} до {n.Value} (заранее: {Name(n.Gear)} {n.Gear.Level}-го ур. потребует {n.Required})"
            : $"{StatName(n.Stat)} до {n.Value} ({Name(n.Gear)} {n.Gear.Level}-го ур.)"));

    private static string Name(GearInfo g) => Unnamed(g) ? "вещь без названия" : $"«{g.Name}»";

    public static string StatName(Stat stat) => stat switch
    {
        Stat.Strength => "сила",
        Stat.Agility => "ловкость",
        Stat.Vitality => "выносливость",
        _ => "интеллект",
    };

    /// <summary>Требование вещи <paramref name="g"/> к характеристике <paramref name="stat"/>.</summary>
    public static int Required(GearInfo g, Stat stat) => stat switch
    {
        Stat.Strength => g.Strength,
        Stat.Agility => g.Agility,
        Stat.Vitality => g.Vitality,
        _ => g.Energy,
    };

    private static bool Unnamed(GearInfo g) => g.Name is not { Length: > 2 };
}
