using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using Notes.Core.Profiles;
using Notes.Core.World;

namespace Notes.Core.GameFiles;

/// <summary>
/// Места мобов, NPC и ресурсов по виду (tid) — те, по которым игра ведёт автопуть заданий. Файл игры element\configs.pck →
/// configs\coord_data.txt: строки «tid карта x высота y» в координатах мира (как позиции в памяти). У ресурса — все места, где
/// он появляется (центр места, сам ресурс встаёт рядом), у моба — несколько точек (где водится, не все места спавна), у NPC
/// обычно одна.
/// <para>
/// В боте вшит свой такой файл (с Comeback 1.4.6, tid у серверов общие) — справочник на случай, когда файла в клиенте нет или он
/// не прочитался. Файл клиента читается поверх вшитого: вид, который есть в клиенте, берётся из клиента целиком (на каждой карте
/// отдельно). У PW Classic ресурсы — в configs2.pck, по несколько точек на место (в configs.pck — только мобы и NPC заданий).
/// </para>
/// <para>
/// Точки хранятся по картам. У моба из подземелья точка в мире — это вход в подземелье (центр ящика входа), а сам он — в точках
/// карты подземелья: где искать вид, решает <see cref="Find"/> по ящикам переноса (<see cref="Maps"/>).
/// </para>
/// </summary>
public sealed class GuidePoints
{
    /// <summary>Основная карта в файле; у подземелий свои названия (a01, a02…).</summary>
    public const string MainWorld = World.MapInfo.MainWorld;

    private const string BuiltInResource = "Notes.Core.GameFiles.coord_data.txt.gz";

    // Порядок важен: что прочитано позже, то и верно (configs2 — поверх configs)
    private static readonly string[] Archives = ["configs.pck", "configs2.pck"];

    // Точка в мире у входа в подземелье дальше этого от края ящика входа — уже не вход, а место вида в мире, м. В coord_data 1.4.6
    // точки-входы — до 46 м от края (у «Логова» — центр ящика и место у пещеры), настоящие места в мире — от 190 м
    private const float EntranceSlack = 50;
    // В подземелье точка-вход в следующее — в самой двери (у Чистилища в Землях — 0,6 м от центра); мобы у выхода — уже места
    private const float InnerSlack = 5;

    private static readonly Lazy<Dictionary<string, Dictionary<int, List<Position>>>> BuiltInPoints = new(ReadBuiltIn);

    // Карта (папка) → вид → точки; основной мир — _points
    private readonly Dictionary<string, Dictionary<int, List<Position>>> _maps;
    private readonly Dictionary<int, List<Position>> _points;

    /// <summary>Точки только основного мира.</summary>
    public GuidePoints(Dictionary<int, List<Position>> points) : this(new Dictionary<string, Dictionary<int, List<Position>>> { [MainWorld] = points })
    {
    }

    private GuidePoints(Dictionary<string, Dictionary<int, List<Position>>> maps)
    {
        _maps = new Dictionary<string, Dictionary<int, List<Position>>>(maps, StringComparer.OrdinalIgnoreCase);
        _points = _maps.TryGetValue(MainWorld, out var world) ? world : [];
    }

    /// <summary>Точки по картам (папка → вид → точки) и карты клиента с ящиками переноса.</summary>
    internal static GuidePoints OfMaps(Dictionary<string, Dictionary<int, List<Position>>> maps, GameMaps? game = null)
        => new(maps) { Maps = game ?? GameMaps.Empty };

    public static GuidePoints Empty { get; } = new(new Dictionary<int, List<Position>>());

    /// <summary>Только вшитый в бота справочник.</summary>
    public static GuidePoints BuiltIn => new(BuiltInPoints.Value);

    /// <summary>Карты клиента и ящики переноса между ними; пусто — не знаем (всё — в основном мире).</summary>
    public GameMaps Maps { get; init; } = GameMaps.Empty;

    /// <summary>Сколько видов знаем.</summary>
    public int Count => _points.Count;

    /// <summary>Все виды (tid), у которых знаем места.</summary>
    public IEnumerable<int> Tids => _points.Keys;

