using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Notes.Core.Profiles;
using Notes.Core.World;

namespace Notes.Core.GameFiles;

/// <summary>
/// Ящик переноса из maps\&lt;карта&gt;\region.clt: перс встал в ящик на карте <see cref="From"/> — клиент сам просит сервер перенести
/// на карту <see cref="To"/> в точку <see cref="Target"/>. Ящик — центр и полуразмеры по осям (<see cref="Extents"/>); <see cref="Level"/> —
/// с какого уровня пускает (0 — всех).
/// </summary>
public sealed record MapTransfer(int To, int From, int Level, Position Center, Position Extents, Position Target)
{
    /// <summary>Внутри ли ящика точка (как проверяет клиент: по трём осям).</summary>
    public bool Holds(Position p)
        => Math.Abs(p.X - Center.X) <= Extents.X && Math.Abs(p.Y - Center.Y) <= Extents.Y && Math.Abs(p.Height - Center.Height) <= Extents.Height;
}

/// <summary>
/// Карты клиента: номер ↔ папка в maps ↔ название (configs.pck → instance.txt) и ящики переноса между ними (maps\*\region.clt).
/// По ним автопуть ведёт на другую карту: к ящику входа, на цепочке карт — к ящику первой из них (<see cref="Door"/>).
/// </summary>
public sealed class GameMaps
{
    /// <summary>Номер основного мира.</summary>
    public const int WorldId = 1;

    // Ящик шире этого (полуразмер по земле, м) — не дверь, а ловушка на всю карту («упал — вернуло к началу»): путь его не обходит
    private const float MaxDoor = 100;

