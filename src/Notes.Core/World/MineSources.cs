using System.Collections.Generic;
using System.Linq;
using Notes.Core.Memory;
using Notes.Core.Profiles;

namespace Notes.Core.World;

/// <summary>
/// Откуда брать предметы заданий: ресурсы, места которых знаем (справочник мест — coord_data), и что они дают; ресурсы, которые
/// копаются только со взятым заданием, — по номеру задания.
/// </summary>
public sealed class MineSources(IReadOnlyDictionary<uint, List<uint>> byItem, IReadOnlyDictionary<int, List<uint>> byQuest)
{
    public static MineSources Empty { get; } = new(new Dictionary<uint, List<uint>>(), new Dictionary<int, List<uint>>());

    /// <summary>Ресурсы (tid), которые дают предмет <paramref name="item"/>.</summary>
    public IReadOnlyList<uint> Giving(uint item) => byItem.TryGetValue(item, out var mines) ? mines : [];

    /// <summary>Ресурсы (tid), которые копаются только со взятым заданием <paramref name="quest"/>.</summary>
    public IReadOnlyList<uint> ForQuest(int quest) => byQuest.TryGetValue(quest, out var mines) ? mines : [];

    /// <summary>
    /// Записи ресурсов из справочника игры для видов <paramref name="tids"/> (виды справочника мест): берутся те, что лежат в
    /// списке ресурсов (<see cref="MineEssenceOffsets.Kind"/>). Нет его в профиле — пусто.
    /// </summary>
    public static MineSources Read(IMemory memory, GameRoots roots, ProfileData profile, IEnumerable<int> tids)
    {
        var m = profile.MineEssence;
        var records = new ElementRecords(memory, roots, profile);
        if (m.Kind == 0 || m.Size == 0 || !records.Known)
            return Empty;

        var byItem = new Dictionary<uint, List<uint>>();
        var byQuest = new Dictionary<int, List<uint>>();
        foreach (var tid in tids.Where(t => t > 0).Select(t => (uint)t))
        {
            try
            {
                if (records.Find(tid, out var kind) is not { } address || kind != m.Kind
                    || !MemoryBlock.TryRead(memory, address, (int)m.Size, out var r) || r.UInt32(m.Id) != tid)
                    continue;
                for (var i = 0u; i < m.MaterialSlots; i++)
                {
                    var item = r.UInt32(m.Materials + i * 8);
                    if (item != 0 && r.Float(m.Materials + i * 8 + 4) > 0)
                        Add(byItem, item, tid);
                }
                if (m.Quest != 0 && r.Int32(m.Quest) is var quest and > 0)
                    Add(byQuest, quest, tid);
            }
            catch (MemoryAccessException)
            {
                // Запись не читается — без этого ресурса
            }
        }
        return new MineSources(byItem, byQuest);
    }

    private static void Add<TKey>(Dictionary<TKey, List<uint>> index, TKey key, uint mine)
    {
        if (!index.TryGetValue(key, out var list))
            index[key] = list = [];
        if (!list.Contains(mine))
            list.Add(mine);
    }
}
