using System.Linq;
using Notes.Core.Actions;
using Notes.Core.World;
using Notes.Core.Logging;
using Notes.Core.Profiles;
using Notes.Core.Settings;

namespace Notes.Core.Brain;

/// <summary>
/// «Старт» не в центре фарма — сначала добраться до него: ближе <see cref="TargetSettings.WalkUpTo"/> — пешком нашим путём
/// (<see cref="SmartWalk"/>: рельеф, камни, дома), дальше — перелётом (<see cref="FlightTrip"/> на высоте <see cref="TargetSettings.TravelHeight"/>).
/// Полётника нет — пешком всегда; центр в воздухе — перелётом всегда. Нашего пути нет (рельеф не прочитан) — перелётом, как раньше.
/// Центр фарма на земле, а перс на земле в радиусе фарма (<see cref="TargetSettings.FarmRadius"/>; радиус не задан — ближе
/// <see cref="ReturnBehavior.NearCenter"/>) — уже на фарме, никуда не идём: бой найдёт мобов и отсюда. Прилетев — как стоял перс, когда точку запоминали:
/// центр на земле — сесть (и дождаться, пока упадёт), в воздухе — взлететь и зависнуть на его высоте, в воде — нырнуть. Только раз за «Старт». Пора сливать опыт
/// (<see cref="ExpDrainBehavior.Due"/>: опыт от порога или слив не закончен) и задана точка для смертей — летим сразу на неё: на фарм слив вернёт сам.
/// <list type="bullet">
/// <item>Стоит раньше слива опыта: решает первым, лететь ли, — слив начнётся или на месте сразу, или долетев (а не в воздухе
/// на полпути и не после боя, который успел начаться, пока решали). Пока летим, ход у перелёта: банки, бой, лут и пет ждут.</item>
/// <item>Центр — точка старта: уже на месте, никуда не летим.</item>
/// </list>
/// </summary>
public sealed class StartTripBehavior : IBehavior, IMultiStepBehavior
{
    /// <summary>Дальше — видимо, точка из другой локации: не летим.</summary>
    public const float MaxTrip = DeathReturnBehavior.MaxTrip;

    // Ближе — дошли пешком, м
    private const float Arrive = 2f;

    private bool _checked;
    private FlightTrip? _trip;
    // Пешком нашим путём: куда (null — не идём)
    private Position? _walkTo;
    private readonly SmartWalk _walk = new();

    public string Name => "к центру фарма";
    public string? Status { get; private set; }
    public string? InMiddle => _trip is not null ? "лечу на место" : _walkTo is not null ? "иду на место" : null;

    public bool Tick(BrainContext c)
    {
        Status = null;
        if (!_checked)
        {
            _checked = true;
            _trip = Plan(c);
            if (_trip is null && _walkTo is null)
                return false;
        }
        if (_walkTo is { } walkTo)
            return WalkOn(c, walkTo);
        if (_trip is null)
            return false;

        var left = c.World.Host.Position.HorizontalDistanceTo(_trip.To);
        Status = $"лечу на место, {left:0} м";
        switch (_trip.Step(c))
        {
            case TripStep.Going:
                return true;
            case TripStep.Arrived:
                c.Log.Info("Долетел");
                break;
            default:
                c.Log.Warning($"Не добрался: {_trip.Failed} — остаюсь здесь");
                break;
        }
        _trip = null;
        Status = null;
        return false;
    }

    private FlightTrip? Plan(BrainContext c)
    {
        var target = c.Settings.Target;
        if (target.NoStartTrip || !c.Runner.Capabilities.Has(Capability.Move))
            return null;

        // Пора сливать опыт и есть точка для смертей — сразу туда: на фарм всё равно вернёмся после слива
        Spot spot;
        string where;
        var farm = false;
        if (ExpDrainBehavior.Due(c) && ExpDrainBehavior.DeathSpot(c) is { } death)
            (spot, where) = (death, $"Пора сливать опыт — точка для смертей «{c.Settings.ExpDrain.DeathPoint}»");
        else if (target.SelectedFarmPoint is { } point)
            (spot, where, farm) = (new Spot(point.Position, BrainContext.SpotEnd(point)), $"Центр фарма «{point.Name}»", true);
        else
            return null;

        var host = c.World.Host;
        var distance = host.Position.HorizontalDistanceTo(spot.Position);
        // Центр фарма на земле, и сами на земле в радиусе фарма — уже на фарме: перелёт на десяток метров ни к чему
        var radius = target.FarmRadius > 0 ? target.FarmRadius : ReturnBehavior.NearCenter;
        if (farm && spot.End == TripEnd.Ground && host.Flying != true && host.InWater != true && distance <= radius)
            return null;
        // Уже на месте (над центром на земле в воздухе — сесть, под центром в воздухе на земле — взлететь: это не «на месте»)
        if (FlightTrip.There(c, spot))
            return null;
        if (distance > MaxTrip)
        {
            c.Log.Warning($"{where} в {distance:0} м — слишком далеко, не лечу");
            return null;
        }

        // Пешком нашим путём: оба на земле и центр ближе «пешком, если ближе» (или полётника нет)
        var walk = spot.End == TripEnd.Ground && host.Flying != true && host.InWater != true && c.Planner is not null
                   && (!FlightTrip.CanFly(c) || distance < target.WalkUpTo);
        if (walk)
        {
            c.Log.Info($"{where} в {distance:0} м — иду туда пешком");
            _walkTo = spot.Position;
            return null;
        }

        c.Log.Info($"{where} в {distance:0} м — лечу туда на высоте {target.TravelHeight:0}");
        return new FlightTrip(spot, target.TravelHeight * 10);
    }

    private bool WalkOn(BrainContext c, Position to)
    {
        Status = $"иду на место, {c.World.Host.Position.HorizontalDistanceTo(to):0} м";
        switch (_walk.Step(c, to, "центра фарма", tolerance: Arrive))
        {
            case WalkStep.Walking:
                return true;
            // Место ещё читается — не стоим: пока автопутём игры, наш путь подхватит, как прочитается. Дошли автопутём — всё
            // (было: команда «идти» на месте каждые 0,3 с, слив на точке для смертей так и не начался)
            case WalkStep.Unavailable when c.Planner is not null && c.World.Host.InWater != true
                                           && c.World.Host.Position.HorizontalDistanceTo(to) > Arrive:
                if (!c.Mine.OfType<MoveAction>().Any())
                    c.Submit(new MoveAction(to, tolerance: Arrive, MoveWay.GameRoute));
                return true;
            case WalkStep.Unavailable when c.Planner is not null && c.World.Host.InWater != true:
            case WalkStep.Arrived:
                c.Log.Info("Дошёл");
                break;
            case WalkStep.Failed:
                c.Log.Warning("Не дошёл — остаюсь здесь");
                break;
        }
        _walkTo = null;
        _walk.Reset();
        Status = null;
        return false;
    }

    public void OnOutcome(BrainContext c, ActionOutcome outcome) => _trip?.OnOutcome(c, outcome);

    public void Reset()
    {
        _checked = false;
        _trip = null;
        _walkTo = null;
        _walk.Reset();
        Status = null;
    }
}
