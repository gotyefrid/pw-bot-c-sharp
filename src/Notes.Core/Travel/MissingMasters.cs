using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Notes.Core.Resources;
using Notes.Core.World;

namespace Notes.Core.Travel;

/// <summary>
/// Мастера телепортации из файла клиента, которых у их места в игре нет (справочник старее сервера): вид и место. Общий для всех
/// вкладок сервера и хранится в файле — телепорт больше не строит путь через такого мастера (пересадка у пустого места забрасывала
/// всю группу на край карты). Увидели мастера у этого места — из списка вон; запись живёт <see cref="Keep"/>.
/// </summary>
public sealed class MissingMasters
{
    /// <summary>Сколько помним, что мастера нет (мог стоять только на время события).</summary>
    public static readonly TimeSpan Keep = TimeSpan.FromDays(7);

    // То же место мастера, м (мастер стоит не точно на месте из файла)
    private const float SamePlace = 50f;

    private static readonly ConcurrentDictionary<string, MissingMasters> Shared = new(StringComparer.OrdinalIgnoreCase);

    private readonly string? _file;
    private readonly object _gate = new();
    private readonly List<(int Tid, float X, float Y, DateTime At)> _list = [];

    /// <summary>Список в файле <paramref name="file"/> (null — только в памяти).</summary>
    public MissingMasters(string? file = null)
    {
        _file = file;
        if (file is null || !File.Exists(file))
            return;
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            while (reader.ReadLine() is { } line)
            {
                var parts = line.Split(';');
                if (parts.Length == 4 && int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var tid)
                    && float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var x)
                    && float.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var y)
                    && DateTime.TryParse(parts[3], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at))
                    _list.Add((tid, x, y, at));
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    /// <summary>Список сервера <paramref name="server"/>: один на процесс, файл — %AppData%\Notes\missing-masters-сервер.txt.</summary>
    public static MissingMasters For(string server)
        => Shared.GetOrAdd(server, s => new MissingMasters(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            SharedFolder.Name, $"missing-masters-{s}.txt")));

    /// <summary>Мастера вида <paramref name="tid"/> у места <paramref name="at"/> недавно не было.</summary>
    public bool Has(int tid, Position at, DateTime now)
    {
        lock (_gate)
            return _list.Any(e => e.Tid == tid && Near(e, at) && now - e.At < Keep);
    }

    /// <summary>Пришли к месту из файла — мастера нет.</summary>
    public void Add(int tid, Position at, DateTime now)
    {
        lock (_gate)
        {
            _list.RemoveAll(e => e.Tid == tid && Near(e, at) || now - e.At >= Keep);
            _list.Add((tid, at.X, at.Y, now));
            Save();
        }
    }

    /// <summary>Мастера вида <paramref name="tid"/> видно у <paramref name="at"/>: он есть — из списка вон.</summary>
    public void Seen(int tid, Position at)
    {
        lock (_gate)
            if (_list.RemoveAll(e => e.Tid == tid && Near(e, at)) > 0)
                Save();
    }

    private static bool Near((int Tid, float X, float Y, DateTime At) e, Position at)
        => new Position(e.X, at.Height, e.Y).HorizontalDistanceTo(at) <= SamePlace;

    private void Save()
    {
        if (_file is null)
            return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
            using var stream = new FileStream(_file, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            using var writer = new StreamWriter(stream, new UTF8Encoding(false));
            foreach (var (tid, x, y, at) in _list)
                writer.WriteLine(string.Join(";", tid.ToString(CultureInfo.InvariantCulture), x.ToString("0.#", CultureInfo.InvariantCulture),
                    y.ToString("0.#", CultureInfo.InvariantCulture), at.ToString("o", CultureInfo.InvariantCulture)));
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
