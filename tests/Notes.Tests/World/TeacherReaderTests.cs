using System.Collections.Generic;
using System.Linq;
using Notes.Core.GameFiles;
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

    // Список учителей: с именем и местом, на всех картах; без имени (служебный), без места, не учитель и моб с тем же номером услуги — мимо
    [Theory]
    [InlineData("comeback136")]
    [InlineData("pwclassic136")]
    public void All_teachers_with_name_and_place(string server)
    {
        const int teacher = 10, nameless = 11, homeless = 12, vendor = 13, mob = 14;
        const uint npcKind = 0x3A, mobKind = 0x26, size = 0x448;
        var profile = new ProfileCatalog().Load(server).Data;
        var (e, t) = (profile.ElementData, profile.Teacher);
        var memory = new MemoryImage();
        memory.WriteUInt32(BasePointer, Base);
        memory.WriteUInt32(Base + e.Manager, Manager);
        memory.WriteUInt32(Manager + e.Table + e.BucketCount, 1);
        memory.WriteUInt32(Manager + e.Table + e.Buckets, Buckets);
        memory.WriteUInt32(Manager + e.Records, Arrays);
        memory.WriteUInt32(Manager + e.RecordSizes, Sizes);
        var last = Buckets;
        uint count = 0;
        void Add(uint key, uint kind, string? name, uint service, params uint[] skills)
        {
            var (node, record) = (Node + count * 0x20, Record + count * size);
            memory.WriteUInt32(last, node);
            memory.WriteUInt32(node, 0);
            memory.WriteUInt32(node + e.NodeKind, kind);
            memory.WriteUInt32(node + e.NodeSlot, count++);
            memory.WriteUInt32(node + e.NodeKey, key);
            // Место записи — от начала списка её вида; здесь списки начинаются в одном месте
            memory.WriteUInt32(Arrays + kind * 4, Record);
            memory.WriteUInt32(Sizes + kind * 4, size);
            memory.WriteBytes(record, new byte[size]);
            memory.WriteBytes(record + profile.Inventory.PlainName, System.Text.Encoding.Unicode.GetBytes(name ?? ""));
            if (service != 0)
                memory.WriteUInt32(record + t.NpcService, service);
            for (uint i = 0; i < skills.Length; i++)
                memory.WriteUInt32(record + t.Skills + i * 4, skills[i]);
            last = node;
        }
        Add(teacher, npcKind, "Наставник", Service);
        Add(nameless, npcKind, null, Service);
        Add(homeless, npcKind, "Без места", Service);
        Add(vendor, npcKind, "Торговец", 0);
        Add(mob, mobKind, "Волк", Service);
        Add(Service, t.ServiceKind, null, 0, 328, 330);
        var at = new Position(1, 2, 3);
        var guide = new GuidePoints(new[] { teacher, nameless, vendor, mob }.ToDictionary(tid => tid, _ => new List<Position> { at }));
        var roots = new GameRoots(memory, BasePointer, profile);

        var all = new TeacherReader(memory, roots, profile).All(guide, new ShopReader(memory, roots, profile), vendor);

        var found = Assert.Single(all);
        Assert.Equal((teacher, "Наставник"), (found.Tid, found.Name));
        Assert.Equal([328, 330], found.Skills.OrderBy(s => s));
        Assert.Equal([(GameMaps.WorldId, at)], found.Places);
        Assert.Equal(0, found.Branch);

        // Стоит только на карте своей ветви — учитель этой ветви
        foreach (var (branch, map) in profile.Teacher.BranchMaps.Select(b => (b.Key, b.Value)))
        {
            var maps = new GameMaps(new Dictionary<int, (string, string)> { [GameMaps.WorldId] = ("world", "Мир"), [map] = ("own", "Своя") }, []);
            var own = GuidePoints.OfMaps(new() { ["own"] = new() { [teacher] = [at] } }, maps);
            Assert.Equal(branch, Assert.Single(new TeacherReader(memory, roots, profile).All(own, new ShopReader(memory, roots, profile), vendor)).Branch);
        }
    }
}
