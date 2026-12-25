using System;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.Logging;
using Notes.Core.Travel;
using Notes.Core.World;

namespace Notes.Core.Brain;

/// <summary>
/// Поход водителем у поведения: одно <see cref="DriveAction"/> на цель, итог — итог пути (дошёл, не дойти), а не поворота. Цель
/// движется (моб, пет) — тот же поход, водителю — новое место (<see cref="DriveAction.MoveGoal"/>: путь заново он решает сам). Другая
/// цель или другие условия похода — новый поход. Вытеснил более важный (бой) — на следующем ходу поход заново. Один на поведение:
/// его итоги поведение отдаёт сюда (<see cref="OnOutcome"/>).
/// </summary>
public sealed class DriveWalk
{
    // Цель сдвинулась больше этого — сказать водителю, м (новый путь он берёт сам: дальше 3 м и не чаще раза в секунду)
    private const float GoalMoved = 0.5f;

    // Подход не вышел — столько идём одной командой напрямик, новых походов не начинаем
    private static readonly TimeSpan OffFor = TimeSpan.FromSeconds(5);

    // Итог старше этого (поведение не ходило: ход был у других) — уже не про этот ход: новый поход
    private static readonly TimeSpan Stale = TimeSpan.FromSeconds(1);

    private DriveAction? _drive;
    private ActionOutcome? _done;
    private DateTime _doneAt;
    private DateTime _offUntil;
    private MoveAction? _straight;
    // Где был перс на прошлом подходе; сдвиг за ход больше StillStep — ещё движется, м
    private Position? _at;
    private const float StillStep = 0.1f;
    // Когда перс последний раз двигался или шёл поход (его конец — «стоять» игре). Игра шлёт серверу «стоп» не чаще раза в 0,5 с,
    // лишний — позже; пришёл он после «копать» — сервер копку отменяет (1.3.6: копать через 0,35 с после похода — 2 отказа из 2,
    // через 0,7 с — копает). Копать — когда перс стоит дольше Quiet
    private DateTime _movedAt;
    private static readonly TimeSpan Quiet = TimeSpan.FromSeconds(0.6);

    /// <summary>Идёт ли поход.</summary>
    public bool Active => _drive is not null;

    /// <summary>Куда идёт поход (цель); null — не идём.</summary>
    public Position? Goal => _drive?.Goal;

    /// <summary>Почему не дойти — у последнего <see cref="DriveStatus.Failed"/>.</summary>
    public string Failure { get; private set; } = "";

    /// <summary>Снимок водителя, пока он ведёт наш поход (точки пути, номер следующей); null — не наш или не идём.</summary>
    public DriveState? State(BrainContext c)
        => _drive is { } drive && c.Executor.Control.Driver?.State is { } state && state.Trip == drive.Trip ? state : null;

    /// <summary>
    /// Посадка своим походом: слез с полётника, а водитель ещё не сел (падает) — true: ждать, поход не бросать («стоять» и каст пета на
    /// лету игра сбивает). Кончил или мы уже в воде — поход отпущен.
    /// </summary>
    public bool Landing(BrainContext c)
    {
        if (!Active || c.World.Host.Flying != false)
            return false;
        if (State(c) is { Done: false } && c.World.Host.InWater != true)
            return true;
        Stop(c);
        return false;
    }

