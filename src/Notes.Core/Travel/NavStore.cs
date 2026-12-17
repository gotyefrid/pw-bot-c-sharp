using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;
using Notes.Core.GameFiles;
using Notes.Core.Resources;
using Notes.Core.Settings;

namespace Notes.Core.Travel;

/// <summary>
/// Склад сеток на диске, в явном виде: <c>&lt;корень&gt;\&lt;сервер&gt;\&lt;карта&gt;\&lt;квадрат&gt;\&lt;часть&gt;.bin</c> и
/// <c>index.json</c> в папке карты — что готово по частям, когда, размер, версия формата, отпечаток. Корень —
/// %AppData%\Notes\navmesh (переменная NOTES_NAVMESH_DIR — другой, для опытов).
/// <para>
/// Файл части (little-endian): «NNAV», int версия формата, строка параметров постройки (JSON <see cref="NavSettings"/>), строка
/// отпечатка файлов игры, int квадрат, int часть, int кусков, на кусок — int x, int y, int слоёв и слои (int длина, сжатый слой
/// TileCache); int переходов, на переход — байт вида, байт признаков (<see cref="NavLinkFlags"/>) и 7 float (откуда x, h, y; куда x,
/// h, y; радиус). Строки — как у BinaryWriter.
/// </para>
/// <para>
/// Тела квадрата для Местности — <c>&lt;квадрат&gt;\bodies.bin</c>: «NBOD», int версия, строка отпечатка, int квадрат, int тел, на
/// тело — 6 float коробки (min x, h, y; max x, h, y), байт вида, байт «трос», int плоскостей и по 4 float на плоскость (nx, nh, ny, d).
/// </para>
/// Не совпали версия, параметры или отпечаток — часть считается непостроенной. Пишет только строитель: часть — атомарно
/// (временный файл → подмена), index.json — под своим замком; квадрат строит один процесс (замок квадрата).
/// </summary>
public sealed class NavStore(string root)
{
    /// <summary>
    /// Версия формата файла части: меняется формат, смысл слоёв (виды пола) или поиск переходов (константы <c>NavLinkFinder</c>, <c>NavSlopeLinks</c>) — +1,
    /// старые части перестроятся.
    /// </summary>
    public const int FormatVersion = 11;

    // Части версии 10 построены без нарезки слоёв по высоте: в них, где слой не влез в байт высоты, дыра (ошибка куска). Такие
    // части перестроятся, а части без ошибок — те же, что дала бы версия 11, их принимаем (перестраивать весь склад долго)
    private const int CleanFromVersion = 10;

    private const string Magic = "NNAV";
    private const string BodiesMagic = "NBOD";
    private const int BodiesVersion = 4;
    private const string IndexFile = "index.json";

    /// <summary>Замок постройки, не обновлявшийся дольше, — брошен (строитель освежает его после каждой части).</summary>
    public static readonly TimeSpan BuildStale = TimeSpan.FromMinutes(10);

    private static readonly JsonSerializerSettings Json = new()
    {
        ContractResolver = new CamelCasePropertyNamesContractResolver(),
        Formatting = Formatting.Indented,
    };

    public string Root { get; } = root;

