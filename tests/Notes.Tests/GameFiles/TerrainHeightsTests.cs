using System;
using System.IO;
using System.IO.Compression;
using Notes.Core.GameFiles;
using Xunit;

namespace Notes.Tests.GameFiles;

public class TerrainHeightsTests
{
    private const int Grid = 2; // клеток в стороне блока: узлов 3×3

    // .t2bk из одного блока (строка, столбец) с высотами узлов
    internal static byte[] Tile(short row, short column, float[] heights)
    {
        var raw = new byte[heights.Length * 4];
        Buffer.BlockCopy(heights, 0, raw, 0, raw.Length);
        var packed = new MemoryStream();
        packed.WriteByte(0x78);
        packed.WriteByte(0x01);
        using (var deflate = new DeflateStream(packed, CompressionMode.Compress, true))
            deflate.Write(raw, 0, raw.Length);

        var file = new MemoryStream();
        var w = new BinaryWriter(file);
        w.Write(0x54424B42); // BKBT
        w.Write(6);
        w.Write(1);
        w.Write(0);
        w.Write(20); // смещение блока
        w.Write(0x304);
        w.Write(row);
        w.Write(column);
        w.Write(1f);
        w.Write(0);
        w.Write((int)packed.Length);
        w.Write(0);
        w.Write(0);
        w.Write(0);
        w.Write(0);
        w.Write(packed.ToArray());
        return file.ToArray();
    }

    // Карта 8×8 м, блок 4 м (2 клетки по 2 м), квадрат 1024 м — все четыре блока в квадрате 1
    private static TerrainHeights Terrain(byte[] tile) => new(8, 8, 4, Grid, t => t == 1 ? tile : null);

    [Fact]
    public void BusyFileIsNotRememberedAsNoTerrain()
    {
        // Файл квадрата на миг занят клиентом: этот вопрос — «земли нет», но «квадрата нет» не запоминается — следующий читает заново
        float[] h = [10, 11, 12, 20, 21, 22, 30, 31, 32];
        var tile = Tile(0, 1, h);
        var reads = 0;
        var terrain = new TerrainHeights(8, 8, 4, Grid, t => ++reads == 1 ? throw new IOException("занят") : t == 1 ? tile : null);

        Assert.Null(terrain.GroundAt(2, 2));
        Assert.Equal(21, terrain.GroundAt(2, 2)!.Value, 3);
        Assert.Equal(2, reads);
        Assert.Equal(1, terrain.ReadFailures);
    }

    [Fact]
    public void UnparsableTileIsNotAFailure()
    {
        // Плохой формат квадрата — файл не изменится: не сбой чтения (сбой — только занят или нет доступа)
        var terrain = new TerrainHeights(8, 8, 4, Grid, t => t == 1 ? [1, 2, 3] : null);

        Assert.Null(terrain.GroundAt(2, 2));
        Assert.Equal(0, terrain.ReadFailures);
    }

    [Fact]
    public void ReadsHeightsOfBlockNorthRowFirst()
    {
        // Блок в строке 0 (север), столбце 1 (восток): x от 0 до 4, y от 4 до 0
        float[] h = [10, 11, 12, 20, 21, 22, 30, 31, 32];
        var terrain = Terrain(Tile(0, 1, h));

        Assert.Equal(10, terrain.GroundAt(0, 4)!.Value, 3); // северо-запад блока
        Assert.Equal(12, terrain.GroundAt(3.999f, 4)!.Value, 1);
        Assert.Equal(30, terrain.GroundAt(0, 0.001f)!.Value, 1); // юго-запад
        Assert.Equal(21, terrain.GroundAt(2, 2)!.Value, 3); // середина
        Assert.Equal(15.5f, terrain.GroundAt(1, 3)!.Value, 3); // между узлами — по плоскости треугольника
    }

    [Fact]
    public void SaddleCellIsCutAlongNorthWestToSouthEastDiagonal()
    {
        // Клетка x 0…2, y 2…4: северо-запад и юго-восток высокие (4), северо-восток и юго-запад низкие (0)
        float[] h = [4, 0, 0, 0, 4, 0, 0, 0, 0];
        var terrain = Terrain(Tile(0, 1, h));

        // Узлы — точно значения узлов
        Assert.Equal(4, terrain.GroundAt(0, 4)!.Value, 3);
        Assert.Equal(0, terrain.GroundAt(1.999f, 3.999f)!.Value, 1);
        Assert.Equal(0, terrain.GroundAt(0, 2.001f)!.Value, 1);
        Assert.Equal(4, terrain.GroundAt(1.999f, 2.001f)!.Value, 1);
        // Центр — на диагонали сз–юв: среднее высоких, а не среднее четырёх (2)
        Assert.Equal(4, terrain.GroundAt(1, 3)!.Value, 3);
        Assert.Equal(4, terrain.GroundAt(0.5f, 3.5f)!.Value, 3);
        // Вне диагонали — по плоскости треугольника (северо-восточный: 4 − 2 + 1)
        Assert.Equal(3, terrain.GroundAt(1, 3.5f)!.Value, 3);
        // Рёбра — линейно
        Assert.Equal(2, terrain.GroundAt(1, 4)!.Value, 3);
        Assert.Equal(2, terrain.GroundAt(0, 3)!.Value, 3);
        Assert.Equal(2, terrain.GroundAt(1, 2.001f)!.Value, 2);
    }

    [Fact]
    public void NoHeightWhereBlockOrTileIsMissing()
    {
        var terrain = Terrain(Tile(0, 1, new float[9]));
        Assert.Null(terrain.GroundAt(-2, 2)); // блок (0, 0) в файле нет
        Assert.Null(terrain.GroundAt(100, 100)); // за краем карты
        Assert.Equal(0, terrain.ReadFailures); // нет файла квадрата или блока — не сбой чтения
    }

    [Fact]
    public void RejectsUnknownVersion()
    {
        var data = Tile(0, 0, new float[9]);
        data[4] = 5; // 4 и 6 — знаем, 5 — нет
        Assert.Throws<InvalidDataException>(() => TerrainHeights.ReadBlocks(data, Grid));
    }
}
