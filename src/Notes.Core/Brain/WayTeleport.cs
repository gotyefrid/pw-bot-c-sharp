using System;
using System.Collections.Generic;
using Notes.Core.Actions;
using Notes.Core.Logging;
using Notes.Core.World;

namespace Notes.Core.Brain;

/// <summary>
/// Телепорт в автопути (<see cref="DriveWalk.To"/>, дальние походы <see cref="Trip"/>): поведение говорит, куда идти, а идти ли
/// пешком, лететь или через мастера телепортации — решает автопуть, одинаково для всех. Цель дальше <see cref="Trip.TeleportFrom"/> — раз на цель решить, быстрее ли
/// через мастера (<see cref="TeleportRide"/>), и если да — сначала к нему. Цель «та же», пока она в <see cref="Trip.TeleportFrom"/> от
/// той, о которой решали (идём за движущимся), и спрашивали недавно. Перенос (<see cref="PortalJump"/>: «Городской портал») быстрее обычного
/// пути — вместо него, а после переноса решаем заново от нового места. Одно на мозг (<see cref="BrainContext.Teleport"/>).
/// </summary>
/// <param name="jumps">Память переносов: у подключения; нет — своя.</param>
public sealed class WayTeleport(JumpMemory? jumps = null)
{
    // Не спрашивали дольше этого (бой, другое дело) — решение забыто: следующий поход к той же цели решает заново, от нового места
    private static readonly TimeSpan Forget = TimeSpan.FromSeconds(60);

    // Перенос выгоден, а рядом опасно: идём обычным путём и столько не решаем заново
    private static readonly TimeSpan UnsafePause = TimeSpan.FromSeconds(15);

    private readonly TeleportRide _ride = new();
    private readonly PortalJump _jump = new(jumps ?? new JumpMemory());
    private Position? _decided;
    private DateTime _askedAt;
    // Способ переноса занят ненадолго: своим ходом — до этого времени, потом решить заново
    private DateTime _again = DateTime.MaxValue;
    // Переносов не было, шли своим ходом, не решая: появятся — время пути считать отсюда
    private bool _noWays;
    private int _rides;
    // Перенёс мастер: его окно закрывается не сразу — столько оно ещё наше
    private static readonly TimeSpan WindowClose = TimeSpan.FromSeconds(3);
    private DateTime _rodeAt;
    // О какой цели уже написали «напали — телепорт не ищу» (решим, когда отстанут)
    private Position? _attackedFor;

    /// <summary>Говорим с мастером: окно NPC — наше.</summary>
    public bool Talking => _ride.Talking;

    /// <summary>Стоим и ждём переноса: своё дело (банк, продажа, скиллы) подождёт.</summary>
    public bool Jumping => _jump.Casting;

    /// <summary>
    /// Идёт перенос по дороге: говорим с мастером (или ждём, чтобы заговорить снова), его окно ещё закрывается или готовим портал. Поход, который туда ведёт, продолжать —
    /// открытое окно NPC не чужое.
    /// </summary>
    public bool Riding(BrainContext c) => _ride.Asked || Jumping || c.Now - _rodeAt < WindowClose;

    /// <summary>Что делает телепорт («телепорт в «Точка» — Мастер») или перенос; null — не идут.</summary>
    public string? Status => _ride.Active ? _ride.Status : _jump.Status;

    /// <summary>Сколько раз перенесло: поведение, которое планирует от места перса, считает заново.</summary>
    public int Arrivals => _rides + _jump.Arrivals;

