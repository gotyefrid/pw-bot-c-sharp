using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.World;

namespace Notes.Core.Travel;

/// <summary>
/// Поход через точки подхода (<see cref="DriveOptions.Via"/>: вход на мост, проход в стене): по порядку к каждой, потом к цели — тем же
/// ведением (земля или воздух), один поход. Пройденные помнит сам: путь за точкой может уводить от цели (лестница с разворотом) —
/// назад к ней не ведёт. Точку, до которой не дойти, — мимо со строкой в лог. В начале похода точки до той, у которой перс уже стоит,
/// пройдены; поход к той же цели через те же точки, начатый заново после боя, продолжает с пройденных прежним (<see cref="Resume"/>).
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
    private bool _started, _stopped;

    /// <summary>Прежний поход шёл не раньше этого — его пройденные точки годятся новому.</summary>
    public static readonly TimeSpan Memory = TimeSpan.FromMinutes(2);

    /// <summary>Перс не дальше этого от места, где прежний поход шёл последний раз, — его пройденные годятся (иначе перенесли, упал), м.</summary>
    public const float ResumeNear = 25f;

    /// <param name="make">Ведение к точке (земля или воздух — по опциям).</param>
    /// <param name="passed">Сколько точек уже пройдено (<see cref="Resume"/>).</param>
    public ViaDrive(Position goal, DriveOptions options, Func<Position, DriveOptions, IDrive> make, int passed = 0)
    {
        (_goal, _options, _make) = (goal, options, make);
        _via = options.Via ?? [];
        _index = Math.Min(passed, _via.Count);
        _leg = Leg();
    }

    /// <summary>
    /// Сколько точек считать пройденными новому походу: прежний (<paramref name="last"/>, шёл последний раз в <paramref name="lastAt"/>
    /// у <paramref name="lastHost"/>) — к той же цели через те же точки, недавно и перс (<paramref name="host"/>) рядом с тем местом
    /// (прерван боем) — его пройденные; иначе 0: поход сам начнёт с точки, у которой перс стоит.
    /// </summary>
    public static int Resume(ViaDrive? last, DateTime lastAt, Position lastHost, Position? host, Position goal, IReadOnlyList<Position> via,
        DateTime now)
        => last is not null && now - lastAt <= Memory && host is { } at && at.DistanceTo(lastHost) <= ResumeNear
           && last._goal.DistanceTo(goal) <= Reach && last._via.SequenceEqual(via)
            ? last._index
            : 0;

    public DriveOptions Options => _options;

    /// <summary>Ведение текущего отрезка (к точке подхода или к цели): водителю — мобы для воздуха.</summary>
    public IDrive Current => _leg;

    public bool Done => (_stopped || _index >= _via.Count) && _leg.Done;

    public DriveState State => _stopped || _index >= _via.Count ? _leg.State : _leg.State with { Status = DriveStatus.Walking, Goal = _goal, What = _options.What };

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
            if (at + 1 > _index)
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
        _stopped = true;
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
