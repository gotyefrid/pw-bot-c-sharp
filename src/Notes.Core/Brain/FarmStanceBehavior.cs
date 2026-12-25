using System;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.Logging;
using Notes.Core.Profiles;

namespace Notes.Core.Brain;

/// <summary>
/// Поза у фарма — как стоял перс, когда точку фарма запоминали (<see cref="FarmHome.FarmSpot"/>). Проверяем только перед новой
/// целью, когда боя нет: точка на земле, а перс в радиусе фарма летит — садимся; точка в воздухе, а перс на земле — взлетаем (не сразу
/// после копки, <see cref="AfterDig"/>) и поднимаемся к центру. Пока поза не та — ход держим: пет и новая цель ждут. В бою позу не трогаем.
/// Только для сохранённой точки фарма: у точки старта позы нет. Вне радиуса, в воде, без полётника — не трогаем.
/// Напали, пока меняем позу, — бросаем (уже падаем — сначала земля), отбиваемся как есть, после боя пробуем снова.
/// В наборе — после лечения, перед петом (пет зовётся по позе) и боем.
/// </summary>
public sealed class FarmStanceBehavior(FarmHome home) : IBehavior
{
    /// <summary>Выкопали ресурс — столько не взлетаем: рядом может быть следующий.</summary>
    public static readonly TimeSpan AfterDig = TimeSpan.FromSeconds(10);

    // Не сели / не взлетели — жмём снова через секунду и ход не отдаём, сколько бы ни было попыток: в неправильной позе
    // скрипт дальше не идёт (игра пропускает «Полёт», пока перс докастовывает)
    private static readonly TimeSpan QuickRetry = TimeSpan.FromSeconds(1);
    private int _fails;

    private DateTime _nextTry = DateTime.MinValue;
    // Сами взлетели к центру в воздухе — следом подняться к нему (иначе возврат ждал бы ещё раз «нечего делать»)
    private bool _climb;

    public string Name => "поза у фарма";
    public string? Status { get; private set; }

    public bool Tick(BrainContext c)
    {
        Status = null;
        // Напали — отбиваемся как есть (бой ход заберёт), позу меняем после боя; ждущее «сесть»/«взлететь» бросаем
        if (c.Aggressor is not null)
        {
            // Уже слезли и падаем — секунду-другую до земли ход держим: удар в падении подвешивает перса, а пета там не позвать
            if (c.World.Host.Flying == false && c.Mine.OfType<FlyAction>().Any(f => !f.Up))
            {
                Status = "сажусь — центр фарма на земле";
                return true;
            }
            foreach (var fly in c.Mine.OfType<FlyAction>().ToList())
                c.Forget(fly);
            return false;
        }

        if (c.Mine.Any(a => a is FlyAction))
        {
            Status = "меняю позу у фарма";
            return true;
        }

        var w = c.World;
        if (home.SavedPoint(c) is null || home.FarmSpot(c) is not { } spot || spot.End == TripEnd.Water
            || w.Host.InWater == true || !home.HostInArea(c, w.Host.Position))
            return false;
        if (c.Now < _nextTry)
        {
            // Пауза между попытками — ход держим: пет и цель ждут позы
            Status = "жду, чтобы снова поменять позу";
            return !c.Fight.Busy && Wrong(c, spot);
        }

        if (_climb && spot.End == TripEnd.Air && w.Host.Flying == true)
        {
            _climb = false;
            if (w.Host.Position.Height < spot.Position.Height - ReturnBehavior.NearCenter
                && c.Send(new MoveAction(spot.Position, tolerance: 2f, fly: true) { Priority = ActionPriority.Background }) == SubmitStatus.Sent)
            {
                c.Log.Info($"Взлетел — поднимаюсь к центру фарма, {spot.Position.Height - w.Host.Position.Height:0} м вверх");
                return true;
            }
        }

        // В бою позу не трогаем — только перед новой целью
        if (c.Fight.Busy)
            return false;

        if (spot.End == TripEnd.Ground && w.Host.Flying == true)
            return Send(c, up: false, "Центр фарма на земле, а перс в воздухе — сажусь");

        if (spot.End != TripEnd.Air || w.Host.Flying != false || w.HasFlyer == false || !c.Runner.Capabilities.Has(Capability.FlyTo))
            return false;

        // Сразу после копки не взлетаем: под центром копают по нескольку ресурсов подряд
        if (c.GatheredAt is { } dug && c.Now - dug < AfterDig)
            return false;
        return Send(c, up: true, "Центр фарма в воздухе, а перс на земле — взлетаю");
    }

    // Поза не та: точка на земле — летим, точка в воздухе — стоим на земле
    private static bool Wrong(BrainContext c, Spot spot)
        => spot.End == TripEnd.Ground ? c.World.Host.Flying == true : spot.End == TripEnd.Air && c.World.Host.Flying == false;

    private bool Send(BrainContext c, bool up, string why)
    {
        // Каст после боя ещё идёт — игра «Полёт» не примет: сначала прервать
        if (c.World.Host.IsCasting)
        {
            c.Send(new CancelAction("каст"));
            Status = "прерываю каст, чтобы " + (up ? "взлететь" : "сесть");
            return true;
        }
        var sent = c.Send(new FlyAction(up));
        if (sent == SubmitStatus.Sent)
            _climb = up;
        if (sent == SubmitStatus.Sent)
            c.Say(up ? "stance-up" : "stance-down", why, seconds: 60);
        Status = up ? "взлетаю — центр фарма в воздухе" : "сажусь — центр фарма на земле";
        // Тело занято (докастовывает, лутает) — всё равно держим ход: новую цель — только в нужной позе
        return sent is not SubmitStatus.Failed;
    }

    public void OnOutcome(BrainContext c, ActionOutcome outcome)
    {
        if (outcome.Action is not FlyAction)
            return;
        if (outcome.Status is ActionStatus.Confirmed)
            _fails = 0;
        else if (outcome.Status is ActionStatus.Rejected or ActionStatus.Timeout or ActionStatus.Failed)
        {
            _fails++;
            _nextTry = c.Now + QuickRetry;
            c.Say("stance-fail", $"Не смог {(((FlyAction)outcome.Action).Up ? "взлететь" : "сесть")} ({outcome.Details}), попыток {_fails} — пробую снова, цель не беру",
                LogLevel.Warning, 60);
        }
    }

    public void Reset()
    {
        _nextTry = DateTime.MinValue;
        _fails = 0;
        _climb = false;
        Status = null;
    }
}