    /// <summary>
    /// Ход к <paramref name="goal"/>: <see cref="DriveStatus.Walking"/> — идём (и когда тело занято другим: ход занят),
    /// <see cref="DriveStatus.Arrived"/> — дошли, <see cref="DriveStatus.Failed"/> — не дойти (<see cref="Failure"/>).
    /// </summary>
    public DriveStatus Step(BrainContext c, Position goal, DriveOptions options, ActionPriority priority = ActionPriority.Normal)
    {
        if (_done is { } done)
        {
            (_drive, _done) = (null, null);
            if (c.Now - _doneAt > Stale)
                done = done with { Status = ActionStatus.Cancelled };
            if (done.Status == ActionStatus.Confirmed)
                return DriveStatus.Arrived;
            if (done.Status != ActionStatus.Cancelled)
                return Fail(done.Details);
        }

        if (_drive is { } going && c.Mine.Contains(going) && going.Options == options)
        {
            if (going.Goal.DistanceTo(goal) > GoalMoved)
                going.MoveGoal(goal);
            return DriveStatus.Walking;
        }

        var drive = new DriveAction(goal, options) { Priority = priority };
        switch (c.Replace(drive))
        {
            case SubmitStatus.Sent:
                _drive = drive;
                return DriveStatus.Walking;
            case SubmitStatus.Failed:
                _drive = null;
                return Fail("поход не начался");
            default:
                return DriveStatus.Walking;
        }
    }

    /// <summary>
    /// Подойти на дальность <paramref name="reach"/> (по прямой с высотой, <see cref="Reach"/>): пешком — к месту на дальности на этаже
    /// цели, в полёте — к ней самой. <see cref="DriveStatus.Arrived"/> — в дальности (или подходить не нужно): делать действие;
    /// <see cref="DriveStatus.Failed"/> — водитель не довёл (<see cref="Failure"/>): следующие 5 с — одна команда напрямик к месту на
    /// дальности (<see cref="DriveStatus.Walking"/>, новых походов нет). Действие — только в дальности.
    /// </summary>
    /// <param name="priority">Важность похода: у копания фоновая — бой, если нападут, её перебьёт.</param>
    /// <param name="avoidAggro">Обходить агр мобов (к ресурсу); к мобу, которого бьём, — нет (если не включено в настройках).</param>
    /// <param name="air">true — лететь, даже если стоим на земле (водитель взлетит сам); false — не взлетать (к мобу на земле);
    /// null — как решит «Использовать полёт» (<see cref="FlightChoice"/>).</param>
    /// <param name="settle">В дальности — ещё дождаться покоя: перс стоит и после похода прошло <see cref="Quiet"/> — копание сразу
    /// после похода игра пропускает («копание не началось» и повтор через 4 с).</param>
    public DriveStatus Approach(BrainContext c, Position target, string what, float reach, ActionPriority priority = ActionPriority.Normal,
        bool avoidAggro = false, bool? air = null, bool settle = false)
    {
        var host = c.World.Host;
        if (_at is { } before && before.DistanceTo(host.Position) > StillStep || _drive is not null || _straight is not null)
            _movedAt = c.Now;
        _at = host.Position;
        if (reach <= 0 || Reach.InReach(host.Position, target, reach, host.Flying == false && host.InWater != true, c.Land))
        {
            Stop(c);
            return settle && c.Now - _movedAt < Quiet ? DriveStatus.Walking : DriveStatus.Arrived;
        }
        if (c.Now < _offUntil)
            return Straight(c, target, reach, priority);
        _straight = null;

        var status = Step(c, target, Options(c, what, avoidAggro, air == true, air is null ? target : null) with { Reach = reach }, priority);
        if (status == DriveStatus.Failed)
        {
            _offUntil = c.Now + OffFor;
            Straight(c, target, reach, priority);
        }
        return status;
    }

    // Одна команда напрямик к месту на дальности (без пути) на паузу после неудачи водителя; дошли не в дальности — стоим до конца паузы
    private DriveStatus Straight(BrainContext c, Position target, float reach, ActionPriority priority)
    {
        if (_straight is null)
        {
            var host = c.World.Host;
            var stand = Reach.Stand(host.Position, target, Math.Max(Reach.Margin, reach - Reach.Margin));
            var move = new MoveAction(stand, Reach.Margin, fly: host.Flying == true, swim: host.InWater == true) { Priority = priority };
            if (c.Replace(move) == SubmitStatus.Sent)
                _straight = move;
        }
        return DriveStatus.Walking;
    }

