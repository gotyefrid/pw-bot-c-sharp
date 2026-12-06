using System;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.Logging;
using Notes.Core.Navigation;
using Notes.Core.Profiles;
using Notes.Core.World;

namespace Notes.Core.Brain;

/// <summary>Чем кончить путь над точкой.</summary>
public enum TripEnd
{
    /// <summary>Сесть на землю.</summary>
    Ground,
    /// <summary>Не садиться — зависнуть на высоте точки.</summary>
    Air,
    /// <summary>Сесть в воду и нырнуть до высоты точки.</summary>
    Water,
}

/// <summary>Куда добраться и чем кончить путь.</summary>
public readonly record struct Spot(Position Position, TripEnd End);

public enum TripStep
{
    /// <summary>В пути: ход занят.</summary>
    Going,
    Arrived,
    /// <summary>Не добрались — причина в <see cref="FlightTrip.Failed"/>.</summary>
    Failed,
}

/// <summary>
/// Долгий путь до точки (из города на место фарма): взлёт, подъём строго вверх до высоты полёта (подъём по пути может врезаться в
/// дом или гору), отрезки по прямой по <see cref="LegLength"/>, над точкой — как велит <see cref="TripEnd"/>: сесть, зависнуть на
/// высоте точки или нырнуть до неё. Садимся, только когда остановились над точкой (<see cref="StillMove"/>, не дольше
/// <see cref="SettleMax"/>): с хода игра опускает по дуге, с инерцией, а не отвесно вниз. Не долетели — выше на <see cref="FailClimb"/>; не долетели <see cref="FlightFails"/> раз или полёта
/// в точку у сервера нет — пешком автопутём. Полётника нет (<see cref="WorldState.HasFlyer"/>) — сразу пешком, «Полёт» не жмём; надет —
/// не взлетели, жмём снова через <see cref="TakeoffRetry"/>, сколько угодно раз. Не знаем, надет ли, — не взлетели, идём пешком.
/// Не сели — жмём «Полёт» снова через <see cref="LandRetry"/>; не сели <see cref="LandFails"/> раз — не добрались: «на месте»
/// в воздухе над земной точкой не бывает (было: висел на 65 м и часами выбирал моба в цель).
/// Есть наш путь (<see cref="BrainContext.Planner"/>, не в воде) — в полёте и пешком ведёт он (<see cref="SmartWalk"/>, по этапам
/// 200 м): набирает высоту полёта по пути, держит её, облетая горы, дома и агр мобов, и снижается к точке — без подъёма столбом
/// и отрезков; не вышло — как раньше. Выше потолка игры (<see cref="AirPathOptions.MapCeiling"/>) не летаем.
/// Точка на земле — «на месте» и на её этаже: сели над точкой, а она под нами (NPC под крышей, под мостом) или над нами (на
/// помосте, балконе) — пешком нашим путём на её пол (<see cref="ApproachWalk.OtherFloor"/>); пути туда нет — на месте, как раньше.
/// Не поведение, а деталь поведения: шаги — из его Tick, итоги — из его OnOutcome; действия уходят от его имени.
/// </summary>
public sealed class FlightTrip
{
    /// <summary>Над точкой — ближе этого по горизонтали (полёт останавливается в ~3 м от точки отрезка).</summary>
    public const float Arrived = 5f;

    /// <summary>Отрезок полёта: дальше за раз не летим (полёт в точку на сотни метров игра ведёт неровно).</summary>
    public const float LegLength = 150f;

    // Высоты — как в памяти (в 10 раз больше, чем в игре): 20 — 2 м
    public const float FailClimb = 20f;
    public const int FlightFails = 5;
    public static readonly TimeSpan TakeoffRetry = TimeSpan.FromSeconds(3);

    /// <summary>Не сели — жмём «Полёт» снова через столько.</summary>
    public static readonly TimeSpan LandRetry = TimeSpan.FromSeconds(3);

    /// <summary>Столько раз подряд не сели — путь не удался.</summary>
    public const int LandFails = 5;

    /// <summary>Между двумя шагами сдвинулись меньше этого (по горизонтали) — стоим над точкой, можно садиться.</summary>
    public const float StillMove = 0.3f;

    /// <summary>Не остановились над точкой за столько — садимся всё равно (не висеть вечно).</summary>
    public static readonly TimeSpan SettleMax = TimeSpan.FromSeconds(3);

    // Над городом бывает выше заданной высоты: во время полёта ниже неё не опускаемся, но и не выше этого запаса
    private const float KeepHigher = 50f;

