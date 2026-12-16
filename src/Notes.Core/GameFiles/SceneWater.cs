using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Notes.Core.GameFiles;

/// <summary>
/// Вода карты по файлам клиента. Вода — плоскость на высоте поверхности: где земля ниже неё — вода (у берега мелко, перс идёт
/// по дну, но пета там не призвать), где выше — суша. Область воды покрывает прямоугольник из клеток (обычно 32 м); в клетках без
/// воды поверхности нет.
/// <para>
/// Где какая область — файл сцены element\maps\&lt;карта&gt;\&lt;карта&gt;.ecwld (см. <see cref="SceneTrees"/>): в блоке после деревьев
/// (16 байт на дерево) — ссылки на воду по 8 байт: int номер области и int смещение в файле &lt;карта&gt;.ecbsd
/// (CECSceneBlock::Load 0x8A6940 → 0x8A74B0 → CECScene::LoadWaterArea 0x8A15D0, PW Classic client.exe). Одна область — во многих
/// блоках, берём один раз.
/// </para>
/// <para>
/// .ecbsd (CECScene::OpenBSDFile 0x89FE60): «MOXB» (метка движка), «FDSB», int версия, int сколько файлов, до 4 + 0x48 — заголовок;
/// дальше имена файлов (int длина и байты, «BSData\N.dat»). По смещению из блока — int номер файла и int номер записи. Файл
/// .dat (CECScene::PrepareSubTerrainData 0x8A2270): в конце int — сколько записей, перед ним столько int — смещения записей.
/// </para>
/// <para>
/// Запись — A3DWaterArea::Load (0x9F9220): int версия (0x1000xxxx), int номер, int цвет, float, float, int ширина и int высота
/// в клетках, float сторона клетки, float x, высота поверхности, y центра; с версии 0x10003000 — ещё байт (A3DWaterArea +0x18,
/// в A3DWaterArea::Load читается перед клетками); дальше байт на клетку (не 0 — вода), строками с севера (сверено по рельефу 1.4.6:
/// низкие места — в помеченных клетках так, а не с юга). Пропустить байт — вся вода съезжает на клетку (32 м) на восток.
/// </para>
/// </summary>
public sealed class SceneWater
{
    private const int SceneMagic = 0x45435744;
    private const int BsdMagic = 0x42534446;
    private const int MoxbMagic = 0x42584F4D;
    private const int HeaderSize = 0x74;

    /// <summary>Область воды (номер — как в сцене): клетки строками с севера, в строке с запада; поверхность одна на всю область.</summary>
    public sealed record Area(int Id, float MinX, float MinY, float Cell, int Columns, int Rows, float Surface, byte[] Cells)
    {
        public float MaxX => MinX + Columns * Cell;
        public float MaxY => MinY + Rows * Cell;

        /// <summary>В клетке точки есть вода (на высоту земли не смотрим).</summary>
        public bool Covers(float x, float y)
        {
            var column = (int)Math.Floor((x - MinX) / Cell);
            var row = (int)Math.Floor((MaxY - y) / Cell);
            return column >= 0 && row >= 0 && column < Columns && row < Rows && Cells[row * Columns + column] != 0;
        }
    }

    private readonly List<Area> _areas;

    // Области по квадратам IndexCell м (номер квадрата от _indexX, _indexY): поверхность в точке спрашивает путь по земле на каждом
    // шаге, а областей в городе — сотня
    private const float IndexCell = 64f;
    private readonly float _indexX, _indexY;
    private readonly int _indexColumns, _indexRows;
    private readonly List<Area>?[] _index = [];

    private SceneWater(List<Area> areas)
    {
        _areas = areas;
        if (areas.Count == 0)
            return;
        _indexX = areas.Min(a => a.MinX);
        _indexY = areas.Min(a => a.MinY);
        _indexColumns = IndexAt(areas.Max(a => a.MaxX), _indexX) + 1;
        _indexRows = IndexAt(areas.Max(a => a.MaxY), _indexY) + 1;
        _index = new List<Area>?[_indexColumns * _indexRows];
        foreach (var area in areas)
            for (var i = IndexAt(area.MinX, _indexX); i <= IndexAt(area.MaxX, _indexX); i++)
                for (var j = IndexAt(area.MinY, _indexY); j <= IndexAt(area.MaxY, _indexY); j++)
                    (_index[i * _indexRows + j] ??= []).Add(area);
    }

    private static int IndexAt(float v, float origin) => (int)Math.Floor((v - origin) / IndexCell);

