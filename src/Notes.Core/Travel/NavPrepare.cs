using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.World;

namespace Notes.Core.Travel;

/// <summary>
/// Карта места заранее: очередь квадратов (свой и соседи у края — <see cref="NavGrid.QuadsAround"/>), строит по одному, готовые
/// пропускает. Ход очереди — <see cref="Tick"/> (бот — раз в секунду из своего таймера, Probe — подряд).
/// </summary>
/// <param name="grid">Сетка карты: квадраты точек, частей в квадрате.</param>
/// <param name="partsBuilt">Сколько частей квадрата уже в складе.</param>
/// <param name="request">Начать постройку квадрата, части у точки — первыми; false — не начата (строитель занят, квадрат строит
/// другой процесс).</param>
/// <param name="busy">Строитель ещё работает (свой квадрат или чужой — водителя).</param>
/// <param name="reach">Соседний квадрат — в очередь, если точка ближе стольких метров к его краю (как подгружает сетка).</param>
public sealed class NavPrepare(NavGrid grid, Func<int, int> partsBuilt, Func<int, float, float, bool> request, Func<bool> busy,
    Action<string>? log = null, float reach = 200)
{
    private readonly object _gate = new();
    private readonly List<(int Quad, float X, float Y)> _queue = [];
    // Квадраты этой волны (очередь, строится, пройдены): процент — по ним; волна кончается, когда очередь пуста
    private readonly HashSet<int> _wave = [];
    private (int Quad, float X, float Y)? _current;
    private int _currentParts;
    private int _done;

    /// <summary>
    /// Поставить места в очередь (квадрат — с первой точкой, которой он нужен: её части строятся первыми); готовые квадраты — нет. Ответ —
    /// новые квадраты.
    /// </summary>
    public IReadOnlyList<int> Add(IEnumerable<Position> points)
    {
        var added = new List<int>();
        lock (_gate)
            foreach (var p in points)
                foreach (var quad in grid.QuadsAround(p.X, p.Y, reach))
                    if (!_wave.Contains(quad) && partsBuilt(quad) < grid.PartCount && _wave.Add(quad))
                    {
                        _queue.Add((quad, p.X, p.Y));
                        added.Add(quad);
                    }
        return added;
    }

    public IReadOnlyList<int> Add(params Position[] points) => Add((IEnumerable<Position>)points);

    /// <summary>Сколько карты места готово, %; null — строить нечего.</summary>
    public int? Percent
    {
        get
        {
            lock (_gate)
                return _wave.Count == 0 ? null : (int)((_done + (float)_currentParts / grid.PartCount) * 100 / _wave.Count);
        }
    }

    /// <summary>
    /// Ход: свой строитель кончил — квадрат пройден (не достроен — в этой волне больше не просим); строитель свободен — следующий
    /// непостроенный квадрат. За ход — не больше одной постройки.
    /// </summary>
    public void Tick()
    {
        lock (_gate)
        {
            if (_current is { } current)
            {
                _currentParts = partsBuilt(current.Quad);
                if (busy())
                    return;
                (_current, _currentParts) = (null, 0);
                _done++;
            }

            while (_queue.Count > 0)
            {
                var next = _queue[0];
                var ready = partsBuilt(next.Quad);
                if (ready < grid.PartCount)
                {
                    if (request(next.Quad, next.X, next.Y))
                    {
                        log?.Invoke($"Карта места: квадрат {next.Quad}, готово частей {ready} из {grid.PartCount} — строю");
                        (_current, _currentParts) = (next, ready);
                        _queue.RemoveAt(0);
                        return;
                    }
                    // Строитель занят (водитель попросил свой квадрат) — ждём, процент — по частям этого квадрата (часто его и строит
                    // водитель); свободен, а не начал — квадрат строит другой процесс
                    if (busy())
                    {
                        _currentParts = ready;
                        return;
                    }
                }
                _queue.RemoveAt(0);
                (_done, _currentParts) = (_done + 1, 0);
            }

            _wave.Clear();
            _done = 0;
        }
    }
}
