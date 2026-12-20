using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Notes.Core.Clients;
using Notes.Core.Resources;
using Notes.Core.World;

namespace Notes.Core.Travel;

/// <summary>
/// Мастера телепортации из файла клиента, которых у их места в игре нет (справочник старее сервера): вид и место. Общий для всех
/// вкладок сервера и хранится в файле — телепорт больше не строит путь через такого мастера (пересадка у пустого места забрасывала
/// всю группу на край карты). Увидели мастера у этого места — из списка вон; запись живёт <see cref="Keep"/>. Файл правят и другие
/// копии бота: запись — под общим для процессов мьютексом, перечитав файл (чужие записи не теряются).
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
        Change(null);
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
        Change(list =>
        {
            list.RemoveAll(e => e.Tid == tid && Near(e, at) || now - e.At >= Keep);
            list.Add((tid, at.X, at.Y, now));
            return true;
        });
    }

    /// <summary>Мастера вида <paramref name="tid"/> видно у <paramref name="at"/>: он есть — из списка вон.</summary>
    public void Seen(int tid, Position at)
    {
        lock (_gate)
            if (!_list.Any(e => e.Tid == tid && Near(e, at)))
                return;
        Change(list => list.RemoveAll(e => e.Tid == tid && Near(e, at)) > 0);
    }

    private static bool Near((int Tid, float X, float Y, DateTime At) e, Position at)
        => new Position(e.X, at.Height, e.Y).HorizontalDistanceTo(at) <= SamePlace;

    // Под мьютексом файла: перечитать файл в память, применить правку (change → true — записать); change null — только прочитать
    private void Change(Func<List<(int Tid, float X, float Y, DateTime At)>, bool>? change)
    {
        lock (_gate)
        {
            if (_file is null)
            {
                change?.Invoke(_list);
                return;
            }
            using var mutex = new Mutex(false, MutexNames.For("missing-masters", Path.GetFullPath(_file).ToLowerInvariant()));
            var owned = false;
            try
            {
                try
                {
                    owned = mutex.WaitOne(TimeSpan.FromSeconds(2));
                }
                catch (AbandonedMutexException)
                {
                    owned = true;
                }
                var read = Read(_file);
                if (read is not null)
                {
                    _list.Clear();
                    _list.AddRange(read);
                }
                if (change?.Invoke(_list) == true)
                    Write(_file, _list);
            }
            finally
            {
                if (owned)
                    mutex.ReleaseMutex();
            }
        }
    }

    // Записи файла; нет файла — пусто; не прочитался — null (память как есть)
    private static List<(int Tid, float X, float Y, DateTime At)>? Read(string file)
    {
        var list = new List<(int Tid, float X, float Y, DateTime At)>();
        if (!File.Exists(file))
            return list;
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
                    list.Add((tid, x, y, at));
            }
            return list;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    // Атомарно (временный файл и подмена): читающий без мьютекса не увидит половину
    private static void Write(string file, List<(int Tid, float X, float Y, DateTime At)> list)
    {
        try
        {
            Settings.JsonFile.Save(file, string.Concat(list.Select(e => string.Join(";", e.Tid.ToString(CultureInfo.InvariantCulture),
                e.X.ToString("0.#", CultureInfo.InvariantCulture), e.Y.ToString("0.#", CultureInfo.InvariantCulture),
                e.At.ToString("o", CultureInfo.InvariantCulture)) + "\n")));
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
