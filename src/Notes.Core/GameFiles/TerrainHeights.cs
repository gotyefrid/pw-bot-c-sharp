using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Threading;

namespace Notes.Core.GameFiles;

/// <summary>
/// Рельеф (высота земли) из файлов клиента: element\maps\&lt;карта&gt;\&lt;карта&gt;.trn2 (описание) и &lt;карта&gt;_N.t2bk (квадраты
/// 1024 м, N — как у папок litmodels: с северо-запада, с 1). Рельеф есть на всех квадратах, в отличие от карты проходимости.
/// <para>
/// .trn2 («2NRT», версия): +8 ширина, +0xC высота карты (float, м), +0x10 сторона блока (float, 64 м), +0x14 клеток в стороне блока
/// (32), +0x1C строк блоков, +0x20 столбцов блоков, +0x44 шаг сетки (float, 2 м). Центр карты — точка (0, 0) мира.
/// </para>
/// <para>
/// .t2bk («BKBT», int версия 6 или 4): int число блоков, int (неизвестно), смещения блоков (int). Блок: int флаги, short строка и
/// short столбец блока во всей карте (строки с севера, столбцы с запада), float, int, 5 int (в версии 4 — 4) — размеры сжатых
/// (zlib) потоков, затем потоки.
/// Поток 0 — высоты: (клеток+1)² float, строка 0 — северный край блока, столбец 0 — западный. Проверено 30.11 на Comeback 1.4.6:
/// высота земли совпала с высотой четырёх записанных наземных точек (до 0,3 м).
/// </para>
/// </summary>
public sealed class TerrainHeights
{
    private const int TrnMagic = 0x54524E32; // «2NRT»
    private const int BlockMagic = 0x54424B42; // «BKBT»
    private const int BlockHeader = 36;

    private readonly Func<int, byte[]?> _readTile;
    // Высоты — недавние квадраты (на 4 бота в разных местах по 2×2 и запас): остальные забываем, понадобятся — прочитаем снова
    private readonly TileCache<IReadOnlyDictionary<(int Row, int Column), float[]>> _tiles = new(24);
    // Чтение квадрата — одним делегатом на всё время: высоту спрашивают миллионы раз за путь, новый делегат на вопрос — мусор для GC
    private readonly Func<int, IReadOnlyDictionary<(int Row, int Column), float[]>> _read;

    public TerrainHeights(float width, float height, float blockSize, int blockGrid, Func<int, byte[]?> readTile)
    {
        Width = width;
        Height = height;
        BlockSize = blockSize;
        BlockGrid = blockGrid;
        _readTile = readTile;
        _read = ReadTile;
        BlockRows = (int)Math.Round(height / blockSize);
        BlockColumns = (int)Math.Round(width / blockSize);
        BlocksPerTile = (int)Math.Round(SceneObstacles.TileSize / blockSize);
    }

    public float Width { get; }
    public float Height { get; }
    public float BlockSize { get; }
    public int BlockGrid { get; }
    public int BlockRows { get; }
    public int BlockColumns { get; }
    public int BlocksPerTile { get; }
    public int TileColumns => BlockColumns / BlocksPerTile;
    public int TileRows => BlockRows / BlocksPerTile;
    public float Cell => BlockSize / BlockGrid;

    private int _readFailures;

    /// <summary>
    /// Сколько раз квадрат не прочитался из-за сбоя доступа (файл занят, нет доступа): при повторе прочитается. Нет файла квадрата и
    /// плохой формат (файл не изменится) — не сбой.
    /// </summary>
    public int ReadFailures => Volatile.Read(ref _readFailures);

    /// <summary>Рельеф карты из папки игры (element); null и причина — нет файлов или формат не тот.</summary>
    public static TerrainHeights? Load(string gameDirectory, string map, out string? problem)
    {
        var folder = Path.Combine(gameDirectory, "maps", map);
        var trn = Path.Combine(folder, map + ".trn2");
        try
        {
            var terrain = ReadDescription(ReadShared(trn), tile =>
            {
                var path = Path.Combine(folder, $"{map}_{tile}.t2bk");
                return File.Exists(path) ? ReadShared(path) : null;
            });
            problem = null;
            return terrain;
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            problem = $"Рельеф {map} не прочитан — {e.Message}";
            return null;
        }
    }

