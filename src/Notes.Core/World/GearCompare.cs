using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Notes.Core.World;

/// <summary>
/// Что даёт вещь танку: средний физ. урон (оружие), физ. защита, сумма маг. защит и здоровье — с её свойствами (у надетой).
/// </summary>
public sealed record GearScore(int Attack, int Defence, int MagicDefence, int Hp)
{
    public static GearScore None { get; } = new(0, 0, 0, 0);

    public override string ToString()
        => string.Join(", ", new[]
        {
            Attack > 0 ? $"атака {Attack}" : null, Defence > 0 ? $"защита {Defence}" : null,
            MagicDefence > 0 ? $"маг. защита {MagicDefence}" : null, Hp > 0 ? $"здоровье {Hp}" : null,
        }.Where(t => t is not null)) is { Length: > 0 } text ? text : "ничего";
}

/// <summary>Товар лавки против надетого в том же месте: можно ли надеть, лучше ли и почему.</summary>
public sealed record GearOffer(ShopGood Good, GearInfo Gear, GearScore Score, InventoryItem? Current, GearScore? CurrentScore)
{
    /// <summary>Почему надеть нельзя; null — можно.</summary>
    public string? CannotWear { get; init; }

    /// <summary>Лучше надетого: можно надеть, ни один показатель не ниже, хотя бы один выше.</summary>
    public bool Better { get; init; }

    /// <summary>Коротко: что лучше или хуже.</summary>
    public string Why { get; init; } = "";
}

/// <summary>
/// «Лучше ли надетого» для танка (оборотень-танк: физ. урон, защиты и здоровье; мана и маг. урон не в счёт). Лучше — только если
/// ни один из четырёх показателей не ниже, а хотя бы один выше: так покупка не меняет надетое на то, что в чём-то хуже. Надеть
/// можно — класс в маске вещи, уровень и характеристики перса (с вещами) не ниже требований.
/// </summary>
public static class GearCompare
{
    // Свойства вещи («Физическая атака +2», «Здоровье +30») — в счёт показателей; другие (сила, ловкость…) — не в счёт
    private static readonly Regex AddonText = new(@"^(?<name>[^+\-\d]+?)\s*\+\s*(?<value>\d+)\s*$", RegexOptions.CultureInvariant);

    /// <summary>Почему перс не может надеть вещь; null — может.</summary>
    public static string? CannotWear(GearInfo gear, HostState host)
    {
        if (host.Class is not { } cls)
            return "класс перса неизвестен";
        if (cls < 0 || cls > 31 || (gear.Classes & (1u << cls)) == 0)
            return $"не для класса «{PlayerClasses.Name(cls) ?? cls.ToString()}»";
        var lacks = new List<string>();
        if (gear.Level > host.Level)
            lacks.Add($"уровень {gear.Level}");
        if (host.Stats is not { } s)
            return lacks.Count > 0 ? "нужен " + string.Join(", ", lacks) : "характеристики перса неизвестны";
        if (gear.Strength > s.Strength)
            lacks.Add($"сила {gear.Strength} (у перса {s.Strength})");
        if (gear.Agility > s.Agility)
            lacks.Add($"ловкость {gear.Agility} (у перса {s.Agility})");
        if (gear.Energy > s.Energy)
            lacks.Add($"интеллект {gear.Energy} (у перса {s.Energy})");
        if (gear.Vitality > s.Vitality)
            lacks.Add($"выносливость {gear.Vitality} (у перса {s.Vitality})");
        return lacks.Count == 0 ? null : "нужно: " + string.Join(", ", lacks);
    }

