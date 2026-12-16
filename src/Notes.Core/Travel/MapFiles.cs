using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.GameFiles;

namespace Notes.Core.Travel;

/// <summary>Карта, которая помнит, что читалась с ошибкой: построенное по ней нельзя считать готовым (<see cref="MapFiles.ReadProblems"/>).</summary>
public interface IMapReadProblems
{
    IReadOnlyList<string> ReadProblems { get; }
}

/// <summary>
/// Файлы карты игры для пути: рельеф (<see cref="TerrainHeights"/>), тела моделей сцены и деревьев целиком по квадратам карты
/// 1024 м, вода (<see cref="SceneWater"/>). Одна на процесс для папки игры и карты (<see cref="OpenShared"/>): копии бота с одним
/// клиентом читают квадрат один раз.
/// </summary>
public sealed class MapFiles : IMapGeometry, IMapReadProblems
{
    // Тела — недавние квадраты (четыре бота в разных местах с запасом): остальные забываем, понадобятся — прочитаем снова
    private readonly TileCache<IReadOnlyList<ConvexBrush>> _bodies = new(16);
    private readonly Action<string>? _report;
    private readonly System.Collections.Concurrent.ConcurrentQueue<string> _problems = new();
    private readonly object _waterLock = new();
    private readonly Lazy<JumpArc> _jumps;
    private SceneWater? _water;

    private static readonly Dictionary<string, MapFiles> Shared = new(StringComparer.OrdinalIgnoreCase);

    private MapFiles(string gameDirectory, string map, PckFormat format, TerrainHeights terrain, Action<string>? report)
    {
        GameDirectory = gameDirectory;
        Map = map;
        Format = format;
        Terrain = terrain;
        _report = report;
        _jumps = new Lazy<JumpArc>(() =>
        {
            var limited = JumpLimits.Limited(gameDirectory, map, format, out var problem);
            if (limited || problem is not null)
                _report?.Invoke(problem is null ? $"Карта {map}: прыжок ограничен — дуга ниже" : $"Прыжок на карте {map}: {problem} — как обычно");
            return JumpArc.For(limited);
        });
    }

    /// <summary>Папка element клиента.</summary>
    public string GameDirectory { get; }

    /// <summary>Карта (папка в maps: «world», подземелья).</summary>
    public string Map { get; }

    public PckFormat Format { get; }

    public TerrainHeights Terrain { get; }

    public float Width => Terrain.Width;
    public float Height => Terrain.Height;
    public float GroundStep => Terrain.Cell;
    public float? GroundAt(float x, float y) => Terrain.GroundAt(x, y);
    public float? WaterSurfaceAt(float x, float y) => Water.SurfaceAt(x, y);

    /// <summary>Дуга прыжка карты по флагу «ограничить прыжок» из instance.txt (<see cref="JumpLimits"/>): читается один раз.</summary>
    public JumpArc Jumps => _jumps.Value;

    /// <summary>Вода карты: читается один раз, при первом обращении (весь мир — пара мегабайт).</summary>
    public SceneWater Water
    {
        get
        {
            lock (_waterLock)
            {
                if (_water is null)
                {
                    _water = SceneWater.Load(GameDirectory, Map, out var problem);
                    if (_water.ReadFailed)
                        _problems.Enqueue(problem ?? "вода не прочитана");
                    _report?.Invoke(problem ?? $"Вода: областей {_water.Areas.Count}");
                }
                return _water;
            }
        }
    }

    /// <summary>Открыть карту: читается только описание рельефа; квадраты — по мере надобности. null — рельефа нет (<paramref name="problem"/>).</summary>
    public static MapFiles? Open(string gameDirectory, string map, PckFormat format, out string? problem, Action<string>? report = null)
        => TerrainHeights.Load(gameDirectory, map, out problem) is { } terrain ? new MapFiles(gameDirectory, map, format, terrain, report) : null;

