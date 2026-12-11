using System;
using System.Collections.Generic;
using Notes.Core.Profiles;

namespace Notes.Core.World;

/// <summary>
/// Какую награду задания взять по классу перса (<see cref="RewardGearData"/>): оружие своей группы — по атаке своего типа (маг. —
/// магическим классам); броня своего вида (подтип без вида — всем) — по сумме защит; кольцо на свой урон; другое украшение — на
/// нужную защиту (тяжам маг., остальным физ.), нет её — на уклонение. Чужое (вещь не для класса, не своё оружие или броня) — хуже
/// всего, даже не-вещей. Вариант оценивается по лучшей вещи в нём; равные — первый.
/// </summary>
public static class QuestRewards
{
    // По возрастанию: чужое, не вещь (или защита не того типа), уклонение, своё
    private enum Fit { Foreign, Neutral, Dodge, Own }

    /// <summary>Номер варианта (с 0) и почему; класса нет или вариант один — первый.</summary>
    public static (int Choice, string Why) Pick(IReadOnlyList<IReadOnlyList<RewardItem>> choices, int? cls, Func<uint, GearInfo?> gear,
        RewardGearData data)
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
                var r = Rate(gear(item.Tid), c, data);
                if (r.Fit > rate.Fit || r.Fit == rate.Fit && r.Score > rate.Score)
                    rate = r;
            }
            if (rate.Fit > top.Fit || rate.Fit == top.Fit && rate.Score > top.Score)
                (best, top) = (i, rate);
        }
        return (best, top.Fit <= Fit.Neutral ? $"своего нет — {top.Why}" : top.Why);
    }

    private static (Fit Fit, int Score, string Why) Rate(GearInfo? g, int cls, RewardGearData data)
    {
        if (g is null)
            return (Fit.Neutral, 0, "не оружие, не броня, не украшение");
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

    // Вид брони подтипа: 0 тяжёлая, 1 лёгкая, 2 магическая; null — подтип ни в одном списке (для всех)
    private static int? ArmorOf(uint subType, RewardGearData data)
        => data.HeavyArmor.Contains(subType) ? 0 : data.LightArmor.Contains(subType) ? 1 : data.MagicArmor.Contains(subType) ? 2 : null;

    // Какую броню носит класс; null — класс не в списках
    private static int? WornBy(int cls, RewardGearData data)
        => data.HeavyClasses.Contains(cls) ? 0 : data.LightClasses.Contains(cls) ? 1 : data.MagicClasses.Contains(cls) ? 2 : null;
}
