using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace Notes.Core.GameFiles;

/// <summary>
/// Архив игры .pck (Angelica File Package, версия 0x00020002) — только чтение.
/// <para>
/// Хвост (0x118 байт у стандартного клиента): 0xFDFDFEEE, версия, (смещение оглавления ^ ключ смещения), 0, описание 0xFC байт,
/// 0xF00DBEEF, число файлов, версия. Число файлов и версия — всегда последние 8 байт архива.
/// Оглавление: для каждого файла (размер записи ^ Key1), (размер записи ^ Key2), запись 0x114 байт (меньше — сжата zlib):
/// путь 260 байт, смещение данных, размер, сжатый размер. Данные сжаты zlib, если сжатый размер меньше размера.
/// </para>
/// <para>
/// Клиенты отличаются ключами и размером хвоста — они в профиле сервера (<see cref="PckFormat"/>). Ещё бывает заголовок
/// в начале файла: 0x4DCA23EF, конец архива, 0x56A089B7 — тогда архив кончается там, а дальше в файле то, что клиент дописал сам.
/// </para>
/// <para>
/// Архив больше 2 ГБ разбит на два файла: .pck и продолжение .pkx рядом. Смещения и конец из заголовка — в склеенном архиве
/// (сначала .pck, затем .pkx), хвост с оглавлением — в конце .pkx.
/// </para>
/// Игра держит архив открытым, поэтому открываем с FileShare.ReadWrite.
/// </summary>
public static class PckArchive
{
    private const uint TailMagic = 0xFDFDFEEE;
    private const uint HeaderMagic1 = 0x4DCA23EF;
    private const uint HeaderMagic2 = 0x56A089B7;
    private const int TailRead = 0x10;
    private const int EntrySize = 0x114;
    private const int PathSize = 260;

    /// <summary>Кодировка путей в архиве и в файлах сцены клиента (китайская GBK, кодовая страница 936).</summary>
    public static Encoding Gbk { get; } = Encoding.GetEncoding(936);

    public sealed record Entry(string Path, uint Offset, int Size, int PackedSize);

    public static IReadOnlyList<Entry> List(string pckFile, PckFormat format) => Table(pckFile, format).Entries;

    /// <summary>Содержимое первого файла, путь которого заканчивается на <paramref name="suffix"/>, или null.</summary>
    public static byte[]? ReadFile(string pckFile, string suffix, PckFormat format) => ReadFiles(pckFile, format, suffix)[0];

    /// <summary>Несколько файлов за один разбор оглавления: для каждого окончания пути — первый такой файл или null.</summary>
    public static byte[]?[] ReadFiles(string pckFile, PckFormat format, params string[] suffixes)
    {
        var files = new byte[]?[suffixes.Length];
        var table = Table(pckFile, format);
        using var stream = Open(pckFile);
        for (var i = 0; i < suffixes.Length; i++)
        {
            if (table.Find(suffixes[i]) is not { } entry)
                continue;

            stream.Position = entry.Offset;
            var data = ReadExactly(stream, entry.PackedSize);
            files[i] = entry.PackedSize < entry.Size ? Inflate(data) : data;
        }

        return files;
    }

    // Оглавление большого архива разбирается секунду (litmodels.pck — 99 тыс. записей), а Местность читает его на каждый квадрат —
    // помним последние, пока файл тот же (размер и время записи)
    private const int RememberedTables = 4;
    private static readonly List<(string Key, ArchiveTable Table)> Tables = new();

    private static ArchiveTable Table(string pckFile, PckFormat format)
    {
        var continuation = Path.ChangeExtension(pckFile, ".pkx");
        var key = string.Join("|", Path.GetFullPath(pckFile), Stamp(pckFile), Stamp(continuation), format.Key1, format.Key2, format.OffsetKey,
            format.TailSize);
        lock (Tables)
        {
            var i = Tables.FindIndex(t => t.Key == key);
            if (i >= 0)
                return Tables[i].Table;
        }

        ArchiveTable table;
        using (var stream = Open(pckFile))
            table = new ArchiveTable(ReadEntries(stream, format));
        lock (Tables)
        {
            Tables.RemoveAll(t => t.Key == key);
            Tables.Add((key, table));
            if (Tables.Count > RememberedTables)
                Tables.RemoveAt(0);
        }
        return table;
    }

    private static string Stamp(string path)
    {
        var file = new FileInfo(path);
        return file.Exists ? $"{file.Length}:{file.LastWriteTimeUtc.Ticks}" : "-";
    }

    /// <summary>Оглавление и поиск по окончанию пути через имя файла: не перебирать все записи на каждый файл.</summary>
    private sealed class ArchiveTable
    {
        private readonly Dictionary<string, List<Entry>> _byName = new(StringComparer.OrdinalIgnoreCase);

        public ArchiveTable(List<Entry> entries)
        {
            Entries = entries;
            foreach (var entry in entries)
            {
                var name = FileName(entry.Path);
                if (!_byName.TryGetValue(name, out var list))
                    _byName[name] = list = new List<Entry>(1);
                list.Add(entry);
            }
        }

