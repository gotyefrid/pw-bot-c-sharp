using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Notes.Core.GameFiles;

/// <summary>
/// Прочитанные квадраты карты: держит не больше <see cref="Capacity"/> последних нужных, остальные забывает (понадобятся снова —
/// прочитаются заново). Без предела бот, который много летает, за часы набирал бы всю карту (квадрат с городом — десятки тысяч
/// тел), а процесс 32-битный. Один квадрат читается один раз, даже если его просят сразу из нескольких потоков.
/// </summary>
public sealed class TileCache<T>(int capacity)
{
    private sealed class Entry(Lazy<T> value)
    {
        public readonly Lazy<T> Value = value;
        public long Used;
    }

    private readonly ConcurrentDictionary<int, Entry> _entries = new();
    private long _clock;
    // Сколько квадратов: Count словаря берёт все его замки — на каждый вопрос о высоте это дорого
    private int _size;

    public int Capacity { get; } = capacity;

    /// <summary>Сколько квадратов сейчас в памяти.</summary>
    public int Count => Volatile.Read(ref _size);

    /// <summary>Квадрат уже прочитан (или читается).</summary>
    public bool Contains(int tile) => _entries.ContainsKey(tile);

    /// <summary>Квадрат уже прочитан до конца (не читается сейчас).</summary>
    public bool IsReady(int tile) => _entries.TryGetValue(tile, out var entry) && entry.Value.IsValueCreated;

    /// <summary>Забыть квадрат: следующий вопрос читает его заново (прочитан с ошибкой — не держать до перезапуска).</summary>
    public void Forget(int tile)
    {
        if (_entries.TryRemove(tile, out _))
            Interlocked.Decrement(ref _size);
    }

    public T GetOrAdd(int tile, Func<int, T> read)
    {
        // Быстрый путь — уже прочитан (высоты земли спрашивают миллионы раз за путь: без лишних выделений памяти)
        if (!_entries.TryGetValue(tile, out var entry))
        {
            var created = new Entry(new Lazy<T>(() => read(tile), LazyThreadSafetyMode.ExecutionAndPublication));
            entry = _entries.GetOrAdd(tile, created);
            if (ReferenceEquals(entry, created))
                Interlocked.Increment(ref _size);
        }
        entry.Used = Interlocked.Increment(ref _clock);
        T value;
        try
        {
            value = entry.Value.Value;
        }
        catch
        {
            // Lazy запоминает исключение: файл на миг занят или не хватило памяти — квадрат был бы «с ошибкой» до перезапуска бота.
            // Запись убрать (ту же, не новую чужого потока): следующий вопрос читает заново
            if (((ICollection<KeyValuePair<int, Entry>>)_entries).Remove(new KeyValuePair<int, Entry>(tile, entry)))
                Interlocked.Decrement(ref _size);
            throw;
        }
        if (Volatile.Read(ref _size) > Capacity)
            Trim(tile);
        return value;
    }

    // Лишние — самые давно нужные (не тот, что только что просили)
    private void Trim(int keep)
    {
        while (Volatile.Read(ref _size) > Capacity)
        {
            var oldest = _entries.Where(e => e.Key != keep).OrderBy(e => e.Value.Used).Select(e => (int?)e.Key).FirstOrDefault();
            if (oldest is not { } key || !_entries.TryRemove(key, out _))
                return;
            Interlocked.Decrement(ref _size);
        }
    }
}
