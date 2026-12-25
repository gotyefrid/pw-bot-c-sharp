using System;
using System.IO;
using System.Linq;
using Notes.Core.GameFiles;
using Notes.Core.Memory;
using Notes.Core.Profiles;
using Notes.Core.World;

namespace Notes.Probe;

/// <summary>
/// Учителя скиллов глазами бота: с кем открыт разговор, кто учит скиллам класса перса, где стоит и на какой карте, и предыдущие скиллы.
/// Только чтение памяти и файлов клиента.
/// </summary>
internal static class TeachersCommand
{
    public const string Usage =
        "  teachers [0xСМЕЩЕНИЕ]  с кем разговор и учит ли он; учителя скиллов класса перса и их места; предыдущие скиллы (по смещению описания, без него — из профиля)";

    public static int Run(ServerProfile profile, GameProcess game, string[] args)
    {
        var data = profile.Data;
        var directory = Path.GetDirectoryName(game.MainModulePath)!;
        var roots = GameRoots.Find(game, game.MainModuleBase, data);
        var names = SkillNames.LoadFromGameDirectory(directory, data.GameFiles.Pck, out _);
        var icons = SkillIcons.Load(game, data, out _);
        var world = new WorldReader(game, roots, data, names.Get).Read();
        var talk = world.TalkNpc is { } wid ? world.Npcs.FirstOrDefault(n => n.Wid == wid) : null;
        Console.WriteLine($"Разговор: {(world.TalkNpc is { } t ? $"0x{t:X8}" : "не читается")} {talk?.Name}, учит скиллам: {talk?.Teaches?.Count ?? 0}; "
                          + $"окно NPC: {world.NpcDialogOpen?.ToString() ?? "?"}, окно «Умения»: {world.SkillDialogOpen?.ToString() ?? "?"}");
        if (world.Host.Class is not { } cls || world.Npcs.FirstOrDefault(n => n.Kind == NpcKind.Npc && n.Tid > 0)?.Tid is not { } sample)
        {
            Console.WriteLine("Класс перса или NPC рядом не прочитаны");
            return 1;
        }
        var guide = GuidePoints.LoadFromGameDirectory(directory, data.GameFiles, out var problem, out _);
        if (problem is not null)
            Console.WriteLine($"Места: {problem}");
        var teachers = new TeacherReader(game, roots, data).All(guide, new ShopReader(game, roots, data), sample);
        var offset = args.Where(a => a.StartsWith("0x")).Select(a => (uint?)Convert.ToUInt32(a, 16)).FirstOrDefault();
        var o = data.Skill.Learn;
        var reader = new SkillNeedReader(game, offset is null ? o : new SkillLearnOffsets
        {
            Spirit = o.Spirit, Level = o.Level, Book = o.Book, Money = o.Money, MaxLevel = o.MaxLevel, Class = o.Class, Status = o.Status, Previous = offset.Value,
        });
        var mine = icons.Ids.Where(id => reader.ClassOf(icons.StubOf(id)) == cls).OrderBy(id => id).ToList();
        Console.WriteLine($"Учителей {teachers.Count}, с местами на картах: {string.Join(", ", teachers.SelectMany(x => x.Places).GroupBy(p => p.Map).Select(g => $"{guide.Maps.Name(g.Key) ?? "?"} [{g.Key}] {g.Count()}"))}");
        foreach (var teacher in teachers.OrderByDescending(x => mine.Count(x.Skills.Contains)))
            Console.WriteLine($"  {teacher.Tid,6} {teacher.Name}: всего {teacher.Skills.Count}, класса перса {mine.Count(teacher.Skills.Contains)}; "
                              + string.Join(" ", teacher.Places.Select(p => $"[{p.Map}] {p.At}")));
        Console.WriteLine($"Скиллы класса {cls}: ид | у перса | ур. перса | дух | деньги | книга | статус | сначала | учителей | название");
        foreach (var id in mine)
        {
            var level = (world.LearnedSkill(id)?.Level ?? 0) + 1;
            if (reader.Read(icons.StubOf(id), level) is not { } n)
                continue;
            static string N(int? v) => v?.ToString() ?? "?";
            Console.WriteLine($"{id,5} | {level - 1,2} | {N(n.Level),4} | {N(n.Spirit),6} | {N(n.Money),7} | {N(n.Book),6} | {N(n.Status),3} | "
                              + $"{string.Join(", ", n.Previous.Select(p => $"{p.Skill} ур. {p.Level}"))} | {teachers.Count(x => x.Skills.Contains(id))} | {names.Get(id)}");
        }
        return 0;
    }
}
