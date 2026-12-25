using System.Collections.Generic;
using System.Linq;
using Notes.Core.Memory;
using Notes.Core.Profiles;

namespace Notes.Core.World;

/// <summary>
/// Что нужно, чтобы выучить уровень скилла: уровень перса, дух, деньги, книга (tid в сумке, 0 — не нужна); null — не знаем.
/// <see cref="MaxLevel"/> — наибольший уровень скилла (выше — чисел нет: за таблицей чужие данные); <see cref="Status"/> — статус перса.
/// </summary>
public sealed record SkillNeed(int? Level, int? Spirit, int? Money, int? Book, int? MaxLevel = null, int? Status = null)
{
    /// <summary>
    /// Подходит ли статус перса, как в клиенте и на сервере: требуемый не выше и (общий 0–9 или та же десятка — 22 учит 20, 30 — нет).
    /// </summary>
    public static bool StatusFits(int need, int has) => need <= has && (need / 10 == 0 || need / 10 == has / 10);

    /// <summary>Какие скиллы и до какого уровня должны быть выучены раньше; пусто — никаких или не знаем (решит сервер).</summary>
    public IReadOnlyList<(int Skill, int Level)> Previous { get; init; } = [];

    /// <summary>Выучены ли скиллы, без которых сервер не даст этот.</summary>
    public bool PreviousKnown(WorldState w) => Previous.All(p => (w.LearnedSkill(p.Skill)?.Level ?? 0) >= p.Level);
}

/// <summary>
/// Требования изучения из описания скилла в памяти клиента (<see cref="SkillLearnOffsets"/>): метод таблицы описания — «xor eax, eax;
/// ret 4» (0), «mov eax, число; ret 4» (у одноуровневых скиллов и скиллов после возвышения) или «push ebp; mov ebp, esp; mov eax, [ebp+8]; mov eax, [eax+N]; mov eax, [eax*4 + таблица]» — число для уровня L —
/// [таблица + 4·L]. Код другого вида — «не знаем» (null у этого числа). Только чтение.
/// </summary>
public sealed class SkillNeedReader(IMemory memory, SkillLearnOffsets offsets)
{
    // Таблицы — по уровням скилла 1…10 (у некоторых больше); дальше — не таблица
    private const int MaxLevel = 64;
    private static readonly byte[] Zero = [0x33, 0xC0, 0xC2, 0x04, 0x00];
    private const byte Constant = 0xB8;
    private static readonly byte[] ConstantTail = [0xC2, 0x04, 0x00];
    // Больше стольких предыдущих скиллов не бывает: столько — это не список
    private const int MaxPrevious = 16;
    private static readonly byte[] Table = [0x55, 0x8B, 0xEC, 0x8B, 0x45, 0x08, 0x8B, 0x40];
    private static readonly byte[] TableTail = [0x8B, 0x04, 0x85];

    /// <summary>Знает ли профиль, где методы.</summary>
    public bool Known => offsets.Level != 0;

    /// <summary>Требования уровня <paramref name="level"/> (с 1) скилла с описанием <paramref name="stub"/>; не знаем — null.</summary>
    public SkillNeed? Read(uint stub, int level)
    {
        if (!Known || stub == 0 || level is < 1 or > MaxLevel || !memory.TryReadUInt32(stub, out var methods) || methods == 0)
            return null;
        var max = Max(stub);
        if (level > max)
            return new SkillNeed(null, null, null, null, max, Status(stub));
        return new SkillNeed(Number(methods, offsets.Level, level), Number(methods, offsets.Spirit, level),
            Number(methods, offsets.Money, level), Number(methods, offsets.Book, level), max, Status(stub))
            { Previous = Previous(stub) };
    }

    /// <summary>Класс скилла (как у перса) — поле описания; не в профиле или не прочитать — null.</summary>
    public int? ClassOf(uint stub)
        => offsets.Class != 0 && stub != 0 && memory.TryReadUInt32(stub + offsets.Class, out var cls) ? (int)cls : null;

    // Предыдущие скиллы — массив пар «номер, уровень» (начало и конец — в описании); номер 0 — пустая пара
    private IReadOnlyList<(int Skill, int Level)> Previous(uint stub)
    {
        if (offsets.Previous == 0 || !memory.TryReadUInt32(stub + offsets.Previous, out var from) || !memory.TryReadUInt32(stub + offsets.Previous + 4, out var to)
            || from == 0 || to <= from || (to - from) % 8 != 0 || to - from > MaxPrevious * 8 || !MemoryBlock.TryRead(memory, from, (int)(to - from), out var pairs))
            return [];
        return Enumerable.Range(0, (int)(to - from) / 8).Select(i => (Skill: pairs.Int32((uint)i * 8), Level: pairs.Int32((uint)i * 8 + 4)))
            .Where(p => p.Skill > 0).ToList();
    }

    // Требуемый статус — поле описания (int); не в профиле — не знаем
    private int? Status(uint stub)
        => offsets.Status != 0 && memory.TryReadUInt32(stub + offsets.Status, out var status) ? (int)status : null;

    // Наибольший уровень — поле описания (int); не в профиле или не похоже на уровень — не знаем
    private int? Max(uint stub)
        => offsets.MaxLevel != 0 && memory.TryReadUInt32(stub + offsets.MaxLevel, out var max) && max is >= 1 and <= MaxLevel ? (int)max : null;

    private int? Number(uint methods, uint slot, int level)
    {
        if (slot == 0 || !memory.TryReadUInt32(methods + slot, out var function) || !MemoryBlock.TryRead(memory, function, 16, out var code))
            return null;
        if (Starts(code, Zero, 0))
            return 0;
        if (code.Byte(0) == Constant && Starts(code, ConstantTail, 5))
            return code.Int32(1);
        if (!Starts(code, Table, 0) || !Starts(code, TableTail, 9))
            return null;
        var table = code.UInt32(12);
        return memory.TryReadUInt32(table + (uint)level * 4, out var value) ? (int)value : null;
    }

    private static bool Starts(MemoryBlock code, byte[] bytes, uint at)
    {
        for (var i = 0; i < bytes.Length; i++)
            if (code.Byte(at + (uint)i) != bytes[i])
                return false;
        return true;
    }
}
