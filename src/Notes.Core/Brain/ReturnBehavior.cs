using System;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.Logging;
using Notes.Core.Profiles;
using Notes.Core.Settings;
using Notes.Core.Travel;
using Notes.Core.World;

namespace Notes.Core.Brain;

/// <summary>
/// Возврат в центр фарма: перс за радиусом фарма (погнался за мобом), а делать нечего (бой ищет цель и не нашёл, копать нечего)
/// не меньше <see cref="IdleBefore"/> — бежим в центр и ждём мобов там. Внутри радиуса — тоже, если нечего делать дольше
/// <see cref="IdleInside"/> и до центра больше <see cref="NearCenter"/>: при большом радиусе на краю мобы из списка клиенту
/// не видны, и перс стоял бы там вечно. Центр в воздухе (точку запоминали в полёте), а перс ниже его больше чем на
/// <see cref="NearCenter"/> (сел копать) — тоже не на месте: снизу мобов в воздухе клиенту не видно; взлетаем и поднимаемся к
/// центру. Только что выкопали ресурс — внутри радиуса ждём не <see cref="IdleInside"/>, а <see cref="IdleBefore"/>: копали — значит,
/// мобов рядом и так не было. Радиус 0 — не возвращаемся. «Умно» — походом водителя (в воздухе — лётом на своей высоте, снизу к
/// центру в воздухе — взлёт и к нему), «напрямик» — одной командой. Ход фоновый: любое действие боя его перебивает.
/// </summary>
public sealed class ReturnBehavior : IBehavior
{
    // Дальше — центр, видимо, в другом месте (сохранён в другой локации): не бежим через полкарты
    private const float MaxDistance = 300f;
    private static readonly TimeSpan RetryAfter = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Сколько подряд должно быть нечего делать. После убийства и лута бой на шаг отдаёт ход, а следующего моба выбирает
    /// шагом позже — без паузы бег в центр успевал начаться (и игра — строить путь) и тут же отменялся подходом к мобу.
    /// </summary>
    public static readonly TimeSpan IdleBefore = TimeSpan.FromSeconds(2);

    /// <summary>Внутри радиуса нечего делать столько — идём в центр (пауза между мобами короче).</summary>
    public static readonly TimeSpan IdleInside = TimeSpan.FromSeconds(10);

    /// <summary>Ближе к центру — уже на месте, внутри радиуса никуда не идём. Для центра в воздухе — и снизу по высоте.</summary>
    public const float NearCenter = 15f;
    // Шаги мозга — раз в ~0.25 с; пропуск дольше — ход забирал кто-то другой, «нечего делать» начинается заново
    private static readonly TimeSpan TickGap = TimeSpan.FromSeconds(0.6);

    private DateTime _nextTry = DateTime.MinValue;
    private DateTime _idleSince = DateTime.MinValue;
    private DateTime _lastIdle = DateTime.MinValue;
    // «Нечего делать» началось сразу после копки (а не после боя, который был уже после неё)
    private bool _afterDig;

    public string Name => "возврат";
    public string? Status { get; private set; }

