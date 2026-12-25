using System;
using Notes.Core.Actions;
using Notes.Core.World;

namespace Notes.Core.Brain.Develop;

/// <summary>
/// Одно правило для бота и кнопки: отправили очки — снова не шлём, пока по памяти игры не видно, что они вложены, или пока не прошла
/// пауза. Вызов без ответа (игра зависла) — не «не ушло»: он мог остаться в очереди окна игры и выполниться позже, а вложенное не вернуть.
/// Один на подключение: «Стоп» и «Старт» его не сбрасывают.
/// </summary>
public sealed class StatHold
{
    public static readonly TimeSpan Pause = TimeSpan.FromMinutes(1);

    private sealed record Sending(HostState Host, int Total, DateTime Until);

    private volatile Sending? _last;

    /// <summary>Отправляем — до самого вызова: чем он кончится, заранее не знаем.</summary>
    public void Sent(WorldState w, int total) => _last = new Sending(w.Host, total, w.Time + Pause);

    /// <summary>Почему снова слать нельзя; null — можно. По снимку: после паузы числа в нём уже перечитаны.</summary>
    public string? Why(WorldState w)
        => _last is { } last && last.Host.Name == w.Host.Name && w.Time < last.Until && AddStatsAction.Spent(last.Host, w.Host, last.Total) != true
            ? $"прошлые очки могли уйти, игра не ответила — жду ещё {Math.Max(1, (last.Until - w.Time).TotalSeconds):0} с" : null;
}