        public IReadOnlyList<Entry> Entries { get; }

        // Первый по оглавлению файл, путь которого кончается на suffix: с папкой («\\skillstr.txt») — среди файлов с тем же именем,
        // без папки («list_1.txt» подходит и к «iconlist_1.txt») — перебором
        public Entry? Find(string suffix)
        {
            var candidates = suffix.IndexOfAny(['\\', '/']) < 0 ? Entries : _byName.TryGetValue(FileName(suffix), out var list) ? list : [];
            foreach (var entry in candidates)
                if (entry.Path.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                    return entry;
            return null;
        }

        private static string FileName(string path) => path.Substring(path.LastIndexOfAny(['\\', '/']) + 1);
    }

    private static Stream Open(string pckFile)
    {
        var first = OpenFile(pckFile);
        var continuation = Path.ChangeExtension(pckFile, ".pkx");
        return File.Exists(continuation) ? new JoinedStream(first, OpenFile(continuation)) : first;
    }

    private static FileStream OpenFile(string path)
        => new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    private static List<Entry> ReadEntries(Stream stream, PckFormat format)
    {
        var end = ArchiveEnd(stream);
        if (end < Math.Max(8, format.TailSize))
            throw new InvalidDataException("Файл слишком короткий для .pck");

        stream.Position = end - 8;
        var count = BitConverter.ToUInt32(ReadExactly(stream, 8), 0);

        stream.Position = end - format.TailSize;
        var tail = ReadExactly(stream, TailRead);
        var tableOffset = BitConverter.ToUInt32(tail, 8) ^ format.OffsetKey;
        if (BitConverter.ToUInt32(tail, 0) != TailMagic || tableOffset >= end)
            throw new InvalidDataException("Неизвестный формат .pck — не подходят ключи из профиля сервера (gameFiles.pck)");

        return ReadTable(stream, format, tableOffset, count);
    }

    // Заголовок «0x4DCA23EF, конец, 0x56A089B7» — архив кончается раньше конца файла
    private static long ArchiveEnd(Stream stream)
    {
        if (stream.Length < 12)
            return stream.Length;

        stream.Position = 0;
        var header = ReadExactly(stream, 12);
        var end = BitConverter.ToUInt32(header, 4);
        return BitConverter.ToUInt32(header, 0) == HeaderMagic1 && BitConverter.ToUInt32(header, 8) == HeaderMagic2 && end <= stream.Length
            ? end
            : stream.Length;
    }

    private static List<Entry> ReadTable(Stream stream, PckFormat format, uint tableOffset, uint count)
    {
        stream.Position = tableOffset;
        var entries = new List<Entry>((int)Math.Min(count, 100_000));
        for (var i = 0u; i < count; i++)
        {
            var header = ReadExactly(stream, 8);
            var size = BitConverter.ToUInt32(header, 0) ^ format.Key1;
            if (size != (BitConverter.ToUInt32(header, 4) ^ format.Key2) || size > 0x10000)
                throw new InvalidDataException($"Повреждённая запись оглавления №{i}");

            var raw = ReadExactly(stream, (int)size);
            var entry = size == EntrySize ? raw : Inflate(raw);

            var pathEnd = Array.IndexOf(entry, (byte)0, 0, PathSize);
            // Пути в архиве — GBK: у деревьев (trees\…\*.spt) в них иероглифы
            var path = Gbk.GetString(entry, 0, pathEnd < 0 ? PathSize : pathEnd);
            entries.Add(new Entry(path, BitConverter.ToUInt32(entry, PathSize), BitConverter.ToInt32(entry, PathSize + 4), BitConverter.ToInt32(entry, PathSize + 8)));
        }

        return entries;
    }

    private static byte[] ReadExactly(Stream stream, int count)
    {
        var buffer = new byte[count];
        var read = 0;
        while (read < count)
        {
            var n = stream.Read(buffer, read, count - read);
            if (n == 0)
                throw new EndOfStreamException("Файл .pck обрывается");
            read += n;
        }

        return buffer;
    }

    // zlib = 2 байта заголовка + deflate; DeflateStream понимает только deflate
    private static byte[] Inflate(byte[] zlib)
    {
        using var input = new MemoryStream(zlib, 2, zlib.Length - 2);
        using var deflate = new DeflateStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        deflate.CopyTo(output);
        return output.ToArray();
    }

    /// <summary>Два файла как один поток только для чтения: сначала <c>first</c>, за ним <c>second</c>.</summary>
    private sealed class JoinedStream(Stream first, Stream second) : Stream
    {
        private long _position;

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => first.Length + second.Length;

        public override long Position
        {
            get => _position;
            set => _position = value;
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var (part, at) = _position < first.Length ? (first, _position) : (second, _position - first.Length);
            if (part == first)
                count = (int)Math.Min(count, first.Length - at);
            part.Position = at;
            var n = part.Read(buffer, offset, count);
            _position += n;
            return n;
        }

        public override long Seek(long offset, SeekOrigin origin) => _position = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _position + offset,
            _ => Length + offset,
        };

        public override void Flush()
        {
        }

        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                first.Dispose();
                second.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
