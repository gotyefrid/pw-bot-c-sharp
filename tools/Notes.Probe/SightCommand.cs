using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using Notes.Core.Memory;
using Notes.Core.Profiles;
using Notes.Core.World;

namespace Notes.Probe;

/// <summary>
/// Дальность видимости вещей на земле: запомнить ближайший предмет или ресурс с этим названием и следить за ним, пока перс
/// отходит; пропал из списка — с какого расстояния. Только чтение памяти; перс двигает владелец.
/// </summary>
internal static class SightCommand
{
    public const string Usage =
        "  sight НАЗВАНИЕ [секунд]  дальность видимости вещей на земле: ближайший предмет/ресурс с этим названием — расстояние\n"
        + "            раз в секунду, пока перс отходит; пропал — с какого расстояния (вернулся в список — тоже); 300 с";

    public static int Run(ServerProfile profile, GameProcess game, string[] args)
    {
        var words = args.TakeWhile(a => a != "--server" && !int.TryParse(a, out _)).ToList();
        var name = string.Join(" ", words);
        var seconds = args.Select(a => int.TryParse(a, out var n) && n is > 0 and <= 1800 ? n : 0).FirstOrDefault(n => n > 0);
        if (seconds == 0)
            seconds = 300;
        var roots = GameRoots.Find(game, game.MainModuleBase, profile.Data);
        var reader = new WorldReader(game, roots, profile.Data, _ => null);
        var world = reader.Read();
        if (world.GroundItems.Where(i => i.Name == name).OrderBy(i => i.Offset.Direct).FirstOrDefault() is not { } item)
        {
            Console.WriteLine($"❌ «{name}» рядом нет; на земле: {string.Join(", ", world.GroundItems.Select(i => i.Name).Distinct())}");
            return 1;
        }

        var at = item.Position;
        Console.WriteLine($"Слежу за {item.Name} 0x{item.Id:X8} в ({at.X:0.0}; {at.Y:0.0}; h {at.Height:0.0}), сейчас {item.Offset.Direct:0.0} м");
        var clock = Stopwatch.StartNew();
        var seen = true;
        var lastPrint = -1.0;
        var lastSeen = 0f;
        while (clock.Elapsed.TotalSeconds < seconds)
        {
            world = reader.Read();
            var here = world.Host.Position;
            var distance = here.DistanceTo(at);
            var flat = here.HorizontalDistanceTo(at);
            var now = world.GroundItems.Any(i => i.Id == item.Id);
            if (now != seen)
            {
                Console.WriteLine(now
                    ? $"{clock.Elapsed.TotalSeconds,6:0.0} с  ✅ снова виден: {distance:0.0} м (по карте {flat:0.0})"
                    : $"{clock.Elapsed.TotalSeconds,6:0.0} с  ❌ пропал: {distance:0.0} м (по карте {flat:0.0}); последний раз виден с {lastSeen:0.0} м");
                seen = now;
            }
            if (now)
                lastSeen = distance;
            if (clock.Elapsed.TotalSeconds - lastPrint >= 1)
            {
                lastPrint = clock.Elapsed.TotalSeconds;
                Console.WriteLine($"{clock.Elapsed.TotalSeconds,6:0.0} с  {distance,6:0.0} м (по карте {flat,6:0.0})  {(now ? "виден" : "не виден")}");
            }
            Thread.Sleep(100);
        }
        return 0;
    }
}
