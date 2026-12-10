using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Notes.Core.Profiles;
using Notes.Core.Travel;
using Notes.Core.World;

namespace Notes.Probe;

/// <summary>
/// Переходы склада (прыжки, спуски — <see cref="NavLink"/>) вокруг точки: что нашёл строитель, без клиента и без сетки в памяти.
/// </summary>
internal static class NavLinksCommand
{
    public const string Usage =
        "  nav links X Y [R] [--game папка] [--store папка]  переходы склада вокруг точки (начало ближе R м, по умолчанию 32): вид,\n"
        + "            откуда → куда, по высоте, длина, время с надбавками, «на модель»; ближние — первыми (до 100 строк), итог по видам;\n"
        + "            склад в сетке, как у бота: сколько переходов не связались (начало или конец без многоугольника)";

    private const float DefaultRadius = 32;
    private const int MaxLines = 100, LooseLines = 20;

    public static int Run(ServerProfile profile, NavBuildJob job, string? gameDir, IReadOnlyList<string> words)
    {
        var numbers = words.Select(Number).ToList();
        if (numbers.Count is not (2 or 3) || numbers.Any(n => n is null))
        {
            Console.WriteLine(Usage);
            return 1;
        }
        float x = numbers[0]!.Value, y = numbers[1]!.Value, r = numbers.Count == 3 ? numbers[2]!.Value : DefaultRadius;

        gameDir ??= Environment.GetEnvironmentVariable("NOTES_" + profile.Name.Replace(".", "").Replace(" ", "").ToUpperInvariant() + "_DIR");
        if (string.IsNullOrEmpty(gameDir))
        {
            Console.WriteLine("❌ не знаю папку игры: --game <папка element>");
            return 2;
        }
        if (MapFiles.Open(gameDir!, job.Map, profile.Data.GameFiles.Pck, out var problem) is not { } files)
        {
            Console.WriteLine($"❌ {problem}");
            return 2;
        }
        var grid = new NavGrid(files.Width, files.Height, job.Settings);
        var store = new NavStore(job.StoreRoot ?? NavStore.DefaultRoot);

        var links = new List<NavLink>();
        int read = 0, missing = 0;
        foreach (var quad in grid.QuadsAround(x, y, r))
        {
            var print = NavStore.Fingerprint(files, grid, quad);
            for (var part = 0; part < grid.PartCount; part++)
            {
                var (minX, minY, maxX, maxY) = grid.PartBounds(quad, part);
                if (x + r < minX || x - r > maxX || y + r < minY || y - r > maxY)
                    continue;
                if (store.ReadPart(profile.Id, job.Map, quad, part, job.Settings, print) is not { } built)
                {
                    missing++;
                    continue;
                }
                read++;
                links.AddRange(built.Links.Where(l => Distance(l, x, y) <= r));
            }
        }
        Console.WriteLine($"Склад {store.Root}; вокруг ({x:0.0}; {y:0.0}) в {r:0} м: частей прочитано {read}"
                          + (missing > 0 ? $", не построено {missing} (nav prepare)" : ""));

        foreach (var l in links.OrderBy(l => Distance(l, x, y)).Take(MaxLines))
        {
            Position from = new(l.FromX, l.FromH, l.FromY), to = new(l.ToX, l.ToH, l.ToY);
            Console.WriteLine($"  {Distance(l, x, y),5:0.0} м  {Fmt(from)} → {Fmt(to)}  "
                              + NavPathCommand.Link(l.Kind, l.Flags, from, to, NavCosts.RunSpeed, files.Jumps));
        }
        if (links.Count > MaxLines)
            Console.WriteLine($"  … ещё {links.Count - MaxLines}");
        Console.WriteLine($"Переходов {links.Count}: "
                          + string.Join(", ", Enum.GetValues(typeof(NavLinkKind)).Cast<NavLinkKind>()
                              .Select(k => $"{NavPathCommand.Kind(k)} {links.Count(l => l.Kind == k)}"))
                          + $"; на модель {links.Count(l => (l.Flags & NavLinkFlags.OntoModel) != 0)}");
        if (read > 0)
            Loose(profile, job, files, store, x, y, r);
        return 0;
    }

    // Склад — в сетку, как у бота: не связавшиеся переходы (начало или конец не нашли многоугольник в допуске по высоте) поиску не видны
    private static void Loose(ServerProfile profile, NavBuildJob job, MapFiles files, NavStore store, float x, float y, float r)
    {
        using var nav = NavMap.Open(store, profile.Id, files, job.Settings, new Land(files, store.BodiesFor(profile.Id, files)));
        nav.Prepare(new Position(x, 0, y)).Wait();
        var states = nav.Links(x - r, y - r, x + r, y + r).Result.Where(s => Distance(s.Link, x, y) <= r).ToList();
        var loose = states.Where(s => !s.Start || !s.End).OrderBy(s => Distance(s.Link, x, y)).ToList();
        // Начало не связалось — конец Detour и не ищет
        Console.WriteLine($"В сетке: переходов {states.Count}, не связались {loose.Count} (начало {loose.Count(s => !s.Start)}, "
                          + $"только конец {loose.Count(s => s.Start && !s.End)})");
        foreach (var s in loose.Take(LooseLines))
            Console.WriteLine($"  не связан{(s.Start ? "" : " с начала")}{(s.End ? "" : " с конца")}: "
                              + $"{Fmt(new Position(s.Link.FromX, s.Link.FromH, s.Link.FromY))} → {Fmt(new Position(s.Link.ToX, s.Link.ToH, s.Link.ToY))} "
                              + NavPathCommand.Kind(s.Link.Kind));
    }

    private static float Distance(NavLink l, float x, float y)
        => (float)Math.Sqrt((l.FromX - x) * (l.FromX - x) + (l.FromY - y) * (l.FromY - y));

    private static float? Number(string s)
        => float.TryParse(s.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var f) ? f : null;

    private static string Fmt(Position p) => $"({p.X:0.0}; {p.Y:0.0}; h {p.Height:0.00})";
}
