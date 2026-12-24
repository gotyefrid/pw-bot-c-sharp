using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Memory;
using Notes.Core.Profiles;
using Notes.Core.World;
using Xunit;

namespace Notes.Tests.World;

/// <summary>Кому сдать задание, в записи которого NPC не назван, — по спискам «сдать задание» в справочнике (раскладка — из профиля).</summary>
public class TurnInReaderTests
{
    private const uint BasePointer = 0x0100_0000, Base = 0x0200_0000, Manager = 0x0300_0000, Buckets = 0x0310_0000, Arrays = 0x0320_0000,
        Sizes = 0x0330_0000, Nodes = 0x0340_0000, NpcRecords = 0x0350_0000, Lists = 0x0360_0000, Template = 0x0400_0000,
        NpcSize = 0x400, ListSize = 0x444;
    private const int Rank = 6933;

    // Справочник: NPC → задания, которые он принимает; otherKind — у услуги другой вид записи
    private static (MemoryImage Memory, ProfileData Profile) Book(string server, uint otherKind, params (uint Npc, int[] Quests)[] npcs)
    {
        var profile = new ProfileCatalog().Load(server).Data;
        var (e, t) = (profile.ElementData, profile.TurnIn);
        var memory = new MemoryImage();
        memory.WriteUInt32(BasePointer, Base);
        memory.WriteUInt32(Base + e.Manager, Manager);
        memory.WriteUInt32(Manager + e.Table + e.BucketCount, 1);
        memory.WriteUInt32(Manager + e.Table + e.Buckets, Buckets);
        memory.WriteUInt32(Buckets, Nodes);
        memory.WriteUInt32(Manager + e.Records, Arrays);
        memory.WriteUInt32(Manager + e.RecordSizes, Sizes);
        foreach (var (kind, records, size) in new[] { (t.NpcKind, NpcRecords, NpcSize), (t.ServiceKind + otherKind, Lists, ListSize) })
        {
            memory.WriteUInt32(Arrays + kind * 4, records);
            memory.WriteUInt32(Sizes + kind * 4, size);
        }
        // Узлы одной цепочкой: NPC и его список
        var nodes = npcs.SelectMany((n, i) => new[] { (Key: n.Npc, Kind: t.NpcKind, Slot: (uint)i), (Key: 900_000 + n.Npc, Kind: t.ServiceKind + otherKind, Slot: (uint)i) }).ToList();
        for (var i = 0; i < nodes.Count; i++)
        {
            var at = Nodes + (uint)i * 0x20;
            memory.WriteUInt32(at, i + 1 < nodes.Count ? at + 0x20 : 0);
            memory.WriteUInt32(at + e.NodeKind, nodes[i].Kind);
            memory.WriteUInt32(at + e.NodeSlot, nodes[i].Slot);
            memory.WriteUInt32(at + e.NodeKey, nodes[i].Key);
        }
        for (var i = 0u; i < npcs.Length; i++)
        {
            memory.WriteBytes(NpcRecords + i * NpcSize, new byte[NpcSize]);
            memory.WriteUInt32(NpcRecords + i * NpcSize + t.NpcService, 900_000 + npcs[i].Npc);
            memory.WriteBytes(Lists + i * ListSize, new byte[ListSize]);
            for (var k = 0u; k < npcs[i].Quests.Length; k++)
                // Пустое место посреди списка — не конец
                memory.WriteUInt32(Lists + i * ListSize + t.Quests + k * 8, (uint)npcs[i].Quests[k]);
        }
        return (memory, profile);
    }

    // Запись задания «Распределитель званий», как на живом клиенте: поговорить, сдать у NPC, а NPC в записи — award
    private static uint AwardNpc(string server, uint award, byte finish = 1, uint otherKind = 0)
    {
        var (memory, profile) = Book(server, otherKind, (2168, [50001, 1044]), (12473, [6518, Rank]));
        var q = profile.Quests;
        memory.Map(Template, 0x600);
        memory.WriteUInt32(Template + q.Id, Rank);
        memory.WriteUInt32(Template + q.Goal, QuestGoals.Talk);
        memory.WriteUInt32(Template + q.AwardNpc, award);
        memory.WriteBytes(Template + q.FinishType, [finish]);
        return new WorldReader(memory, new GameRoots(memory, BasePointer, profile), profile).ReadQuestCard(Template)!.Quest.AwardNpc;
    }

    [Theory]
    [InlineData("comeback136")]
    [InlineData("pwclassic136")]
    public void Empty_award_npc_is_found_by_npc_lists(string server)
    {
        Assert.Equal(12473u, AwardNpc(server, award: 0));
        // Назван — верим записи; сдаётся само — NPC не нужен; услуга другого вида — не список заданий
        Assert.Equal(2222u, AwardNpc(server, award: 2222));
        Assert.Equal(0u, AwardNpc(server, award: 0, finish: 0));
        Assert.Equal(0u, AwardNpc(server, award: 0, otherKind: 1));
    }

    // Принимают несколько: кто дал — он же; иначе первый, чьё место известно (у 999999 его нет)
    [Theory]
    [InlineData(2162u, 2162u)]
    [InlineData(0u, 2161u)]
    [InlineData(777u, 2161u)]
    public void Several_npcs_giver_first_then_known_place(uint giver, uint expected)
    {
        var (memory, profile) = Book("comeback136", 0, (999_999, [5948]), (2161, [5948]), (2162, [5948]));

        Assert.Equal(expected, new TurnInReader(memory, new GameRoots(memory, BasePointer, profile), profile).Npc(5948, giver));
    }
}
