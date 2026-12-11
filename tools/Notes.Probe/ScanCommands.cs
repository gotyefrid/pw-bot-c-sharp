using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using Notes.Core.Clients;
using Notes.Core.Memory;
using Notes.Core.Profiles;
using Notes.Core.World;

namespace Notes.Probe;

/// <summary>Помощники для поиска полей в структурах. Только чтение.</summary>
internal static class ScanCommands
{
    private static readonly Regex Readable = new(@"^[A-Za-zА-Яа-яЁё0-9☆★][A-Za-zА-Яа-яЁё0-9 \-'.,()☆★]{1,}$");

    /// <summary>
    /// Ищет в структуре указатели на строки UTF-16 (прямые [+x] и через ещё один указатель [[+x]]).
    /// Цель: адрес (0x...) или «mob» — объект ближайшего моба (тип 6).
    /// </summary>
    public static int ScanStrings(ServerProfile profile, GameProcess game, string[] args)
    {
        var what = args.FirstOrDefault(a => a.StartsWith("0x", StringComparison.OrdinalIgnoreCase) || a is "mob" or "npc" or "pet" or "item") ?? "mob";
        var size = 0x800u;

        uint[] objects;
        if (what.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            objects = [uint.Parse(what.Substring(2), NumberStyles.HexNumber)];
        }
        else
        {
            var world = new WorldReader(game, GameRoots.Find(game, game.MainModuleBase, profile.Data), profile.Data).Read();
            objects = what switch
            {
                "item" => world.GroundItems.OrderBy(i => i.Offset.Direct).Take(3).Select(i => i.Address).ToArray(),
                "pet" => world.Npcs.Where(n => n.Kind == NpcKind.Pet).OrderBy(n => n.Offset.Horizontal).Take(3).Select(n => n.Address).ToArray(),
                "npc" => world.Npcs.Where(n => n.Kind == NpcKind.Npc).OrderBy(n => n.Offset.Horizontal).Take(3).Select(n => n.Address).ToArray(),
                _ => world.Mobs.OrderBy(n => n.Offset.Horizontal).Take(3).Select(n => n.Address).ToArray(),
            };
        }

        foreach (var obj in objects)
        {
            Console.WriteLine($"Объект 0x{obj:X8}");
            for (var offset = 0u; offset < size; offset += 4)
            {
                if (!game.TryReadUInt32(obj + offset, out var pointer) || pointer < 0x10000)
                    continue;

                if (TryString(game, pointer) is { } direct)
                    Console.WriteLine($"  +0x{offset:X3} → «{direct}»");
                if (game.TryReadUInt32(pointer, out var inner) && inner >= 0x10000 && TryString(game, inner) is { } indirect)
                    Console.WriteLine($"  +0x{offset:X3} → [] → «{indirect}»");
            }

            // Строка прямо внутри структуры
            for (var offset = 0u; offset < size; offset += 2)
            {
                if (TryString(game, obj + offset) is { Length: >= 3 } inline)
                {
                    Console.WriteLine($"  +0x{offset:X3} (внутри) «{inline}»");
                    offset += (uint)inline.Length * 2;
                }
            }
        }

        return 0;
    }

    /// <summary>
    /// Ищет в структуре персонажа int32 с заданным значением (поиск поля «до/после»): scanint 490 [ещё значения...].
    /// Повторить после изменения значения в игре — настоящее поле останется в обоих списках.
    /// </summary>
    public static int ScanInt(ServerProfile profile, GameProcess game, string[] args)
    {
        var values = args.Where(a => int.TryParse(a, out _)).Select(int.Parse).ToList();
        var world = new WorldReader(game, GameRoots.Find(game, game.MainModuleBase, profile.Data), profile.Data).Read();
        var host = world.Host.Address;
        var block = game.ReadBytes(host, 0x2000);
        Console.WriteLine($"Перс 0x{host:X8}: HP {world.Host.Hp}/{world.Host.MaxHp}, MP {world.Host.Mp}");
        foreach (var value in values)
        {
            var hits = Enumerable.Range(0, block.Length / 4).Where(i => BitConverter.ToInt32(block, i * 4) == value).Select(i => $"+0x{i * 4:X3}");
            Console.WriteLine($"{value}: {string.Join(" ", hits)}");
        }

        return 0;
    }

