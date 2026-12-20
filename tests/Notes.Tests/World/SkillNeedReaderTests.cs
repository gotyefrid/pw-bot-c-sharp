using System;
using System.Linq;
using Notes.Core.Memory;
using Notes.Core.Profiles;
using Notes.Core.World;
using Xunit;

namespace Notes.Tests.World;

// Требования изучения из описания скилла: методы таблицы — «вернуть 0» или «число из таблицы по уровню скилла» (как в 1.4.6)
public sealed class SkillNeedReaderTests
{
    private const uint Stub = 0x2000_0000, Methods = 0x2000_1000, Code = 0x2000_2000, Tables = 0x2000_3000;
    private static readonly SkillLearnOffsets Offsets = new() { Spirit = 0x4, Level = 0x8, Book = 0x10, Money = 0x14 };
    private static readonly SkillLearnOffsets WithMax = new() { Spirit = 0x4, Level = 0x8, Book = 0x10, Money = 0x14, MaxLevel = 0x18 };
    private readonly MemoryImage _memory = new();

    public SkillNeedReaderTests()
    {
        _memory.Map(Stub, 0x4000);
        _memory.WriteUInt32(Stub, Methods);
        _memory.WriteUInt32(Stub + 4, 113);
        Method(0x4, Code, TableCode(Tables), [0, 240, 960]);
        Method(0x8, Code + 0x20, TableCode(Tables + 0x100), [0, 5, 10]);
        Method(0x14, Code + 0x40, TableCode(Tables + 0x200), [0, 30, 130]);
        Method(0x10, Code + 0x60, [0x33, 0xC0, 0xC2, 0x04, 0x00], []);
    }

    // push ebp; mov ebp, esp; mov eax, [ebp+8]; mov eax, [eax+28h]; mov eax, [eax*4 + таблица]; pop ebp; ret 4
    private static byte[] TableCode(uint table)
        => [0x55, 0x8B, 0xEC, 0x8B, 0x45, 0x08, 0x8B, 0x40, 0x28, 0x8B, 0x04, 0x85, .. BitConverter.GetBytes(table), 0x5D, 0xC2, 0x04, 0x00];

    // Таблица по уровню скилла: [0] не используется, [L] — для уровня L
    private void Method(uint slot, uint code, byte[] bytes, int[] values)
    {
        _memory.WriteUInt32(Methods + slot, code);
        _memory.WriteBytes(code, bytes);
        if (values.Length > 0)
            _memory.WriteBytes(BitConverter.ToUInt32(bytes, 12) + 4, [.. values.SelectMany(BitConverter.GetBytes)]);
    }

    [Fact]
    public void NumbersByLevel_BookZero()
    {
        var reader = new SkillNeedReader(_memory, Offsets);
        Assert.Equal(new SkillNeed(0, 0, 0, 0), reader.Read(Stub, 1));
        Assert.Equal(new SkillNeed(10, 960, 130, 0), reader.Read(Stub, 3));
    }

    // Требуемый статус — поле описания +0x20
    [Fact]
    public void Status_FromStub()
    {
        _memory.WriteUInt32(Stub + 0x20, 4);
        var reader = new SkillNeedReader(_memory, new SkillLearnOffsets { Spirit = 0x4, Level = 0x8, Book = 0x10, Money = 0x14, Status = 0x20 });
        Assert.Equal(new SkillNeed(5, 240, 30, 0, null, 4), reader.Read(Stub, 2));
    }

    // Наибольший уровень — поле описания +0x18: выше него чисел нет (за таблицей чужие данные)
    [Fact]
    public void AboveMaxLevel_NoNumbers()
    {
        _memory.WriteUInt32(Stub + 0x18, 2);
        _memory.WriteBytes(Tables + 12, BitConverter.GetBytes(777));
        var reader = new SkillNeedReader(_memory, WithMax);
        Assert.Equal(new SkillNeed(5, 240, 30, 0, 2), reader.Read(Stub, 2));
        Assert.Equal(new SkillNeed(null, null, null, null, 2), reader.Read(Stub, 3));
    }

    [Fact]
    public void OtherCode_Unknown()
    {
        _memory.WriteBytes(Code + 0x40, [0x8B, 0x41, 0x08, 0xC3]);
        Assert.Equal(new SkillNeed(5, 240, null, 0), new SkillNeedReader(_memory, Offsets).Read(Stub, 2));
    }

    [Fact]
    public void NotInProfile_OrNoStub_Null()
    {
        Assert.Null(new SkillNeedReader(_memory, new SkillLearnOffsets()).Read(Stub, 2));
        Assert.Null(new SkillNeedReader(_memory, Offsets).Read(0, 2));
        Assert.Null(new SkillNeedReader(_memory, Offsets).Read(Stub, 0));
    }
}
