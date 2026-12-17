using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using Notes.Core.Profiles;

namespace Notes.Core.Travel;

/// <summary>
/// Постройка квадрата в склад: части, ближние к точке, — первыми; годные части (версия, параметры, отпечаток совпали) —
/// пропускаются. Квадрат строит один процесс (замок). Запускает строитель — <c>Notes.exe --navmesh</c> (отдельный процесс:
/// постройка выделяет сотни МБ, в боте сборка мусора останавливала бы мозг); Probe и тесты зовут то же в своём процессе.
/// </summary>
public sealed record NavBuildJob
{
    /// <summary>Коды выхода строителя.</summary>
    public const int Ok = 0, BadArguments = 1, Failed = 2, Busy = 3;

    /// <summary>Профиль сервера (id: comeback146): формат архивов игры и папка склада.</summary>
    public string Server { get; init; } = "";

    /// <summary>Папка element клиента.</summary>
    public string GameDirectory { get; init; } = "";

    public string Map { get; init; } = GameFiles.GuidePoints.MainWorld;

    /// <summary>Квадрат; null — квадрат точки <see cref="NearX"/>, <see cref="NearY"/>.</summary>
    public int? Quad { get; init; }

    /// <summary>Точка мира: части ближе к ней строятся первыми.</summary>
    public float? NearX { get; init; }

    public float? NearY { get; init; }

    /// <summary>Корень склада; null — <see cref="NavStore.DefaultRoot"/>.</summary>
    public string? StoreRoot { get; init; }

    /// <summary>Потоков постройки кусков: процесс 32-битный — каждый поток держит свой heightfield куска.</summary>
    public int Threads { get; init; } = Math.Min(Environment.ProcessorCount, 8);

    public NavSettings Settings { get; init; } = new();

    /// <summary>
    /// Ключи постройки (общие у <c>Notes.exe --navmesh</c> и Probe): --near X Y, --store папка, --threads N, --cell м,
    /// --half м, --band м. Остальные слова — в <paramref name="words"/>. Ошибка в ключах — текст, иначе null.
    /// </summary>
    public static string? ParseOptions(IReadOnlyList<string> args, ref NavBuildJob job, List<string> words)
    {
        for (var i = 0; i < args.Count; i++)
        {
            string? Next() => i + 1 < args.Count ? args[++i] : null;
            switch (args[i])
            {
                case "--near":
                    if (Number(Next()) is not { } x || Number(Next()) is not { } y)
                        return "--near X Y — две координаты мира";
                    job = job with { NearX = x, NearY = y };
                    break;
                case "--store":
                    if (Next() is not { } store)
                        return "--store папка";
                    job = job with { StoreRoot = store };
                    break;
                case "--threads":
                    if (!int.TryParse(Next(), out var threads) || threads < 1)
                        return "--threads N — число потоков";
                    job = job with { Threads = threads };
                    break;
                case "--cell" or "--half" or "--band":
                    var key = args[i];
                    if (Number(Next()) is not { } value)
                        return $"{key} — число, м";
                    job = job with
                    {
                        Settings = key switch
                        {
                            "--cell" => job.Settings with { Cell = value },
                            "--half" => job.Settings with { AgentHalfWidth = value },
                            _ => job.Settings with { WallBand = value },
                        },
                    };
                    break;
                default:
                    words.Add(args[i]);
                    break;
            }
        }
        return null;
    }

    /// <summary>Ключи для <c>Notes.exe --navmesh</c> из этого задания (Probe запускает строитель отдельным процессом).</summary>
    public List<string> OptionArguments()
    {
        var args = new List<string>();
        if (NearX is { } x && NearY is { } y)
            args.AddRange(["--near", Format(x), Format(y)]);
        if (StoreRoot is not null)
            args.AddRange(["--store", StoreRoot]);
        args.AddRange(["--threads", Threads.ToString(CultureInfo.InvariantCulture)]);
        var defaults = new NavSettings();
        if (Settings.Cell != defaults.Cell)
            args.AddRange(["--cell", Format(Settings.Cell)]);
        if (Settings.AgentHalfWidth != defaults.AgentHalfWidth)
            args.AddRange(["--half", Format(Settings.AgentHalfWidth)]);
        if (Settings.WallBand != defaults.WallBand)
            args.AddRange(["--band", Format(Settings.WallBand)]);
        return args;
    }

