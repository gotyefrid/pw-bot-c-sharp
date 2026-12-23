using System;
using Notes.Core.Logging;
using Notes.Core.Actions;
using Notes.Core.Profiles;
using Notes.Core.Travel;
using Notes.Core.World;

namespace Notes.Core.Brain;

public enum TripStep
{
    /// <summary>В пути: ход занят.</summary>
    Going,
    Arrived,
    /// <summary>Не добрались — причина в <see cref="Trip.Failed"/>.</summary>
    Failed,
}

/// <summary>
/// Дальний поход до точки (из города на место фарма, к NPC ремонта, на точку медитации) одним походом водителя
/// (<see cref="DriveAction"/>): пешком — если ближе <c>walkUpTo</c> (оба на земле) или лететь нельзя (сервер не умеет полёт в
/// точку, полётника нет, сервер не знает, в воздухе ли перс); иначе — перелётом на высоте <c>cruise</c> (подъём, облёт гор и агра,
/// посадка на сушу вне агра — у водителя). Чем кончить — как велит <see cref="TripEnd"/>: сесть, зависнуть на высоте точки или
/// нырнуть до неё. Перелёт не удался: полётника нет — дальше пешком; иначе пробуем снова, не долетели <see cref="AirFails"/> раз —
/// пешком. Пешком не дошли — не добрались. Перед взлётом пет «только на время боя» отзывается
/// (<see cref="PetBehavior.RecallBeforeTakeOff"/>).
/// Дальний поход, который через мастера телепортации заметно быстрее, начинается с телепорта (решает автопуть —
/// <see cref="WayTeleport"/>, раз за поход): дойти до мастера, попросить точку, дальше — обычный поход от точки. Не вышло или напали — обычный поход.
/// Не поведение, а деталь поведения: шаги — из его Tick, итоги — из его OnOutcome; поход уходит от его имени.
/// </summary>
public sealed class Trip
{
    /// <summary>Над точкой — ближе этого по горизонтали: уже на месте (<see cref="There"/>).</summary>
    public const float Arrived = 5f;

    /// <summary>Столько раз не долетели — дальше пешком.</summary>
    public const int AirFails = 5;

    // Пешком дошли — ближе этого, м
    private const float WalkTolerance = 2f;

    /// <summary>Ближе этого до цели телепорт не считаем: заметной выгоды (<see cref="TeleportPlan.MinGain"/>) не будет, м.</summary>
    public const float TeleportFrom = 150f;

    private readonly Spot _to;
    private readonly float _cruise;
    private readonly string _what;
    private readonly bool _landAside;
    private readonly float _walkUpTo;
    // Телепорт автопути идёт для этого похода (решили или ведём к мастеру)
    private bool _riding;
    // Сколько раз переносило к началу похода: перенос (портал) виден между ходами, не внутри своего
    private int _arrivals;
    private DriveAction? _drive;
    private bool _arrived;
    private int _fails;

    /// <param name="cruise">Высота перелёта, как в памяти (0 — без неё).</param>
    /// <param name="walkUpTo">Оба на земле и ближе этого — пешком, м (0 — всегда перелётом, если можно).</param>
    /// <param name="what">К чему идём — для лога водителя и окна.</param>
    /// <param name="landAside">Точка у моба, чей агр её накрывает, — сесть в стороне вне агра, поход кончится там (<see cref="DriveOptions.LandAwayFromGuard"/>).
    /// false — у того, кто после такого «дошёл» шлёт поход к той же точке заново: взлёт и посадка по кругу.</param>
    public Trip(BrainContext c, Spot to, float cruise, float walkUpTo = 0, string what = "", bool landAside = true)
    {
        _to = to;
        _cruise = cruise;
        _what = what;
        _landAside = landAside;
        _walkUpTo = walkUpTo;
        c.Teleport.NewTrip();
        _arrivals = c.Teleport.Arrivals;
        var host = c.World.Host;
        if (host.Flying == true)
            return;
        if (c.Runner.Capabilities.WhyNot(Capability.FlyTo) is { } why)
            WalkBecause(c, $"Лететь не умею ({why}) — иду пешком");
        else if (host.Flying is null)
            WalkBecause(c, "Сервер не знает, в воздухе ли перс, — иду пешком");
        else if (c.World.HasFlyer == false)
            WalkBecause(c, "Полётника нет — иду пешком");
        else if (Near(c))
            Walking = true;
    }

    // Оба на земле и ближе walkUpTo — пешком
    private bool Near(BrainContext c)
        => _to.End == TripEnd.Ground && c.World.Host.InWater != true && c.World.Host.Position.HorizontalDistanceTo(_to.Position) < _walkUpTo;

    public Position To => _to.Position;

    /// <summary>Идём пешком (иначе — перелётом).</summary>
    public bool Walking { get; private set; }

