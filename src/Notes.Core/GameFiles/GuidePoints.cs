using System;
using System.Collections.Concurrent;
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
/// Точки хранятся по картам. У моба из подземелья точка в мире — это вход в подземелье (центр ящика входа или место у NPC, который
/// пускает), а сам он — в точках карты подземелья: где искать вид, решает <see cref="Find"/> по ящикам переноса (<see cref="Maps"/>)
/// и по точкам, общим для всех обитателей карты.
/// </para>
/// </summary>
public sealed class GuidePoints
{
    /// <summary>Основная карта в файле; у подземелий свои названия (a01, a02…).</summary>
    public const string MainWorld = World.MapInfo.MainWorld;

    private const string BuiltInResource = "Notes.Core.GameFiles.coord_data.txt.gz";

    // Порядок важен: что прочитано позже, то и верно (configs2 — поверх configs)
    private static readonly string[] Archives = ["configs.pck", "configs2.pck"];

    // Точка в мире дальше этого от края ящика входа — уже не вход, а место вида в мире, м: у входа стоят и свои мобы («Заколдованный
    // скелет» — в 28 м от «Могильника героя»). Входы дальше от двери узнаём по общей точке (EntranceKinds)
    private const float EntranceSlack = 10;
    // В подземелье точка-вход в следующее — в самой двери (у Чистилища в Землях — 0,6 м от центра); мобы у выхода — уже места
    private const float InnerSlack = 5;
    // Общая точка-вход: её делят не меньше стольких видов, и живут на той карте почти все (доля). В coord_data 1.4.6 точку входа делят
    // от 12 до 422 видов (на 1.3.6 и PW Classic — от 11), настоящее место — не больше 6
    private const int EntranceKinds = 10;
    private const float EntranceShare = 0.9f;

    private static readonly Lazy<Dictionary<string, Dictionary<int, List<Position>>>> BuiltInPoints = new(ReadBuiltIn);

    // Карта (папка) → вид → точки; основной мир — _points
    private readonly Dictionary<string, Dictionary<int, List<Position>>> _maps;
    private readonly Dictionary<int, List<Position>> _points;
    // Карта (папка) → общая точка-вход → папки карт, куда она ведёт
    private readonly Lazy<Dictionary<string, Dictionary<Position, HashSet<string>>>> _entrances;

    /// <summary>Точки только основного мира.</summary>
    public GuidePoints(Dictionary<int, List<Position>> points) : this(new Dictionary<string, Dictionary<int, List<Position>>> { [MainWorld] = points })
    {
    }

    private GuidePoints(Dictionary<string, Dictionary<int, List<Position>>> maps)
    {
        _maps = new Dictionary<string, Dictionary<int, List<Position>>>(maps, StringComparer.OrdinalIgnoreCase);
        _points = _maps.TryGetValue(MainWorld, out var world) ? world : [];
        _entrances = new(FindEntrances);
    }

