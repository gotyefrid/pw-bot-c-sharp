using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Notes.Core.Actions;
using Notes.Core.Logging;
using Notes.Core.Travel;
using Notes.Core.World;

namespace Notes.Core.Brain;

/// <summary>
/// «Использовать полёт» (вкладка «Общее», «Автопуть»): идти к цели или лететь. Дорога пешком длиннее «путь более, м»
/// (<see cref="Settings.WalkSettings.FlyFrom"/>) — лётом, хоть пешком и быстрее; короче — что быстрее. Дорога и время — по оценке водителя
/// (<see cref="IDriver.Estimate"/>: сетка и воздушная карта со скоростями перса и обходом агра) плюс взлёт. Одна на мозг
/// (<see cref="BrainContext.Flight"/>): поход спрашивает каждый ход, оценка — одна на цель; пока считается — пешком, посчитал
/// «лётом» — поход сменится на полёт (водитель взлетит сам). Уже в воздухе — лётом, как всегда. Не взлетел — <see cref="NoFlyFor"/>
/// пешком (на этой карте). Полёт к цели отказал (цель в теле, не долетел) — к ней <see cref="NoFlyFor"/> пешком (<see cref="Refused"/>: летящий
/// сначала садится, <see cref="DriveWalk.To"/>).
/// </summary>
public sealed class FlightChoice
{
    /// <summary>
    /// Ближе этого по горизонтали (и порога «путь более, м», если он меньше) — пешком, не считая: взлёт и посадка не окупятся (к луту, к
    /// пету), м. Дорога туда длинная (другой ярус, обрыв) — видно по пути, которым уже идём (<see cref="LongRoad"/>).
    /// </summary>
    public const float MinDistance = 30f;

    /// <summary>Цель уходит от идущего пешком (ведущий группы): порог для этого похода больше на столько — не взлетать у границы, м.</summary>
    public const float OnFootSpare = 50f;

    /// <summary>Взлёт (около секунды) и торможение у цели — сверх времени пути по воздуху, с.</summary>
    public const float TakeOffSeconds = 1.5f;

    /// <summary>Лётом быстрее хотя бы на столько, иначе пешком (не взлетать ради мелочи), с.</summary>
    public const float Gain = 5f;

    /// <summary>Не взлетел (нет полётника, облик, место не даёт) — столько не пробуем.</summary>
    public static readonly TimeSpan NoFlyFor = TimeSpan.FromMinutes(10);

    // Цель сдвинулась меньше этого — оценка та же (моб идёт), м
    private const float SameGoal = 10f;
    // Оценку не спрашивали дольше этого (поход кончился, ход у боя) — забыть: следующий поход считается заново, от нового места
    private static readonly TimeSpan Forget = TimeSpan.FromSeconds(3);
    // Водитель считает дольше этого — оценки нет (карта места строится)
    private static readonly TimeSpan EstimateWait = TimeSpan.FromSeconds(3);

    // shortcut: одна цель на мозг — два поведения, идущие к разным дальним целям по очереди, считали бы заново каждый ход; сейчас
    // поход один (ход у одного поведения до конца похода), понадобится — кэш на несколько целей
    private Position? _goal;
    private Task<(float? Ground, float? Air, float? Road)>? _estimate;
    private DateTime _since;
    private DateTime _askedAt;
    // О какой цели спрашивали в прошлый раз: движется понемногу — тот же поход
    private Position? _asked;
    // Поход уже идёт пешком, а цель ушла: порог — с запасом OnFootSpare
    private bool _onFoot;
    private bool? _fly;
    private DateTime _noFlyUntil;
    // Карта, где не взлетели: сменил карту (вышел из подземелья) — запрет снят
    private int? _noFlyMap;
    // Сколько раз подряд не взлетели на ней
    private int _noFlyTimes;