    /// <summary>Строка аргументов <c>Notes.exe --navmesh &lt;профиль&gt; &lt;папка&gt; &lt;карта&gt; &lt;квадрат | -&gt; [ключи]</c> для этого задания.</summary>
    public string CommandLine()
    {
        var args = new List<string> { "--navmesh", Server, GameDirectory, Map, Quad?.ToString(CultureInfo.InvariantCulture) ?? "-" };
        args.AddRange(OptionArguments());
        return string.Join(" ", args.ConvertAll(a => a.IndexOf(' ') >= 0 ? $"\"{a}\"" : a));
    }

    /// <summary>Построить: открыть файлы карты по профилю и строить. Код выхода — <see cref="Ok"/> и др.</summary>
    public int Run(Action<string> report)
    {
        ServerProfile profile;
        try
        {
            profile = ProfileCatalog.Default().Load(Server);
        }
        catch (Exception e) when (e is ArgumentException or FormatException)
        {
            report($"❌ {e.Message}");
            return BadArguments;
        }
        if (MapFiles.Open(GameDirectory, Map, profile.Data.GameFiles.Pck, out var problem, report) is not { } files)
        {
            report($"❌ {problem}");
            return Failed;
        }
        var grid = new NavGrid(files.Width, files.Height, Settings);
        var quad = Quad ?? (NearX is { } x && NearY is { } y ? grid.QuadAt(x, y) : null);
        if (quad is not { } q || q < 1 || q > grid.QuadRows * grid.QuadColumns)
        {
            report("❌ нет такого квадрата на карте");
            return BadArguments;
        }
        return Build(files, NavStore.Fingerprint(files, grid, q), q, report);
    }

    /// <summary>Построить квадрат из готовой геометрии (тесты — своя геометрия и отпечаток).</summary>
    public int Build(IMapGeometry map, string fingerprint, int quad, Action<string> report)
    {
        if (Settings.Problem() is { } wrong)
        {
            report($"❌ параметры: {wrong}");
            return BadArguments;
        }
        var store = new NavStore(StoreRoot ?? NavStore.DefaultRoot);
        try
        {
            using var guard = store.LockQuad(Server, Map, quad);
            if (guard is null)
            {
                report($"Квадрат {quad} уже строит другой процесс");
                return Busy;
            }

            var builder = new NavTileBuilder(map, Settings, LandFor(map, quad));
            var parts = builder.Grid.PartsByDistance(quad, NearX, NearY);
            report($"Квадрат {quad}: частей {parts.Count} по {Settings.PartSize:0} м, кусок {Settings.TileSize:0} м, клетка {Settings.Cell} м, "
                   + $"потоков {Threads}; склад {store.MapFolder(Server, Map)}");
            var total = Stopwatch.StartNew();
            var (built, ready, bytes, links, linkSeconds) = (0, 0, 0L, 0, 0.0);
            foreach (var p in parts)
            {
                if (store.IsBuilt(Server, Map, quad, p, Settings, fingerprint))
                {
                    ready++;
                    continue;
                }
                var clock = Stopwatch.StartNew();
                var part = builder.BuildPart(quad, p, Threads);
                // Деревья, вода или рельеф не прочитались — часть построена без них: не пишем её (файл части и есть «готово») и
                // строитель кончает с провалом (сервис подождёт, а не запустит заново сразу)
                if (ReadProblems(map) is { Count: > 0 } bad)
                {
                    report($"❌ часть {p}: данные карты прочитаны с ошибкой ({string.Join("; ", bad)}) — не записана и не помечена готовой");
                    return Failed;
                }
                var size = store.WritePart(Server, Map, part, Settings, fingerprint);
                store.MarkBuilt(Server, Map, part, Settings, fingerprint, size);
                guard.Touch();
                built++;
                bytes += size;
                links += part.Links.Count;
                linkSeconds += part.LinkSeconds;
                using var self = Process.GetCurrentProcess();
                report($"  часть {p,2} ({built + ready}/{parts.Count}): кусков {part.Tiles.Count}, слоёв {part.LayerCount} (на кусок до {part.MaxLayers}), "
                       + $"областей на слой до {part.MaxRegions}, {Links(part)}, "
                       + $"{size / 1024.0 / 1024:0.00} МБ, {clock.Elapsed.TotalSeconds:0.0} с; память {self.PrivateMemorySize64 >> 20} МБ, "
                       + $"пик {self.PeakWorkingSet64 >> 20} МБ"
                       + (part.Errors > 0 ? $"; ⚠ кусков с ошибкой {part.Errors}: {FirstError(part)}" : ""));
            }
            // Тела для Местности: без них первое чтение квадрата в боте — десятки секунд (модели свои и восьми соседей)
            var bodies = "тела уже были";
            if (store.ReadBodies(Server, Map, quad, fingerprint) is null)
            {
                var clock = Stopwatch.StartNew();
                var (minX, minY, maxX, maxY) = builder.Grid.QuadBounds(quad);
                var list = AirMap.BodiesAround(map, minX, minY, maxX, maxY);
                if (ReadProblems(map) is { Count: > 0 } bad)
                {
                    report($"❌ тела квадрата {quad}: данные карты прочитаны с ошибкой ({string.Join("; ", bad)}) — не записаны");
                    return Failed;
                }
                var size = store.WriteBodies(Server, Map, quad, list, fingerprint);
                bodies = $"тел {list.Count}, {size / 1024.0 / 1024:0.0} МБ, {clock.Elapsed.TotalSeconds:0.0} с";
            }
            report($"Квадрат {quad} готов: построено частей {built} за {total.Elapsed.TotalSeconds:0} с ({bytes / 1024.0 / 1024:0.0} МБ, "
                   + $"переходов {links}, их поиск {linkSeconds:0} с по потокам), "
                   + $"уже были готовы {ready}; {bodies}");
            return Ok;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            report($"❌ склад: {e.Message}");
            return Failed;
        }
    }