    /// <summary>
    /// Ищет поле-«свойство вида» в структуре мобов (например, уровень): int в [min..max], одинаковый у всех мобов
    /// с одним названием и разный хотя бы у двух видов. Нужны рядом мобы двух и более видов, лучше по нескольку штук.
    /// </summary>
    public static int MobFields(ServerProfile profile, GameProcess game, string[] args)
    {
        var numbers = args.Where(a => int.TryParse(a, out _)).Select(int.Parse).ToList();
        int min = numbers.Count > 0 ? numbers[0] : 1, max = numbers.Count > 1 ? numbers[1] : 150;
        var mobs = new WorldReader(game, GameRoots.Find(game, game.MainModuleBase, profile.Data), profile.Data).Read().Mobs.Where(m => m.Name.Length > 0).ToList();
        var blocks = mobs.Select(m => (m.Name, Bytes: game.ReadBytes(m.Address, 0x800))).ToList();
        var kinds = mobs.Select(m => m.Name).Distinct().ToList();
        Console.WriteLine($"Мобов {mobs.Count}, видов {kinds.Count}: {string.Join(", ", kinds)}");

        for (var offset = 0; offset < 0x800; offset += 4)
        {
            var values = blocks.Select(b => (b.Name, Value: BitConverter.ToInt32(b.Bytes, offset))).ToList();
            if (values.Any(v => v.Value < min || v.Value > max))
                continue;
            var byKind = values.GroupBy(v => v.Name).ToDictionary(g => g.Key, g => g.Select(v => v.Value).Distinct().ToList());
            if (byKind.Values.Any(v => v.Count > 1) || byKind.Values.Select(v => v[0]).Distinct().Count() < 2)
                continue;

            Console.WriteLine($"  +0x{offset:X3}: " + string.Join(", ", byKind.Select(k => $"{k.Key}={k.Value[0]}")));
        }

        return 0;
    }

