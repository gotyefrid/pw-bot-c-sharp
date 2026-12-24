using Notes.Core.Memory;
using Notes.Core.Profiles;
using Notes.Core.World;
using Xunit;

namespace Notes.Tests.World;

/// <summary>Чему учит NPC — из справочника в памяти (раскладка — из профиля).</summary>
public class TeacherReaderTests
{
    private const uint BasePointer = 0x0100_0000, Base = 0x0200_0000, Manager = 0x0300_0000, Buckets = 0x0310_0000, Arrays = 0x0320_0000,
        Sizes = 0x0330_0000, Node = 0x0340_0000, Record = 0x0350_0000, Npc = 0x0400_0000, Service = 11535;

    [Theory]
    [InlineData("comeback136", 0u, new[] { 328, 330 })]
    [InlineData("pwclassic136", 0u, new[] { 328, 330 })]
    // Запись другого вида — не учитель
    [InlineData("comeback136", 1u, null)]
    public void Skills_come_from_teaching_service(string server, uint otherKind, int[]? expected)
    {
        var profile = new ProfileCatalog().Load(server).Data;
        var (e, t) = (profile.ElementData, profile.Teacher);
        var memory = new MemoryImage();
        var kind = t.ServiceKind + otherKind;
        memory.WriteUInt32(BasePointer, Base);
        memory.WriteUInt32(Base + e.Manager, Manager);
        memory.WriteUInt32(Manager + e.Table + e.BucketCount, 1);
        memory.WriteUInt32(Manager + e.Table + e.Buckets, Buckets);
        memory.WriteUInt32(Buckets, Node);
        memory.WriteUInt32(Manager + e.Records, Arrays);
        memory.WriteUInt32(Manager + e.RecordSizes, Sizes);
        memory.WriteUInt32(Arrays + kind * 4, Record);
        memory.WriteUInt32(Sizes + kind * 4, 0x448);
        memory.WriteUInt32(Node, 0);
        memory.WriteUInt32(Node + e.NodeKind, kind);
        memory.WriteUInt32(Node + e.NodeSlot, 0);
        memory.WriteUInt32(Node + e.NodeKey, Service);
        memory.WriteBytes(Record, new byte[0x448]);
        memory.WriteUInt32(Record + t.Skills, 328);
        // Пустое место посреди списка — не конец
        memory.WriteUInt32(Record + t.Skills + 8, 330);
        memory.WriteUInt32(Npc + t.NpcService, Service);

        var reader = new TeacherReader(memory, new GameRoots(memory, BasePointer, profile), profile);

        Assert.Equal(expected, reader.Skills(Npc));
    }
}
