using System;
using Notes.Core.Actions;
using Notes.Core.Logging;
using Notes.Core.World;

namespace Notes.Core.Brain;

/// <summary>
/// Телепорт в автопути (<see cref="DriveWalk.To"/>, дальние походы <see cref="Trip"/>): поведение говорит, куда идти, а идти ли
/// пешком, лететь или через мастера телепортации — решает автопуть, одинаково для всех. Цель дальше <see cref="Trip.TeleportFrom"/> — раз на цель решить, быстрее ли
/// через мастера (<see cref="TeleportRide"/>), и если да — сначала к нему. Цель «та же», пока она в <see cref="Trip.TeleportFrom"/> от
/// той, о которой решали (идём за движущимся), и спрашивали недавно. Одно на мозг (<see cref="BrainContext.Teleport"/>).
/// </summary>
public sealed class WayTeleport
{
    // Не спрашивали дольше этого (бой, другое дело) — решение забыто: следующий поход к той же цели решает заново, от нового места
    private static readonly TimeSpan Forget = TimeSpan.FromSeconds(60);

    private readonly TeleportRide _ride = new();
    private Position? _decided;
    private DateTime _askedAt;
    // О какой цели уже написали «напали — телепорт не ищу» (решим, когда отстанут)
    private Position? _attackedFor;

    /// <summary>Говорим с мастером: окно NPC — наше.</summary>
    public bool Talking => _ride.Talking;

    /// <summary>Что делает телепорт («телепорт в «Точка» — Мастер»); null — не идёт.</summary>
    public string? Status => _ride.Active ? _ride.Status : null;

    /// <summary>Сколько раз перенесло: поведение, которое планирует от места перса, считает заново.</summary>
    public int Arrivals { get; private set; }

    /// <summary>Ход к <paramref name="goal"/>: true — ход занят телепортом (считаем, идём к мастеру, говорим); false — идти своим ходом.</summary>
    /// <param name="what">Начало строки лога о решении («Путь к …», «Дальний поход (…)»).</param>
    /// <param name="useFlight">Как пойдёт перс своим ходом (см. <see cref="FlightChoice.Seconds"/>): null — как велит «Использовать полёт».</param>
    public bool Step(BrainContext c, Position goal, string what, bool? useFlight = null)
    {
        var same = _decided is { } decided && decided.HorizontalDistanceTo(goal) < Trip.TeleportFrom && c.Now - _askedAt <= Forget;
        _askedAt = c.Now;
        if (_ride.Active && (!same || c.Aggressor is not null))
        {
            _ride.Abort(c, c.Aggressor is not null ? "напали" : "цель сменилась");
            // Брошенная поездка — не решение «пешком»: к той же цели после драки решить заново, от нового места
            (_decided, same) = (null, false);
        }
        if (!_ride.Active)
        {
            if (same || !TeleportRide.Allowed(c) || c.World.Host.Position.HorizontalDistanceTo(goal) < Trip.TeleportFrom)
                return false;
            if (c.Aggressor is not null)
            {
                if (_attackedFor is not { } told || told.HorizontalDistanceTo(goal) >= Trip.TeleportFrom)
                    c.Log.Info($"{what}: на нас напали — телепорт не ищу");
                _attackedFor = goal;
                return false;
            }
            var go = _ride.Begin(c, goal, what, useFlight);
            if (go is null)
                return true;
            _decided = goal;
            if (go == false)
                return false;
        }

        switch (_ride.Step(c))
        {
            case RideStep.Going:
                return true;
            case RideStep.Done:
                Arrivals++;
                // Пересадка — у точки решить ещё раз
                if (_ride.More)
                    _decided = null;
                return false;
            default:
                // Не вышло (мастера нет, не дойти, отказал) — без него решить заново отсюда: другой мастер рядом или открытая точка
                // ближе, чем своим ходом через всю карту. Мастер молчал весь срок — решать заново незачем: выберем его же
                if (!_ride.TimedOut)
                    _decided = null;
                return false;
        }
    }

    /// <summary>Итог действия мозга (все): к мастеру не дошли — считает поездка; чужие походы (посадка, бой) не в счёт.</summary>
    public void OnOutcome(ActionOutcome outcome)
    {
        if (outcome.Action is DriveAction drive && _ride.MasterAt == drive.Goal)
            _ride.OnOutcome(outcome);
    }

    /// <summary>Новый поход (<see cref="Trip"/>): к той же цели решить заново, а не по прошлому походу.</summary>
    public void NewTrip()
    {
        if (!_ride.Active)
            _decided = null;
    }

    /// <summary>Поход отменён (погиб): телепорт бросить (водитель встаёт, окно мастера закрыто).</summary>
    public void Cancel(BrainContext c, string why, string then = "иду пешком")
    {
        if (!_ride.Active)
            return;
        _ride.Abort(c, why, then);
        _decided = null;
    }

    public void Reset()
    {
        _ride.Reset();
        (_decided, _attackedFor) = (null, null);
    }
}