    /// <summary>
    /// Как идти: обход агра (по просьбе поведения или везде по настройке) с запасом из настроек; летим — лётом; задана
    /// <paramref name="choose"/> — лететь ли к ней, решает «Использовать полёт» (<see cref="FlightChoice"/>).
    /// </summary>
    public static DriveOptions Options(BrainContext c, string what, bool avoidAggro = false, bool air = false, Position? choose = null)
        => new()
        {
            What = what,
            AvoidAggro = avoidAggro || c.Settings.Walk.AvoidAggro,
            AggroMargin = c.Settings.Walk.AggroMargin,
            Costs = Costs(c),
            Air = air || c.World.Host.Flying == true ? new AirCosts() : choose is { } goal ? c.Flight.Air(c, goal, what) : null,
        };

    /// <summary>
    /// Цены пути по земле для всех походов мозга: прыжки — по галочке «Прыгать», спуски с края — всегда; напрямик, пока строится
    /// карта, — по галочке «Идти напрямик, пока строится карта».
    /// </summary>
    public static NavCosts Costs(BrainContext c) => Costs(c.Settings.Walk);

    /// <summary>Цены пути по настройкам «Автопуть» (мозг и агент).</summary>
    public static NavCosts Costs(Settings.WalkSettings walk) => new() { Jumps = walk.Jumps, DirectWhileBuilding = walk.DirectWhileBuilding };

    /// <summary>
    /// Идти водителем (в воздухе — лётом); уже идём так же (те же опции: моб того же вида, места мобов) — цель сдвинулась: новый
    /// путь водитель возьмёт сам (сдвиг &gt; 3 м, не чаще 1 с); к другому — новый поход. Лётом — в воздухе и (<paramref name="choose"/>)
    /// когда так решит «Использовать полёт» (<see cref="FlightChoice"/>): пока решения нет — пешком, решило лететь — опции другие,
    /// поход заново лётом. Цель далеко и через мастера телепортации быстрее — сначала телепорт (<see cref="WayTeleport"/>): это решает
    /// автопуть, а не поведение.
    /// </summary>
    /// <param name="teleport">false — без телепорта (путь к самому мастеру).</param>
    public static bool To(BrainContext c, Position goal, DriveOptions options, bool choose = true, bool teleport = true)
    {
        // Цель на другой карте — сначала к двери туда (MapWay)
        if (options.Map is { } map && c.MapWay.Step(c, map, options, choose, teleport) is { } way)
            return way;
        if (teleport && c.Teleport.Step(c, goal, $"Путь к {options.What}"))
            return true;
        // Обход агра и запас — по настройке «Автопуть», как у боя и сбора (поведение может попросить обход и без неё)
        options = options with { Costs = Costs(c), AvoidAggro = options.AvoidAggro || c.Settings.Walk.AvoidAggro, AggroMargin = c.Settings.Walk.AggroMargin };
        // Полёт к цели отказал (цель в теле: воздушная карта не видит места у неё) — сесть здесь, дальше пешком: сетка на земле знает
        // этажи и входы. Иначе — отказ, пауза, снова лётом по кругу
        if (c.World.Host.Flying == true && c.Flight.Refused(c, goal, options.What))
        {
            var here = c.World.Host.Position;
            var land = new DriveOptions { What = FlightChoice.LandingTo(options.What), Air = new AirCosts(), Land = true, Costs = options.Costs };
            // Суши рядом нет, под нами вода без агрессивных мобов — слезть в неё, дальше вплавь
            if (c.Flight.Landings(c, goal, options.What) > 0 && c.Land?.WaterSurface(here.X, here.Y) is { } surface)
            {
                var water = here with { Height = surface - 1 };
                if (!c.World.Mobs.Any(m => DangerZones.Aggressive(m) && DangerZones.Inside(m, water, c.Settings.Walk.AggroMargin)))
                    (here, land) = (water, land with { What = FlightChoice.WaterTo(options.What), Land = false, Dive = true });
            }
            if (c.Mine.OfType<DriveAction>().Any(d => d.Options.What == land.What))
                return true;
            if (c.Refusals.Refused(c, here, land.What, true) is not null)
                return true;
            return c.Replace(new DriveAction(here, land)) is SubmitStatus.Sent or SubmitStatus.AlreadyPending;
        }
        if (c.World.Host.Flying == true)
            options = options with { Air = new AirCosts() };
        else if (choose)
            options = options with { Air = c.Flight.Air(c, goal, options.What) };
        // Сесть у цели — только лётом (пешком и так на земле)
        options = options with { Land = options.Land && options.Air is not null, OrWalk = options.Air is not null };
        if (c.Mine.OfType<DriveAction>().FirstOrDefault() is { } going && going.Options == options)
        {
            if (going.Goal != goal)
                going.MoveGoal(goal);
            return true;
        }

        // Водитель только что отказал в том же походе, а перс не сдвинулся — новый не начинать: ждать паузу (ход держим)
        if (c.Refusals.Refused(c, goal, options.What, options.Air is not null) is { } why)
        {
            if (c.Refusals.Tell(c, goal, options.What, options.Air is not null))
                c.Log.Info($"К {options.What}: {why} — снова через {DriveRefusals.Pause.TotalSeconds:0} с");
            return true;
        }

        return c.Replace(new DriveAction(goal, options)) is SubmitStatus.Sent or SubmitStatus.AlreadyPending;
    }