    /// <summary>Как <see cref="Open"/>, но одна на процесс для этой папки игры и карты. Лог чтения — тому, кто открыл первым.</summary>
    public static MapFiles? OpenShared(string gameDirectory, string map, PckFormat format, out string? problem, Action<string>? report = null)
    {
        var key = $"{System.IO.Path.GetFullPath(gameDirectory)}|{map}|{format}";
        lock (Shared)
        {
            problem = null;
            if (Shared.TryGetValue(key, out var have))
                return have;
            var opened = Open(gameDirectory, map, format, out problem, report);
            if (opened is not null)
                Shared[key] = opened;
            return opened;
        }
    }

    /// <summary>Квадраты карты (номера с 1, строки с севера), которые задевает прямоугольник мира.</summary>
    public IEnumerable<int> QuadsIn(float minX, float minY, float maxX, float maxY) => Terrain.TilesIn(minX, minY, maxX, maxY);

    /// <summary>Границы квадрата в координатах мира.</summary>
    public (float MinX, float MinY, float MaxX, float MaxY) QuadBounds(int quad) => TerrainHeights.TileBounds(quad, Terrain.TileRows, Terrain.TileColumns);

    /// <summary>Тела квадрата: модели сцены (только из списка игры) и деревья целиком. Тела бывают шире квадрата — за его край.</summary>
    public IReadOnlyList<ConvexBrush> Bodies(int quad)
    {
        var failed = false;
        var bodies = _bodies.GetOrAdd(quad, q =>
        {
            var models = SceneObstacles.LoadFromGameDirectory(GameDirectory, Map, [q], Format, out var modelsProblem);
            var (minX, minY, maxX, maxY) = QuadBounds(q);
            var trees = SceneTrees.LoadFromGameDirectory(GameDirectory, Map, minX, minY, maxX, maxY, Format, out var treesProblem, wholeTree: true);
            var modelFiles = models.FromGameList
                ? $"моделей по списку игры {models.ModelCount}, лишних файлов пропущено {models.SkippedModels}"
                : $"моделей {models.ModelCount} (все файлы папки)";
            _report?.Invoke($"Карта: квадрат {q} — {modelFiles}, тел моделей {models.Brushes.Count}, деревьев {trees.TreeCount}"
                            + (modelsProblem is null ? "" : $"; модели: {modelsProblem}")
                            + (treesProblem is null ? "" : $"; деревья: {treesProblem}"));
            if (models.ReadFailed || trees.ReadFailed)
            {
                failed = true;
                _problems.Enqueue($"тела квадрата {q}: " + string.Join("; ", new[] { modelsProblem, treesProblem }.Where(p => p is not null)));
            }
            return models.Brushes.Concat(trees.Brushes).ToList();
        });
        // Прочитанные с ошибкой тела не запоминаем: следующий вопрос читает заново
        if (failed)
            _bodies.Forget(quad);
        return bodies;
    }

    /// <summary>
    /// Чем читалось с ошибкой за жизнь процесса (файл был, но не прочитался: тела квадрата, вода, рельеф); пусто — всё прочиталось. Нет
    /// файла (у квадрата нет деревьев, на карте нет воды) — не ошибка.
    /// </summary>
    public IReadOnlyList<string> ReadProblems
    {
        get
        {
            var list = _problems.ToList();
            if (Terrain.ReadFailures > 0)
                list.Add($"рельеф: квадрат не прочитан {Terrain.ReadFailures} раз");
            return list;
        }
    }

    // Тело из соседнего квадрата заходит через границу — соседей смотрим, если прямоугольник ближе этого к ним.
    // shortcut: 50 м — на глаз (дома, мосты), тело длиннее у самой границы потеряется; поднять, если найдётся такое
    private const float BodyReach = 50f;

    /// <summary>Тела, задевающие прямоугольник мира (из его квадратов и соседних, если он у их границы).</summary>
    public IReadOnlyList<ConvexBrush> BodiesIn(float minX, float minY, float maxX, float maxY)
        => QuadsIn(minX - BodyReach, minY - BodyReach, maxX + BodyReach, maxY + BodyReach).SelectMany(Bodies)
            .Where(b => b.MaxX > minX && b.MinX < maxX && b.MaxY > minY && b.MinY < maxY)
            .ToList();
}
