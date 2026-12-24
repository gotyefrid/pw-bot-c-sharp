using System;
using Notes.Core.Actions;

namespace Notes.Core.Clients;

/// <summary>
/// Клиент закрывается на одном и том же действии бота: после перезахода бот дойдёт до него и уронит клиент снова. Повтор — второе
/// закрытие подряд за <see cref="Near"/>, оба сразу (<see cref="Soon"/>) после одного действия: вид и номер скилла те же, рецепт
/// может быть другим. Действие, которое в этом запуске уже много раз прошло (бой), закрытия не объясняет — не считается.
/// </summary>
public sealed class CrashLoop
{
    public static readonly TimeSpan Near = TimeSpan.FromMinutes(30);
    public static readonly TimeSpan Soon = TimeSpan.FromSeconds(5);
    /// <summary>Послано за запуск бота больше — действие обычное, клиент закрылся не из-за него.</summary>
    public const int Rare = 5;

    private (Type Type, ActionKey Key, DateTime At)? _last;

    /// <summary>
    /// Персонаж выпал из игры. <paramref name="sent"/> — последнее действие бота; null — его не было или клиент не закрылся
    /// (обрыв связи). true — повтор, заходить больше не надо.
    /// </summary>
    public bool Repeats(SentAction? sent, DateTime now)
    {
        var before = _last;
        _last = sent is not null && now - sent.At <= Soon && sent.Times <= Rare ? (sent.Action.GetType(), sent.Action.Key, now) : null;
        return before is { } b && _last is { } l && (b.Type, b.Key) == (l.Type, l.Key) && now - b.At <= Near;
    }

    /// <summary>«Старт» игрока — счёт заново.</summary>
    public void Reset() => _last = null;
}
