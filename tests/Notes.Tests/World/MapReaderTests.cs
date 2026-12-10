using System.Text;
using Notes.Core.Memory;
using Notes.Core.Profiles;
using Notes.Core.World;
using Xunit;

namespace Notes.Tests.World;

/// <summary>Карта перса: номер в мире → таблица карт игры → папка и название (раскладка — как у pwclassic136).</summary>
public class MapReaderTests
{
    private const uint Game = 0x1000;
    private const uint World = 0x2000;
    private const uint Table = 0x3000;
    private static readonly MapOffsets Offsets = new() { Id = 0x94, Table = 0x80, Slots = 0x8C, Folder = 0x8, Name = 0x4 };

    // Две карты в одной ячейке (108 и 11 при 97 ячейках): нужная — вторая в цепочке
    private static MemoryImage Memory(uint mapId)
    {
        var m = new MemoryImage();
        m.WriteUInt32(World + 0x94, mapId);
        m.WriteUInt32(Game + 0x80, Table);
        m.WriteUInt32(Game + 0x8C, 97);
        m.WriteUInt32(Table + 11 * 4, 0x4000);
        Node(m, 0x4000, next: 0x4100, record: 0x5000, id: 11);
        Node(m, 0x4100, next: 0, record: 0x5100, id: 108);
        Record(m, 0x5000, "a11", "Другая");
        Record(m, 0x5100, "a08", "Зеленый курган");
        return m;
    }

    private static void Node(MemoryImage m, uint at, uint next, uint record, uint id)
    {
        m.WriteUInt32(at, next);
        m.WriteUInt32(at + 4, record);
        m.WriteUInt32(at + 8, id);
    }

    private static void Record(MemoryImage m, uint at, string folder, string name)
    {
        m.WriteUInt32(at + 0x8, at + 0x40);
        m.WriteUInt32(at + 0x4, at + 0x80);
        m.WriteBytes(at + 0x40, Encoding.ASCII.GetBytes(folder + "\0"));
        m.WriteBytes(at + 0x80, Encoding.Unicode.GetBytes(name + "\0"));
    }

    [Fact]
    public void FindsMapByIdInChain()
    {
        var map = new MapReader(Memory(108), Offsets).Read(Game, World);

        Assert.Equal(new MapInfo(108, "a08", "Зеленый курган"), map);
    }

    [Fact]
    public void UnknownIdIsNull()
        => Assert.Null(new MapReader(Memory(5), Offsets).Read(Game, World));

    [Fact]
    public void NoOffsetIsNull()
        => Assert.Null(new MapReader(Memory(108), new MapOffsets()).Read(Game, World));
}
