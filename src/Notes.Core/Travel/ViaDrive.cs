using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.World;

namespace Notes.Core.Travel;

/// <summary>
/// Поход через точки подхода (<see cref="DriveOptions.Via"/>: вход на мост, проход в стене): по порядку к каждой, потом к цели — тем же
/// ведением (земля или воздух), один поход. Пройденные помнит сам: путь за точкой может уводить от цели (лестница с разворотом) —
/// назад к ней не ведёт. Точку, до которой не дойти, — мимо со строкой в лог. В начале похода точки до той, у которой перс уже стоит,
/// пройдены (поход начат заново после боя).
/// </summary>
public sealed class ViaDrive : IDrive
{
    /// <summary>Точка подхода пройдена ближе, м.</summary>
    public const float Reach = 5f;

    private readonly IReadOnlyList<Position> _via;
    private readonly DriveOptions _options;
    private readonly Func<Position, DriveOptions, IDrive> _make;
    private Position _goal;
    private int _index;
    private IDrive _leg;
    private bool _started;

    /// <param name="make">Ведение к точке (земля или воздух — по опциям).</param>
    public ViaDrive(Position goal, DriveOptions options, Func<Position, DriveOptions, IDrive> make)
    {
        (_goal, _options, _make) = (goal, options, make);
        _via = options.Via ?? [];
        _leg = Leg();
    }

    public DriveOptions Options => _options;

    /// <summary>Ведение текущего отрезка (к точке подхода или к цели): водителю — мобы для воздуха.</summary>
    public IDrive Current => _leg;

    public bool Done => _index >= _via.Count && _leg.Done;

    public DriveState State => _index >= _via.Count ? _leg.State : _leg.State with { Status = DriveStatus.Walking, Goal = _goal, What = _options.What };

    public DriveStep Tick(DateTime now, DriveHost host)
    {
        var log = new List<string>();
        if (!_started)
        {
            _started = true;
            var at = -1;
            for (var i = 0; i < _via.Count; i++)
                if (host.At.DistanceTo(_via[i]) <= Reach)
                    at = i;
            if (at >= 0)
            {
                _index = at + 1;
                _leg = Leg();
            }
        }

        var step = _leg.Tick(now, host);
        if (_index < _via.Count && _leg.Done && _leg.State.Status != DriveStatus.Stopped)
        {
            if (_leg.State.Status == DriveStatus.Failed)
                log.Add($"Точка подхода {_index + 1} к {_options.What}: {_leg.State.Reason} — мимо");
            _index++;
            _leg = Leg();
        }
        return log.Count == 0 ? step : step with { Log = step.Log.Concat(log).ToList() };
    }

    public DriveStep Stop(DriveHost host)
    {
        _index = _via.Count;
        return _leg.Stop(host);
    }

    public void MoveGoal(Position goal)
    {
        _goal = goal;
        if (_index >= _via.Count)
            _leg.MoveGoal(goal);
    }

    // Ведение к текущей точке подхода (к самой точке, без посадки и дальности) или, точки кончились, к цели как просили
    private IDrive Leg()
        => _index < _via.Count
            ? _make(_via[_index], _options with
            {
                Via = null, Reach = null, Tolerance = Reach, Land = false, LandAwayFromGuard = false, Settle = false, Dive = false, Near = null,
                What = $"точке подхода {_index + 1} к {_options.What}",
            })
            : _make(_goal, _options with { Via = null });
}
