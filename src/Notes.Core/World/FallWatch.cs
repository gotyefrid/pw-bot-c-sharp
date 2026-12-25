using System;

namespace Notes.Core.World;

/// <summary>
/// Падает ли персонаж. Слез с полётника — «летит» уже нет, а до земли ещё секунды: каст пета (призвать, отозвать, воскресить) игра в
/// это время сбивает. Признак — скорость вверх/вниз (<see cref="HostState.JumpSpeed"/>: в падении минус, на земле 0); на первом снимке после
/// полёта она бывает 0 — он падение всегда. Поля скорости на сервере нет или оно в падении ещё ни разу не ожило — после полёта судим по
/// высоте: снижается — падает (бег в гору — не падение). Снимки — по одному (<see cref="See"/>).
/// </summary>
public sealed class FallWatch
{
    /// <summary>Высота между снимками меняется меньше этого (как в памяти: 0,05 — 5 мм) — не падает.</summary>
    public const float StillFall = 0.05f;

    /// <summary>Поля скорости нет: столько снимков подряд высота не снижается — на земле.</summary>
    public const int StillSnapshots = 2;

    /// <summary>Скорость не ноль, а высота столько снимков подряд та же — поле залипло, не верим.</summary>
    public const int StuckSnapshots = 3;

    /// <summary>Падение после полёта не кончилось за столько — считаем, что сел (не ждать вечно).</summary>
    public static readonly TimeSpan FallMax = TimeSpan.FromSeconds(60);

    // Медленнее — стоит: по земле скорость бывает чуть не ноль, м/с
    private const float MinSpeed = 0.3f;

    private DateTime? _seen;
    private bool _flew;
    private DateTime? _dismounted;
    private float _height;
    // Снимков подряд высота та же / не снижается
    private int _still;
    private int _noDrop;
    // Скорость при перемене высоты хоть раз была не 0: полю можно верить — 0 значит «на земле», хоть бы перс и бежал под гору
    private bool _speedWorks;

    /// <summary>Последнее падение не кончилось за <see cref="FallMax"/>.</summary>
    public bool TooLong { get; private set; }

    /// <summary>Падает ли на этом снимке; один и тот же снимок можно спрашивать сколько угодно раз.</summary>
    public bool Falling { get; private set; }

    public bool See(WorldState now)
    {
        if (now.Time == _seen)
            return Falling;
        var host = now.Host;
        var first = _seen is null;
        _seen = now.Time;
        // Слез только что — счёт заново: пока висел, высота тоже стояла
        var up = first || _flew ? float.NaN : host.Position.Height - _height;
        _still = Math.Abs(up) <= StillFall ? _still + 1 : 0;
        _noDrop = up >= -StillFall ? _noDrop + 1 : 0;
        _speedWorks |= Math.Abs(up) > StillFall && host.Flying == false && Math.Abs(host.JumpSpeed ?? 0) > MinSpeed;
        _height = host.Position.Height;
        if (_flew)
            (_dismounted, TooLong) = (now.Time, false);
        _flew = host.Flying == true;
        if (host.InWater == true)
            _dismounted = null;
        // В воде не падает (там качает); летит ли, не знаем — как раньше, не держим
        return Falling = host.Flying == false && host.InWater != true && (FromFlight(now) || Speeding(host));
    }

    private bool FromFlight(WorldState now)
    {
        if (_dismounted is not { } at)
            return false;
        TooLong = now.Time - at >= FallMax;
        if (!TooLong && (now.Time == at || !_speedWorks && _noDrop < (now.Host.JumpSpeed is null ? StillSnapshots : 1)))
            return true;
        _dismounted = null;
        return false;
    }

    private bool Speeding(HostState host) => host.JumpSpeed is { } speed && Math.Abs(speed) > MinSpeed && _still < StuckSnapshots;
}
