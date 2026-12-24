using System;
using System.Collections.Generic;

namespace Notes.Core.Session;

/// <summary>
/// Неполадка, которая повторяется на каждом снимке: когда писать о ней в лог. Первый раз — когда длится <paramref name="patience"/>,
/// потом раз в <see cref="Again"/>; у каждой неполадки счёт свой: чередуются — тоже не на каждом снимке. Зовётся из одного потока — потока снимков.
/// </summary>
internal sealed class TroubleTimer(TimeSpan patience)
{
    public static readonly TimeSpan Again = TimeSpan.FromMinutes(1);

    private readonly Dictionary<string, (DateTime Since, DateTime? Told)> _known = [];

    /// <summary>Сколько длится — на последний вопрос.</summary>
    public TimeSpan Lasts { get; private set; }

    /// <summary>Случилась снова: true — пора писать.</summary>
    public bool Due(DateTime now, string what)
    {
        if (!_known.TryGetValue(what, out var trouble))
            _known[what] = trouble = (now, null);
        Lasts = now - trouble.Since;
        if (Lasts < patience || now - trouble.Told < Again)
            return false;
        _known[what] = (trouble.Since, now);
        return true;
    }

    /// <summary>Прошла: следующая — счёт заново.</summary>
    public void Over() => _known.Clear();
}