    // Всем обитателям подземелья игра пишет в мире одну и ту же точку — где в него входят. Двери рядом может не быть: вход у NPC,
    // дверь в сотне метров («Лабиринт времени») или ведёт на карту по дороге («Зеленый курган» — через «Могильник героя»)
    private Dictionary<string, Dictionary<Position, HashSet<string>>> FindEntrances()
    {
        var homes = _maps.Where(m => !Same(m.Key, MainWorld)).SelectMany(m => m.Value.Keys.Select(tid => (Tid: tid, Map: m.Key)))
            .ToLookup(x => x.Tid, x => x.Map);
        var all = new Dictionary<string, Dictionary<Position, HashSet<string>>>(StringComparer.OrdinalIgnoreCase);
        foreach (var map in _maps)
        {
            var entrances = all[map.Key] = [];
            foreach (var at in map.Value.SelectMany(kind => kind.Value.Distinct().Select(p => (Tid: kind.Key, Point: p))).GroupBy(x => x.Point, x => x.Tid))
            {
                var kinds = at.Count();
                if (kinds < EntranceKinds)
                    continue;
                var to = at.SelectMany(tid => homes[tid]).Where(m => !Same(m, map.Key)).GroupBy(m => m, StringComparer.OrdinalIgnoreCase)
                    .Where(g => g.Count() >= Math.Max(EntranceKinds, kinds * EntranceShare)).Select(g => g.Key).ToList();
                if (to.Count > 0)
                    entrances[at.Key] = new HashSet<string>(to, StringComparer.OrdinalIgnoreCase);
            }
        }
        return all;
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

    /// <summary>Все виды (tid) на всех картах.</summary>
    public IEnumerable<int> AllTids => _maps.Values.SelectMany(m => m.Keys).Distinct();

    /// <summary>Места вида на каждой карте клиента, где он есть (номер карты), без входов на другие карты, где он водится.</summary>
    public IEnumerable<(int Map, IReadOnlyList<Position> Points)> Everywhere(int tid)
        => Lives(tid).Where(m => Same(m, MainWorld) || Maps.Id(m) is not null)
            .Select(m => (Maps.Id(m) ?? GameMaps.WorldId, (IReadOnlyList<Position>)Places(tid, m))).Where(x => x.Item2.Count > 0);

    /// <summary>Все точки вида на основной карте; нет — пусто.</summary>
    public IReadOnlyList<Position> Of(int tid) => _points.TryGetValue(tid, out var list) ? list : [];

    /// <summary>Все точки вида на карте <paramref name="map"/> (папка); нет — пусто.</summary>
    public IReadOnlyList<Position> Of(int tid, string map)
        => _maps.TryGetValue(map, out var points) && points.TryGetValue(tid, out var list) ? list : [];

    /// <summary>
    /// Где искать вид, если перс на карте <paramref name="here"/> (папка): места этой карты; нет — мира; нет и там — карты, где мест
    /// больше всего. Место — точка вида, кроме входов на другую карту, где вид водится: точка у двери туда (в мире — до
    /// <see cref="EntranceSlack"/> от ящика, в подземелье — в самой двери, как вход в Чистилище в Землях небожителей) или одна точка на
    /// всех обитателей той карты (<see cref="EntranceKinds"/>). Не знаем вид — основной мир и пусто.
    /// </summary>
    public (string Map, IReadOnlyList<Position> Points) Find(int tid, string here) => _found.GetOrAdd((tid, here), x => Search(x.Tid, x.Here));

    // Ответы Find: точки и карты не меняются, а план заданий спрашивает одно и то же десятки тысяч раз
    private readonly ConcurrentDictionary<(int Tid, string Here), (string Map, IReadOnlyList<Position> Points)> _found = new();

    private (string Map, IReadOnlyList<Position> Points) Search(int tid, string here)
    {
        if (Places(tid, here) is { Count: > 0 } local)
            return (here, local);
        if (!Same(here, MainWorld) && Places(tid, MainWorld) is { Count: > 0 } world)
            return (MainWorld, world);
        return Inner(tid, here) ?? (MainWorld, []);
    }

    /// <summary>Номер карты, кроме основного мира, где вид тоже живёт (мест больше всего); нигде или карты в клиенте нет — null.</summary>
    public int? AlsoOn(int tid) => Inner(tid, MainWorld) is { } inner ? Maps.Id(inner.Map) : null;

    // Не мир и не here: карта, где мест вида больше всего
    private (string Map, IReadOnlyList<Position> Points)? Inner(int tid, string here)
        => Lives(tid).Where(m => !Same(m, here) && !Same(m, MainWorld)).Select(m => (Map: m, Points: (IReadOnlyList<Position>)Places(tid, m)))
            .Where(x => x.Points.Count > 0).OrderByDescending(x => x.Points.Count).ThenBy(x => x.Map, StringComparer.OrdinalIgnoreCase)
            .Select(x => ((string, IReadOnlyList<Position>)?)x).FirstOrDefault();

    private List<string> Lives(int tid) => _maps.Where(m => m.Value.ContainsKey(tid)).Select(m => m.Key).ToList();

    // Точки вида на карте без входов на другие карты, где он водится
    private List<Position> Places(int tid, string map)
    {
        var lives = Lives(tid);
        var doors = Maps.Id(map) is { } id
            ? Maps.DoorsOn(id).Where(d => Maps.Folder(d.To) is { } to && lives.Any(m => Same(m, to))).ToList()
            : [];
        var slack = Same(map, MainWorld) ? EntranceSlack : InnerSlack;
        // Карты в клиенте нет — вести туда нечем: точка мира остаётся местом
        var shared = _entrances.Value.TryGetValue(map, out var found) ? found : null;
        return Of(tid, map).Where(p => !(shared is not null && shared.TryGetValue(p, out var to) && lives.Any(m => to.Contains(m) && Maps.Id(m) is not null))
                                       && !doors.Any(d => d.Center.HorizontalDistanceTo(p) <= Math.Max(d.Extents.X, d.Extents.Y) + slack)).ToList();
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
