using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Notes.Core.GameFiles;
using Notes.Core.Memory;
using Notes.Core.Profiles;
using Notes.Core.World;

namespace Notes.Probe;

/// <summary>
/// Поля описания скилла (stub): объект скилла → ElementSkill → описание. Печатает int и float рядом по выбранным скиллам —
/// так ищутся стоимость в ярости и другие числа подсказки. Только чтение.
/// </summary>
internal static class SkillCommands
{
    public const string Usage = "  skillints ID... [0xОТ 0xДО]  числа описания скиллов рядом: стоимость ярости и другие поля подсказки";

    private static readonly Regex SkillString = new("^\\s*(\\d+)\\s+\"([^\"]*)\"", RegexOptions.Multiline | RegexOptions.Compiled);
    private static readonly string[] Archives = ["configs.pck", "configs2.pck"];

    /// <summary>
    /// Текст скилла из skillstr.txt как есть: название (ID*10) и описание (ID*10+1). По нему видно, какие строки подсказки
    /// игра собирает сама. Только чтение файлов игры.
    /// </summary>
    public static int Text(ServerProfile profile, GameProcess game, string[] args)
    {
        var ids = args.Where(a => int.TryParse(a, out var n) && n != game.Pid).Select(int.Parse).ToList();
        if (ids.Count == 0)
        {
            Console.Error.WriteLine("Номера скиллов: skilltext 54 363");
            return 1;
        }

        var directory = Path.GetDirectoryName(game.MainModulePath)!;
        string? text = null;
        foreach (var archive in Archives)
        {
            var path = Path.Combine(directory, archive);
            if (!File.Exists(path))
                continue;
            try
            {
                if (PckArchive.ReadFile(path, "\\skillstr.txt", profile.Data.GameFiles.Pck) is { } data)
                {
                    text = Encoding.Unicode.GetString(data);
                    break;
                }
            }
            catch (Exception e) when (e is IOException or InvalidDataException)
            {
                Console.Error.WriteLine($"{archive}: {e.Message}");
            }
        }

        if (text is null)
        {
            Console.Error.WriteLine("❌ Нет skillstr.txt в configs.pck/configs2.pck");
            return 1;
        }

        var lines = new Dictionary<int, string>();
        foreach (Match match in SkillString.Matches(text))
            if (int.TryParse(match.Groups[1].Value, out var key))
                lines[key] = match.Groups[2].Value;

        foreach (var id in ids)
        {
            Console.WriteLine($"=== {id} ===");
            Console.WriteLine(lines.TryGetValue(id * 10, out var name) ? name : "(названия нет)");
            Console.WriteLine(lines.TryGetValue(id * 10 + 1, out var description) ? description : "(описания нет)");
            Console.WriteLine();
        }

        return 0;
    }


