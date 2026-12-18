using System;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.Logging;
using Notes.Core.Profiles;
using Notes.Core.Settings;
using Notes.Core.World;

namespace Notes.Core.Brain;

/// <summary>
/// Медитация («Общее → Медитация»): когда нет боя и HP или MP (или оба — как настроено) по порогу — сесть медитировать; сидя —
/// держать ход, пока все включённые не поднимутся до своих порогов «вставать»; тогда встать. Где: выбрана точка медитации —
/// добраться до неё (<see cref="Trip"/> на своей высоте) и сесть на землю; «Здесь» — в воздухе сесть на землю под собой (водитель садится на сушу вне агра),
/// на земле — на месте. Улетали или садились с полётника — после медитации обратно на фарм (<see cref="FarmHome.FarmSpot"/>,
/// как велит точка: на землю или зависнуть в воздухе). Напали или идёт бой — встаём, путь бросаем, ход — бою; после боя решаем
/// заново. Не долетели до точки — садимся «здесь». Пора медитировать — ход не отдаём (никого в цель не берём), пока не сядем;
/// не сели — жмём снова через паузу.
/// В наборе — после банок и пета, перед боем.
/// </summary>
/// <param name="back">Куда вернуться после медитации; null (по умолчанию) — никуда: дальше ведёт главный в режиме (задание, точка маршрута).
/// Фарм мобов передаёт центр фарма.</param>
/// <param name="seat">Точка медитации, к которой лететь; null (по умолчанию) — садиться только на месте (задания: ход держат они, к точке за
/// сотни метров перс не уводится). Какую точку брать, решает режим: фарм и обход передают точку из настроек («Общее → Медитация»).</param>
public sealed class MeditationBehavior(Func<BrainContext, Spot?>? back = null, Func<BrainContext, FarmPoint?>? seat = null) : IBehavior
{
    /// <summary>Не сели — столько ждём перед новой попыткой.</summary>
    public static readonly TimeSpan RetryPause = TimeSpan.FromSeconds(3);

    private DateTime _nextTry = DateTime.MinValue;
    private bool _toldNoCapability;
    private Trip? _trip;
    // Путь к месту медитации (true) или обратно на фарм (false)
    private bool _toSeat;
    // Улетали с фарма или садились с полётника — после медитации обратно на фарм
    private bool _mustReturn;
    // Не долетели до точки — в этот раз садимся «здесь»
    private bool _here;

    public string Name => "медитация";
    public string? Status { get; private set; }

    public bool Tick(BrainContext c)
    {
        Status = null;
        var s = c.Settings.Meditation;
        var w = c.World;
        var host = w.Host;
        if (!s.Enabled)
        {
            Drop(c);
            return false;
        }

        if (!c.Runner.Capabilities.Has(Capability.Meditate))
        {
            if (!_toldNoCapability)
            {
                _toldNoCapability = true;
                c.Log.Warning($"Медитация включена, но {c.Runner.Capabilities.WhyNot(Capability.Meditate)} — не медитирую");
            }

            return false;
        }

        var sitting = host.Sitting == true;
        // Медитируем, только когда цели нет (мёртвый моб в цели — не цель). Напали — встаём: бой возьмёт его в цель
        var hasTarget = host.TargetWid != 0 && w.Target is not { IsDead: true };
        if (c.Aggressor is not null || hasTarget)
        {
            if (sitting && !c.Mine.Any(a => a is MeditateAction { Sit: false }))
            {
                c.Log.Info("Медитация: напали — встаю");
                Stand(c);
            }

            Drop(c);
            return false;
        }

        // Ждём ответа на «сесть» / «встать» — ход держим, чтобы никто не сдвинул перса
        if (c.Mine.Any(a => a is MeditateAction))
        {
            Status = "медитация: сажусь или встаю";
            return true;
        }

        if (sitting)
        {
            if (!Restored(host, s))
            {
                Status = $"медитирую ({Levels(host)})";
                return true;
            }

            c.Log.Info($"Медитация: {Levels(host)} — встаю");
            _here = false;
            Stand(c);
            Status = "медитация: встаю";
            return true;
        }

        if (_trip is not null)
            return Fly(c);

        var why = "";
        if (Restored(host, s) || !Wanted(host, s, out why))
            return _mustReturn && GoBack(c);

        // Пора медитировать — ход держим всегда, даже в паузе между попытками: никого в цель не берём
        if (c.Now < _nextTry)
        {
            Status = "медитация: жду, чтобы сесть снова";
            return true;
        }

        // Где сесть: точка медитации (если не долетели в этот раз — здесь); в воздухе над местом — сесть на землю
        var point = _here ? null : seat?.Invoke(c);
        var spot = point is not null ? new Spot(point.Position, TripEnd.Ground) : new Spot(host.Position, TripEnd.Ground);
        if (point is not null && !Trip.There(c, spot))
        {
            c.Log.Info($"Медитация: {why} — к точке «{point.Name}» ({host.Position.HorizontalDistanceTo(point.Position):0} м)");
            return StartTrip(c, spot, c.Settings.Meditation.FlightHeight * 10, toSeat: true);
        }

        // Сесть здесь: поход водителя «в воздухе, сесть» к себе
        if (host.Flying == true)
        {
            c.Log.Info($"Медитация: {why} — сажусь на землю");
            return StartTrip(c, spot, 0, toSeat: true);
        }

        c.Log.Info($"Медитация: {why} — сажусь");
        _nextTry = c.Now + RetryPause;
        c.Submit(new MeditateAction(true));

        Status = "сажусь медитировать";
        return true;
    }