    /// <summary>Склад по умолчанию: %AppData%\Notes\navmesh или папка из NOTES_NAVMESH_DIR.</summary>
    public static string DefaultRoot
        => Environment.GetEnvironmentVariable("NOTES_NAVMESH_DIR") is { Length: > 0 } dir
            ? dir
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), SharedFolder.Name, "navmesh");

    public string MapFolder(string server, string map) => Path.Combine(Root, server, map);

    public string PartPath(string server, string map, int quad, int part)
        => Path.Combine(MapFolder(server, map), quad.ToString(CultureInfo.InvariantCulture), part.ToString(CultureInfo.InvariantCulture) + ".bin");

    public string BodiesPath(string server, string map, int quad)
        => Path.Combine(MapFolder(server, map), quad.ToString(CultureInfo.InvariantCulture), "bodies.bin");

    /// <summary>Записать тела квадрата для Местности (свои и заходящие от соседей) атомарно; размер файла.</summary>
    public long WriteBodies(string server, string map, int quad, IReadOnlyList<ConvexBrush> bodies, string fingerprint)
    {
        var path = BodiesPath(server, map, quad);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = $"{path}.{System.Diagnostics.Process.GetCurrentProcess().Id}.tmp";
        using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        using (var w = new BinaryWriter(new BufferedStream(stream), Encoding.UTF8))
        {
            w.Write(Encoding.ASCII.GetBytes(BodiesMagic));
            w.Write(BodiesVersion);
            w.Write(fingerprint);
            w.Write(quad);
            w.Write(bodies.Count);
            foreach (var b in bodies)
            {
                foreach (var f in new[] { b.MinX, b.MinHeight, b.MinY, b.MaxX, b.MaxHeight, b.MaxY })
                    w.Write(f);
                w.Write((byte)b.Kind);
                w.Write(b.Wire);
                w.Write(b.Planes.Count);
                foreach (var p in b.Planes)
                {
                    w.Write(p.NX);
                    w.Write(p.NH);
                    w.Write(p.NY);
                    w.Write(p.D);
                    w.Write(p.Bevel);
                }
            }
        }
        var bytes = new FileInfo(temp).Length;
        if (File.Exists(path))
            File.Replace(temp, path, destinationBackupFileName: null);
        else
            File.Move(temp, path);
        return bytes;
    }

    /// <summary>Тела квадрата из склада; нет файла, битый, другая версия или отпечаток — null (читать из файлов игры).</summary>
    public IReadOnlyList<ConvexBrush>? ReadBodies(string server, string map, int quad, string fingerprint)
    {
        var path = BodiesPath(server, map, quad);
        if (!File.Exists(path))
            return null;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var r = new BinaryReader(new BufferedStream(stream), Encoding.UTF8);
            if (Encoding.ASCII.GetString(r.ReadBytes(4)) != BodiesMagic || r.ReadInt32() != BodiesVersion || r.ReadString() != fingerprint
                || r.ReadInt32() != quad)
                return null;
            var bodies = new ConvexBrush[r.ReadInt32()];
            for (var i = 0; i < bodies.Length; i++)
            {
                float minX = r.ReadSingle(), minH = r.ReadSingle(), minY = r.ReadSingle(), maxX = r.ReadSingle(), maxH = r.ReadSingle(), maxY = r.ReadSingle();
                var kind = (BrushKind)r.ReadByte();
                var wire = r.ReadBoolean();
                var planes = new ConvexBrush.Plane[r.ReadInt32()];
                for (var j = 0; j < planes.Length; j++)
                    planes[j] = new ConvexBrush.Plane(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadBoolean());
                bodies[i] = new ConvexBrush(minX, minH, minY, maxX, maxH, maxY, planes, wire) { Kind = kind };
            }
            return bodies;
        }
        catch (Exception e) when (e is IOException or EndOfStreamException or UnauthorizedAccessException or ArgumentException
                                       or OverflowException or OutOfMemoryException)
        {
            return null;
        }
    }

    /// <summary>Источник тел для <see cref="Land"/>: тела квадрата из склада с отпечатком этого квадрата; нет — null.</summary>
    public Func<int, IReadOnlyList<ConvexBrush>?> BodiesFor(string server, MapFiles files)
    {
        var grid = new NavGrid(files.Width, files.Height, new NavSettings());
        return quad => ReadBodies(server, files.Map, quad, Fingerprint(files, grid, quad));
    }

    /// <summary>Замок постройки квадрата; строит другой живой процесс — null.</summary>
    public NavLock? LockQuad(string server, string map, int quad)
        => NavLock.TryTake(Path.Combine(MapFolder(server, map), quad.ToString(CultureInfo.InvariantCulture) + ".lock"), BuildStale);

    /// <summary>Записать часть атомарно: читатель видит прежний файл или новый целиком.</summary>
    public long WritePart(string server, string map, NavPart part, NavSettings settings, string fingerprint)
    {
        var path = PartPath(server, map, part.Quad, part.Part);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = $"{path}.{System.Diagnostics.Process.GetCurrentProcess().Id}.tmp";
        using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        using (var w = new BinaryWriter(stream, Encoding.UTF8))
        {
            w.Write(Encoding.ASCII.GetBytes(Magic));
            w.Write(FormatVersion);
            w.Write(settings.ToJson());
            w.Write(fingerprint);
            w.Write(part.Quad);
            w.Write(part.Part);
            w.Write(part.Tiles.Count);
            foreach (var tile in part.Tiles)
            {
                w.Write(tile.X);
                w.Write(tile.Y);
                w.Write(tile.Layers.Count);
                foreach (var layer in tile.Layers)
                {
                    w.Write(layer.Length);
                    w.Write(layer);
                }
            }
            w.Write(part.Links.Count);
            foreach (var link in part.Links)
            {
                w.Write((byte)link.Kind);
                w.Write((byte)link.Flags);
                foreach (var f in new[] { link.FromX, link.FromH, link.FromY, link.ToX, link.ToH, link.ToY, link.Radius })
                    w.Write(f);
            }
        }

        var bytes = new FileInfo(temp).Length;
        if (File.Exists(path))
            File.Replace(temp, path, destinationBackupFileName: null);
        else
            File.Move(temp, path);
        return bytes;
    }

    /// <summary>Часть из склада; нет файла, битый, другая версия, параметры или отпечаток — null (часть не построена).</summary>
    public NavPart? ReadPart(string server, string map, int quad, int part, NavSettings settings, string fingerprint)
        => Read(PartPath(server, map, quad, part), settings, fingerprint, headerOnly: false, () => IsClean(server, map, quad, part));

    /// <summary>Готова ли часть — по заголовку файла (быстро, слои не читаются).</summary>
    public bool IsBuilt(string server, string map, int quad, int part, NavSettings settings, string fingerprint)
        => Read(PartPath(server, map, quad, part), settings, fingerprint, headerOnly: true, () => IsClean(server, map, quad, part)) is not null;

    // По index.json: часть построена версией CleanFromVersion и без ошибок кусков (нет записи — не знаем, считаем с ошибкой)
    private bool IsClean(string server, string map, int quad, int part)
        => ReadIndex(server, map).Quads.TryGetValue(quad.ToString(CultureInfo.InvariantCulture), out var q)
           && q.Parts.TryGetValue(part.ToString(CultureInfo.InvariantCulture), out var p) && p.Version == CleanFromVersion && p.Errors == 0;

    private static NavPart? Read(string path, NavSettings settings, string fingerprint, bool headerOnly, Func<bool> oldIsClean)
    {
        if (!File.Exists(path))
            return null;
        try
        {
            // Строитель подменяет файл, пока его читают, — не мешаем ему
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var r = new BinaryReader(stream, Encoding.UTF8);
            if (Encoding.ASCII.GetString(r.ReadBytes(4)) != Magic)
                return null;
            var version = r.ReadInt32();
            if ((version != FormatVersion && !(version == CleanFromVersion && oldIsClean())) || r.ReadString() != settings.ToJson()
                || r.ReadString() != fingerprint)
                return null;
            int quad = r.ReadInt32(), part = r.ReadInt32();
            if (headerOnly)
                return new NavPart(quad, part, [], []);
            var tiles = new NavTile[r.ReadInt32()];
            for (var t = 0; t < tiles.Length; t++)
            {
                int x = r.ReadInt32(), y = r.ReadInt32();
                var layers = new byte[r.ReadInt32()][];
                for (var l = 0; l < layers.Length; l++)
                    layers[l] = r.ReadBytes(r.ReadInt32());
                tiles[t] = new NavTile(x, y, layers);
            }
            var links = new NavLink[r.ReadInt32()];
            for (var i = 0; i < links.Length; i++)
            {
                var (kind, flags) = ((NavLinkKind)r.ReadByte(), (NavLinkFlags)r.ReadByte());
                links[i] = new NavLink(kind, r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle(),
                    r.ReadSingle(), flags);
            }
            return new NavPart(quad, part, tiles, links);
        }
        catch (Exception e) when (e is IOException or EndOfStreamException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>Что готово на карте (index.json); нет или не читается — пусто. Правду о части говорит её файл, это — сводка.</summary>
    public NavIndex ReadIndex(string server, string map)
    {
        var path = Path.Combine(MapFolder(server, map), IndexFile);
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            return JsonConvert.DeserializeObject<NavIndex>(reader.ReadToEnd(), Json) ?? new NavIndex();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return new NavIndex();
        }
    }

    /// <summary>Отметить в index.json построенную часть (под замком index: квадраты одной карты могут строить разные процессы).</summary>
    public void MarkBuilt(string server, string map, NavPart part, NavSettings settings, string fingerprint, long bytes)
    {
        var folder = MapFolder(server, map);
        using var guard = NavLock.Take(Path.Combine(folder, "index.lock"), TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(30))
                          ?? throw new IOException("index.json занят другим строителем дольше 30 с");
        var index = ReadIndex(server, map);
        var key = part.Quad.ToString(CultureInfo.InvariantCulture);
        var settingsJson = settings.ToJson();
        if (!index.Quads.TryGetValue(key, out var quad) || quad.Fingerprint != fingerprint || quad.Settings != settingsJson)
            index.Quads[key] = quad = new NavIndexQuad { Fingerprint = fingerprint, Settings = settingsJson };
        quad.Parts[part.Part.ToString(CultureInfo.InvariantCulture)] = new NavIndexPart
        {
            Version = FormatVersion,
            Built = DateTime.UtcNow,
            Bytes = bytes,
            Tiles = part.Tiles.Count,
            Layers = part.LayerCount,
            MaxLayers = part.MaxLayers,
            Errors = part.Errors,
        };
        JsonFile.Save(Path.Combine(folder, IndexFile), JsonConvert.SerializeObject(index, Json));
    }

    /// <summary>
    /// Отпечаток файлов игры, из которых строится квадрат: размер и время изменения файлов (не содержимое — файлы гигабайты; без
    /// пути папки клиента — копия клиента в другой папке не перестраивает склад): рельеф квадрата и соседей (у края куски берут их узлы), litmodels и trees (.pck/.pkx),
    /// сцена .ecwld/.ecbsd, описание рельефа, вода (BSData). Общие на карту файлы обновились — перестроится всё, это нормально.
    /// Карта с ограничением прыжка (<see cref="MapFiles.Jumps"/>) — ещё метка дуги: переходы там ниже, у обычных карт отпечаток прежний.
    /// </summary>
    public static string Fingerprint(MapFiles mapFiles, NavGrid grid, int quad)
    {
        var (gameDirectory, map, jumps) = (mapFiles.GameDirectory, mapFiles.Map, mapFiles.Jumps);
        var folder = Path.Combine(gameDirectory, "maps", map);
        var files = new List<string>
        {
            Path.Combine(gameDirectory, "litmodels.pck"), Path.Combine(gameDirectory, "litmodels.pkx"),
            Path.Combine(gameDirectory, "trees.pck"), Path.Combine(gameDirectory, "trees.pkx"),
            Path.Combine(folder, map + ".trn2"), Path.Combine(folder, map + ".ecwld"), Path.Combine(folder, map + ".ecbsd"),
        };
        var (minX, minY, maxX, maxY) = grid.QuadBounds(quad);
        var around = new SortedSet<int>();
        foreach (var x in new[] { minX - 1, (minX + maxX) / 2, maxX + 1 })
            foreach (var y in new[] { minY - 1, (minY + maxY) / 2, maxY + 1 })
                if (grid.QuadAt(x, y) is { } q)
                    around.Add(q);
        files.AddRange(around.Select(q => Path.Combine(folder, $"{map}_{q}.t2bk")));
        var water = Path.Combine(folder, "BSData");
        if (Directory.Exists(water))
            files.AddRange(Directory.GetFiles(water).OrderBy(f => f, StringComparer.OrdinalIgnoreCase));

        var text = new StringBuilder(jumps.IsLimited ? $"jump:{jumps.Gravity}" : "");
        foreach (var file in files)
        {
            var info = new FileInfo(file);
            text.Append('|').Append(Path.GetFileName(file).ToLowerInvariant()).Append(':')
                .Append(info.Exists ? $"{info.Length}:{info.LastWriteTimeUtc.Ticks}" : "-");
        }
        using var sha = SHA256.Create();
        return string.Concat(sha.ComputeHash(Encoding.UTF8.GetBytes(text.ToString())).Take(12).Select(b => b.ToString("x2")));
    }
}

/// <summary>index.json папки карты: квадраты по номеру.</summary>
public sealed class NavIndex
{
    public Dictionary<string, NavIndexQuad> Quads { get; set; } = new();
}

/// <summary>Квадрат в index.json: с каким отпечатком и параметрами построены части.</summary>
public sealed class NavIndexQuad
{
    public string Fingerprint { get; set; } = "";
    public string Settings { get; set; } = "";
    public Dictionary<string, NavIndexPart> Parts { get; set; } = new();
}

/// <summary>Часть в index.json.</summary>
public sealed class NavIndexPart
{
    public int Version { get; set; }
    public DateTime Built { get; set; }
    public long Bytes { get; set; }
    public int Tiles { get; set; }
    public int Layers { get; set; }
    public int MaxLayers { get; set; }
    public int Errors { get; set; }
}
