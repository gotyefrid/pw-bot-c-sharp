using System.Collections.Generic;
using System.Text;
using Notes.Core.Memory;
using Notes.Core.Profiles;

namespace Notes.Core.World;

/// <summary>
/// На какой карте перс: номер карты в мире, по нему — папка и название из таблицы карт игры (<see cref="MapOffsets"/>). Таблица
/// не меняется, пока клиент запущен: каждую карту ищем один раз.
/// </summary>
internal sealed class MapReader(IMemory memory, MapOffsets offsets)
{
    // Узел таблицы карт: +0x0 следующий в ячейке, +0x4 запись карты, +0x8 номер
    private const uint NodeRecord = 0x4;
    private const uint NodeId = 0x8;
    private const int MaxChain = 64;
    // Карт в игре около сотни, ячеек 97
    private const uint MaxSlots = 4096;
    private const int MaxFolder = 32;

    private readonly Dictionary<int, MapInfo> _known = [];

    /// <summary>Карта мира <paramref name="world"/>; null — не найдено для сервера или не прочиталось.</summary>
    public MapInfo? Read(uint game, uint world)
    {
        if (offsets.Id == 0 || !memory.TryReadUInt32(world + offsets.Id, out var raw))
            return null;
        var id = (int)raw;
        if (_known.TryGetValue(id, out var known))
            return known;
        // Не нашлась — не запоминаем: таблица бывает ещё не прочитана (загрузка)
        return Find(game, raw) is { } found ? _known[id] = found : null;
    }

    private MapInfo? Find(uint game, uint id)
    {
        if (!memory.TryReadUInt32(game + offsets.Table, out var table) || table == 0
            || !memory.TryReadUInt32(game + offsets.Slots, out var slots) || slots is 0 or > MaxSlots
            || !memory.TryReadUInt32(table + id % slots * 4, out var node))
            return null;
        for (var i = 0; node != 0 && i < MaxChain; i++)
        {
            if (!memory.TryReadUInt32(node + NodeId, out var nodeId) || !memory.TryReadUInt32(node + NodeRecord, out var record))
                return null;
            if (nodeId == id)
                return record != 0 && memory.TryReadUInt32(record + offsets.Folder, out var folder) && Ascii(folder) is { Length: > 0 } name
                    ? new MapInfo((int)id, name, Name(record))
                    : null;
            if (!memory.TryReadUInt32(node, out node))
                return null;
        }
        return null;
    }

    private string? Ascii(uint address)
    {
        var buffer = new byte[MaxFolder];
        if (address == 0 || !memory.TryRead(address, buffer, MaxFolder))
            return null;
        var end = System.Array.IndexOf(buffer, (byte)0);
        return end < 0 ? null : Encoding.ASCII.GetString(buffer, 0, end);
    }

    private string? Name(uint record)
    {
        try
        {
            return offsets.Name != 0 && memory.TryReadUInt32(record + offsets.Name, out var name) && name != 0
                ? memory.ReadUnicodeString(name)
                : null;
        }
        catch (MemoryAccessException)
        {
            return null;
        }
    }
}
