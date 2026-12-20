using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Profiles;

namespace Notes.Core.World;

/// <summary>
/// Какую награду задания взять по классу перса (<see cref="RewardGearData"/>): оружие своей группы — по атаке своего типа (маг. —
/// магическим классам); броня своего вида (подтип без вида — всем) — по сумме защит; кольцо на свой урон; другое украшение — на
/// нужную защиту (тяжам маг., остальным физ.), нет её — на уклонение; знак атаки — на свой урон; камень души — из выбранных в
/// настройках (<see cref="Settings.QuestSettings.StoneNames"/>, раньше в списке — важнее). Чужое (вещь не для класса, не своё оружие
/// или броня, знак на чужой урон) — хуже всего, даже не-вещей. Банки, амулеты, знаки защиты и всё остальное не оцениваем: первая.
/// Вариант оценивается по лучшей вещи в нём; равные — первый.
/// </summary>
public static class QuestRewards
{
    // По возрастанию: чужое, не вещь (или защита не того типа), уклонение, своё
    private enum Fit { Foreign, Neutral, Dodge, Own }

    // Начало причины, когда вещь оценить нечем: «своего нет» тут было бы неправдой
    private const string Unrated = "оценить нечем";

    /// <summary>
    /// Номер варианта (с 0) и почему; класса нет или вариант один — первый. <paramref name="stones"/> — названия камней души, которые
    /// брать (из настроек), по убыванию важности; пусто — камни не оцениваются.
    /// </summary>
    public static (int Choice, string Why) Pick(IReadOnlyList<IReadOnlyList<RewardItem>> choices, int? cls, Func<uint, GearInfo?> gear,
        RewardGearData data, IReadOnlyList<string>? stones = null)
    {
        if (choices.Count < 2)
            return (0, "выбора нет");
        if (cls is not { } c)
            return (0, "класс перса неизвестен — первая");
        var best = 0;
        var top = (Fit: Fit.Foreign, Score: -1, Why: "");
        for (var i = 0; i < choices.Count; i++)
        {
            var rate = (Fit: Fit.Foreign, Score: -1, Why: "");
            foreach (var item in choices[i])
            {
                var r = Rate(gear(item.Tid), c, data, stones ?? []);
                if (r.Fit > rate.Fit || r.Fit == rate.Fit && r.Score > rate.Score)
                    rate = r;
            }
            if (rate.Fit > top.Fit || rate.Fit == top.Fit && rate.Score > top.Score)
                (best, top) = (i, rate);
        }
        if (top.Fit > Fit.Neutral)
            return (best, top.Why);
        // Лучшего нет: берём первый из равных — так и пишем, а «своего нет» — только если оценили и ничего не подошло
        var why = top.Why.StartsWith(Unrated) ? top.Why : $"своего нет — {top.Why}";
        return (best, best == 0 ? $"{why} — первая" : why);
    }

    /// <summary>Вещь «своя» классу по той же оценке, что выбор награды: почему; null — чужая, нейтральная или только на уклонение.</summary>
    public static string? Own(GearInfo gear, int cls, RewardGearData data)
        => Rate(gear, cls, data, []) is { Fit: Fit.Own } rate ? rate.Why : null;

