using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Notes.Core.GameFiles;

namespace Notes.Tests.GameFiles;

/// <summary>Маленькие файлы сцены и архив .pck для тестов — в тех же форматах, что у клиента.</summary>
internal static class SceneFiles
{
    /// <summary>Блок сцены: сколько деревьев и воды (содержимое — нули) и украшения — номер и где запись в .ecbsd.</summary>
    public sealed record Block(int Trees, int Water, params (int Id, int Record)[] Ornaments);

    /// <summary>
    /// Сцена .ecwld версии 12: карта 128×128 м, блоки по 64 м (2×2) — строками с севера, в строке с запада; null — пустой блок.
    /// Видов деревьев нет.
    /// </summary>
    public static byte[] Scene(params Block?[] blocks)
    {
        using var stream = new MemoryStream();
        using var w = new BinaryWriter(stream);
        const int header = 0x74;
        w.Write(0x45435744);
        w.Write(12);
        w.Write(128f);
        w.Write(128f);
        w.Write(64f);
        w.Write(32);
        w.Write(4);
        w.Write(2);
        w.Write(2);
        w.Write(header + 4 * 4); // список видов деревьев — пустой
        w.Write(0);
        w.Write(0);
        w.Write(new byte[header - 0x30]);

        var at = header + 4 * 4;
        foreach (var block in blocks)
        {
            w.Write(block is null ? 0 : at);
            if (block is not null)
                at += 4 * 11 + block.Trees * 16 + block.Water * 8 + block.Ornaments.Length * 8;
        }

        foreach (var block in blocks.Where(b => b is not null).Select(b => b!))
        {
            w.Write(0);
            foreach (var count in new[] { block.Trees, block.Water, 0, block.Ornaments.Length, 0, 0, 0, 0, 0, 0 })
                w.Write(count);
            w.Write(new byte[block.Trees * 16 + block.Water * 8]);
            foreach (var (id, record) in block.Ornaments)
            {
                w.Write(id);
                w.Write(record);
            }
        }

        return stream.ToArray();
    }

    /// <summary>Файл моделей сцены .ecbsd с записями путей; Records — где каждая запись.</summary>
    public static (byte[] Data, int[] Records) ModelList(params string[] paths)
    {
        using var stream = new MemoryStream();
        using var w = new BinaryWriter(stream);
        w.Write(Encoding.ASCII.GetBytes("MOXBFDSB"));
        w.Write(12);
        var records = new List<int>();
        foreach (var path in paths)
        {
            records.Add((int)stream.Position);
            w.Write(new byte[0x28]);
            var bytes = PckArchive.Gbk.GetBytes(path);
            w.Write(bytes.Length);
            w.Write(bytes);
        }

        w.Flush();
        return (stream.ToArray(), records.ToArray());
    }

    /// <summary>Архив .pck со стандартными ключами: файлы без сжатия.</summary>
    public static void Pck(string path, params (string Path, byte[] Data)[] files)
    {
        var format = PckFormat.Standard;
        using var stream = File.Create(path);
        using var w = new BinaryWriter(stream);
        var offsets = new List<uint>();
        foreach (var (_, data) in files)
        {
            offsets.Add((uint)stream.Position);
            w.Write(data);
        }

        var table = (uint)stream.Position;
        for (var i = 0; i < files.Length; i++)
        {
            w.Write(0x114u ^ format.Key1);
            w.Write(0x114u ^ format.Key2);
            var name = new byte[260];
            PckArchive.Gbk.GetBytes(files[i].Path).CopyTo(name, 0);
            w.Write(name);
            w.Write(offsets[i]);
            w.Write(files[i].Data.Length);
            w.Write(files[i].Data.Length);
            w.Write(0); // до 0x114 байт записи
        }

        w.Write(0xFDFDFEEE);
        w.Write(0x00020002);
        w.Write(table ^ format.OffsetKey);
        w.Write(0);
        w.Write(new byte[0xFC]);
        w.Write(0xF00DBEEF);
        w.Write(files.Length);
        w.Write(0x00020002);
    }
}