    private static readonly Regex Comment = new(@"//[^\n]*", RegexOptions.Compiled);
    private static readonly Regex MapBlock = new(@"""([^""]*)""\s*\{\s*(\d+)\s*""([^""]*)""", RegexOptions.Compiled);
    private static readonly Regex Version = new(@"version\s+(\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex TransBlock = new(@"\[trans\]([^\[]*)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex Number = new(@"-?\d+(?:\.\d+)?", RegexOptions.Compiled);

    private readonly Dictionary<int, (string Folder, string Name)> _maps;
    private readonly Dictionary<string, int> _ids;

    public GameMaps(IReadOnlyDictionary<int, (string Folder, string Name)> maps, IReadOnlyList<MapTransfer> transfers)
    {
        _maps = maps.ToDictionary(m => m.Key, m => m.Value);
        // У одной папки бывает несколько номеров — берём первый (меньший)
        _ids = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var map in _maps.OrderBy(m => m.Key))
            if (!_ids.ContainsKey(map.Value.Folder))
                _ids[map.Value.Folder] = map.Key;
        Transfers = transfers;
    }

    public static GameMaps Empty { get; } = new(new Dictionary<int, (string, string)>(), []);

    /// <summary>Все ящики переноса всех карт.</summary>
    public IReadOnlyList<MapTransfer> Transfers { get; }

    /// <summary>Что не прочиталось (список карт, ящики); null — всё прочитано.</summary>
    public string? Problem { get; init; }

    /// <summary>Номер карты по папке («a06» → 106); не знаем — null.</summary>
    public int? Id(string folder) => _ids.TryGetValue(folder, out var id) ? id : null;

    /// <summary>Папка карты по номеру; не знаем — null.</summary>
    public string? Folder(int id) => _maps.TryGetValue(id, out var map) ? map.Folder : null;

    /// <summary>Название карты по номеру («Логово бешеных волков»); не знаем — null.</summary>
    public string? Name(int id) => _maps.TryGetValue(id, out var map) && map.Name.Length > 0 ? map.Name : null;

    /// <summary>
    /// Двери карты <paramref name="map"/>: ящики переноса на другую карту (вход в подземелье, выход из него). Ящики внутри карты и
    /// ловушки размером с карту — не двери.
    /// </summary>
    public IEnumerable<MapTransfer> DoorsOn(int map)
        => Transfers.Where(t => t.From == map && t.To != map && Math.Max(t.Extents.X, t.Extents.Y) <= MaxDoor);

    /// <summary>
    /// Куда идти с карты <paramref name="from"/>, чтобы попасть на карту <paramref name="to"/>: дверь этой карты на кратчайшей (по числу
    /// переходов) цепочке, из таких — ближайшая к <paramref name="at"/>. Двери, которые пускают с уровня выше <paramref name="level"/>,
    /// — не путь (игра не перенесёт); null — уровень не смотрим. Та же карта или пути нет — null.
    /// </summary>
    public MapTransfer? Door(int from, int to, Position at, int? level = null)
        => from == to ? null : _doors.GetOrAdd((from, to, level), x => FirstDoors(x.From, x.To, x.Level)).OrderBy(t => t.Center.HorizontalDistanceTo(at)).FirstOrDefault();

    // Двери первого перехода: ящики не меняются, а план заданий спрашивает их для каждого места на другой карте
    private readonly ConcurrentDictionary<(int From, int To, int? Level), List<MapTransfer>> _doors = new();

    private List<MapTransfer> FirstDoors(int from, int to, int? level)
    {
        // Сколько переходов до цели — назад от неё по слоям
        var steps = new Dictionary<int, int> { [to] = 0 };
        var doors = Transfers.Where(t => t.To != t.From && Math.Max(t.Extents.X, t.Extents.Y) <= MaxDoor && (level is null || t.Level <= level)).ToList();
        for (var layer = 0; !steps.ContainsKey(from); layer++)
        {
            var next = doors.Where(t => !steps.ContainsKey(t.From) && steps.TryGetValue(t.To, out var s) && s == layer).Select(t => t.From).Distinct().ToList();
            if (next.Count == 0)
                return [];
            foreach (var map in next)
                steps[map] = layer + 1;
        }
        return doors.Where(t => t.From == from && steps.TryGetValue(t.To, out var s) && s == steps[from] - 1).ToList();
    }

    /// <summary>Список карт из instance.txt и ящики из maps\*\region.clt папки element; не прочиталось — что есть и причина в <see cref="Problem"/>.</summary>
    public static GameMaps Load(string gameDirectory, PckFormat format)
    {
        var problems = new List<string>();
        var maps = JumpLimits.ReadText(gameDirectory, format, out var problem) is { } text ? ParseMaps(text) : [];
        if (problem is not null)
            problems.Add("список карт: " + problem);

        var transfers = new List<MapTransfer>();
        var folder = Path.Combine(gameDirectory, "maps");
        if (Directory.Exists(folder))
        {
            foreach (var file in Directory.GetDirectories(folder).Select(d => Path.Combine(d, "region.clt")).Where(File.Exists))
            {
                try
                {
                    using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    using var reader = new StreamReader(stream, Encoding.Unicode, detectEncodingFromByteOrderMarks: true);
                    transfers.AddRange(ParseTransfers(reader.ReadToEnd()));
                }
                catch (IOException e)
                {
                    problems.Add($"{Path.GetFileName(Path.GetDirectoryName(file))}: {e.Message}");
                }
            }
        }
        else
            problems.Add("нет папки maps");

        return new GameMaps(maps, transfers) { Problem = problems.Count == 0 ? null : string.Join("; ", problems) };
    }

    /// <summary>Блоки <c>"название" { номер "папка" …</c> из instance.txt: номер → папка и название.</summary>
    internal static Dictionary<int, (string Folder, string Name)> ParseMaps(string text)
    {
        var maps = new Dictionary<int, (string, string)>();
        foreach (Match m in MapBlock.Matches(Comment.Replace(text, "")))
            maps[int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture)] = (m.Groups[3].Value, m.Groups[1].Value.Trim());
        return maps;
    }

    /// <summary>
    /// Ящики из region.clt: после <c>[trans]</c> — на какую карту, с какой (с версии 3), с какого уровня (с версии 5), центр
    /// «x, высота, y», полуразмеры, точка переноса.
    /// </summary>
    internal static List<MapTransfer> ParseTransfers(string text)
    {
        text = Comment.Replace(text, "");
        var version = Version.Match(text) is { Success: true } v ? int.Parse(v.Groups[1].Value, CultureInfo.InvariantCulture) : 5;
        var ints = 1 + (version >= 3 ? 1 : 0) + (version >= 5 ? 1 : 0);
        var list = new List<MapTransfer>();
        foreach (Match block in TransBlock.Matches(text))
        {
            var n = Number.Matches(block.Groups[1].Value).Cast<Match>().Select(m => m.Value).ToList();
            if (n.Count < ints + 9)
                continue;
            float F(int i) => float.Parse(n[ints + i], NumberStyles.Float, CultureInfo.InvariantCulture);
            Position P(int i) => new(F(i), F(i + 1), F(i + 2));
            var to = (int)double.Parse(n[0], CultureInfo.InvariantCulture);
            var from = ints >= 2 ? (int)double.Parse(n[1], CultureInfo.InvariantCulture) : WorldId;
            var level = ints >= 3 ? (int)double.Parse(n[2], CultureInfo.InvariantCulture) : 0;
            list.Add(new MapTransfer(to, from, level, P(0), P(3), P(6)));
        }
        return list;
    }
}
