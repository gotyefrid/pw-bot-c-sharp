using System.Collections.Generic;
using System.Linq;
using Notes.Core.Memory;
using Notes.Core.Profiles;

namespace Notes.Core.World;

/// <summary>Каким скиллам учит NPC — из справочника игры (<see cref="TeacherOffsets"/>); он не меняется, каждого читаем один раз.</summary>
public sealed class TeacherReader(IMemory memory, GameRoots roots, ProfileData profile)
{
    private readonly ElementRecords _records = new(memory, roots, profile);
    private readonly Dictionary<uint, IReadOnlyList<int>?> _byNpc = [];

    /// <summary>Номера скиллов по записи NPC (npc.essence); null — не учитель или не читается.</summary>
    public IReadOnlyList<int>? Skills(uint npcRecord)
    {
        var t = profile.Teacher;
        if (npcRecord == 0 || t.NpcService == 0)
            return null;
        if (_byNpc.TryGetValue(npcRecord, out var known))
            return known;
        try
        {
            var service = memory.ReadUInt32(npcRecord + t.NpcService);
            return _byNpc[npcRecord] = service != 0 && _records.Find(service, out var kind) is { } record && kind == t.ServiceKind
                ? Enumerable.Range(0, (int)t.SkillCount).Select(i => memory.ReadInt32(record + t.Skills + (uint)i * 4)).Where(id => id != 0).ToList()
                : null;
        }
        catch (MemoryAccessException)
        {
            return null;
        }
    }
}