    /// <summary>
    /// Бросить поход: перс встаёт, ход свободен (перед «привет» NPC игра принимает «стоять» одним ходом). Поездка через мастера и перенос —
    /// часть похода и тоже отменяются: иначе окно мастера осталось бы открытым, а продолжать его уже некому.
    /// </summary>
    public static void Forget(BrainContext c)
    {
        c.Teleport.Cancel(c, "поход больше не нужен", "остаюсь");
        Halt(c);
    }

    /// <summary>
    /// Только остановить свои ходы, поездку через мастера не трогать: для неё самой и для тех, кто отошёл посреди чужого похода (лекарь).
    /// </summary>
    public static void Halt(BrainContext c)
    {
        foreach (var walking in c.Mine.Where(a => a is MoveAction or DriveAction).ToList())
            c.Forget(walking);
    }

    /// <summary>
    /// Забыть любые ходы и походы, чьи бы ни были (погиб, лечить посреди чужого похода): водитель встаёт. Итога хозяину нет — на своём
    /// следующем ходу он начинает поход к той же цели заново, от места перса. true — было что останавливать.
    /// </summary>
    public static bool StopAll(BrainContext c)
    {
        var walks = c.Runner.Pending.Where(a => a is MoveAction or DriveAction).ToList();
        walks.ForEach(c.Forget);
        return walks.Count > 0;
    }

    /// <summary>Итог своего действия (поведение отдаёт все свои итоги — чужие походы здесь не в счёт).</summary>
    public void OnOutcome(BrainContext c, ActionOutcome outcome)
    {
        if (ReferenceEquals(outcome.Action, _drive))
            (_done, _doneAt) = (outcome, c.Now);
    }

    /// <summary>Бросить поход (цель сменилась, дошли сами): водитель — «стоять». Следующий подход — снова водителем.</summary>
    public void Stop(BrainContext c)
    {
        if (_drive is { } drive && c.Mine.Contains(drive))
            c.Forget(drive);
        if (_straight is { } straight && c.Mine.Contains(straight))
            c.Forget(straight);
        (_drive, _done, _offUntil, _straight) = (null, null, default, null);
    }

    /// <summary>Сброс без контекста (бот остановлен): походы исполнитель сбросит сам.</summary>
    public void Reset() => (_drive, _done, _offUntil, _straight, _at) = (null, null, default, null, null);

    private DriveStatus Fail(string why)
    {
        Failure = why;
        return DriveStatus.Failed;
    }
}