    /// <summary>Показатели вещи; <paramref name="addons"/> — тексты её свойств (у вещи из лавки их нет).</summary>
    public static GearScore Score(GearInfo gear, IEnumerable<string>? addons = null)
    {
        var attack = gear.Kind == GearKind.Weapon ? (gear.DamageLow + gear.DamageHigh) / 2 : 0;
        int defence = gear.Defence, magic = gear.MagicDefence, hp = gear.Hp;
        foreach (var text in addons ?? [])
        {
            if (AddonText.Match(text.Trim()) is not { Success: true } m)
                continue;
            var value = int.Parse(m.Groups["value"].Value);
            switch (m.Groups["name"].Value.Trim())
            {
                case "Физическая атака":
                    attack += value;
                    break;
                case "Физическая защита":
                    defence += value;
                    break;
                case "Магическая защита":
                    magic += value * 5;
                    break;
                case "Здоровье":
                    hp += value;
                    break;
            }
        }
        return new GearScore(attack, defence, magic, hp);
    }

    /// <summary>Лучше ли: ни один показатель не ниже, хотя бы один выше.</summary>
    public static bool Better(GearScore candidate, GearScore current)
        => candidate.Attack >= current.Attack && candidate.Defence >= current.Defence && candidate.MagicDefence >= current.MagicDefence
           && candidate.Hp >= current.Hp && candidate != current;

    /// <summary>
    /// Оружие и броня из лавки против надетого. <paramref name="gearOf"/> — свойства надетой вещи по tid (null — не оружие и не
    /// броня: тогда не сравнить, товар не лучше); <paramref name="addonsOf"/> — тексты свойств надетой вещи.
    /// </summary>
    public static IReadOnlyList<GearOffer> Offers(IEnumerable<ShopGood> goods, WorldState world, Func<uint, GearInfo?> gearOf,
        Func<InventoryItem, IEnumerable<string>> addonsOf)
    {
        var result = new List<GearOffer>();
        foreach (var good in goods)
        {
            if (good.Gear is not { } gear)
                continue;
            var score = Score(gear);
            var current = world.Equipment.FirstOrDefault(i => i.Slot == gear.EquipSlot);
            GearScore? currentScore = current is null ? GearScore.None
                : gearOf(current.Tid) is { } worn && worn.Kind == gear.Kind ? Score(worn, addonsOf(current)) : null;
            var cannot = CannotWear(gear, world.Host);
            var better = cannot is null && currentScore is not null && Better(score, currentScore);
            result.Add(new GearOffer(good, gear, score, current, currentScore)
            {
                CannotWear = cannot,
                Better = better,
                Why = Why(score, currentScore, current),
            });
        }
        return result;
    }

    /// <summary>
    /// Что купить на каждое место: из лучших надетого — с самым большим главным показателем (оружие — атака, броня — защита), потом
    /// здоровье, потом дешевле. Цена должна быть известна и не больше <paramref name="money"/>.
    /// </summary>
    public static IReadOnlyList<GearOffer> Best(IEnumerable<GearOffer> offers, int money)
        => offers.Where(o => o.Better && o.Good.Price is { } price && price <= money)
            .GroupBy(o => o.Gear.EquipSlot)
            .Select(g => g.OrderByDescending(o => o.Gear.Kind == GearKind.Weapon ? o.Score.Attack : o.Score.Defence)
                .ThenByDescending(o => o.Score.Hp).ThenByDescending(o => o.Score.MagicDefence).ThenBy(o => o.Good.Price).First())
            .OrderBy(o => o.Gear.EquipSlot)
            .ToList();

    private static string Why(GearScore score, GearScore? current, InventoryItem? worn)
    {
        if (current is null)
            return $"надето «{worn?.Name}» — не оружие и не броня, не сравнить";
        var parts = new List<string>();
        void Part(string name, int mine, int theirs)
        {
            if (mine != theirs)
                parts.Add($"{name} {theirs} → {mine}");
        }
        Part("атака", score.Attack, current.Attack);
        Part("защита", score.Defence, current.Defence);
        Part("маг. защита", score.MagicDefence, current.MagicDefence);
        Part("здоровье", score.Hp, current.Hp);
        var against = worn is null ? "место пустое" : $"против «{worn.Name}»";
        return parts.Count == 0 ? $"{against}: то же самое" : $"{against}: {string.Join(", ", parts)}";
    }
}