    /// <summary>Почему не добрались; null — в пути или на месте.</summary>
    public string? Failed { get; private set; }

    /// <summary>
    /// Можно лететь: уже в полёте или сервер умеет полёт в точку, знает, в воздухе ли перс, и полётник не «точно нет».
    /// </summary>
    public static bool CanFly(BrainContext c)
        => c.World.Host.Flying == true
           || c.World.Host.Flying is not null && c.World.HasFlyer != false && c.Runner.Capabilities.Has(Capability.FlyTo);

    /// <summary>
    /// Уже на месте, идти некуда: над точкой (по карте ближе <see cref="Arrived"/>) и как велит <see cref="TripEnd"/> — в воздухе на
    /// её высоте или не в полёте (на земле, в воде); на земле — и на её этаже (<see cref="Reach.OtherFloor"/>: на мосту над ней — не на
    /// месте).
    /// </summary>
    public static bool There(BrainContext c, Spot to)
    {
        var host = c.World.Host;
        if (host.Position.HorizontalDistanceTo(to.Position) > Arrived)
            return false;
        if (to.End == TripEnd.Air)
            return host.Flying == true && Math.Abs(host.Position.Height - to.Position.Height) <= Arrived;
        return host.Flying != true
               && (to.End != TripEnd.Ground || host.InWater == true || !Reach.OtherFloor(c.Land, host.Position, to.Position));
    }

    public TripStep Step(BrainContext c)
    {
        if (Failed is not null)
            return TripStep.Failed;
        if (_arrived)
            return TripStep.Arrived;
        if (Ride(c))
            return TripStep.Going;
        if (c.Mine.Count > 0)
            return TripStep.Going;

        var air = !Walking;
        if (air && c.World.Host.Flying != true && PetBehavior.RecallBeforeTakeOff(c))
            return TripStep.Going;
        _drive = new DriveAction(_to.Position, Options(c, air));
        c.Submit(_drive);
        return TripStep.Going;
    }

    // Телепорт по дороге решает автопуть (WayTeleport), раз за поход; своим ходом — как идёт поход: пешком — пешком, иначе лётом
    // (хоть «Использовать полёт» и выключено). true — ход занят телепортом. Напали, не вышло — обычный поход (причина в логе)
    private bool Ride(BrainContext c)
    {
        _riding = c.Teleport.Step(c, _to.Position, $"Дальний поход ({_what})", useFlight: !Walking);
        if (c.Teleport.Arrivals == _arrivals)
            return _riding;
        _arrivals = c.Teleport.Arrivals;
        // Перенесло — от точки, может, уже пешком
        if (c.World.Host.Flying != true && Near(c))
            Walking = true;
        return true;
    }

    /// <summary>Поход больше не нужен (напали, выключили): водитель встаёт, тело свободно для других.</summary>
    public void Cancel(BrainContext c)
    {
        if (_riding)
            c.Teleport.Cancel(c, "поход отменён");
        if (_drive is { } drive)
            c.Forget(drive);
        _drive = null;
    }

    private DriveOptions Options(BrainContext c, bool air) => new()
    {
        Tolerance = WalkTolerance,
        What = _what,
        AvoidAggro = true,
        AggroMargin = c.Settings.Walk.AggroMargin,
        Costs = DriveWalk.Costs(c),
        Air = air ? new AirCosts { Cruise = _cruise > 0 ? _cruise : null } : null,
        Land = air && _to.End == TripEnd.Ground,
        LandAwayFromGuard = _landAside,
        Dive = _to.End == TripEnd.Water,
        // Срок похода — по расстоянию (3 м/с с запасом на обходы), не меньше обычных 15 мин: дальний поход не обрывать
        Limit = TimeSpan.FromSeconds(Math.Max(900, c.World.Host.Position.HorizontalDistanceTo(_to.Position) / 3)),
    };

    public void OnOutcome(BrainContext c, ActionOutcome outcome)
    {
        if (outcome.Action != _drive || outcome.Status == ActionStatus.Cancelled)
            return;
        _drive = null;
        if (outcome.Status == ActionStatus.Confirmed)
        {
            _arrived = true;
            return;
        }
        if (Walking)
        {
            Failed = $"не дошёл: {outcome.Details}";
            return;
        }
        if (!CanFly(c))
            WalkBecause(c, $"Не долетел ({outcome.Details}) — иду пешком");
        else if (++_fails >= AirFails)
            WalkBecause(c, $"Не долетел {AirFails} раз ({outcome.Details}) — дальше пешком");
        else
            c.Log.Warning($"Не долетел ({outcome.Details}) — пробую снова");
    }

    private void WalkBecause(BrainContext c, string why)
    {
        Walking = true;
        c.Log.Info(why);
    }
}