    public bool Tick(BrainContext c)
    {
        Status = null;
        if (!c.Settings.Target.ReturnToCenter || c.FarmCenter is not { } center || !c.Runner.Capabilities.Has(Capability.Move))
            return false;
        if (c.Fight.Busy)
        {
            _walk.Stop(c);
            return false;
        }

        var w = c.World;
        if (_walk.Active)
            return WalkOn(c);
        if (c.Mine.Any(a => a is MoveAction))
        {
            // Своё ждём — делать всё ещё нечего: взлетели — сразу к центру, без новых 10 с
            _lastIdle = c.Now;
            Status = "возвращаюсь в центр фарма";
            return true;
        }

        var distance = w.Host.Position.HorizontalDistanceTo(center);
        var inside = c.InFarmArea(w.Host.Position);
        var below = BelowAirCenter(c, center);
        if (c.Settings.Target.FarmRadius <= 0 || (inside && distance <= NearCenter && !below) || c.Now < _nextTry || c.Runner.BodyBusy(w) is not null)
            return false;

        if (c.Now - _lastIdle > TickGap)
        {
            _idleSince = c.Now;
            _afterDig = c.GatheredAt > _lastIdle;
        }
        _lastIdle = c.Now;
        if (c.Now - _idleSince < (inside && !_afterDig ? IdleInside : IdleBefore))
            return false;
        if (distance > MaxDistance)
        {
            c.Say("return-too-far", $"Центр фарма в {distance:0} м — слишком далеко, не возвращаюсь", LogLevel.Warning, 300);
            return false;
        }

        // Под центром в воздухе на земле — взлететь (водитель) и к нему; пет «на время боя» призван — сначала отозвать: отзыв после
        // взлёта отменил бы полёт
        var takeOff = below && w.Host.Flying != true;
        if (takeOff && PetBehavior.RecallBeforeTakeOff(c))
        {
            Status = "отзываю пета, потом взлетаю к центру фарма";
            return true;
        }

        if (takeOff || c.Settings.Target.ReturnPath == ApproachPath.Smart)
        {
            c.Log.Info(takeOff ? $"{NoTargets()}, центр фарма в воздухе — взлетаю к нему"
                : inside
                    ? below ? $"{NoTargets()} — поднимаюсь к центру фарма, {center.Height - w.Host.Position.Height:0} м вверх"
                    : $"{NoTargets()} — иду в центр фарма, {distance:0} м"
                    : $"Вне радиуса фарма, целей нет — возвращаюсь в центр, {distance:0} м");
            // В воздухе — к центру на своей высоте (ниже центра — к нему, с его высотой): решаем один раз на поход
            var flying = w.Host.Flying == true || takeOff;
            var goal = flying && !below ? center with { Height = w.Host.Position.Height } : center;
            // Не дошёл за вдвое больше, чем бежать напрямик, и ещё 10 с — где-то застрял: пауза и снова (тело не держим 15 мин)
            _options = DriveWalk.Options(c, "центра фарма", air: takeOff)
                with { Tolerance = 2f, Limit = TimeSpan.FromSeconds(10 + 2 * w.Host.Position.DistanceTo(goal) / NavCosts.RunSpeed) };
            if (flying)
                _options = _options with { Air = new AirCosts { Cruise = goal.Height } };
            _goal = goal;
            return WalkOn(c);
        }

        // Напрямик одной командой. В воздухе — к центру на своей высоте (обычный ход в полёте высоту не держит, а к земле на перелёте —
        // в склон); в воде — плывём прямо в центр: обычный ход держит глубину и до центра не доводит. Ниже центра в воздухе — к нему
        var move = w.Host.Flying == true
            ? new MoveAction(below ? center : center with { Height = w.Host.Position.Height }, tolerance: 2f, fly: true) { Priority = ActionPriority.Background }
            : c.Swimming ? new MoveAction(center, tolerance: 2f, swim: true) { Priority = ActionPriority.Background }
            : new MoveAction(center, tolerance: 2f) { Priority = ActionPriority.Background };
        var sent = c.Send(move);
        if (sent == SubmitStatus.Sent)
            c.Log.Info(inside
                ? below ? $"{NoTargets()} — поднимаюсь к центру фарма, {center.Height - w.Host.Position.Height:0} м вверх"
                : $"{NoTargets()} — иду в центр фарма, {distance:0} м"
                : $"Вне радиуса фарма, целей нет — возвращаюсь в центр, {distance:0} м");
        Status = "возвращаюсь в центр фарма";
        return sent is SubmitStatus.Sent or SubmitStatus.AlreadyPending;
    }

    // Ход похода к центру
    private bool WalkOn(BrainContext c)
    {
        switch (_walk.Step(c, _goal, _options, ActionPriority.Background))
        {
            case DriveStatus.Walking:
                _lastIdle = c.Now;
                Status = "возвращаюсь в центр фарма";
                return true;
            case DriveStatus.Failed:
                c.Log.Info($"До центра фарма не дойти: {_walk.Failure} — пробую через {RetryAfter.TotalSeconds:0} с");
                _nextTry = c.Now + RetryAfter;
                return false;
            default:
                return false;
        }
    }

    // Поход к центру: куда и как (решено при начале)
    private readonly DriveWalk _walk = new();
    private Position _goal;
    private DriveOptions _options = new();

    private string NoTargets() => _afterDig ? "Выкопал, целей рядом нет" : $"Целей рядом нет {IdleInside.TotalSeconds:0} с";

    /// <summary>
    /// Центр фарма в воздухе (точку запоминали в полёте), а перс ниже его больше чем на <see cref="NearCenter"/> и может туда
    /// подняться: летит или стоит на земле, а полётник не «точно нет». Выше центра — не в счёт: мобы в воздухе видны и так.
    /// </summary>
    private static bool BelowAirCenter(BrainContext c, Position center)
    {
        var w = c.World;
        if (c.FarmSpot is not { End: TripEnd.Air } || w.Host.Position.Height >= center.Height - NearCenter)
            return false;
        return w.Host.Flying == true
            || w.Host.Flying == false && w.HasFlyer != false && c.Runner.Capabilities.Has(Capability.FlyTo);
    }

    public void OnOutcome(BrainContext c, ActionOutcome outcome)
    {
        _walk.OnOutcome(c, outcome);
        // Напрямик не дошли — не долбим заново каждый шаг (поход водителя — по его итогу, в WalkOn)
        if (outcome.Action is MoveAction && outcome.Status is ActionStatus.Rejected or ActionStatus.Timeout or ActionStatus.Failed)
            _nextTry = c.Now + RetryAfter;
    }

    public void Reset()
    {
        _nextTry = DateTime.MinValue;
        _idleSince = _lastIdle = DateTime.MinValue;
        _afterDig = false;
        _walk.Reset();
        Status = null;
    }
}