    public static int Ints(ServerProfile profile, GameProcess game, string[] args)
    {
        var range = args.Where(a => a.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            .Select(a => Convert.ToInt32(a.Substring(2), 16)).ToList();
        var from = range.Count > 0 ? range[0] : 0;
        var to = range.Count > 1 ? range[1] : 0xFF;
        if (from < 0 || to < from || to - from > 0x800)
        {
            Console.Error.WriteLine("❌ Диапазон — 0xОТ 0xДО, не больше 0x800 байт");
            return 1;
        }

        var ids = args.Where(a => int.TryParse(a, out var n) && n != game.Pid).Select(int.Parse).ToList();
        var names = SkillNames.LoadFromGameDirectory(Path.GetDirectoryName(game.MainModulePath)!, profile.Data.GameFiles.Pck, out _);
        var world = new WorldReader(game, GameRoots.Find(game, game.MainModuleBase, profile.Data), profile.Data, names.Get).Read();
        var host = world.Host.Address;
        var array = game.ReadUInt32(host + profile.Data.Host.Skills);
        var count = game.ReadInt32(host + profile.Data.Host.SkillsCount);
        var skillOffsets = profile.Data.Skill;

        var found = new List<(int Id, string? Name, int Level, uint Skill, uint Element, uint Stub)>();
        for (var i = 0; i < Math.Min(count, 256); i++)
        {
            var skill = game.ReadUInt32(array + (uint)i * 4);
            if (skill == 0)
                continue;
            var id = game.ReadInt32(skill + skillOffsets.Id);
            if (ids.Count > 0 && !ids.Contains(id))
                continue;
            var element = skillOffsets.Range.Element == 0 ? 0 : game.ReadUInt32(skill + skillOffsets.Range.Element);
            var stub = element == 0 ? 0 : game.ReadUInt32(element + skillOffsets.Range.Stub);
            found.Add((id, world.Skill(id)?.Name, game.ReadInt32(skill + skillOffsets.Level), skill, element, stub));
        }

        if (found.Count == 0)
        {
            Console.WriteLine("Скиллы не найдены — проверьте номера");
            return 1;
        }

        foreach (var s in found)
            Console.WriteLine($"Скилл {s.Id} «{s.Name ?? "?"}» ур. {s.Level}: объект 0x{s.Skill:X8}, ElementSkill 0x{s.Element:X8}, описание 0x{s.Stub:X8}");

        var blocks = found.Select(s => s.Stub == 0 ? null : Block(game, s.Stub + (uint)from, to - from + 4)).ToList();
        if (blocks.All(b => b is null))
        {
            Console.WriteLine("Описание не прочиталось — не задан skill.range?");
            return 1;
        }

        Console.WriteLine("смещение  | " + string.Join(" | ", found.Select(s => $"{s.Id,10} int/float")));
        for (var offset = from; offset <= to; offset += 4)
        {
            var at = offset - from;
            var cells = blocks.Select(b => b is null
                ? "—"
                : $"{BitConverter.ToInt32(b, at),10} {BitConverter.ToSingle(b, at),10:0.##}");
            Console.WriteLine($"+0x{offset:X3}    | " + string.Join(" | ", cells));
        }

        return 0;
    }

    public const string NeedUsage = "  skillneed ID [УРОВЕНЬ]  что нужно, чтобы выучить скилл (и невыученный): уровень перса, дух, деньги, книга — по уровням 1…10 или одному; у перса — уровень, дух, деньги";

    /// <summary>Требования изучения скилла из его описания в памяти (как бот, <see cref="SkillNeedReader"/>). Только чтение.</summary>
    public static int Need(ServerProfile profile, GameProcess game, string[] args)
    {
        var numbers = args.Where(a => int.TryParse(a, out var n) && n != game.Pid).Select(int.Parse).ToList();
        if (numbers.Count == 0)
        {
            Console.Error.WriteLine("Номер скилла: skillneed 113 [уровень]");
            return 1;
        }
        var (id, levels) = (numbers[0], numbers.Count > 1 ? [numbers[1]] : Enumerable.Range(1, 10).ToList());
        var reader = new SkillNeedReader(game, profile.Data.Skill.Learn);
        if (!reader.Known)
        {
            Console.Error.WriteLine("❌ В профиле нет skill.learn");
            return 1;
        }
        var icons = SkillIcons.Load(game, profile.Data, out var problem);
        var stub = icons.StubOf(id);
        if (stub == 0)
        {
            Console.Error.WriteLine($"❌ Описания скилла {id} нет{(problem is null ? "" : $" ({problem})")}");
            return 1;
        }
        var names = SkillNames.LoadFromGameDirectory(Path.GetDirectoryName(game.MainModulePath)!, profile.Data.GameFiles.Pck, out _);
        var roots = GameRoots.Find(game, game.MainModuleBase, profile.Data);
        var world = new WorldReader(game, roots, profile.Data, names.Get).Read();
        var items = new ShopReader(game, roots, profile.Data);
        var h = world.Host;
        Console.WriteLine($"Скилл {id} «{names.Get(id) ?? "?"}», описание 0x{stub:X8}; у перса ур. {world.LearnedSkill(id)?.Level ?? 0}");
        Console.WriteLine($"Перс: ур. {h.Level}, дух {h.Spirit?.ToString() ?? "?"}, деньги {h.Money?.ToString() ?? "?"}, статус {h.Status?.ToString() ?? "?"}");
        var first = reader.Read(stub, 1);
        Console.WriteLine($"Наибольший уровень скилла: {first?.MaxLevel?.ToString() ?? "?"}, нужен статус: {first?.Status?.ToString() ?? "?"}"
            + (first?.Status is { } st && h.Status is { } hs ? (SkillNeed.StatusFits(st, hs) ? " (подходит)" : " (не подходит)") : ""));
        Console.WriteLine("ур. скилла | ур. перса |       дух |    деньги | книга");
        foreach (var level in levels)
        {
            var need = reader.Read(stub, level);
            static string N(int? n) => n?.ToString() ?? "?";
            Console.WriteLine($"{level,10} | {N(need?.Level),9} | {N(need?.Spirit),9} | {N(need?.Money),9} | {(need?.Book is > 0 and var book ? $"{book} «{items.Name((uint)book) ?? "?"}»" : N(need?.Book))}");
        }
        return 0;
    }

    public const string ClassUsage = "  skillclass [СМЕЩЕНИЕ]  скиллы класса перса: число описания по смещению (0x8 — класс) по всем скиллам и список скиллов класса перса с требованиями 1-го уровня";

    /// <summary>Какие скиллы — класса перса: число описания по смещению (по умолчанию +0x8) у всех описаний и список совпавших. Только чтение.</summary>
    public static int Class(ServerProfile profile, GameProcess game, string[] args)
    {
        var offset = args.Select(a => a.StartsWith("0x") ? Convert.ToUInt32(a, 16) : (uint?)null).FirstOrDefault(a => a is not null) ?? 8;
        var reader = new SkillNeedReader(game, profile.Data.Skill.Learn);
        var icons = SkillIcons.Load(game, profile.Data, out var problem);
        var names = SkillNames.LoadFromGameDirectory(Path.GetDirectoryName(game.MainModulePath)!, profile.Data.GameFiles.Pck, out _);
        var roots = GameRoots.Find(game, game.MainModuleBase, profile.Data);
        var world = new WorldReader(game, roots, profile.Data, names.Get).Read();
        var values = icons.Ids.Select(id => (Id: id, Value: game.TryReadUInt32(icons.StubOf(id) + offset, out var v) ? (int)v : int.MinValue)).ToList();
        Console.WriteLine($"Описаний: {values.Count}{(problem is null ? "" : $" ({problem})")}; перс: класс {world.Host.Class?.ToString() ?? "?"}, ур. {world.Host.Level}, дух {world.Host.Spirit?.ToString() ?? "?"}");
        Console.WriteLine($"Число +0x{offset:X} → сколько описаний:");
        foreach (var group in values.GroupBy(v => v.Value).OrderByDescending(g => g.Count()).Take(20))
            Console.WriteLine($"  {group.Key,12}: {group.Count()}");
        if (world.Host.Class is not { } cls)
            return 0;
        Console.WriteLine($"Скиллы с числом {cls} (класс перса): ид | у перса | ур. перса | дух | деньги | книга | макс | название");
        foreach (var (id, _) in values.Where(v => v.Value == cls).OrderBy(v => reader.Read(icons.StubOf(v.Id), 1)?.Level ?? 999).ThenBy(v => v.Id))
        {
            var need = reader.Read(icons.StubOf(id), 1);
            static string N(int? n) => n?.ToString() ?? "?";
            Console.WriteLine($"{id,5} | {world.LearnedSkill(id)?.Level ?? 0,2} | {N(need?.Level),4} | {N(need?.Spirit),6} | {N(need?.Money),7} | {N(need?.Book),6} | {N(need?.MaxLevel),3} | {names.Get(id) ?? "?"}");
        }
        return 0;
    }

    private static byte[]? Block(GameProcess game, uint address, int size)
    {
        var data = new byte[size];
        return game.TryRead(address, data, size) ? data : null;
    }
}
