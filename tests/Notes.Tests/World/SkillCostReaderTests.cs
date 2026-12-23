using System;
using Notes.Core.Memory;
using Notes.Core.Profiles;
using Notes.Core.World;
using Xunit;

namespace Notes.Tests.World;

/// <summary>Стоимость скилла: ярость из описания (+0x35 на Comeback) и мана — функция описания, которую считаем сами.</summary>
public class SkillCostReaderTests
{
    // Объект скилла → [+4] объект с уровнем (+0x28) → [+4] описание; [описание] — таблица функций, мана — в ней +0x20
    private const uint Skill = 0x1000, Element = 0x2000, Stub = 0x3000, Table = 0x4000, Function = 0x5000;

    private static readonly SkillRangeOffsets Offsets = new() { Element = 4, Stub = 4, ChiCost = 0x35, ManaCostFunction = 0x20 };

    // «Звериный молот»: ур × 5 − 3
    private static readonly byte[] ManaCode =
    [
        0x55, 0x8B, 0xEC, 0x8B, 0x45, 0x08, 0x8B, 0x40, 0x28, 0x8D, 0x04, 0x80, 0x83, 0xC0, 0xFD, 0x89, 0x45, 0x08, 0xDB, 0x45,
        0x08, 0xD9, 0x5D, 0x08, 0xD9, 0x45, 0x08, 0x5D, 0xC2, 0x04, 0x00,
    ];

    private static MemoryImage Memory(uint apCost, int level)
    {
        var m = new MemoryImage();
        m.WriteUInt32(Skill + 4, Element);
        m.WriteUInt32(Element + 4, Stub);
        m.WriteUInt32(Element + 0x28, (uint)level);
        m.WriteUInt32(Stub, Table);
        // Как в памяти: +0x34 — маска обликов (байт), стоимость — dword сразу за ним, не выровнена
        m.TryWrite(Stub + 0x34, [1]);
        m.TryWrite(Stub + 0x35, BitConverter.GetBytes(apCost));
        m.WriteUInt32(Table + 0x20, Function);
        m.TryWrite(Function, ManaCode);
        return m;
    }

    [Fact]
    public void ChiAndManaAreRead()
    {
        // «Уничтожение»: 30 ярости (0,3 капли); мана — по уровню
        var cost = new SkillCostReader(Memory(30, 5), Offsets).Read(Skill, 5);

        Assert.Equal(30, cost.Chi);
        Assert.Equal(22f, cost.Mana);
    }

    [Fact]
    public void StaminaCostIsNotChi()
    {
        // «Ярость»: 520 выносливости ×1000 — то же поле, но это не ярость
        Assert.Null(new SkillCostReader(Memory(520000, 1), Offsets).Read(Skill, 1).Chi);
    }

    [Fact]
    public void ManaIsRecountedWhenLevelChanges()
    {
        var m = Memory(0, 1);
        var reader = new SkillCostReader(m, Offsets);
        Assert.Equal(2f, reader.Read(Skill, 1).Mana);

        m.WriteUInt32(Element + 0x28, 3);
        Assert.Equal(2f, reader.Read(Skill, 1).Mana);
        Assert.Equal(12f, reader.Read(Skill, 3).Mana);
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(3, 3)]
    [InlineData(0, null)]
    [InlineData(200, null)]
    public void FormsMaskIsRead(int inMemory, int? expected)
    {
        var m = Memory(0, 1);
        m.TryWrite(Stub + 0x34, [(byte)inMemory]);
        Assert.Equal(expected, new SkillCostReader(m, new SkillRangeOffsets { Element = 4, Stub = 4, Forms = 0x34 }).Read(Skill, 1).Forms);
        Assert.Null(new SkillCostReader(m, Offsets).Read(Skill, 1).Forms);
    }

    [Fact]
    public void NotFoundOnServerGivesUnknown()
    {
        Assert.Equal(default, new SkillCostReader(Memory(30, 1), new SkillRangeOffsets()).Read(Skill, 1));
        Assert.Equal(new SkillCost(30, null), new SkillCostReader(Memory(30, 1), new SkillRangeOffsets { Element = 4, Stub = 4, ChiCost = 0x35 }).Read(Skill, 1));
    }
}
