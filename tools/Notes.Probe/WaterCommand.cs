using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using Notes.Core.Brain;
using Notes.Core.GameFiles;
using Notes.Core.Memory;
using Notes.Core.Navigation;
using Notes.Core.Profiles;
using Notes.Core.World;

namespace Notes.Probe;

/// <summary>
/// Перс и вода, как их видит бот (<see cref="WaterHere"/>): что в памяти (земля, вода, воздух) и что по файлам клиента (поверхность,
/// дно, глубина). Раз в полсекунды печатает перемены. Только чтение памяти; перса двигает владелец.
/// </summary>
internal static class WaterCommand
{
    public const string Usage =
        "  water [секунд]  перс и вода, как видит бот: в памяти (земля/вода/воздух) и по файлам клиента (поверхность, дно, глубина);\n"
        + "            итог — «на суше», «стоит в воде», «плывёт»; раз в 0,5 с — перемены, 300 с; только чтение";

    public static int Run(ServerProfile profile, GameProcess game, string[] args)
    {
        var seconds = args.Select(a => int.TryParse(a, out var n) && n is > 0 and <= 1800 ? n : 0).FirstOrDefault(n => n > 0);
        if (seconds == 0)
            seconds = 300;
        if (AirMap.Open(Path.GetDirectoryName(game.MainModulePath)!, GuidePoints.MainWorld, profile.Data.GameFiles.Pck, out var problem) is not { } map)
        {
            Console.WriteLine($"❌ {problem}");
            return 2;
        }
        var planner = new PathPlanner(map);
        var roots = GameRoots.Find(game, game.MainModuleBase, profile.Data);
        var reader = new WorldReader(game, roots, profile.Data, _ => null);

        // Место вокруг перса — сразу (секунды), чтобы первая строка была с глубиной
        var start = reader.Read().Host.Position;
        planner.SpaceAround(start, start);

        var clock = Stopwatch.StartNew();
        string? last = null;
        while (clock.Elapsed.TotalSeconds < seconds)
        {
            var host = reader.Read().Host;
            var p = host.Position;
            var water = WaterHere.Of(host, planner);
            var space = planner.SpaceAround(p, p);
            var ground = space.Ground(p.X, p.Y);
            var surface = (space as IWaterSpace)?.WaterSurface(p.X, p.Y);
            var memory = host.Flying == true ? "воздух" : host.InWater == true ? "вода" : host.InWater == false ? "земля" : "?";
            var line = $"{water}  | память: {memory} | файлы: поверхность {Fmt(surface)}, дно {Fmt(ground)}";
            if (line != last)
            {
                Console.WriteLine($"{clock.Elapsed.TotalSeconds,6:0.0} с  ({p.X:0.0}; {p.Y:0.0}; h {p.Height:0.0})  {line}");
                last = line;
            }
            Thread.Sleep(500);
        }
        return 0;
    }

    private static string Fmt(float? v) => v is { } x ? $"{x:0.0}" : "нет";
}