    // К этим целям полёт отказал — до срока к ним пешком. Цель ходит (ведущий группы) — место отказа за ней
    private sealed class Refusal(string what, Position goal, DateTime at)
    {
        public readonly string What = what;
        public readonly DateTime Until = at + NoFlyFor;
        public Position Goal = goal;
        public DateTime SeenAt = at;
        // Цель при нас сдвигалась (ведущий, а не место из справочника)
        public bool Moving;
        // Сколько раз не вышло сесть
        public int Landings;
        // Сесть негде или пешком не дойти: отказ полёта ему больше не помеха
        public bool NoWayOnFoot;
    }

    // Столько раз пробуем сесть после отказа полёта
    private const int MaxLandings = 3;
    // Поход, который продолжим другим способом
    private DriveAction? _goesOn;
    // Поход, который не взлетел: дальше к той же цели — пешком
    private DriveAction? _onFootNext;

    private readonly List<Refusal> _refused = [];
    // Ход был у других (бой) не дольше этого — та же цель могла уйти на столько, сколько пробегает за это время, м/с
    private static readonly TimeSpan SeenGap = TimeSpan.FromSeconds(30);
    private const float GoalSpeed = 6f;
    // Дальше этого за ход цель не уходит, м
    private const float GoalStep = 5f;

    /// <summary>
    /// Как идти к <paramref name="goal"/>: в воздухе — лётом; «Использовать полёт» включено, лететь можно и дорога длиннее порога или лётом
    /// заметно быстрее — лётом; иначе (и пока водитель считает) — null, пешком. Решение — одно на поход.
    /// </summary>
    /// <param name="what">К чему идём (<see cref="DriveOptions.What"/>): отказ полёта помнится и за ушедшей целью.</param>
    public AirCosts? Air(BrainContext c, Position goal, string what)
    {
        var host = c.World.Host;
        if (host.Flying == true)
            return new AirCosts();
        if (!c.Settings.Walk.UseFlight || host.InWater == true || NoFly(c) || !Trip.CanFly(c) || Refused(c, goal, what))
            return null;
        // Пешком туда не дойти — лётом, если лётный путь есть
        var noWay = NoWayOnFoot(c, goal, what);
        if (!noWay && !Same(c, goal) && Near(c, goal) && !LongRoad(c, goal))
            return null;
        if (!Track(c, goal, out var way))
            return _fly == true ? new AirCosts() : null;
        // Решили лететь, а цель ушла туда, куда лётного пути нет, — решить заново
        if (_fly is null || _fly == true && way.Air is null)
        {
            var from = From(c, goal);
            _fly = noWay && way.Air is not null || Chooses(way.Ground, way.Air, way.Road, from);
            var walk = way.Ground is { } g ? $"пешком {g:0} с ({way.Road:0} м)" : "пешком пути нет";
            var fly = way.Air is { } a ? $"лётом {a + TakeOffSeconds:0} с" : "лётом пути нет";
            var why = _fly == true && !noWay && !Faster(way.Ground, way.Air) ? $" (дорога длиннее {from:0} м)" : "";
            c.Log.Info($"До цели в {host.Position.HorizontalDistanceTo(goal):0} м: {walk}, {fly} — {(_fly == true ? "лечу" : "иду пешком")}{why}");
        }
        return _fly == true ? new AirCosts() : null;
    }

    /// <summary>
    /// Время до <paramref name="goal"/> по оценке водителя тем способом, которым перс пойдёт (<see cref="Own"/>). false — водитель ещё
    /// считает (спросить на следующем ходу); <paramref name="seconds"/> null — оценки нет.
    /// </summary>
    /// <param name="useFlight">Как идёт тот, кто спрашивает: true — лётом, если можно (дальний поход режима летит всегда), false — только
    /// пешком; null — как велит «Использовать полёт».</param>
    public bool Seconds(BrainContext c, Position goal, out float? seconds, bool? useFlight = null)
    {
        seconds = null;
        if (!Track(c, goal, out var way))
            return c.Now - _since >= EstimateWait;
        seconds = Own(c, goal, way, useFlight);
        return true;
    }