    /// <summary>Каждый снимок до хода поведений (мозг): чем кончился перенос — виден и когда ход у других.</summary>
    public void Watch(BrainContext c)
    {
        var arrivals = _jump.Arrivals;
        if (_jump.Watch(c))
            _decided = null;
        if (_jump.Arrivals != arrivals)
            c.Flight.Moved();
    }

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
        if (_jump.Active && !same)
        {
            _jump.Drop(c, "цель сменилась", own: true);
            _decided = null;
        }
        if (_jump.Active)
        {
            if (_jump.Step(c))
                return true;
            (_decided, same) = (null, false);
        }
        if (!_ride.Active)
        {
            if (same && c.Now < _again)
                return false;
            // Пауза вышла, а перс всё шёл: время «без переноса» — заново, отсюда
            if (same)
            {
                c.Flight.Moved();
                _decided = null;
            }
            if (c.World.Host.Position.HorizontalDistanceTo(goal) < Trip.TeleportFrom)
                return false;
            var ways = _jump.Ways(c, goal, out var later);
            if (!TeleportRide.Allowed(c) && ways.Count == 0)
            {
                _noWays = true;
                return false;
            }
            if (c.Aggressor is not null)
            {
                if (_attackedFor is not { } told || told.HorizontalDistanceTo(goal) >= Trip.TeleportFrom)
                    c.Log.Info($"{what}: на нас напали — телепорт не ищу");
                _attackedFor = goal;
                return false;
            }
            if (_noWays && ways.Count > 0)
                c.Flight.Moved();
            _noWays = false;
            var go = _ride.Begin(c, goal, what, useFlight, ways);
            if (go is null)
                return true;
            (_decided, _again) = (goal, later ?? DateTime.MaxValue);
            if (_ride.Jump is { } jump)
            {
                var gain = $"{what} — {jump.Way.Title} быстрее: ~{jump.Seconds:0} с против ~{jump.Usual:0} с";
                if (PortalJump.Unsafe(c) is not { } danger)
                {
                    c.Log.Info(gain);
                    _ride.Forgo();
                    _jump.Start(c, jump, goal);
                    return _jump.Step(c);
                }
                c.Log.Info($"{gain}, но {danger} — пока обычным путём");
                _again = c.Now + UnsafePause;
            }
            if (go == false)
                return false;
        }

        switch (_ride.Step(c))
        {
            case RideStep.Going:
                return true;
            case RideStep.Done:
                _rides++;
                _rodeAt = c.Now;
                _jump.RodeInstead();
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

    /// <summary>
    /// К какому из мест (все на карте перса) быстрее добраться: своим ходом, через мастеров или переносом. Режим знает только «куда»,
    /// как туда идти и сколько это займёт — автопуть.
    /// </summary>
    /// <param name="from">Откуда пойдём; null — отсюда.</param>
    public (Position At, float Seconds) Quickest(BrainContext c, IReadOnlyList<Position> places, Position? from = null)
        => _ride.Quickest(c, places, p => _jump.Ways(c, p, out _), from);

    /// <summary>Итог действия мозга (все): к мастеру не дошли — считает поездка; чужие походы (посадка, бой) не в счёт.</summary>
    public void OnOutcome(ActionOutcome outcome)
    {
        if (outcome.Action is DriveAction drive && _ride.MasterAt == drive.Goal)
            _ride.OnOutcome(outcome);
    }

    /// <summary>Новый поход (<see cref="Trip"/>): к той же цели решить заново, а не по прошлому походу.</summary>
    public void NewTrip()
    {
        if (!_ride.Active && !_jump.Active)
            _decided = null;
    }

    /// <summary>Поход отменён (погиб): телепорт и перенос бросить (водитель встаёт, окно мастера закрыто).</summary>
    public void Cancel(BrainContext c, string why, string then = "иду пешком")
    {
        if (_jump.Active)
        {
            _jump.Drop(c, why, own: true);
            _decided = null;
        }
        if (!_ride.Active)
            return;
        _ride.Abort(c, why, then);
        _decided = null;
    }

    public void Reset()
    {
        _ride.Reset();
        _jump.Reset();
        (_decided, _attackedFor, _again, _noWays, _rodeAt) = (null, null, DateTime.MaxValue, false, default);
    }
}
