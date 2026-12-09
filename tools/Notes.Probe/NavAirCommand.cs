using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using Notes.Core.GameFiles;
using Notes.Core.Profiles;
using Notes.Core.Travel;

namespace Notes.Probe;

/// <summary>Воздушная карта квадрата (<see cref="AirMap"/>): построить и показать замеры — время, узлы, размер.</summary>
internal static class NavAirCommand
{
    public const string Usage =
        "  nav air КВАДРАТ [КВАДРАТ …] [--game папка]  построить воздушную карту квадрата (тела — из склада, нет — из файлов игры):\n"
        + "            время, узлы (свободные, занятые, делятся, кирпичи), размер";

    public static int Run(ServerProfile profile, NavBuildJob job, string? gameDir, IReadOnlyList<string> words)
    {
        var quads = words.Select(w => int.TryParse(w, NumberStyles.Integer, CultureInfo.InvariantCulture, out var q) ? q : (int?)null).ToList();
        if (quads.Count == 0 || quads.Any(q => q is null))
        {
            Console.WriteLine(Usage);
            return 1;
        }
        gameDir ??= Environment.GetEnvironmentVariable("NOTES_" + profile.Name.Replace(".", "").Replace(" ", "").ToUpperInvariant() + "_DIR");
        if (string.IsNullOrEmpty(gameDir) || MapFiles.Open(gameDir!, job.Map, profile.Data.GameFiles.Pck, out var problem) is not { } files)
        {
            Console.WriteLine("❌ не знаю папку игры: --game <папка element>");
            return 2;
        }
        var stored = new NavStore(job.StoreRoot ?? NavStore.DefaultRoot).BodiesFor(profile.Id, files);
        foreach (var quad in quads.Select(q => q!.Value))
        {
            var (minX, minY, maxX, maxY) = files.QuadBounds(quad);
            var clock = Stopwatch.StartNew();
            var bodies = stored(quad) ?? files.BodiesIn(minX, minY, maxX, maxY);
            var read = clock.ElapsedMilliseconds;
            files.GroundAt(minX + 1, minY + 1);
            clock.Restart();
            var map = AirMap.Build(minX, minY, files.GroundAt, bodies);
            var built = clock.ElapsedMilliseconds;
            var (free, solid, mixed, bits) = map.Count();
            Console.WriteLine($"Квадрат {quad}: тел {bodies.Count} (деревьев {bodies.Count(b => b.Kind == BrushKind.Tree)}), чтение {read} мс; "
                              + $"карта {built} мс, узлов {map.Nodes} (свободных {free}, занятых {solid}, делятся {mixed}, кирпичей {bits}), "
                              + $"{map.Bytes / 1024.0 / 1024:0.0} МБ");
        }
        return 0;
    }
}