    private static (Fit Fit, int Score, string Why) Rate(GearInfo? g, int cls, RewardGearData data, IReadOnlyList<string> stones)
    {
        if (g is null)
            return (Fit.Neutral, 0, $"{Unrated} (не оружие, броня, украшение, знак атаки и не камень души)");
        var name = $"«{g.Name ?? g.Tid.ToString()}»";
        if (cls is < 0 or > 31 || (g.Classes & (1u << cls)) == 0)
            return (Fit.Foreign, 0, $"{name} не для класса");
        var magic = data.MagicClasses.Contains(cls);
        int Damage() => magic ? (g.MagicDamageLow + g.MagicDamageHigh) / 2 : (g.DamageLow + g.DamageHigh) / 2;
        switch (g.Kind)
        {
            case GearKind.Weapon:
                return data.ClassWeapons.TryGetValue(cls, out var groups) && groups.Contains(g.Group)
                    ? (Fit.Own, Damage(), $"{name}: оружие класса, {(magic ? "маг. " : "")}атака {Damage()}")
                    : (Fit.Foreign, 0, $"{name}: оружие другого класса");
            case GearKind.Armor:
                var kind = ArmorOf(g.Group, data);
                return kind is null || kind == WornBy(cls, data)
                    ? (Fit.Own, g.Defence + g.MagicDefence, $"{name}: {(kind is null ? "броня для всех" : "своя броня")}, защита {g.Defence}, маг. {g.MagicDefence}")
                    : (Fit.Foreign, 0, $"{name}: броня другого вида");
            case GearKind.Rune:
                return Damage() > 0
                    ? (Fit.Own, Damage(), $"{name}: знак на {(magic ? "маг." : "физ.")} атаку +{Damage()}")
                    : (Fit.Foreign, 0, $"{name}: знак на {(magic ? "физ." : "маг.")} атаку");
            case GearKind.Stone:
                var kindName = data.Stones.FirstOrDefault(s => s.Value == g.Group).Key;
                var rank = kindName is null ? -1 : stones.ToList().FindIndex(s => string.Equals(s.Trim(), kindName, StringComparison.OrdinalIgnoreCase));
                return rank >= 0
                    ? (Fit.Own, stones.Count - rank, $"{name}: камень из выбранных в настройках ({kindName})")
                    : (Fit.Neutral, 0, $"{name}: этого камня нет среди выбранных в настройках");
            default:
                if (data.Ring != 0 && g.Group == data.Ring)
                    return Damage() > 0
                        ? (Fit.Own, Damage(), $"{name}: кольцо на {(magic ? "маг." : "физ.")} урон {Damage()}")
                        : (Fit.Foreign, 0, $"{name}: кольцо на {(magic ? "физ." : "маг.")} урон");
                var heavy = data.HeavyClasses.Contains(cls);
                var (want, other) = heavy ? (g.MagicDefence, g.Defence) : (g.Defence, g.MagicDefence);
                if (want > 0)
                    return (Fit.Own, want, $"{name}: {(heavy ? "маг." : "физ.")} защита {want}");
                if (g.Dodge > 0)
                    return (Fit.Dodge, g.Dodge, $"{name}: уклонение {g.Dodge}");
                return (Fit.Neutral, 0, $"{name}: {(heavy ? "физ." : "маг.")} защита {other}");
        }
    }

    /// <summary>
    /// Носит ли класс такую вещь вообще (не «лучше ли»): маска классов, оружие — своей группы, броня — своего вида или для всех,
    /// украшение — любое. null — что носит класс, не знаем (его нет в списках <paramref name="data"/>).
    /// </summary>
    public static bool? Suits(GearInfo g, int cls, RewardGearData data)
    {
        if (!data.ClassWeapons.TryGetValue(cls, out var groups) || WornBy(cls, data) is not { } worn)
            return null;
        if (cls is < 0 or > 31 || (g.Classes & (1u << cls)) == 0)
            return false;
        return g.Kind switch
        {
            GearKind.Weapon => groups.Contains(g.Group),
            GearKind.Armor => ArmorOf(g.Group, data) is not { } kind || kind == worn,
            _ => true,
        };
    }

    // Вид брони подтипа: 0 тяжёлая, 1 лёгкая, 2 магическая; null — подтип ни в одном списке (для всех)
    private static int? ArmorOf(uint subType, RewardGearData data)
        => data.HeavyArmor.Contains(subType) ? 0 : data.LightArmor.Contains(subType) ? 1 : data.MagicArmor.Contains(subType) ? 2 : null;

    // Какую броню носит класс; null — класс не в списках
    private static int? WornBy(int cls, RewardGearData data)
        => data.HeavyClasses.Contains(cls) ? 0 : data.LightClasses.Contains(cls) ? 1 : data.MagicClasses.Contains(cls) ? 2 : null;
}
