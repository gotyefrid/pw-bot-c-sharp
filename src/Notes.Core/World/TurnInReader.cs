using System.Collections.Generic;
using System.Linq;
using Notes.Core.GameFiles;
using Notes.Core.Memory;
using Notes.Core.Profiles;

namespace Notes.Core.World;

/// <summary>
/// Кто принимает задание — по спискам «сдать задание» всех NPC справочника игры (<see cref="TurnInOffsets"/>): сервер верит им, а номер
/// NPC в самой записи задания бывает пуст. Справочник не меняется — обходим его один раз, при первом таком задании.
/// </summary>
public sealed class TurnInReader(IMemory memory, GameRoots roots, ProfileData profile)
{
    private readonly ElementRecords _records = new(memory, roots, profile);
    private Dictionary<int, List<uint>>? _byQuest;

    /// <summary>
    /// NPC (tid), который принимает задание <paramref name="quest"/>; 0 — никто или не знаем. Принимают несколько — тот, кто его дал
    /// (<paramref name="giver"/>), иначе первый, чьё место в мире известно.
    /// </summary>
    public uint Npc(int quest, uint giver)
    {
        if (profile.TurnIn.NpcService == 0 || !(_byQuest ?? Read()).TryGetValue(quest, out var npcs))
            return 0;
        if (npcs.Count == 1 || npcs.Contains(giver))
            return npcs.Count == 1 ? npcs[0] : giver;
        // shortcut: не ближайший к персонажу, понадобится — выбирать по его месту в QuestPlaces
        var guide = GuidePoints.BuiltIn;
        return npcs.FirstOrDefault(n => guide.Of((int)n).Count > 0) is var known and not 0 ? known : npcs[0];
    }

    private Dictionary<int, List<uint>> Read()
    {
        var t = profile.TurnIn;
        var result = new Dictionary<int, List<uint>>();
        try
        {
            foreach (var npc in _records.Keys(t.NpcKind))
            {
                if (_records.Find(npc, out _) is not { } record || memory.ReadUInt32(record + t.NpcService) is not (not 0 and var service)
                    || _records.Find(service, out var kind) is not { } list || kind != t.ServiceKind)
                    continue;
                var quests = MemoryBlock.Read(memory, list + t.Quests, (int)t.QuestCount * 4);
                for (var i = 0u; i < t.QuestCount; i++)
                    if (quests.Int32(i * 4) is > 0 and var quest)
                    {
                        if (!result.TryGetValue(quest, out var npcs))
                            result[quest] = npcs = [];
                        npcs.Add(npc);
                    }
            }
        }
        catch (MemoryAccessException)
        {
            // Справочник ещё грузится — прочтём в другой раз
            return [];
        }
        return result.Count == 0 ? result : _byQuest = result;
    }
}
