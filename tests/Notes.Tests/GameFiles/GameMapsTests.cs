using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Notes.Core.GameFiles;
using Notes.Core.Profiles;
using Notes.Core.World;
using Xunit;

namespace Notes.Tests.GameFiles;

public class GameMapsTests
{
    // Кусок instance.txt нового формата; названия придуманные
    private const string Instance = """
        // Client instance description file
        "Большой мир"
        {
        1		//  ID
        "world"		//  path
        11, 8		  //  row, column
        0
        ""
        {}
        }

        "Волчья нора"
        {
        106
        "a06"
        1, 1
        1
        ""
        {}
        }
        """;

    // Кусок region.clt мира: вход в «нору», ящик внутри мира и комментарии
    private const string WorldRegions = """
        //  Element region file
        version  5
        2

        [trans]
        1  1  0
        -3607.0, 227.0, 5183.0
        10.0, 10.0, 10.0
        0.0, 0.0, 0.0

        [trans]
        106  1  0
        -303.403748, 310.850311, 708.193115
        10.000000, 10.000000, 10.000000
        -385.643005, 334.407990, 327.777008
        """;

    // Подземелье: выход в мир и ловушка на всю карту (упал — вернуло к началу)
    private const string CaveRegions = """
        //  Element region file
        version  5
        2

        [trans]
        1  106  0
        -398.188690, 336.496643, 317.403717
        4.000000, 5.000000, 4.000000
        -275.994995, 301.338989, 725.169006

        [trans]
        106  106  0
        0, 372, 0
        1000, 5, 1000
        -96, 307, 126
        """;

    internal static GameMaps Sample()
        => new(GameMaps.ParseMaps(Instance), GameMaps.ParseTransfers(WorldRegions).Concat(GameMaps.ParseTransfers(CaveRegions)).ToList());

    [Fact]
    public void ReadsMapIdsFoldersAndNames()
    {
        var maps = Sample();

        Assert.Equal(106, maps.Id("a06"));
        Assert.Equal(106, maps.Id("A06"));
        Assert.Equal("world", maps.Folder(1));
        Assert.Equal("Волчья нора", maps.Name(106));
        Assert.Null(maps.Id("a99"));
    }

    [Fact]
    public void ReadsTransferBoxXHeightY()
    {
        var entrance = GameMaps.ParseTransfers(WorldRegions).Single(t => t.To == 106);

        Assert.Equal(1, entrance.From);
        Assert.Equal(new Position(-303.403748f, 310.850311f, 708.193115f), entrance.Center);
        Assert.Equal(new Position(10, 10, 10), entrance.Extents);
        Assert.Equal(new Position(-385.643005f, 334.407990f, 327.777008f), entrance.Target);
        Assert.True(entrance.Holds(new Position(-295, 305, 715)));
        Assert.False(entrance.Holds(new Position(-290, 305, 715)));
        Assert.False(entrance.Holds(new Position(-295, 330, 715)));
    }

    [Fact]
    public void DoorsAreTransfersToOtherMapsNotTrapsOrInnerBoxes()
    {
        var maps = Sample();

        Assert.Equal([106], maps.DoorsOn(1).Select(d => d.To));
        Assert.Equal([1], maps.DoorsOn(106).Select(d => d.To));
    }

    [Fact]
    public void DoorLeadsInAndOut()
    {
        var maps = Sample();

        Assert.Equal(106, maps.Door(1, 106, new Position(0, 0, 0))?.To);
        Assert.Equal(1, maps.Door(106, 1, new Position(0, 0, 0))?.To);
        Assert.Null(maps.Door(1, 1, new Position(0, 0, 0)));
        Assert.Null(maps.Door(1, 107, new Position(0, 0, 0)));
    }

    [Fact]
    public void ChainOfMapsGoesThroughFirstMap()
    {
        // В «курган» (108) из мира не войти — только через «могильник» (102); у могильника два входа — ближний
        var far = new MapTransfer(102, 1, 0, new Position(1669, 242, 1935), new Position(3, 7, 3), default);
        var near = new MapTransfer(102, 1, 0, new Position(100, 242, 100), new Position(3, 7, 3), default);
        var inner = new MapTransfer(108, 102, 0, new Position(75, 223, -21), new Position(5, 5, 5), default);
        var maps = new GameMaps(new Dictionary<int, (string, string)>(), [far, near, inner]);

        Assert.Same(near, maps.Door(1, 108, new Position(0, 0, 0)));
        Assert.Same(inner, maps.Door(102, 108, new Position(0, 0, 0)));
        Assert.Null(maps.Door(108, 1, new Position(0, 0, 0)));
    }

    [Fact]
    public void DoorAboveHostLevelIsNotAWay()
    {
        // Вход в храм — с 60 уровня; второй, далёкий, — всем
        var high = new MapTransfer(131, 1, 60, new Position(10, 0, 10), new Position(5, 5, 5), default);
        var open = new MapTransfer(131, 1, 0, new Position(900, 0, 900), new Position(5, 5, 5), default);
        var maps = new GameMaps(new Dictionary<int, (string, string)>(), [high, open]);

        Assert.Same(high, maps.Door(1, 131, new Position(0, 0, 0), 60));
        Assert.Same(open, maps.Door(1, 131, new Position(0, 0, 0), 41));
        Assert.Same(high, maps.Door(1, 131, new Position(0, 0, 0)));
        Assert.Null(new GameMaps(new Dictionary<int, (string, string)>(), [high]).Door(1, 131, new Position(0, 0, 0), 41));
    }

    [Fact]
    public void RealClientKnowsWolfLairEntranceAndExit()
    {
        var directory = Environment.GetEnvironmentVariable("NOTES_COMEBACK146_DIR") ?? "";
        Assert.SkipUnless(Directory.Exists(directory), "Не задана NOTES_COMEBACK146_DIR — папка element клиента Comeback 1.4.6");

        var maps = GameMaps.Load(directory, new ProfileCatalog().Load("comeback146").Data.GameFiles.Pck);

        Assert.Null(maps.Problem);
        Assert.Equal(106, maps.Id("a06"));
        Assert.NotNull(maps.Door(1, 106, new Position(0, 0, 0)));
        Assert.NotNull(maps.Door(106, 1, new Position(0, 0, 0)));
        // Зеленый курган — через Могильник героя
        Assert.Equal(102, maps.Door(1, 108, new Position(0, 0, 0))?.To);
    }
}
