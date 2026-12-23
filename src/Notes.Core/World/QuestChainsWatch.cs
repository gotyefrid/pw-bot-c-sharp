using System;

namespace Notes.Core.World;

/// <summary>Отпечаток полной таблицы заданий: где корзины и сколько записей сейчас (<see cref="WorldReader.QuestTableStamp"/>).</summary>
public readonly record struct QuestTableStamp(uint Begin, uint End, uint Count);

/// <summary>
/// Цепочки заданий одного клиента. Счётчик игры — сколько записей в таблице сейчас, а не сколько будет: при входе в мир она грузится в
/// два приёма (файл клиента, потом задания сервера) с паузой. Готовой считаем ту, что не менялась <see cref="Settle"/>; сменилась потом —
/// перечитываем, а до тех пор цепочек нет: по прежним, пока карточки грузятся, повторяемое выглядело бы сданным. Сверка — три числа раз в <see cref="LookEvery"/>, тяжёлое чтение — в фоне и
/// только после смены; не вышло — снова через <see cref="Retry"/>, с каждым разом реже.
/// </summary>
/// <param name="stamp">Отпечаток сейчас; null — таблицы ещё нет.</param>
/// <param name="read">Прочитать цепочки (тяжело); null — не вышло.</param>
/// <param name="changed">Прочитана новая таблица (не под замком): забыть то, что считали по прежней.</param>
/// <param name="run">Запуск в фоне.</param>
public sealed class QuestChainsWatch(Func<QuestTableStamp?> stamp, Func<QuestChains?> read, Action changed, Func<DateTime> now, Action<Action> run)
{
    public static readonly TimeSpan Settle = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan LookEvery = TimeSpan.FromSeconds(0.5);
    public static readonly TimeSpan Retry = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan RetryMax = TimeSpan.FromMinutes(1);

    private readonly object _lock = new();
    private QuestChains? _chains;
    private QuestTableStamp? _seen;
    private DateTime _since, _looked, _notBefore;
    private TimeSpan _pause = Retry;
    private bool _reading, _ready;

    /// <summary>Цепочки; null — таблица ещё не готова или читается.</summary>
    public QuestChains? Current()
    {
        lock (_lock)
        {
            var at = now();
            if (_reading || at - _looked < LookEvery)
                return _ready ? _chains : null;
            _looked = at;
            var seen = stamp();
            if (seen != _seen)
                (_seen, _since, _ready) = (seen, at, false);
            if (seen is not { Count: > 0 } || _ready || at - _since < Settle || at < _notBefore)
                return _ready ? _chains : null;
            _reading = true;
            run(Load);
            return _ready ? _chains : null;
        }
    }

    private void Load()
    {
        QuestChains? chains = null;
        try
        {
            chains = read();
            if (chains is not null)
                changed();
        }
        finally
        {
            lock (_lock)
            {
                _reading = false;
                if (chains is not null)
                    (_chains, _ready, _pause) = (chains, true, Retry);
                else
                {
                    _notBefore = now() + _pause;
                    _pause = _pause + _pause < RetryMax ? _pause + _pause : RetryMax;
                }
            }
        }
    }
}
