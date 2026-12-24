using System;

namespace Notes.Core.Clients;

/// <summary>
/// Клиент закрывается на одном и том же действии бота: после перезахода бот дойдёт до него и уронит клиент снова. Второй раз
/// подряд за <see cref="Near"/> на действии того же вида (рецепт или скилл может быть другим) — повтор: заходить больше не надо.
/// </summary>
public sealed class CrashLoop
{
    public static readonly TimeSpan Near = TimeSpan.FromMinutes(30);

    private (Type? Action, DateTime At)? _last;

    /// <summary>Клиент закрылся; <paramref name="action"/> — вид последнего действия бота (null — ничего не делал). true — повтор.</summary>
    public bool Repeats(Type? action, DateTime now)
    {
        var repeats = action is not null && _last is { } last && last.Action == action && now - last.At <= Near;
        _last = (action, now);
        return repeats;
    }
}