    /// <summary>
    /// Время пути <paramref name="way"/> (оценка водителя до <paramref name="goal"/>) тем способом, которым перс пойдёт: в воздухе и
    /// в дальнем походе режима — лётом, иначе — как выберет <see cref="Air"/>. null — этим способом пути нет.
    /// </summary>
    public float? Own(BrainContext c, Position goal, (float? Ground, float? Air, float? Road) way, bool? useFlight = null)
    {
        if (way.Air is not { } air || !Flies(c, useFlight) || useFlight is null && Refused(c, goal))
            return way.Ground;
        var fly = Always(c, useFlight) || (!Near(c, goal) || Long(c, way.Road)) && Chooses(way.Ground, air, way.Road, From(c, goal));
        return fly ? air + (c.World.Host.Flying == true ? 0 : TakeOffSeconds) : way.Ground;
    }

    /// <summary>
    /// Можно ли персу лётом: уже в воздухе или лететь можно (полётник, сервер умеет, не в воде, не «не взлетел» недавно) и
    /// <paramref name="useFlight"/> (null — «Использовать полёт») разрешает.
    /// </summary>
    public bool Flies(BrainContext c, bool? useFlight = null)
        => c.World.Host.Flying == true
           || (useFlight ?? c.Settings.Walk.UseFlight) && !NoFly(c) && Trip.CanFly(c) && c.World.Host.InWater != true;

    /// <summary>
    /// Для пути, который водитель не считал (от мастера, от города до цели): скорость полёта (null — только пешком) и с какой длины дороги
    /// лётом (0 — с любой: перс в воздухе или дальний поход режима).
    /// </summary>
    public (float? Speed, float From) Leg(BrainContext c, bool? useFlight = null)
        => (Flies(c, useFlight) ? c.World.Host.FlySpeed ?? new AirCosts().FlySpeed : null, Always(c, useFlight) ? 0 : c.Settings.Walk.FlyFrom);

    private static bool Always(BrainContext c, bool? useFlight) => c.World.Host.Flying == true || useFlight == true;

    /// <summary>
    /// Лететь ли: лётный путь есть, и дорога пешком (<paramref name="road"/>, м) длиннее <paramref name="from"/> или лётом быстрее
    /// (<see cref="Faster"/>).
    /// </summary>
    public static bool Chooses(float? ground, float? air, float? road, float from) => air is not null && (road > from || Faster(ground, air));

    /// <summary>Лётом (со взлётом) быстрее пешего хотя бы на <see cref="Gain"/>; пешком пути нет, а лётом есть — лететь.</summary>
    public static bool Faster(float? ground, float? air)
        => air is { } a && (ground is not { } g || g - (a + TakeOffSeconds) >= Gain);

    /// <summary>
    /// Итог похода (мозг отдаёт сюда все): сами выбрали полёт, а поход лётом не удался и перс не в воздухе (не взлетел) — пешком
    /// <see cref="NoFlyFor"/>.
    /// </summary>
    public void OnOutcome(BrainContext c, ActionOutcome outcome)
    {
        _goesOn = null;
        if (outcome.Action is DriveAction drive && outcome.Status is not (ActionStatus.Confirmed or ActionStatus.Cancelled) && Switches(c, drive, outcome))
        {
            _goesOn = drive;
            return;
        }
        if (outcome is { Action: DriveAction { Options.Air: not null }, Status: ActionStatus.Confirmed })
            _noFlyTimes = 0;
        if (_fly != true || c.Now - _askedAt > Forget || outcome.Action is not DriveAction { Options.Air: not null }
            || outcome.Status is ActionStatus.Confirmed or ActionStatus.Cancelled || c.World.Host.Flying == true)
            return;
        _noFlyTimes = c.World.Map?.Id == _noFlyMap ? _noFlyTimes + 1 : 1;
        (_noFlyUntil, _noFlyMap, _fly) = (c.Now + NoFlyFor, c.World.Map?.Id, false);
        _onFootNext = outcome.Action as DriveAction;
        c.Log.Warning($"Не взлетел ({outcome.Details}) — {(NoFlyHere(c) ? "до выхода отсюда" : $"{NoFlyFor.TotalMinutes:0} мин")} хожу пешком");
    }

