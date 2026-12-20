using System;
using System.Collections.Generic;
using Notes.Core.Memory;
using Notes.Core.Profiles;

namespace Notes.Core.World;

/// <summary>
/// Записи справочника игры (elements.data в памяти клиента) по номеру: вещи, NPC, услуги NPC. Раскладка поиска —
/// <see cref="ElementDataOffsets"/>; в записи лежит то же, что в файле.
/// </summary>
public sealed class ElementRecords(IMemory memory, GameRoots roots, ProfileData profile)
{
    private const int MaxChain = 64;

    /// <summary>Есть ли справочник в профиле.</summary>
    public bool Known => profile.ElementData.Manager != 0;

    /// <summary>
    /// Адрес записи с номером <paramref name="key"/> и её вид (<paramref name="kind"/> — номер списка справочника: оружие,
    /// броня, услуга NPC…); null — нет такой. Чтение памяти может бросить <see cref="MemoryAccessException"/>.
    /// </summary>
    public uint? Find(uint key, out uint kind)
    {
        var e = profile.ElementData;
        kind = 0;
        if (e.Manager == 0)
            return null;
        var manager = memory.ReadUInt32(roots.Base() + e.Manager);
        var table = manager + e.Table;
        var buckets = memory.ReadUInt32(table + e.BucketCount);
        if (manager == 0 || buckets == 0)
            return null;
        var node = memory.ReadUInt32(memory.ReadUInt32(table + e.Buckets) + key % buckets * 4);
        for (var i = 0; node != 0 && i < MaxChain; i++, node = memory.ReadUInt32(node))
        {
            if (memory.ReadUInt32(node + e.NodeKey) != key)
                continue;
            kind = memory.ReadUInt32(node + e.NodeKind);
            var slot = memory.ReadUInt32(node + e.NodeSlot);
            var records = memory.ReadUInt32(memory.ReadUInt32(manager + e.Records) + kind * 4);
            var size = memory.ReadUInt32(memory.ReadUInt32(manager + e.RecordSizes) + kind * 4);
            return records + slot * size;
        }
        return null;
    }

    /// <summary>
    /// Номера всех записей вида <paramref name="kind"/> — обходом всей таблицы поиска (долго: десятки тысяч чтений, звать раз на
    /// подключение). Чтение памяти может бросить <see cref="MemoryAccessException"/>.
    /// </summary>
    public List<uint> Keys(uint kind)
    {
        var e = profile.ElementData;
        var keys = new List<uint>();
        if (e.Manager == 0)
            return keys;
        var manager = memory.ReadUInt32(roots.Base() + e.Manager);
        var table = manager + e.Table;
        var buckets = memory.ReadUInt32(table + e.BucketCount);
        if (manager == 0 || buckets == 0)
            return keys;
        var first = MemoryBlock.Read(memory, memory.ReadUInt32(table + e.Buckets), (int)buckets * 4);
        var nodeSize = (int)Math.Max(e.NodeKey, e.NodeKind) + 4;
        for (uint b = 0; b < buckets; b++)
        {
            var node = first.UInt32(b * 4);
            for (var i = 0; node != 0 && i < MaxChain; i++)
            {
                var n = MemoryBlock.Read(memory, node, nodeSize);
                if (n.UInt32(e.NodeKind) == kind)
                    keys.Add(n.UInt32(e.NodeKey));
                node = n.UInt32(0);
            }
        }
        return keys;
    }

    /// <summary>Размер записи вида <paramref name="kind"/>; 0 — не читается.</summary>
    public uint SizeOf(uint kind)
    {
        var e = profile.ElementData;
        if (e.Manager == 0)
            return 0;
        var manager = memory.ReadUInt32(roots.Base() + e.Manager);
        return manager == 0 ? 0 : memory.ReadUInt32(memory.ReadUInt32(manager + e.RecordSizes) + kind * 4);
    }
}
