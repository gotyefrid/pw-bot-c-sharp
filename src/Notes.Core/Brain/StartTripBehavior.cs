using System.Linq;
using Notes.Core.Actions;
using Notes.Core.World;
using Notes.Core.Logging;
using Notes.Core.Profiles;
using Notes.Core.Settings;

namespace Notes.Core.Brain;

/// <summary>
/// «Старт» не в центре фарма — сначала добраться до него походом водителя (<see cref="Trip"/>): ближе
/// <see cref="TargetSettings.WalkUpTo"/> — пешком, дальше — перелётом на высоте <see cref="TargetSettings.TravelHeight"/>.
/// Полётника нет — пешком всегда; центр в воздухе — перелётом всегда.
/// Центр фарма на земле, а перс на земле в радиусе фарма (<see cref="TargetSettings.FarmRadius"/>; радиус не задан — ближе
/// <see cref="ReturnBehavior.NearCenter"/>) — уже на фарме, никуда не идём: бой найдёт мобов и отсюда. Добравшись — как стоял перс, когда точку запоминали:
/// центр на земле — сесть, в воздухе — зависнуть на его высоте, в воде — нырнуть. Только раз за «Старт». Пора сливать опыт
/// (<see cref="ExpDrainBehavior.Due"/>: опыт от порога или слив не закончен) и задана точка для смертей — летим сразу на неё: на фарм слив вернёт сам.
/// <list type="bullet">
/// <item>Стоит раньше слива опыта: решает первым, лететь ли, — слив начнётся или на месте сразу, или долетев (а не в воздухе
/// на полпути и не после боя, который успел начаться, пока решали). Пока идём, ход у похода: банки, бой, лут и пет ждут.</item>
/// <item>Центр — точка старта: уже на месте, никуда не идём.</item>
/// </list>
/// </summary>
public sealed class StartTripBehavior : IBehavior, IMultiStepBehavior
{
    /// <summary>Дальше — видимо, точка из другой локации: не летим.</summary>
    public const float MaxTrip = DeathReturnBehavior.MaxTrip;

    private bool _checked;
    private Trip? _trip;

    public string Name => "к центру фарма";
    public string? Status { get; private set; }
    public string? InMiddle => _trip is null ? null : _trip.Walking ? "иду на место" : "лечу на место";

    public bool Tick(BrainContext c)
    {
        Status = null;
        if (!_checked)
        {
            _checked = true;
            _trip = Plan(c);
        }
        if (_trip is null)
            return false;

        var left = c.World.Host.Position.HorizontalDistanceTo(_trip.To);
        Status = $"{(_trip.Walking ? "иду" : "лечу")} на место, {left:0} м";
        switch (_trip.Step(c))
        {
            case TripStep.Going:
                return true;
            case TripStep.Arrived:
                c.Log.Info(_trip.Walking ? "Дошёл" : "Долетел");
                break;
            default:
                c.Log.Warning($"Не добрался: {_trip.Failed} — остаюсь здесь");
                break;
        }
        _trip = null;
        Status = null;
        return false;
    }

    private Trip? Plan(BrainContext c)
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
        if (Trip.There(c, spot))
            return null;
        if (distance > MaxTrip)
        {
            c.Log.Warning($"{where} в {distance:0} м — слишком далеко, не лечу");
            return null;
        }

        var trip = new Trip(c, spot, target.TravelHeight * 10, target.WalkUpTo, "места");
        c.Log.Info(trip.Walking ? $"{where} в {distance:0} м — иду туда пешком" : $"{where} в {distance:0} м — лечу туда на высоте {target.TravelHeight:0}");
        return trip;
    }

    public void OnOutcome(BrainContext c, ActionOutcome outcome) => _trip?.OnOutcome(c, outcome);

    public void Reset()
    {
        _checked = false;
        _trip = null;
        Status = null;
    }
}
