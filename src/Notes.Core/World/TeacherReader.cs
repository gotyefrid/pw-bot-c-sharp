using System.Collections.Generic;
using System.Linq;
using Notes.Core.GameFiles;
using Notes.Core.Memory;
using Notes.Core.Profiles;

namespace Notes.Core.World;

/// <summary>Учитель скиллов: tid, имя, чему учит и места по картам (номер карты клиента).</summary>
public sealed record SkillTeacher(int Tid, string Name, IReadOnlyCollection<int> Skills, IReadOnlyList<(int Map, Position At)> Places)
{
    /// <summary>Чьей ветви карта учителя: десятка статуса перса (2 — небожители, 3 — маги и демоны); 0 — для всех или не знаем.</summary>
    public int Branch { get; init; }
}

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

    /// <summary>
    /// Все учителя справочника мест на всех картах. NPC без имени — служебные (стоят в пустом углу мира и учат всему сразу), без места —
    /// идти некуда: пропускаем. <paramref name="sameKindAs"/> — tid любого NPC: запись другого вида (моб, вещь) не читаем.
    /// </summary>
    public List<SkillTeacher> All(GuidePoints guide, ShopReader names, int sameKindAs)
    {
        var all = new List<SkillTeacher>();
        try
        {
            if (profile.Teacher.NpcService == 0 || _records.Find((uint)sameKindAs, out var npcKind) is null)
                return all;
            foreach (var tid in guide.AllTids)
            {
                if (_records.Find((uint)tid, out var kind) is not { } record || kind != npcKind || Skills(record) is not { Count: > 0 } skills)
                    continue;
                var places = guide.Everywhere(tid).SelectMany(m => m.Points.Select(at => (m.Map, at))).ToList();
                if (places.Count > 0 && names.Name((uint)tid)?.Trim() is { Length: > 0 } name)
                    all.Add(new SkillTeacher(tid, name, new HashSet<int>(skills), places)
                        { Branch = profile.Teacher.BranchMaps.FirstOrDefault(b => places.All(p => p.Map == b.Value)).Key });
            }
        }
        catch (MemoryAccessException)
        {
            all.Clear();
        }
        return all;
    }
}