    public IReadOnlyList<Area> Areas => _areas;

    /// <summary>
    /// Сбой доступа к файлам воды (заняты, нет доступа): при повторе прочитаются, воды пока не знаем. Нет файлов и неразборчивый
    /// формат (<see cref="None"/>) — не сбой.
    /// </summary>
    public bool ReadFailed { get; private init; }

    /// <summary>Пусто: воды не знаем (нет файлов) — везде суша, как раньше.</summary>
    public static SceneWater None { get; } = new([]);

    /// <summary>Высота поверхности воды над точкой; null — здесь воды нет (не смотрим и на землю: см. <see cref="Depth"/>).</summary>
    public float? SurfaceAt(float x, float y)
    {
        float? best = null;
        int i = IndexAt(x, _indexX), j = IndexAt(y, _indexY);
        if (i < 0 || j < 0 || i >= _indexColumns || j >= _indexRows || _index[i * _indexRows + j] is not { } areas)
            return null;
        foreach (var area in areas)
            if (x >= area.MinX && x < area.MaxX && y >= area.MinY && y < area.MaxY && area.Covers(x, y)
                && (best is null || area.Surface > best))
                best = area.Surface;
        return best;
    }

    /// <summary>Глубина воды над землёй <paramref name="ground"/>; 0 — суша (воды нет или земля выше поверхности).</summary>
    public float Depth(float x, float y, float ground) => SurfaceAt(x, y) is { } surface && surface > ground ? surface - ground : 0;

    /// <summary>Вода карты из папки игры (element); нет файлов — <see cref="None"/> и причина.</summary>
    public static SceneWater Load(string gameDirectory, string map, out string? problem)
    {
        var folder = Path.Combine(gameDirectory, "maps", map);
        var scenePath = Path.Combine(folder, map + ".ecwld");
        var bsdPath = Path.Combine(folder, map + ".ecbsd");
        if (!File.Exists(scenePath) || !File.Exists(bsdPath))
        {
            problem = $"Нет {(File.Exists(scenePath) ? bsdPath : scenePath)} — воду не знаем";
            return None;
        }

        try
        {
            var files = new Dictionary<int, (byte[] Data, int[] Offsets)?>();
            var bsd = ReadShared(bsdPath);
            var names = BsdFiles(bsd);
            (byte[] Data, int[] Offsets)? File(int index)
            {
                if (files.TryGetValue(index, out var have))
                    return have;
                var path = index >= 0 && index < names.Count ? Path.Combine(folder, names[index].Replace('\\', Path.DirectorySeparatorChar)) : null;
                var loaded = path is not null && System.IO.File.Exists(path) ? Records(ReadShared(path)) : ((byte[], int[])?)null;
                files[index] = loaded;
                return loaded;
            }

            var areas = new List<Area>();
            foreach (var (id, at) in References(ReadShared(scenePath)))
            {
                if (at < 0 || at + 8 > bsd.Length)
                    continue;
                if (File(BitConverter.ToInt32(bsd, at)) is not { } file)
                    continue;
                var record = BitConverter.ToInt32(bsd, at + 4);
                if (record >= 0 && record < file.Offsets.Length && ReadArea(file.Data, file.Offsets[record], id) is { } area)
                    areas.Add(area);
            }

            problem = null;
            return new SceneWater(areas);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            problem = $"Вода {map} не прочитана — {e.Message}";
            return new SceneWater([]) { ReadFailed = true };
        }
        catch (Exception e) when (e is InvalidDataException or ArgumentException)
        {
            problem = $"Вода {map} не прочитана — {e.Message}";
            return None;
        }
    }

    /// <summary>Только области, что задевают прямоугольник мира (путь ищется в своём квадрате — областей там обычно 0–3).</summary>
    public SceneWater Within(float minX, float minY, float maxX, float maxY)
        => new(_areas.Where(a => a.MaxX > minX && a.MinX < maxX && a.MaxY > minY && a.MinY < maxY).ToList());

    /// <summary>Из областей (проверки без файлов).</summary>
    public static SceneWater Of(IEnumerable<Area> areas) => new(areas.ToList());

