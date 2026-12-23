using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Notes.Core.World;

namespace Notes.Core.Travel;

/// <summary>
/// Водитель на все карты: у каждой карты (папка в maps) свой водитель со своей сеткой, открывается при первом походе на ней. Поход
/// идёт водителю карты, на которой перс сейчас. Перс перешёл на другую карту посреди похода — поход прежней карты отпускается без
/// команд (координаты там уже чужие) и кончается «остановлен»: поведение начнёт новый, уже на новой карте. Номера походов — свои:
/// у водителей карт счёт у каждого свой.
/// </summary>
public sealed class MapDriver : IDriver, IDisposable
{
    private readonly object _gate = new();
    private readonly Func<string> _map;
    private readonly Func<string, IDriver> _open;
    private readonly Dictionary<string, IDriver> _drivers = new(StringComparer.OrdinalIgnoreCase);
    private IDriver? _going;
    private int _inner;
    private int _trip;
    private DriveState? _left;

    /// <param name="map">Карта перса сейчас (папка).</param>
    /// <param name="open">Водитель карты (папка) — зовётся раз на карту.</param>
    public MapDriver(Func<string> map, Func<string, IDriver> open)
    {
        _map = map;
        _open = open;
    }

    /// <summary>Водитель карты, на которой перс сейчас.</summary>
    public IDriver Here
    {
        get
        {
            lock (_gate)
                return HereLocked();
        }
    }

    public DriveState State
    {
        get
        {
            lock (_gate)
            {
                if (_going is not { } going)
                    return _left ?? HereLocked().State with { Trip = 0 };
                var state = going.State;
                if (state.Trip != _inner)
                    return state with { Trip = 0 };
                if (ReferenceEquals(going, HereLocked()))
                    return state with { Trip = _trip };
                // Перс на другой карте: поход той карты кончен, команд ей больше нет
                going.Release(_inner);
                _going = null;
                _left = state with { Status = DriveStatus.Stopped, Reason = "перс перешёл на другую карту", Trip = _trip };
                return _left;
            }
        }
    }

    public int Go(Position goal, DriveOptions? options = null)
    {
        lock (_gate)
        {
            var here = HereLocked();
            if (_going is { } old && !ReferenceEquals(old, here))
                old.Release(_inner);
            _inner = here.Go(goal, options);
            (_going, _left) = (here, null);
            return ++_trip;
        }
    }

    public void MoveGoal(Position goal)
    {
        lock (_gate)
        {
            if (_going is { } going && ReferenceEquals(going, HereLocked()))
                going.MoveGoal(goal);
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            var here = HereLocked();
            if (_going is { } going && !ReferenceEquals(going, here))
                going.Release(_inner);
            here.Stop();
        }
    }

    public void Release(int trip)
    {
        lock (_gate)
        {
            if (trip == _trip && _going is { } going)
                going.Release(_inner);
        }
    }

    public Task<(float? Ground, float? Air, float? Road)> Estimate(Position from, Position to, float reach = 0) => Here.Estimate(from, to, reach);

    /// <summary>Остановить водителей всех карт (поток каждого кончен).</summary>
    public void Dispose()
    {
        List<IDriver> drivers;
        lock (_gate)
            drivers = [.. _drivers.Values];
        foreach (var driver in drivers)
            (driver as IDisposable)?.Dispose();
    }

    private IDriver HereLocked()
    {
        var map = _map();
        if (!_drivers.TryGetValue(map, out var driver))
            _drivers[map] = driver = _open(map);
        return driver;
    }
}
