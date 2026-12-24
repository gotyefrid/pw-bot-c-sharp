using System;

namespace Notes.Core.Session;

/// <summary>
/// Неполадка, которая повторяется на каждом снимке: когда писать о ней в лог. Первый раз — когда длится <paramref name="patience"/>,
/// потом раз в <see cref="Again"/>; другая неполадка — счёт заново. Зовётся из одного потока — потока снимков.
/// </summary>
internal sealed class TroubleTimer(TimeSpan patience)
{
    public static readonly TimeSpan Again = TimeSpan.FromMinutes(1);

    private string? _what;
    private DateTime _since;
    private DateTime? _told;

    /// <summary>Сколько длится — на последний вопрос.</summary>
    public TimeSpan Lasts { get; private set; }

    /// <summary>Случилась снова: true — пора писать.</summary>
    public bool Due(DateTime now, string what)
    {
        if (_what != what)
            (_what, _since, _told) = (what, now, null);
        Lasts = now - _since;
        if (Lasts < patience || now - _told < Again)
            return false;
        _told = now;
        return true;
    }

    /// <summary>Прошла: следующая — счёт заново.</summary>
    public void Over() => _what = null;
}
