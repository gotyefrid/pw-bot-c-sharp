using System;
using System.IO;
using System.Linq;
using Notes.Core.GameFiles;
using Notes.Core.Memory;
using Notes.Core.Profiles;
using Notes.Core.World;

namespace Notes.Probe;

/// <summary>
/// Карты и переходы глазами бота: на какой карте перс, двери этой карты (ящики переноса), и для видов — где бот их ищет (карта,
/// точки) и через какую дверь туда идти. Только чтение памяти и файлов клиента.
/// </summary>
internal static class MapsCommand
{
    public const string Usage =
        "  maps [TID…]  карта перса и её двери (ящики переноса на другие карты); с TID — где бот ищет вид (карта, точки) и через какую дверь идти";

    public static int Run(ServerProfile profile, GameProcess game, string[] args)
    {
        var roots = GameRoots.Find(game, game.MainModuleBase, profile.Data);
        var world = new WorldReader(game, roots, profile.Data, _ => null).Read();
        var guide = GuidePoints.LoadFromGameDirectory(Path.GetDirectoryName(game.MainModulePath)!, profile.Data.GameFiles, out var problem, out _);
        var maps = guide.Maps;
        if (problem is not null)
            Console.WriteLine($"Места мобов и NPC: {problem}");
        if (maps.Problem is not null)
            Console.WriteLine($"Карты: {maps.Problem}");
        var here = world.Map;
        var at = world.Host.Position;
        Console.WriteLine($"Карта перса: {here?.ToString() ?? "не прочитана"}, перс в {at}");
        Console.WriteLine($"Карт в списке: ящиков переноса {maps.Transfers.Count}");
        if (here is null)
            return 1;

        foreach (var door in maps.DoorsOn(here.Id).OrderBy(d => d.Center.HorizontalDistanceTo(at)))
            Console.WriteLine($"  дверь → {Name(maps, door.To)}: ящик {door.Center} ±{door.Extents}, {door.Center.HorizontalDistanceTo(at):0} м"
                              + (door.Level > 0 ? $", с {door.Level} ур." : "") + $"; перенесёт в {door.Target}");

        foreach (var tid in args.TakeWhile(a => a != "--server").Select(a => int.TryParse(a, out var n) ? n : 0).Where(n => n > 0 && n != game.Pid))
        {
            var (map, points) = guide.Find(tid, here.Folder);
            var id = maps.Id(map);
            Console.WriteLine($"Вид {tid}: карта {map}{(id is { } i ? $" ({Name(maps, i)})" : "")}, точек {points.Count}"
                              + (points.Count > 0 && id == here.Id ? $", ближайшая {points.Min(p => p.HorizontalDistanceTo(at)):0} м" : ""));
            if (id is { } target && target != here.Id)
                Console.WriteLine(maps.Door(here.Id, target, at) is { } door
                    ? $"  идти через дверь → {Name(maps, door.To)}: ящик {door.Center}, {door.Center.HorizontalDistanceTo(at):0} м"
                    : "  перехода на эту карту отсюда не знаю");
        }
        return 0;
    }

    private static string Name(GameMaps maps, int id) => $"{maps.Name(id) ?? "?"} [{id} {maps.Folder(id)}]";
}