    /// <summary>Поход отказал, но к цели продолжим другим способом (пешком вместо полёта или наоборот): она ещё не «недостижимая».</summary>
    public bool GoesOn(DriveAction drive) => ReferenceEquals(drive, _goesOn);

    /// <summary>
    /// Поход, который водитель не довёл окончательно; null — итог о другом или к цели ещё пойдём другим способом (отказал полёт в воздухе,
    /// не взлетел).
    /// </summary>
    public DriveAction? GaveUp(ActionOutcome outcome)
        => outcome is { Action: DriveAction drive, Status: ActionStatus.Rejected } && !GoesOn(drive) && !ReferenceEquals(drive, _onFootNext) ? drive : null;

    /// <summary>К цели полёт отказал, а пешком не дойти или сесть негде: ещё раз лётом, его отказ — уже «не дойти».</summary>
    public bool NoWayOnFoot(BrainContext c, Position goal, string what) => Find(c, goal, what) is { NoWayOnFoot: true };

    /// <summary>Сколько раз пробовали сесть после отказа полёта к <paramref name="goal"/>.</summary>
    internal int Landings(BrainContext c, Position goal, string what) => Find(c, goal, what)?.Landings ?? 0;

    internal static string LandingTo(string what) => $"посадке ({what})";
    internal static string WaterTo(string what) => $"спуску в воду ({what})";

    // Отказ похода меняет способ: полёт отказал в воздухе — сесть и пешком; пешком не дойти или сесть негде — ещё раз лётом, и его отказ
    // уже окончательный (false)
    private bool Switches(BrainContext c, DriveAction drive, ActionOutcome outcome)
    {
        var (what, flying) = (drive.Options.What, c.World.Host.Flying == true);
        if (_refused.FirstOrDefault(r => what == LandingTo(r.What) || what == WaterTo(r.What)) is { } landed)
        {
            if (flying && ++landed.Landings == MaxLandings)
            {
                landed.NoWayOnFoot = true;
                c.Log.Warning($"Сесть негде ({outcome.Details}) — к {landed.What} ещё раз лётом, не выйдет — не дойти");
            }
            return false;
        }
        if (outcome.Status != ActionStatus.Rejected)
            return false;
        var known = Find(c, drive.Goal, what);
        if (drive.Options.Air is not null)
        {
            // Дальний поход режима и посадка — не наши
            if (!flying || drive.Options is { Land: true, OrWalk: false } || known is { NoWayOnFoot: true })
                return false;
            if (known is null)
            {
                _refused.Add(new Refusal(what, drive.Goal, c.Now));
                c.Log.Warning($"Не долететь к {what} ({outcome.Details}) — сяду и пойду пешком");
            }
            return true;
        }
        if (known is not { NoWayOnFoot: false } || !Flies(c))
            return false;
        known.NoWayOnFoot = true;
        c.Log.Warning($"К {what} пешком не дойти ({outcome.Details}) — ещё раз лётом");
        return true;
    }

    // «Не взлетел» недавно и на той же карте
    private bool NoFly(BrainContext c)
        => _noFlyUntil != default && c.World.Map?.Id == _noFlyMap && (c.Now < _noFlyUntil || NoFlyHere(c));

    // В подземелье не взлетели дважды подряд — пешком, пока не вышли: там не летают, каждая проба — 10 с на месте
    private bool NoFlyHere(BrainContext c) => _noFlyTimes >= 2 && c.World.MapFolder != MapInfo.MainWorld;

    // Порог для похода, о котором решаем
    private float From(BrainContext c, Position goal) => c.Settings.Walk.FlyFrom + (_onFoot && Same(c, goal) ? OnFootSpare : 0);

    private static bool Near(BrainContext c, Position goal)
        => c.World.Host.Position.HorizontalDistanceTo(goal) < Math.Min(MinDistance, c.Settings.Walk.FlyFrom);

