using System;

namespace Notes.Core.World;

/// <summary>
/// Падает ли персонаж. Слез с полётника — «летит» уже нет, а до земли ещё секунды: каст пета (призвать, отозвать, воскресить) игра в
/// это время сбивает. Признак — скорость вверх/вниз (<see cref="HostState.JumpSpeed"/>: в падении минус, на земле 0), а после полёта ещё
/// и высота: на первом снимке скорость бывает 0. Поля скорости на сервере нет — только высота. Снимки — по одному (<see cref="See"/>).
/// </summary>
public sealed class FallWatch
{
    /// <summary>Высота между снимками меняется меньше этого (как в памяти: 0,05 — 5 мм) — не падает.</summary>
    public const float StillFall = 0.05f;

    /// <summary>Поля скорости нет: столько снимков подряд высота стоит — на земле.</summary>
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
    private int _still;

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
        _still = !first && !_flew && Math.Abs(host.Position.Height - _height) <= StillFall ? _still + 1 : 0;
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
        if (!TooLong && _still < (now.Host.JumpSpeed is null ? StillSnapshots : 1))
            return true;
        _dismounted = null;
        return false;
    }

    private bool Speeding(HostState host) => host.JumpSpeed is { } speed && Math.Abs(speed) > MinSpeed && _still < StuckSnapshots;
}