    private readonly TripEnd _end;
    private float _cruise;
    private bool _started;
    private bool _climbed;
    private bool _walk;
    private int _landFails;
    private DateTime _landAt = DateTime.MinValue;
    private bool _diveFailed;
    private int _fails;
    private int _takeoffFails;
    private DateTime _takeoffAt = DateTime.MinValue;
    // Где были на прошлом шаге и с какого времени висим над точкой: садимся после остановки
    private Position? _last;
    private DateTime? _overSince;
    // Наш путь; не вышел (пути нет, застряли) — до конца перелёта как раньше
    private readonly SmartWalk _smart = new();
    private bool _noSmart;

    /// <param name="cruise">Высота полёта, как в памяти. Зависнуть в воздухе — не ниже высоты точки.</param>
    public FlightTrip(Spot to, float cruise)
    {
        To = to.Position;
        _end = to.End;
        // Не выше потолка игры (точка в воздухе выше него — туда как есть)
        _cruise = Math.Max(Math.Min(cruise, AirPathOptions.MapCeiling), _end == TripEnd.Air ? To.Height : 0);
    }

    public Position To { get; }

    /// <summary>
    /// Точка в воздухе, а персонаж не летит (и полётник не «точно нет»): даже рядом с ней надо взлететь и подняться до её
    /// высоты, а не стоять на земле.
    /// </summary>
    public static bool MustTakeOff(BrainContext c, Spot to)
        => to.End == TripEnd.Air && c.World.Host.Flying != true && c.World.HasFlyer != false && c.Runner.Capabilities.Has(Capability.FlyTo);

    /// <summary>
    /// Можно лететь: уже в полёте или полётник не «точно нет» и сервер умеет полёт в точку. Нельзя — <see cref="Step"/> идёт пешком.
    /// </summary>
    public static bool CanFly(BrainContext c)
        => c.World.Host.Flying == true || c.World.HasFlyer != false && c.Runner.Capabilities.Has(Capability.FlyTo);

    /// <summary>
    /// Уже на месте, лететь некуда: над точкой (по карте ближе <see cref="Arrived"/>) и как велит <see cref="TripEnd"/> — в воздухе
    /// на её высоте или не в полёте (на земле, в воде); на земле — и на её этаже (<see cref="FloorAway"/>).
    /// </summary>
    public static bool There(BrainContext c, Spot to)
    {
        var host = c.World.Host;
        if (host.Position.HorizontalDistanceTo(to.Position) > Arrived)
            return false;
        return to.End == TripEnd.Air
            ? host.Flying == true && Math.Abs(host.Position.Height - to.Position.Height) <= Arrived
            : host.Flying != true && !FloorAway(c, to);
    }

    /// <summary>
    /// Пешком у точки на земле, а она на другом этаже (<see cref="ApproachWalk.OtherFloor"/>): на мосту над ней, внизу под помостом.
    /// В воде и без нашего пути — нет.
    /// </summary>
    private static bool FloorAway(BrainContext c, Spot to)
        => to.End == TripEnd.Ground && c.World.Host.Flying != true && c.World.Host.InWater != true && !c.Swimming
           && ApproachWalk.OtherFloor(c.Planner, c.World.Host.Position, to.Position);

    /// <summary>Почему не добрались; null — в пути или на месте.</summary>
    public string? Failed { get; private set; }

