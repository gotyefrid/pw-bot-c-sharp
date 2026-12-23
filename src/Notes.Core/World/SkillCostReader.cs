using System.Collections.Generic;
using Notes.Core.Memory;
using Notes.Core.Profiles;

namespace Notes.Core.World;

/// <summary>
/// Сколько стоит скилл: ярость — число в описании скилла (<see cref="SkillRangeOffsets.ChiCost"/>), мана — функция в таблице
/// описания (<see cref="SkillRangeOffsets.ManaCostFunction"/>), её код считаем сами (<see cref="SkillFunctionRunner"/>).
/// Заодно — в каких обликах скилл работает (<see cref="SkillRangeOffsets.Forms"/>). Цепочка та же, что у дальности: объект скилла → <see cref="SkillRangeOffsets.Element"/> → <see cref="SkillRangeOffsets.Stub"/>.
/// </summary>
public sealed class SkillCostReader(IMemory memory, SkillRangeOffsets offsets)
{
    // Дороже 999 ярости скиллов нет: в том же поле у скиллов на выносливость — выносливость ×1000 (520000 = 520), это не ярость
    private const uint MaxChiCost = 999;
    private const double MaxMana = 100_000;

    // Объект скилла и его уровень → стоимость: считаем заново, только когда уровень сменился
    private readonly Dictionary<uint, (int Level, SkillCost Cost)> _cache = [];

    /// <summary>Стоимость скилла по объекту из списка скиллов перса; неизвестное — null.</summary>
    public SkillCost Read(uint skill, int level)
    {
        if (offsets.Element == 0 || skill == 0)
            return default;
        if (_cache.TryGetValue(skill, out var cached) && cached.Level == level)
            return cached.Cost;

        var cost = Compute(skill);
        _cache[skill] = (level, cost);
        return cost;
    }

    private SkillCost Compute(uint skill)
    {
        if (!memory.TryReadUInt32(skill + offsets.Element, out var element) || element == 0
            || !memory.TryReadUInt32(element + offsets.Stub, out var stub) || stub == 0)
            return default;

        int? chi = offsets.ChiCost != 0 && memory.TryReadUInt32(stub + offsets.ChiCost, out var ap) && ap <= MaxChiCost ? (int)ap : null;

        float? mana = null;
        if (offsets.ManaCostFunction != 0 && memory.TryReadUInt32(stub, out var table)
            && memory.TryReadUInt32(table + offsets.ManaCostFunction, out var function)
            && SkillFunctionRunner.Run(memory, function, element, stub) is { } value && value is >= 0 and <= MaxMana)
            mana = (float)value;

        var forms = new byte[1];
        int? mask = offsets.Forms != 0 && memory.TryRead(stub + offsets.Forms, forms, 1) && forms[0] is > 0 and < 8 ? forms[0] : null;

        return new SkillCost(chi, mana, mask);
    }
}

/// <summary>Стоимость скилла — ярость (100 — одна капля) и мана — и маска обликов; null — не знаем (поле не найдено, код функции незнакомый).</summary>
public readonly record struct SkillCost(int? Chi, float? Mana, int? Forms = null);
