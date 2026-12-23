using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Notes.Core.World;

namespace Notes.Core.GameFiles;

/// <summary>
/// Области мира из maps\world\precinct.clt: в какой стоит перс — туда ведут «Городской портал» и воскрешение «в ближнем городе» (не в
/// ближайший по прямой). Области перекрываются: главная — с меньшим числом приоритета, при равенстве — последняя в файле.
/// </summary>
public sealed class TownAreas
{
    private static readonly Regex Comment = new(@"//[^\n]*", RegexOptions.Compiled);
    private static readonly Regex Token = new(@"""[^""]*""|[^\s,]+", RegexOptions.Compiled);

    // Один файл на все окна процесса: читаем раз, при первом вопросе
    private static readonly ConcurrentDictionary<string, Lazy<TownAreas>> Files = new(StringComparer.OrdinalIgnoreCase);

    private sealed record Area(int Priority, int From, int To, Position Town, Position[] Corners)
    {
        // Луч вправо пересекает границу нечётное число раз — внутри
        public bool Holds(Position p)
        {
            var inside = false;
            for (int i = 0, j = Corners.Length - 1; i < Corners.Length; j = i++)
            {
                var (a, b) = (Corners[i], Corners[j]);
                if ((a.Y > p.Y) != (b.Y > p.Y) && p.X < (b.X - a.X) * (p.Y - a.Y) / (b.Y - a.Y) + a.X)
                    inside = !inside;
            }
            return inside;
        }
    }

    private readonly List<Area> _areas = [];

    /// <summary>Почему областей нет; null — прочитаны.</summary>
    public string? Problem { get; private init; }

    public int Count => _areas.Count;

    /// <summary>Точки городов, куда ведут области, без повторов.</summary>
    public IEnumerable<Position> Towns => _areas.Select(a => a.Town).Distinct();

    /// <summary>Куда перенесёт «в город» с места <paramref name="at"/> основного мира; null — не знаем или город на другой карте.</summary>
    public Position? Town(Position at)
    {
        Area? best = null;
        foreach (var area in _areas)
            if (area.From == GameMaps.WorldId && (best is null || area.Priority <= best.Priority) && area.Holds(at))
                best = area;
        return best is { To: GameMaps.WorldId } ? best.Town : null;
    }

    /// <summary>Области файла; не прочитался — пустые, причина в <see cref="Problem"/>.</summary>
    public static TownAreas Of(string file) => Files.GetOrAdd(file, f => new Lazy<TownAreas>(() => Load(f))).Value;

    private static TownAreas Load(string file)
    {
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream, Encoding.Unicode, detectEncodingFromByteOrderMarks: true);
            return Parse(reader.ReadToEnd());
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new TownAreas { Problem = e.Message };
        }
    }

    /// <summary>
    /// Текст файла: «version N», метка времени, дальше области — название; номер, сколько углов, сколько меток, приоритет, карта города,
    /// сколько мелодий, пауза, повтор, своя карта (с версии 6 ещё владение, с 7 — защита от PK); точка города; углы; метки (название и
    /// место); звук, мелодии, звук ночью. Места — «x, высота, y». Что-то не сошлось — областей нет совсем: по половине файла город был бы
    /// чужим, а перенос потрачен.
    /// </summary>
    internal static TownAreas Parse(string text)
    {
        var areas = new TownAreas();
        var token = Token.Match(Comment.Replace(text, ""));
        try
        {
            var version = Next() == "version" ? Int() : 0;
            if (version is < 4 or > 7)
                return new TownAreas { Problem = "незнакомый вид файла областей" };
            Next();
            while (token.Success)
            {
                Quoted();
                Next();
                var (corners, marks, priority, to, music) = (Int(), Int(), Int(), Int(), Int());
                Next();
                Next();
                var from = Int();
                for (var extra = 6; extra <= version; extra++)
                    Next();
                if (corners < 3)
                    throw new FormatException($"у области {corners} углов");
                var town = Place();
                var border = new List<Position>();
                for (var i = 0; i < corners; i++)
                    border.Add(Place());
                for (var i = 0; i < marks; i++)
                {
                    Quoted();
                    Place();
                }
                for (var i = 0; i < music + 2; i++)
                    Quoted();
                areas._areas.Add(new Area(priority, from, to, town, border.ToArray()));
            }
            return areas.Count > 0 ? areas : new TownAreas { Problem = "областей в файле нет" };
        }
        catch (Exception e) when (e is FormatException or OverflowException)
        {
            return new TownAreas { Problem = $"файл областей не разобрать после {areas.Count}-й: {e.Message}" };
        }

        string Next()
        {
            if (!token.Success)
                throw new FormatException("файл обрывается");
            var value = token.Value;
            token = token.NextMatch();
            return value;
        }

        void Quoted()
        {
            if (Next() is var name && name[0] != '"')
                throw new FormatException($"вместо названия «{name}»");
        }

        int Int() => int.Parse(Next(), NumberStyles.Integer, CultureInfo.InvariantCulture);
        float Number() => float.Parse(Next(), NumberStyles.Float, CultureInfo.InvariantCulture);
        Position Place() => new(Number(), Number(), Number());
    }
}