    public TripStep Step(BrainContext c)
    {
        if (Failed is not null)
            return TripStep.Failed;
        if (!_started)
        {
            _started = true;
            if (c.Runner.Capabilities.WhyNot(Capability.FlyTo) is { } why)
            {
                c.Log.Info($"Лететь не умею ({why}) — иду пешком");
                _walk = true;
            }
            else if (c.World.HasFlyer == false && c.World.Host.Flying != true)
            {
                c.Log.Info("Полётника нет — иду пешком");
                _walk = true;
            }
        }
        var host = c.World.Host;
        var here = host.Position;
        var last = _last;
        _last = here;
        var left = here.HorizontalDistanceTo(To);
        var air = _end == TripEnd.Air && !_walk;
        // Над точкой, но не на её этаже — дойти нашим путём (не вышел — на месте, как раньше)
        var floorAway = left <= Arrived && !_noSmart && FloorAway(c, new Spot(To, _end));
        var over = left <= Arrived && (!air || Math.Abs(here.Height - To.Height) <= Arrived) && !floorAway;

        // Наш путь: в полёте — полётом, пешком — бегом; свои шаги он ведёт сам (ход идёт и пока шаг в пути)
        if (!over && !_noSmart && (host.Flying == true || _walk || floorAway) && c.Planner is not null && host.InWater != true && !c.Swimming
            && !c.Mine.OfType<FlyAction>().Any())
        {
            switch (_smart.Step(c, To, "места", tolerance: 3f, avoidAggro: true, cruise: _cruise > 0 ? _cruise : null))
            {
                case WalkStep.Walking:
                    return TripStep.Going;
                case WalkStep.Failed:
                    _noSmart = true;
                    _smart.Stop(c);
                    c.Log.Info("Перелёт: нашим путём не вышло — дальше как раньше");
                    break;
                // Путь «дошёл» по горизонтали, а этаж не тот — больше его не ждём: на месте, как раньше
                case WalkStep.Arrived when floorAway:
                    _noSmart = true;
                    _smart.Stop(c);
                    return TripStep.Going;
            }
        }
        if (c.Mine.Count > 0)
            return TripStep.Going;

        if (over)
        {
            // Зависнуть можно только в полёте: на земле над точкой — взлететь
            if (air && host.Flying != true)
                c.Submit(new FlyAction(up: true));
            if (air)
                return host.Flying == true ? TripStep.Arrived : TripStep.Going;
            if (host.Flying == true)
            {
                _overSince ??= c.Now;
                var still = last is { } was && was.HorizontalDistanceTo(here) < StillMove;
                if ((still || c.Now - _overSince >= SettleMax) && c.Now >= _landAt)
                {
                    // «Сесть» сделано, когда стоит на земле (FlyAction ждёт конца падения) — до тех пор путь идёт
                    c.Submit(new FlyAction(up: false));
                }
                return TripStep.Going;
            }
            // Сели в воду — нырнуть до высоты точки: обычный ход держит глубину
            if (_end == TripEnd.Water && host.InWater == true && !_diveFailed && Math.Abs(here.Height - To.Height) > Arrived)
            {
                c.Submit(new MoveAction(To, tolerance: 2f, swim: true));
                return TripStep.Going;
            }
            return TripStep.Arrived;
        }

        if (_walk)
            c.Submit(new MoveAction(To, tolerance: 3f, MoveWay.GameRoute));
        else if (host.Flying != true)
        {
            if (c.Now >= _takeoffAt)
                c.Submit(new FlyAction(up: true));
        }
        else if (!_climbed && here.Height < _cruise - 2)
        {
            _climbed = true;
            c.Submit(new MoveAction(here with { Height = _cruise }, tolerance: 2f, fly: true));
        }
        else
        {
            _climbed = true;
            c.Submit(Leg(here, left));
        }
        return TripStep.Going;
    }

    private MoveAction Leg(Position here, float left)
    {
        if (left <= Arrived)
            return new MoveAction(To, tolerance: 2f, fly: true); // в воздухе — опуститься на высоту точки
        var k = Math.Min(1f, LegLength / left);
        var height = Math.Max(_cruise, Math.Min(here.Height, _cruise + KeepHigher));
        var to = left <= LegLength && _end == TripEnd.Air ? To with { Height = height }
            : new Position(here.X + (To.X - here.X) * k, height, here.Y + (To.Y - here.Y) * k);
        return new MoveAction(to, tolerance: 3f, fly: true);
    }

    public void OnOutcome(BrainContext c, ActionOutcome outcome)
    {
        if (outcome.Status is ActionStatus.Confirmed or ActionStatus.Cancelled)
            return;

        switch (outcome.Action)
        {
            // Полётник надет — пробуем снова (сидел, каст, полёт здесь на время нельзя): пешком до места далеко
            case FlyAction { Up: true } when c.World.HasFlyer == true:
                _takeoffAt = c.Now + TakeoffRetry;
                if (++_takeoffFails == 1 || _takeoffFails % 10 == 0)
                    c.Log.Warning($"Не взлетел ({outcome.Details}) — полётник надет, пробую снова");
                break;
            // Не знаем, надет ли полётник: нет крыльев или полёт здесь запрещён
            case FlyAction { Up: true }:
                c.Log.Warning("Не взлетел — иду пешком");
                _walk = true;
                break;
            // Не сели (игра не приняла «Полёт») — снова; не вышло столько раз — не добрались
            case FlyAction:
                if (++_landFails >= LandFails)
                    Failed = $"не смог сесть: {LandFails} раз подряд";
                else
                {
                    _landAt = c.Now + LandRetry;
                    c.Log.Warning($"Не сел ({outcome.Details}) — пробую снова");
                }
                break;
            case MoveAction { Fly: true } when ++_fails > FlightFails:
                c.Log.Warning("Не долетел — дальше пешком");
                _walk = true;
                break;
            case MoveAction { Fly: true }:
                _cruise = Math.Max(_cruise, Math.Min(_cruise + FailClimb, AirPathOptions.MapCeiling));
                c.Log.Info($"Не долетел — поднимаюсь до {_cruise / 10:0.0}");
                break;
            case MoveAction { Swim: true }:
                _diveFailed = true;
                break;
            case MoveAction:
                Failed = "не дошёл до места";
                break;
        }
    }
}