    internal static TerrainHeights ReadDescription(byte[] trn, Func<int, byte[]?> readTile)
    {
        if (trn.Length < 0x48 || BitConverter.ToInt32(trn, 0) != TrnMagic)
            throw new InvalidDataException("Не файл рельефа .trn2 (нет «2NRT» в начале)");
        var blockSize = BitConverter.ToSingle(trn, 0x10);
        var blockGrid = BitConverter.ToInt32(trn, 0x14);
        if (blockSize <= 0 || blockGrid <= 0 || blockGrid > 256)
            throw new InvalidDataException($"Непонятный размер блока рельефа: {blockSize} м, клеток {blockGrid}");
        return new TerrainHeights(BitConverter.ToSingle(trn, 8), BitConverter.ToSingle(trn, 12), blockSize, blockGrid, readTile);
    }

    /// <summary>Границы квадрата карты по номеру (как у папок litmodels: с северо-запада, с 1).</summary>
    public static (float MinX, float MinY, float MaxX, float MaxY) TileBounds(int tile, int rows, int columns)
    {
        var row = (tile - 1) / columns;
        var column = (tile - 1) % columns;
        var minX = column * SceneObstacles.TileSize - columns * SceneObstacles.TileSize / 2f;
        var minY = (rows - row - 1) * SceneObstacles.TileSize - rows * SceneObstacles.TileSize / 2f;
        return (minX, minY, minX + SceneObstacles.TileSize, minY + SceneObstacles.TileSize);
    }

    /// <summary>Номер квадрата (с 1) по точке мира; null — за краем карты.</summary>
    public int? TileAt(float x, float y)
    {
        var (row, column) = BlockAt(x, y);
        if (row < 0 || column < 0 || row >= BlockRows || column >= BlockColumns)
            return null;
        return row / BlocksPerTile * TileColumns + column / BlocksPerTile + 1;
    }

    /// <summary>Высота земли в точке (между узлами сетки — по треугольнику плоскости, диагональ северо-запад → юго-восток); null — за краем карты или квадрата нет.</summary>
    public float? GroundAt(float x, float y)
    {
        var (row, column) = BlockAt(x, y);
        // Прошлый блок этого потока: путь спрашивает высоту миллионы раз подряд в одном месте, а словари квадратов и счётчик их
        // свежести (общий для всех потоков) — заметная доля времени. Квадрат освежается, когда поток переходит в другой блок
        float[] h;
        var last = _last ??= new LastBlock();
        if (ReferenceEquals(last.Owner, this) && last.Row == row && last.Column == column)
        {
            h = last.Heights!;
        }
        else if (ReferenceEquals(last.Owner2, this) && last.Row2 == row && last.Column2 == column)
        {
            // Блок перед прошлым: у границы блоков крутизна склона спрашивает высоты то по одну, то по другую сторону
            h = last.Heights2!;
            last.Swap();
        }
        else
        {
            if (TileAt(x, y) is not { } tile || Tile(tile) is not { } blocks || !blocks.TryGetValue((row, column), out h))
                return null;
            last.Swap();
            (last.Owner, last.Row, last.Column, last.Heights) = (this, row, column, h);
        }

        var n = BlockGrid + 1;
        var fx = (x + Width / 2 - column * BlockSize) / Cell;
        var fy = (Height / 2 - y - row * BlockSize) / Cell;
        var i = Math.Min((int)fy, BlockGrid - 1);
        var j = Math.Min((int)fx, BlockGrid - 1);
        var u = fx - j;
        var v = fy - i;
        var h00 = h[i * n + j];
        var h01 = h[i * n + j + 1];
        var h10 = h[(i + 1) * n + j];
        var h11 = h[(i + 1) * n + j + 1];
        // Клетка — два треугольника по диагонали северо-запад (h00) → юго-восток (h11), как режет игра; на седловине двулинейно — не то
        return u >= v ? h00 + u * (h01 - h00) + v * (h11 - h01) : h00 + v * (h10 - h00) + u * (h11 - h10);
    }

    [ThreadStatic] private static LastBlock? _last;

    // Два последних блока потока (свой у каждого потока — без замков; меняется на месте — без выделения памяти на каждый переход)
    private sealed class LastBlock
    {
        public TerrainHeights? Owner, Owner2;
        public int Row, Column, Row2, Column2;
        public float[]? Heights, Heights2;

        public void Swap()
        {
            (Owner, Owner2) = (Owner2, Owner);
            (Row, Row2) = (Row2, Row);
            (Column, Column2) = (Column2, Column);
            (Heights, Heights2) = (Heights2, Heights);
        }
    }

    /// <summary>Прочитан ли квадрат (или его нет — тогда тоже «готов»): чтение — пара десятков мс, лучше заранее.</summary>
    public bool Loaded(int tile) => _tiles.Contains(tile);