    // Цель рядом, а путь, которым водитель уже ведёт к ней, длиннее порога: тогда и считать полёт (своего поиска не нужно)
    private static bool LongRoad(BrainContext c, Position goal)
    {
        if (c.Executor.Control.Driver?.State is not { Status: DriveStatus.Walking } state || state.Goal.HorizontalDistanceTo(goal) > SameGoal)
            return false;
        var road = 0f;
        for (var i = 1; i < state.Points.Count; i++)
            road += state.Points[i - 1].At.DistanceTo(state.Points[i].At);
        return Long(c, road);
    }

    private static bool Long(BrainContext c, float? road) => road > Math.Max(MinDistance, c.Settings.Walk.FlyFrom);

    public void Reset()
    {
        (_goal, _estimate, _fly, _noFlyUntil, _noFlyTimes, _asked, _onFoot) = (null, null, null, default, 0, null, false);
        _refused.Clear();
    }

    /// <summary>Перса перенесло: время до цели от старого места не годится.</summary>
    public void Moved() => (_goal, _estimate, _fly, _asked, _onFoot) = (null, null, null, null, false);

    /// <summary>
    /// К <paramref name="goal"/> полёт недавно отказал (<see cref="NoFlyFor"/>): идти пешком, летящему — сначала сесть.
    /// <paramref name="what"/> задано (идём к ней) — отказ переезжает за целью, которая сдвинулась с прошлого раза: иначе через каждые
    /// 10 м её пути снова взлёт, отказ и посадка.
    /// </summary>
    public bool Refused(BrainContext c, Position goal, string? what = null)
    {
        if (Find(c, goal, what) is not { } same)
            return false;
        // Соседнее место того же задания — не «цель ушла»: за ход она так далеко не уходит
        var step = same.Goal.HorizontalDistanceTo(goal);
        same.Moving |= same.What == what && step > 0.1f && step <= GoalStep;
        if (same.What == what && (same.Moving || step <= GoalStep))
            (same.Goal, same.SeenAt) = (goal, c.Now);
        return !same.NoWayOnFoot;
    }

    // Отказ у этой цели; за ходящей — и там, куда она успела уйти, пока ход был у других
    private Refusal? Find(BrainContext c, Position goal, string? what)
    {
        _refused.RemoveAll(r => c.Now >= r.Until);
        return _refused.OrderBy(r => r.Goal.HorizontalDistanceTo(goal)).FirstOrDefault(r => r.Goal.HorizontalDistanceTo(goal) <= Reached(r));

        float Reached(Refusal r) => r.Moving && r.What == what && c.Now - r.SeenAt <= SeenGap
            ? SameGoal + GoalSpeed * (float)(c.Now - r.SeenAt).TotalSeconds : SameGoal;
    }

    // Оценка для этой цели уже есть или считается (спрашивали недавно)
    private bool Same(BrainContext c, Position goal)
        => _goal is { } g && g.HorizontalDistanceTo(goal) <= SameGoal && c.Now - _askedAt <= Forget;

    // Оценка до цели: та же цель — прежняя, другая — новая у водителя. false — ещё считает
    private bool Track(BrainContext c, Position goal, out (float? Ground, float? Air, float? Road) way)
    {
        way = default;
        if (!Same(c, goal))
        {
            // Цель ушла понемногу — поход тот же: решили лететь — летим, идём пешком — порог с запасом
            var moved = c.Now - _askedAt <= Forget && _asked?.HorizontalDistanceTo(goal) <= SameGoal;
            // Оценка ещё считается — дождаться её: за бегущим новая каждые 10 м не успевала бы никогда
            if (!moved || _estimate is not { IsCompleted: false })
            {
                (_onFoot, _fly) = (moved && (_onFoot || _fly == false), moved && _fly == true ? true : null);
                (_estimate, _since) = (c.Executor.Control.Driver?.Estimate(c.World.Host.Position, goal), c.Now);
            }
            _goal = goal;
        }
        (_askedAt, _asked) = (c.Now, goal);
        if (_estimate is null)
            return true;
        if (!_estimate.IsCompleted)
            return false;
        if (_estimate.Status == TaskStatus.RanToCompletion)
            way = _estimate.Result;
        return true;
    }
}