    // Ссылки на воду во всех блоках сцены: номер области → смещение в .ecbsd (одна область — во многих блоках)
    internal static IReadOnlyList<(int Id, int At)> References(byte[] scene)
    {
        if (scene.Length < HeaderSize || BitConverter.ToInt32(scene, 0) != SceneMagic)
            throw new InvalidDataException("не файл сцены .ecwld (нет «DWCE»)");
        var version = BitConverter.ToInt32(scene, 4);
        // Ссылка «файл .dat и запись» — с версии 7; раньше вода лежала в самой сцене
        if (version is < 7 or > 12)
            throw new InvalidDataException($"версия сцены {version} (воду знаем у 7…12)");
        var blocks = BitConverter.ToInt32(scene, 0x18);
        if (blocks < 0 || HeaderSize + blocks * 4L > scene.Length)
            throw new InvalidDataException("сцена .ecwld: не сходится число блоков");
        var counts = version >= 9 ? 10 : 9;
        var seen = new HashSet<int>();
        var result = new List<(int, int)>();
        for (var b = 0; b < blocks; b++)
        {
            var at = BitConverter.ToInt32(scene, HeaderSize + b * 4);
            if (at <= 0 || at + 4 * (1 + counts) > scene.Length)
                continue;
            var trees = BitConverter.ToInt32(scene, at + 4);
            var water = BitConverter.ToInt32(scene, at + 8);
            var first = at + 4 * (1 + counts) + trees * 16L;
            if (trees < 0 || water <= 0 || first + water * 8L > scene.Length)
                continue;
            for (var i = 0; i < water; i++)
            {
                var p = (int)first + i * 8;
                var id = BitConverter.ToInt32(scene, p);
                if (seen.Add(id))
                    result.Add((id, BitConverter.ToInt32(scene, p + 4)));
            }
        }

        return result;
    }

    // Имена файлов .dat из .ecbsd
    internal static IReadOnlyList<string> BsdFiles(byte[] bsd)
    {
        var start = bsd.Length >= 4 && BitConverter.ToInt32(bsd, 0) == MoxbMagic ? 4 : 0;
        if (bsd.Length < start + 0x48 || BitConverter.ToInt32(bsd, start) != BsdMagic)
            throw new InvalidDataException("не файл .ecbsd (нет «FDSB»)");
        var count = BitConverter.ToInt32(bsd, start + 8);
        if (count is < 0 or > 10000)
            throw new InvalidDataException($".ecbsd: файлов {count}");
        var names = new List<string>(count);
        var at = start + 0x48;
        for (var i = 0; i < count; i++)
        {
            var length = at + 4 <= bsd.Length ? BitConverter.ToInt32(bsd, at) : -1;
            if (length < 0 || at + 4 + length > bsd.Length)
                throw new InvalidDataException(".ecbsd: имя файла обрывается");
            names.Add(PckArchive.Gbk.GetString(bsd, at + 4, length));
            at += 4 + length;
        }

        return names;
    }

    // Файл .dat: смещения записей — в конце (перед последним int — сколько их)
    private static (byte[], int[])? Records(byte[] data)
    {
        if (data.Length < 4)
            return null;
        var count = BitConverter.ToInt32(data, data.Length - 4);
        if (count < 0 || 4 + count * 4L > data.Length)
            return null;
        var offsets = new int[count];
        Buffer.BlockCopy(data, data.Length - 4 - count * 4, offsets, 0, count * 4);
        return (data, offsets);
    }

    internal static Area? ReadArea(byte[] data, int at, int id)
    {
        const int Header = 4 * 5 + 4 * 3 + 4 * 3;
        if (at < 0 || at + Header + 1 > data.Length || (BitConverter.ToUInt32(data, at) >> 24) != 0x10)
            return null;
        // С версии 0x10003000 перед клетками — байт A3DWaterArea +0x18 (что это, не важно: клетки — после него)
        var cellsAt = Header + (BitConverter.ToUInt32(data, at) >= 0x10003000 ? 1 : 0);
        var columns = BitConverter.ToInt32(data, at + 20);
        var rows = BitConverter.ToInt32(data, at + 24);
        var cell = BitConverter.ToSingle(data, at + 28);
        var x = BitConverter.ToSingle(data, at + 32);
        var surface = BitConverter.ToSingle(data, at + 36);
        var y = BitConverter.ToSingle(data, at + 40);
        if (columns is <= 0 or > 4096 || rows is <= 0 or > 4096 || cell <= 0 || at + cellsAt + (long)columns * rows > data.Length)
            return null;
        var cells = new byte[columns * rows];
        Buffer.BlockCopy(data, at + cellsAt, cells, 0, cells.Length);
        return new Area(id, x - columns * cell / 2, y - rows * cell / 2, cell, columns, rows, surface, cells);
    }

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