    /// <summary>Все точки вида на основной карте; нет — пусто.</summary>
    public IReadOnlyList<Position> Of(int tid) => _points.TryGetValue(tid, out var list) ? list : [];

    /// <summary>Все точки вида на карте <paramref name="map"/> (папка); нет — пусто.</summary>
    public IReadOnlyList<Position> Of(int tid, string map)
        => _maps.TryGetValue(map, out var points) && points.TryGetValue(tid, out var list) ? list : [];

    /// <summary>
    /// Где искать вид, если перс на карте <paramref name="here"/> (папка): места этой карты; нет — мира; нет и там — карты, где мест
    /// больше всего. Место — точка вида, кроме точек у двери на другую карту, где вид водится: это вход (в мире — до
    /// <see cref="EntranceSlack"/> от ящика, в подземелье — в самой двери, как вход в Чистилище в Землях небожителей). Не знаем вид —
    /// основной мир и пусто.
    /// </summary>
    public (string Map, IReadOnlyList<Position> Points) Find(int tid, string here)
    {
        var lives = _maps.Where(m => m.Value.ContainsKey(tid)).Select(m => m.Key).ToList();
        List<Position> Places(string map)
        {
            var doors = Maps.Id(map) is { } id
                ? Maps.DoorsOn(id).Where(d => Maps.Folder(d.To) is { } to && lives.Any(m => Same(m, to))).ToList()
                : [];
            var slack = Same(map, MainWorld) ? EntranceSlack : InnerSlack;
            return Of(tid, map).Where(p => !doors.Any(d => d.Center.HorizontalDistanceTo(p) <= Math.Max(d.Extents.X, d.Extents.Y) + slack)).ToList();
        }

        if (Places(here) is { Count: > 0 } local)
            return (here, local);
        if (!Same(here, MainWorld) && Places(MainWorld) is { Count: > 0 } world)
            return (MainWorld, world);
        var best = lives.Where(m => !Same(m, here) && !Same(m, MainWorld)).Select(m => (Map: m, Points: Places(m)))
            .Where(x => x.Points.Count > 0).OrderByDescending(x => x.Points.Count).ThenBy(x => x.Map, StringComparer.OrdinalIgnoreCase).FirstOrDefault();
        if (best.Map is null)
            return (MainWorld, []);
        return (best.Map, best.Points);
    }

    /// <summary>
    /// Места вида в основном мире (<see cref="Find"/> из мира): без точек-входов на карту, где он водится (мастер телепортации Морая
    /// в мире записан у двери в Морай — это не место мастера). Живёт только на другой карте — пусто.
    /// </summary>
    public IReadOnlyList<Position> WorldPlaces(int tid) => Find(tid, MainWorld) is var (map, points) && Same(map, MainWorld) ? points : [];

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>Ближайшая к <paramref name="from"/> точка вида (по горизонтали); нет — null.</summary>
    public Position? Nearest(int tid, Position from) =>
        Of(tid).Select(p => (Position?)p).OrderBy(p => p!.Value.HorizontalDistanceTo(from)).FirstOrDefault();

    /// <summary>Все точки любых видов не дальше <paramref name="radius"/> от <paramref name="from"/> (по горизонтали), ближние — первыми.</summary>
    public IReadOnlyList<(int Tid, Position Point)> Within(Position from, float radius) =>
        _points.SelectMany(kind => kind.Value.Select(p => (Tid: kind.Key, Point: p)))
            .Select(e => (Entry: e, Distance: e.Point.HorizontalDistanceTo(from)))
            .Where(e => e.Distance <= radius)
            .OrderBy(e => e.Distance)
            .Select(e => e.Entry)
            .ToList();

    /// <summary>
    /// Вшитый справочник и поверх него — файл клиента. Файл клиента не прочитан — только вшитый и причина в
    /// <paramref name="problem"/>; <paramref name="fromClient"/> — сколько видов взято из клиента.
    /// </summary>
    public static GuidePoints LoadFromGameDirectory(string gameDirectory, GameFilesData files, out string? problem, out int fromClient)
    {
        var client = ReadClient(gameDirectory, files, out problem);
        fromClient = client is not null && client.TryGetValue(MainWorld, out var world) ? world.Count : 0;
        return OfMaps(Merge(BuiltInPoints.Value, client)._maps, GameMaps.Load(gameDirectory, files.Pck));
    }