    /// <summary>Числа структуры перса подряд — int и float: соседние поля по уже известным (опыт сразу за MP).</summary>
    public static int HostInts(ServerProfile profile, GameProcess game, string[] args)
    {
        var range = args.Where(a => a.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            .Select(a => Convert.ToInt32(a.Substring(2), 16)).ToList();
        int from = range.Count > 0 ? range[0] : 0x480, to = range.Count > 1 ? range[1] : 0x540;
        var world = new WorldReader(game, GameRoots.Find(game, game.MainModuleBase, profile.Data), profile.Data).Read();
        var block = game.ReadBytes(world.Host.Address + (uint)from, to - from + 4);
        Console.WriteLine($"Перс 0x{world.Host.Address:X8}: ур. {world.Host.Level}, HP {world.Host.Hp}/{world.Host.MaxHp}, MP {world.Host.Mp}/{world.Host.MaxMp}");
        for (var offset = from; offset <= to; offset += 4)
            Console.WriteLine($"  +0x{offset:X3}: {BitConverter.ToInt32(block, offset - from),12} {BitConverter.ToSingle(block, offset - from),12:0.##}");
        return 0;
    }

    /// <summary>
    /// Поля записи моба в справочнике (по указателю profile npc.essence) — по одному мобу каждого вида, int и float: так ищутся
    /// поля справочника (агрессивный, обзор, где обитает) сравнением видов, о которых знаем это из игры.
    /// </summary>
    public static int MobEssence(ServerProfile profile, GameProcess game, string[] args)
    {
        var range = args.Where(a => a.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            .Select(a => Convert.ToInt32(a.Substring(2), 16)).ToList();
        int from = range.Count > 0 ? range[0] : 0x2A0, to = range.Count > 1 ? range[1] : 0x300;
        if (profile.Data.Npc.Essence == 0)
        {
            Console.WriteLine("В профиле нет npc.essence — запись моба не найти");
            return 1;
        }

        var mobs = new WorldReader(game, GameRoots.Find(game, game.MainModuleBase, profile.Data), profile.Data).Read().Mobs
            .Where(m => m.Name.Length > 0 && m.Kind == NpcKind.Mob).GroupBy(m => m.Name).Select(g => g.First()).ToList();
        var blocks = mobs.Select(m => (Mob: m, Bytes: game.ReadBytes(game.ReadUInt32(m.Address + profile.Data.Npc.Essence) + (uint)from, to - from + 4))).ToList();
        Console.WriteLine("Вид: " + string.Join(", ", blocks.Select(b => $"{b.Mob.Name} (tid {b.Mob.Tid}, {b.Mob.Offset.Vertical:+0;-0} м)")));
        for (var offset = from; offset <= to; offset += 4)
        {
            var at = offset - from;
            Console.WriteLine($"  +0x{offset:X3}: " + string.Join(" | ", blocks.Select(b =>
                $"{BitConverter.ToInt32(b.Bytes, at),6} {BitConverter.ToSingle(b.Bytes, at),8:0.##}")));
        }
        return 0;
    }

    /// <summary>
    /// Записи заданий рядом — поиск полей (раскладка без выравнивания: поле может начинаться с любого байта). По каждому смещению,
    /// где хоть у одного задания не ноль: байт и int с этого байта; int — указатель на строку UTF-16 — её начало.
    /// questfields ID... [0xОТ 0xДО].
    /// </summary>
    public static int QuestFields(ServerProfile profile, GameProcess game, string[] args)
    {
        var clients = NativeWindows.FindClientProcesses();
        var words = args.TakeWhile(a => a != "--server").ToList();
        var ids = words.Where(a => !a.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            .Select(a => int.TryParse(a, out var n) ? n : 0).Where(n => n > 0 && !clients.Contains(n)).ToList();
        var range = words.Where(a => a.StartsWith("0x", StringComparison.OrdinalIgnoreCase)).Select(a => Convert.ToInt32(a.Substring(2), 16)).ToList();
        int from = range.Count > 0 ? range[0] : 0, to = range.Count > 1 ? range[1] : 0x600;
        var reader = new WorldReader(game, GameRoots.Find(game, game.MainModuleBase, profile.Data), profile.Data);
        // raw ФАЙЛ — все записи в файл для разбора скриптом: строка на задание — номер, родитель, адрес, байты (hex), тексты +0x430…
        if (words.IndexOf("raw") is var raw and >= 0 && raw + 1 < words.Count)
            return QuestDump(reader, game, words[raw + 1], from, to, profile.Data.Quests.Award);
        if (ids.Count == 0)
        {
            Console.WriteLine("Нужно: questfields ID... [0xОТ 0xДО] | questfields raw ФАЙЛ [0xОТ 0xДО]");
            return 1;
        }

        var found = new List<(int Id, uint Address, byte[] Bytes)>();
        foreach (var id in ids)
        {
            if (reader.FindQuestTemplate(id) is { } address)
                found.Add((id, address, game.ReadBytes(address + (uint)from, to - from + 4)));
            else
                Console.WriteLine($"Задание {id}: записи нет");
        }
        if (found.Count == 0)
            return 1;

        Console.WriteLine("Записи: " + string.Join(", ", found.Select(f => $"{f.Id} 0x{f.Address:X8}")));
        for (var offset = from; offset <= to; offset++)
        {
            var at = offset - from;
            if (found.All(f => f.Bytes[at] == 0))
                continue;
            Console.WriteLine($"+0x{offset:X3}: " + string.Join(" | ", found.Select(f =>
            {
                var value = BitConverter.ToInt32(f.Bytes, at);
                return $"{f.Bytes[at],3} {value,11}{Pointed(game, (uint)value)}";
            })));
        }
        return 0;
    }

    private static int QuestDump(WorldReader reader, GameProcess game, string path, int from, int to, uint awardOffset)
    {
        var count = 0;
        using var file = new System.IO.StreamWriter(path, false, new System.Text.UTF8Encoding(false));
        var ids = new Dictionary<uint, int>();
        foreach (var (id, address, parent) in reader.QuestTemplates())
        {
            ids[address] = id;
            var bytes = game.ReadBytes(address + (uint)from, to - from + 4);
            // Указатели на тексты — каждое смещение, где лежит указатель на читаемую строку
            var texts = new List<string>();
            for (var at = 0; at + 4 <= bytes.Length; at++)
            {
                var value = BitConverter.ToUInt32(bytes, at);
                if (value < 0x10000 || value >= 0x80000000 || !game.TryReadUInt32(value, out _))
                    continue;
                var text = game.ReadUnicodeString(value, 1024);
                if (text.Length >= 4 && text.Count(char.IsLetter) * 2 >= text.Length && text.All(c => !char.IsControl(c) || c is '\r' or '\n'))
                    texts.Add($"{from + at:X}={text.Replace("\r", "\\r").Replace("\n", "\\n").Replace("\t", " ")}");
            }
            // Награда за выполнение — своя структура по указателю (quests.award): её начало, A=байты
            var award = awardOffset is var at0 and > 0 && game.TryReadUInt32(address + at0, out var awardAt) && awardAt != 0
                && game.TryReadUInt32(awardAt, out _) ? "A=" + BitConverter.ToString(game.ReadBytes(awardAt, 0x100)).Replace("-", "") : "";
            file.WriteLine($"{id}\t{(parent == 0 ? 0 : ids.TryGetValue(parent, out var p) ? p : -1)}\t{address:X8}\t"
                           + BitConverter.ToString(bytes).Replace("-", "") + "\t" + string.Join("\t", texts.Append(award)));
            count++;
        }
        Console.WriteLine($"Записей: {count} → {path}");
        return 0;
    }

    // Указатель на строку UTF-16 — её начало в кавычках; нет — пусто
    private static string Pointed(GameProcess game, uint value)
    {
        if (value < 0x10000 || value >= 0x80000000 || !game.TryReadUInt32(value, out _))
            return "";
        var text = game.ReadUnicodeString(value, 24);
        return text.Length >= 2 && text.All(c => !char.IsControl(c)) ? $" «{text}»" : "";
    }

    /// <summary>
    /// Числа по любому адресу — int и float: таблицы функций, объекты скиллов и прочие структуры.
    /// memints 0xАДРЕС [0xОТ 0xДО].
    /// </summary>
    public static int MemInts(GameProcess game, string[] args)
    {
        var range = args.Where(a => a.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            .Select(a => Convert.ToUInt32(a.Substring(2), 16)).ToList();
        if (range.Count == 0)
        {
            Console.Error.WriteLine("Адрес: memints 0xАДРЕС [0xОТ 0xДО]");
            return 1;
        }

        var address = range[0];
        var from = range.Count > 1 ? range[1] : 0;
        var to = range.Count > 2 ? range[2] : from + 0xFF;
        if (to < from || to - from > 0x800)
        {
            Console.Error.WriteLine("❌ Диапазон — 0xОТ 0xДО, не больше 0x800 байт");
            return 1;
        }

        var block = game.ReadBytes(address + from, (int)(to - from) + 4);
        Console.WriteLine($"Адрес 0x{address:X8}");
        for (var offset = from; offset <= to; offset += 4)
        {
            var at = (int)(offset - from);
            var u = BitConverter.ToUInt32(block, at);
            Console.WriteLine($"+0x{offset:X3}: 0x{u:X8} {unchecked((int)u),12} {BitConverter.ToSingle(block, at),12:0.##}");
        }

        return 0;
    }

    /// <summary>Байты по адресу — код функций, таблицы: memhex 0xАДРЕС [сколько].</summary>
    public static int MemHex(GameProcess game, string[] args)
    {
        var hex = args.Where(a => a.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            .Select(a => Convert.ToUInt32(a.Substring(2), 16)).ToList();
        if (hex.Count == 0)
        {
            Console.Error.WriteLine("Адрес: memhex 0xАДРЕС [сколько байт]");
            return 1;
        }

        var address = hex[0];
        var count = hex.Count > 1 ? (int)hex[1] : 64;
        if (count <= 0 || count > 0x1000)
        {
            Console.Error.WriteLine("❌ Сколько байт — от 1 до 0x1000");
            return 1;
        }

        var data = game.ReadBytes(address, count);
        for (var i = 0; i < count; i += 16)
        {
            var line = data.Skip(i).Take(16).Select(b => b.ToString("X2"));
            Console.WriteLine($"{address + (uint)i:X8}: {string.Join(" ", line)}");
        }

        return 0;
    }

    /// <summary>Строка UTF-16 по адресу (в данные игры): memstr 0xАДРЕС.</summary>
    public static int MemStr(GameProcess game, string[] args)
    {
        var address = args.Where(a => a.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            .Select(a => Convert.ToUInt32(a.Substring(2), 16)).FirstOrDefault();
        if (address == 0)
        {
            Console.Error.WriteLine("Адрес: memstr 0xАДРЕС");
            return 1;
        }

        Console.WriteLine($"0x{address:X8}: «{game.ReadUnicodeString(address, 200)}»");
        return 0;
    }

    internal static string? TryString(IMemory memory, uint address)
    {
        try
        {
            var text = memory.ReadUnicodeString(address, 32);
            return Readable.IsMatch(text) ? text : null;
        }
        catch (MemoryAccessException)
        {
            return null;
        }
    }
}