    /// <summary>
    /// Местность для переходов — по тем же файлам; геометрия тестов — без переходов. Переходы уходят за квадрат меньше чем на
    /// 2 × <see cref="NavLinkFinder.Reach"/>: у соседних квадратов — тела только в этой полосе, иначе Местность читала бы целиком и
    /// их соседей (лишние секунды чтения файлов).
    /// </summary>
    private Land? LandFor(IMapGeometry map, int quad)
    {
        if (map is not MapFiles files)
            return null;
        const float near = 2 * NavLinkFinder.Reach;
        var (minX, minY, maxX, maxY) = new NavGrid(map.Width, map.Height, Settings).QuadBounds(quad);
        return new Land(files, q =>
        {
            if (q == quad)
                return null;
            var (x0, y0, x1, y1) = files.QuadBounds(q);
            return files.BodiesIn(Math.Max(x0, minX - near), Math.Max(y0, minY - near), Math.Min(x1, maxX + near), Math.Min(y1, maxY + near));
        });
    }

    // Чем карта читалась с ошибкой (пусто — ничем или карта не следит: подделки тестов)
    private static IReadOnlyList<string> ReadProblems(IMapGeometry map) => map is IMapReadProblems p ? p.ReadProblems : [];

    // Переходы части по видам и время их поиска (сумма по потокам)
    private static string Links(NavPart part)
    {
        int Count(NavLinkKind kind) => part.Links.Count(l => l.Kind == kind);
        return $"переходов {part.Links.Count} (спуск {Count(NavLinkKind.Descent)}, прыжок {Count(NavLinkKind.Jump)}, "
               + $"двойной {Count(NavLinkKind.Jump2)}, склон {Count(NavLinkKind.SlopeJump)}, спуск прыжком {Count(NavLinkKind.DescentJump)}; "
               + $"поиск {part.LinkSeconds:0.0} с)";
    }

    private static string FirstError(NavPart part)
    {
        foreach (var tile in part.Tiles)
            if (tile.Error is not null)
                return $"кусок {tile.X}×{tile.Y} — {tile.Error}";
        return "";
    }

    private static float? Number(string? s)
        => s is not null && float.TryParse(s.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var f) ? f : null;

    private static string Format(float f) => f.ToString(CultureInfo.InvariantCulture);
}
