using System;
using System.Linq;
using Notes.Core.World;

namespace Notes.Core.Actions;

public enum PotionKind
{
    Hp,
    Mp,
}

/// <summary>Что с выбранной банкой: <see cref="Missing"/> — её нет в сумке; <see cref="NeedsLevel"/> &gt; 0 — есть, но нужен этот уровень.</summary>
public readonly record struct ChosenPotion(bool Missing, int NeedsLevel);

/// <summary>
/// Какую банку пить. Только банки с перезарядкой 10 с (время действия из описания банки; у малых 10 с — подтверждено в игре,
/// это же перезарядка банки): выбранную по названию, а «Авто» (пустое название) — самую слабую подходящую по уровню.
/// Банка этого вида (HP или MP) на перезарядке — не пить: сколько осталось, читаем из памяти перса (у HP и MP — свои, по 15 с).
/// Поля нет для сервера — не знаем: жмём, игра на перезарядке просто откажет.
/// </summary>
public sealed class PotionPolicy
{
    /// <summary>Перезарядка банок, из которых выбираем, — секунды действия в описании банки.</summary>
    public const int CooldownSeconds = 10;

    /// <summary>Банка этого вида с перезарядкой 10 с (по уровню не смотрим).</summary>
    public static bool Fits(InventoryItem item, PotionKind kind)
        => item.Potion is { } p && Amount(p, kind) > 0 && Seconds(p, kind) == CooldownSeconds;

    /// <summary>Банка «Авто» — самая слабая подходящая (как <see cref="Choose(WorldState, PotionKind, string, out string, out ChosenPotion)"/> без выбора).</summary>
    public InventoryItem? Choose(WorldState world, PotionKind kind, out string why) => Choose(world, kind, "", out why, out _);

    /// <summary>
    /// Банка, которую пить сейчас, или null (причина в <paramref name="why"/>). <paramref name="chosen"/> — название выбранной,
    /// пусто — «Авто». Выбранной нет в сумке или не хватает уровня — берём как «Авто», а что с ней — в <paramref name="state"/>.
    /// </summary>
    public InventoryItem? Choose(WorldState world, PotionKind kind, string chosen, out string why, out ChosenPotion state)
    {
        why = "";
        state = default;
        if ((kind == PotionKind.Hp ? world.Host.HpPotionCooldownMs : world.Host.MpPotionCooldownMs) is > 0 and var left)
        {
            why = $"банка {kind} на перезарядке ещё {left / 1000.0:0.0} с";
            return null;
        }

        var usable = world.Inventory
            .Where(i => Fits(i, kind) && i.Potion!.RequiredLevel <= world.Host.Level && i.Count > 0)
            .OrderBy(i => Amount(i.Potion!, kind))
            .ToList();
        if (chosen.Length > 0)
        {
            var named = world.Inventory
                .Where(i => Fits(i, kind) && i.Count > 0 && string.Equals(i.Name?.Trim(), chosen, StringComparison.OrdinalIgnoreCase))
                .OrderBy(i => i.Potion!.RequiredLevel)
                .FirstOrDefault();
            if (named is not null && named.Potion!.RequiredLevel <= world.Host.Level)
                return named;
            // Сумка не прочиталась — это не «банки нет»
            state = named is not null ? new ChosenPotion(false, named.Potion!.RequiredLevel) : new ChosenPotion(world.Inventory.Count > 0, 0);
        }

        var potion = usable.FirstOrDefault();
        if (potion is null)
            why = $"нет банок {kind}";
        return potion;
    }

    private static int Amount(PotionInfo potion, PotionKind kind) => kind == PotionKind.Hp ? potion.Hp : potion.Mp;

    private static int Seconds(PotionInfo potion, PotionKind kind) => kind == PotionKind.Hp ? potion.HpSeconds : potion.MpSeconds;
}