    private bool StartTrip(BrainContext c, Spot to, float cruise, bool toSeat)
    {
        _trip = new Trip(c, to, cruise, what: toSeat ? "места медитации" : "места", landAside: !toSeat);
        _toSeat = toSeat;
        if (toSeat)
            _mustReturn = true;
        return Fly(c);
    }

    private bool Fly(BrainContext c)
    {
        var go = _trip!.Walking ? "иду" : "лечу";
        Status = _toSeat
            ? $"медитация: {go} на место, {c.World.Host.Position.HorizontalDistanceTo(_trip.To):0} м"
            : $"медитация: {go} на фарм, {c.World.Host.Position.HorizontalDistanceTo(_trip.To):0} м";
        var step = _trip.Step(c);
        if (step == TripStep.Going)
            return true;

        var failed = _trip.Failed;
        _trip = null;
        if (_toSeat)
        {
            if (step == TripStep.Failed)
            {
                c.Log.Warning($"Медитация: не добрался до места: {failed} — сажусь здесь");
                _here = true;
            }

            // Сесть — следующим шагом (там же проверки)
            Status = "медитация: на месте";
            return true;
        }

        _mustReturn = false;
        if (step == TripStep.Failed)
            c.Log.Warning($"Медитация: не добрался до фарма: {failed} — остаюсь здесь");
        else
            c.Log.Info("Медитация: вернулся на фарм");
        return false;
    }

    // После медитации — обратно на фарм, как велит его точка; уже там или центра нет — ничего
    private bool GoBack(BrainContext c)
    {
        if (back?.Invoke(c) is not { } spot || Trip.There(c, spot))
        {
            _mustReturn = false;
            return false;
        }

        c.Log.Info("Медитация: обратно на фарм");
        return StartTrip(c, spot, c.Settings.Meditation.FlightHeight * 10, toSeat: false);
    }

    // Путь бросаем (напали, выключили): водитель встаёт, ход — другим
    private void Drop(BrainContext c)
    {
        _trip?.Cancel(c);
        _trip = null;
    }

    public void OnOutcome(BrainContext c, ActionOutcome outcome)
    {
        _trip?.OnOutcome(c, outcome);
        if (outcome.Action is MeditateAction { Sit: true } && outcome.Status is not ActionStatus.Confirmed)
            c.Log.Warning($"Медитация: сесть не получилось ({outcome.Status}) — попробую через {RetryPause.TotalSeconds:0} с");
    }

    public void Reset()
    {
        _nextTry = DateTime.MinValue;
        _trip = null;
        _mustReturn = false;
        _here = false;
        Status = null;
    }

    private static void Stand(BrainContext c) => c.Submit(new MeditateAction(false));

    /// <summary>Пора садиться: включённые условия по HP и MP (любое или оба) выполнены. MP без максимума в снимке — не учитываем.</summary>
    public static bool Wanted(HostState host, MeditationSettings s, out string why)
    {
        why = "";
        var hp = s.UseHp ? Matches(HpPercent(host), s.HpCompare, s.HpPercent) : (bool?)null;
        var mp = s.UseMp && MpPercent(host) is { } m ? Matches(m, s.MpCompare, s.MpPercent) : (bool?)null;
        if (hp is null && mp is null)
            return false;

        var wanted = s.RequireBoth ? hp != false && mp != false : hp == true || mp == true;
        if (wanted)
            why = Levels(host);
        return wanted;
    }

    /// <summary>Восстановились: все включённые (HP, MP) поднялись до своих порогов «вставать при».</summary>
    public static bool Restored(HostState host, MeditationSettings s)
    {
        var hpOk = !s.UseHp || HpPercent(host) >= s.StandHpPercent;
        var mpOk = !s.UseMp || MpPercent(host) is not { } m || m >= s.StandMpPercent;
        return hpOk && mpOk;
    }

    private static bool Matches(double value, MeditationCompare compare, int percent) => compare switch
    {
        MeditationCompare.AtMost => value <= percent,
        MeditationCompare.Above => value > percent,
        MeditationCompare.AtLeast => value >= percent,
        _ => value < percent,
    };

    private static double HpPercent(HostState host) => host.MaxHp <= 0 ? 100 : 100.0 * host.Hp / host.MaxHp;

    private static double? MpPercent(HostState host) => host.MaxMp is int max && max > 0 ? 100.0 * host.Mp / max : null;

    private static string Levels(HostState host)
        => $"HP {HpPercent(host):0} %" + (MpPercent(host) is { } mp ? $", MP {mp:0} %" : "");
}