    /// <summary>
    /// Виды из <paramref name="client"/> заменяют такие же из <paramref name="builtIn"/> целиком (на каждой карте отдельно); остальные — из
    /// вшитого.
    /// </summary>
    internal static GuidePoints Merge(Dictionary<string, Dictionary<int, List<Position>>> builtIn, Dictionary<string, Dictionary<int, List<Position>>>? client)
    {
        var maps = builtIn.ToDictionary(m => m.Key, m => new Dictionary<int, List<Position>>(m.Value), StringComparer.OrdinalIgnoreCase);
        foreach (var map in client ?? [])
        {
            if (!maps.TryGetValue(map.Key, out var points))
                maps[map.Key] = points = [];
            foreach (var pair in map.Value)
                points[pair.Key] = pair.Value;
        }
        return new GuidePoints(maps);
    }

    private static Dictionary<string, Dictionary<int, List<Position>>>? ReadClient(string gameDirectory, GameFilesData files, out string? problem)
    {
        problem = "Не найдены configs.pck/configs2.pck в " + gameDirectory;
        Dictionary<string, Dictionary<int, List<Position>>>? points = null;
        foreach (var archive in Archives)
        {
            var path = Path.Combine(gameDirectory, archive);
            if (!File.Exists(path))
                continue;

            try
            {
                var data = PckArchive.ReadFile(path, "\\coord_data.txt", files.Pck);
                if (data is null)
                {
                    if (points is null)
                        problem = $"В {archive} нет coord_data.txt";
                    continue;
                }

                points ??= new Dictionary<string, Dictionary<int, List<Position>>>(StringComparer.OrdinalIgnoreCase);
                foreach (var map in Parse(Decode(data)))
                {
                    if (!points.TryGetValue(map.Key, out var kinds))
                        points[map.Key] = kinds = [];
                    foreach (var pair in map.Value)
                        kinds[pair.Key] = pair.Value;
                }
                problem = null;
            }
            catch (Exception e) when (e is IOException or InvalidDataException)
            {
                if (points is null)
                    problem = $"{archive}: {e.Message}";
            }
        }

        return points;
    }

    private static Dictionary<string, Dictionary<int, List<Position>>> ReadBuiltIn()
    {
        using var stream = typeof(GuidePoints).Assembly.GetManifestResourceStream(BuiltInResource)
                           ?? throw new InvalidOperationException("В сборке нет " + BuiltInResource);
        using var gzip = new GZipStream(stream, CompressionMode.Decompress);
        using var text = new MemoryStream();
        gzip.CopyTo(text);
        return Parse(Decode(text.ToArray()));
    }

    // Файл в GBK; нужны только числа и латинское название карты — кодировка не важна
    private static string Decode(byte[] data) => Encoding.GetEncoding(28591).GetString(data);

    /// <summary>Строки «tid карта x высота y» по картам (папка → вид → точки); заголовок и строки не по формату пропускаются.</summary>
    internal static Dictionary<string, Dictionary<int, List<Position>>> Parse(string text)
    {
        var maps = new Dictionary<string, Dictionary<int, List<Position>>>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in text.Split('\n'))
        {
            var f = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (f.Length < 5 || !int.TryParse(f[0], NumberStyles.None, CultureInfo.InvariantCulture, out var tid)
                || !TryFloat(f[2], out var x) || !TryFloat(f[3], out var height) || !TryFloat(f[4], out var y))
                continue;

            if (!maps.TryGetValue(f[1], out var points))
                maps[f[1]] = points = [];
            if (!points.TryGetValue(tid, out var list))
                points[tid] = list = [];
            list.Add(new Position(x, height, y));
        }

        return maps;
    }

    private static bool TryFloat(string s, out float value) =>
        float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
}