    /// <summary>Квадраты, которые задевает прямоугольник.</summary>
    public IEnumerable<int> TilesIn(float minX, float minY, float maxX, float maxY)
    {
        var (top, left) = BlockAt(minX, maxY);
        var (bottom, right) = BlockAt(maxX, minY);
        for (var row = Math.Max(0, top) / BlocksPerTile; row <= Math.Min(BlockRows - 1, bottom) / BlocksPerTile; row++)
            for (var column = Math.Max(0, left) / BlocksPerTile; column <= Math.Min(BlockColumns - 1, right) / BlocksPerTile; column++)
                yield return row * TileColumns + column + 1;
    }

    /// <summary>
    /// Прочитать квадрат сейчас (в этом потоке); не прочитался — квадрат без рельефа. Сбой доступа к файлу (занят клиентом) не
    /// запоминается: следующий вопрос читает снова; плохой формат — запоминается (файл не изменится).
    /// </summary>
    public IReadOnlyDictionary<(int Row, int Column), float[]>? Tile(int tile)
    {
        IReadOnlyDictionary<(int Row, int Column), float[]> blocks;
        try
        {
            blocks = _tiles.GetOrAdd(tile, _read);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Interlocked.Increment(ref _readFailures);
            return null;
        }
        return blocks.Count == 0 ? null : blocks;
    }

    private IReadOnlyDictionary<(int Row, int Column), float[]> ReadTile(int tile)
    {
        try
        {
            return _readTile(tile) is { } data ? ReadBlocks(data, BlockGrid) : new Dictionary<(int, int), float[]>();
        }
        catch (InvalidDataException)
        {
            return new Dictionary<(int, int), float[]>();
        }
    }

    /// <summary>Блоки квадрата .t2bk: (строка, столбец во всей карте) → высоты узлов.</summary>
    internal static IReadOnlyDictionary<(int Row, int Column), float[]> ReadBlocks(byte[] data, int blockGrid)
    {
        if (data.Length < 16 || BitConverter.ToInt32(data, 0) != BlockMagic)
            throw new InvalidDataException("Не файл блоков рельефа .t2bk (нет «BKBT» в начале)");
        var version = BitConverter.ToInt32(data, 4);
        // Версия 6 (Comeback 1.4.6) — 5 сжатых потоков в заголовке блока, 4 (Comeback 1.3.6, PW Classic) — 4; высоты — первый в обеих
        if (version is not (4 or 6))
            throw new InvalidDataException($"Версия блоков рельефа {version} — разобраны только 4 и 6");
        var header = version == 6 ? BlockHeader : BlockHeader - 4;
        var count = BitConverter.ToInt32(data, 8);
        if (count < 0 || 16 + count * 4 > data.Length)
            throw new InvalidDataException($"Непонятное число блоков рельефа: {count}");

        var nodes = (blockGrid + 1) * (blockGrid + 1);
        var result = new Dictionary<(int, int), float[]>(count);
        for (var b = 0; b < count; b++)
        {
            var at = BitConverter.ToInt32(data, 16 + b * 4);
            if (at < 0 || at + header > data.Length)
                throw new InvalidDataException($"Блок рельефа {b} за концом файла");
            var row = BitConverter.ToInt16(data, at + 4);
            var column = BitConverter.ToInt16(data, at + 6);
            var packed = BitConverter.ToInt32(data, at + 16);
            if (packed <= 2 || at + header + packed > data.Length)
                throw new InvalidDataException($"Блок рельефа {b}: непонятный размер высот {packed}");

            // zlib: 2 байта заголовка, дальше deflate
            using var input = new MemoryStream(data, at + header + 2, packed - 2);
            using var inflate = new DeflateStream(input, CompressionMode.Decompress);
            var raw = new byte[nodes * 4];
            var read = 0;
            while (read < raw.Length && inflate.Read(raw, read, raw.Length - read) is var n and > 0)
                read += n;
            if (read < raw.Length)
                throw new InvalidDataException($"Блок рельефа {b}: высот меньше, чем нужно");
            var heights = new float[nodes];
            Buffer.BlockCopy(raw, 0, heights, 0, raw.Length);
            result[(row, column)] = heights;
        }
        return result;
    }

    private (int Row, int Column) BlockAt(float x, float y)
        => ((int)Math.Floor((Height / 2 - y) / BlockSize), (int)Math.Floor((x + Width / 2) / BlockSize));

    // Файлы держит клиент — читаем, не мешая ему
    private static byte[] ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var data = new byte[stream.Length];
        var read = 0;
        while (read < data.Length && stream.Read(data, read, data.Length - read) is var n and > 0)
            read += n;
        return data;
    }
}
