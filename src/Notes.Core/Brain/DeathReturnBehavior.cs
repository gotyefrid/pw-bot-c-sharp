using System;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.Logging;
using Notes.Core.Profiles;
using Notes.Core.World;

namespace Notes.Core.Brain;

/// <summary>Одна смерть: опыт до неё и после воскрешения (null — не знаем); убил ли игрок (по чату).</summary>
public sealed record DeathRecord(int? ExpBefore, int? ExpAfter, double? PercentBefore, double? PercentAfter, bool ByPlayer = false)
{
    /// <summary>Сколько опыта сняла смерть; null — не знаем.</summary>
    public int? Lost => ExpBefore is { } before && ExpAfter is { } after ? before - after : null;
}

/// <summary>
/// После смерти: встать в ближнем городе и вернуться на место (<see cref="Trip"/>: перелётом, без полётника — пешком). Ждёт смерть тот, кто её и устраивает
/// (слив опыта: <see cref="Expect"/>). Смерть, которую никто не ждал: включено «встать и вернуться»
/// (<see cref="Settings.TargetSettings.ReviveAndReturn"/>) и режим сказал, куда (<c>home</c>: центр фарма), — встаём и летим туда на
/// высоте полёта к центру; иначе бот останавливается. Убили снова раньше, чем отфармили <see cref="QuietFarm"/> после возвращения
/// (или по пути), — перед вылетом стоим в городе, и с каждой такой смертью дольше на <see cref="PauseStep"/>: у места, видимо, тот,
/// кто убивает раз за разом, — пусть уйдёт. Отфармили <see cref="QuietFarm"/> без смерти — снова без паузы.
/// Пора сливать опыт и есть точка для смертей — после случайной смерти летим на неё, а не на фарм (<see cref="ExpDrainBehavior.Due"/>).
/// Перед вылетом на фарм после случайной смерти пет готовится в городе (<see cref="PetPrep"/>: воскресить, вылечить до полного,
/// отозвать) — на месте, где мобы нападают сами, остаётся только призвать. Готовим во время паузы, если она есть.
/// <list type="bullet">
/// <item>Стоит в наборе первым: пока встаём и летим обратно, ход у него, остальные не ходят — и сам слив тоже.</item>
/// <item>Куда лететь, спрашиваем у ждавшего уже после воскрешения: он знает, сколько сняла смерть (слив: ещё сливать — в точку
/// для смертей, слили — на место фарма).</item>
/// <item>Вернулись — ход свободен; кто ждал смерть, видит <see cref="Deaths"/> и <see cref="LastDeath"/> (сколько снято опыта).</item>
/// <item>Ожидание сняли (<see cref="Release"/>), пока встаём или летим, — всё равно долетаем: в городе бот не фармит.</item>
/// </list>
/// </summary>
/// <param name="reviveOnly">Случайная смерть — только встать в ближнем городе, назад ведёт сам режим (задания в группе: шаг группы с
/// табло); да — так и делаем, без паузы и полёта на место.</param>
/// <param name="revival">Там, где режим разрешил (задания в группе, <paramref name="reviveOnly"/>): прежде города — дать лекарю пати
/// воскресить. Воскрешают (игра предлагает) — принять; кто-то воскрешает (<see cref="Brain.Revival.Who"/>) — ждать до
/// <see cref="Brain.Revival.Wait"/>; точно некому (<see cref="Brain.Revival.Nobody"/>), никто не взялся за <see cref="NoReviver"/>, он пропал или время вышло — город. Нет — сразу город.</param>
public sealed class DeathReturnBehavior(Func<BrainContext, Spot?>? home = null, Func<BrainContext, bool>? reviveOnly = null,
    Revival? revival = null) : IDeathBehavior
{
    /// <summary>Столько после смерти (или с тех пор, как знали лекаря) ждём, что кто-то возьмётся воскрешать, если про кого-то в пати не знаем; никого — встаём в городе.</summary>
    public static readonly TimeSpan NoReviver = TimeSpan.FromSeconds(3);

    /// <summary>Принять воскрешение: столько ждём, что перс ожил, до следующей попытки.</summary>
    private static readonly TimeSpan AcceptRetry = TimeSpan.FromSeconds(3);

    /// <summary>Столько отфармили после возвращения без смерти — пауза перед вылетом сбрасывается.</summary>
    public static readonly TimeSpan QuietFarm = TimeSpan.FromMinutes(10);

    /// <summary>На столько дольше стоим в городе с каждой смертью подряд: 0, 5, 10, 15 мин…</summary>
    public static readonly TimeSpan PauseStep = TimeSpan.FromMinutes(5);

    /// <summary>После смерти до «Ближнего города» (окно смерти появляется не сразу).</summary>
    public static readonly TimeSpan ReviveDelay = TimeSpan.FromSeconds(2);

    /// <summary>Встали в городе — пауза до взлёта (мир вокруг подгружается).</summary>
    public static readonly TimeSpan AfterRevive = TimeSpan.FromSeconds(2.5);

    private static readonly TimeSpan ReviveRetry = TimeSpan.FromSeconds(5);
    public const int ReviveAttempts = 3;

    private enum Phase { Idle, Dead, Revived, Return }

    private Phase _phase;
    private bool _expected;
    private Func<BrainContext, Spot>? _whereTo;
    private Spot _spot;
    private Func<BrainContext, float>? _cruise;
    private Trip? _trip;
    private PetPrep? _prep;
    // Случайные смерти подряд (без QuietFarm фарма между ними): от их числа — пауза в городе перед вылетом
    private int _streak;
    private TimeSpan _pause;
    // Летим на фарм после случайной смерти; когда долетели — от этого считаем QuietFarm
    private bool _accidentTrip;
    // Встать и всё: назад ведёт режим (reviveOnly)
    private bool _stay;
    // Ждём воскрешения до этого времени (null — не ждём: сразу город); кто воскрешал; решили встать в городе; воскрешён на месте
    private DateTime? _waitUntil;
    private string? _reviver;
    private DateTime _seenAt;
    private bool _toTown;
    private bool _onSpot;
    private int _accepts;
    private DateTime _acceptAt;
    private DateTime? _backAt;

    private int? _expAlive;
    private double? _percentAlive;
    private int? _expBefore;
    private double? _percentBefore;
    private int _tries;
    private DateTime _reviveAt;
    private DateTime _diedAt;
    private DateTime _since;

    public string Name => "после смерти";
    public string? Status { get; private set; }

    /// <summary>Встаём или летим обратно.</summary>
    public bool Busy => _phase != Phase.Idle;

    /// <summary>Сколько раз вставали (с запуска бота).</summary>
    public int Deaths { get; private set; }

    public DeathRecord? LastDeath { get; private set; }

    /// <summary>
    /// Следующая смерть — ожидаемая: встать в городе и лететь туда, куда скажет <paramref name="whereTo"/> (спросим после
    /// воскрешения, <see cref="LastDeath"/> уже известна), на высоте <paramref name="cruise"/> (как в памяти; спросим сразу после
    /// <paramref name="whereTo"/> — высота может зависеть от того, куда летим).
    /// </summary>
    public void Expect(Func<BrainContext, Spot> whereTo, Func<BrainContext, float> cruise)
    {
        _expected = true;
        _whereTo = whereTo;
        _cruise = cruise;
    }

    /// <summary>Смерть больше не ждём. Уже начатое (встаём, летим) доводим до конца.</summary>
    public void Release() => _expected = false;

    public bool Tick(BrainContext c)
    {
        Status = null;
        switch (_phase)
        {
            case Phase.Idle:
                _expAlive = c.World.Host.Exp;
                _percentAlive = c.World.Host.ExpPercent;
                return false;
            case Phase.Dead:
                return Revived(c);
            case Phase.Revived:
                return AfterRevival(c);
            default:
                return Return(c);
        }
    }

    public bool TickDead(BrainContext c)
    {
        if (_phase != Phase.Dead)
        {
            // Смерть никто не ждал: встать и вернуться на фарм, если так настроено. Нет — бот остановится; но если ещё в пути после
            // прошлой смерти — встаём и долетаем, как раньше
            _pause = TimeSpan.Zero;
            (_accidentTrip, _stay) = (false, false);
            if (!_expected && !Accident(c) && _phase == Phase.Idle)
                return false;

            _phase = Phase.Dead;
            _diedAt = c.Now;
            _trip = null;
            _prep = null;
            // Поход, начатый до смерти (свой или чужой), — бросить: иначе после «Ближнего города» он повёл бы перса к старой цели, а
            // поход на место ждал бы его конца (до 15 мин)
            DriveWalk.StopAll(c);
            // И телепорт по дороге: разговор с мастером иначе держал бы «посреди дела» (ремонт, закрытие окон) до следующего похода
            c.Teleport.Cancel(c, "перс погиб", "бросаю");
            _expBefore = _expAlive;
            _percentBefore = _percentAlive;
            _tries = 0;
            _reviveAt = c.Now + ReviveDelay;
            (_reviver, _toTown, _onSpot, _accepts, _acceptAt) = (null, false, false, 0, c.Now);
            _waitUntil = _stay && revival?.Wait(c) is { } wait && wait > TimeSpan.Zero ? c.Now + wait : null;
            c.Log.Info(_waitUntil is { } until
                ? $"Перс умер — жду воскрешения от лекаря пати (до {(until - c.Now).TotalSeconds:0} с), иначе встану в ближнем городе"
                : "Перс умер — встаю в ближнем городе");
        }

        if (_waitUntil is not null && !_toTown && WaitRevival(c))
            return true;

        Status = "встаю в ближнем городе";
        if (c.Mine.OfType<ReviveInTownAction>().Any() || c.Now < _reviveAt)
            return true;
        if (_tries >= ReviveAttempts)
        {
            c.Say("revive-town-failed", $"«Ближний город» не сработал {ReviveAttempts} раза", LogLevel.Warning);
            return false;
        }

        _tries++;
        _reviveAt = c.Now + ReviveRetry;
        c.Send(new ReviveInTownAction());
        return true;
    }

    // Ждать воскрешения от лекаря пати: воскрешают — принять; кто-то берётся — ждать; иначе — решение встать в городе (false)
    private bool WaitRevival(BrainContext c)
    {
        if (c.Mine.OfType<ReviveAcceptAction>().Any())
        {
            Status = "принимаю воскрешение";
            return true;
        }
        if (c.World.Host.ReviveOffered == true && c.Runner.Capabilities.Has(Capability.ReviveAccept) && _accepts < ReviveAttempts)
        {
            Status = "принимаю воскрешение";
            if (c.Now < _acceptAt)
                return true;
            _accepts++;
            _acceptAt = c.Now + AcceptRetry;
            _onSpot = true;
            c.Log.Info($"Воскрешают{(_reviver is null ? "" : $" ({_reviver})")} — принимаю");
            c.Send(new ReviveAcceptAction());
            return true;
        }

        var who = revival!.Who(c);
        var waited = c.Now - _diedAt;
        var total = _waitUntil!.Value - _diedAt;
        if (c.Now < _waitUntil && (who is not null
            // Данные о лекаре пропали (снимок опоздал, скиллы не прочитались) — ещё не «некому»: решение встать в городе не отменить
            || c.Now - (_reviver is null ? _diedAt : _seenAt) < NoReviver && !revival.Nobody(c)))
        {
            if (who is not null)
                _seenAt = c.Now;
            if (who is not null && who != _reviver)
                c.Log.Info($"Воскрешать будет {who} — жду (до {total.TotalSeconds:0} с)");
            _reviver = who ?? _reviver;
            Status = who is null ? "смотрю, воскресит ли кто" : $"жду воскрешения от {who}: {waited.TotalSeconds:0} из {total.TotalSeconds:0} с";
            return true;
        }

        c.Log.Info(_accepts >= ReviveAttempts ? $"Воскрешение не принялось {ReviveAttempts} раза — встаю в ближнем городе"
            : c.Now >= _waitUntil ? $"{_reviver ?? "Никто"} не воскресил за {total.TotalSeconds:0} с — встаю в ближнем городе"
            : _reviver is not null ? $"{_reviver} больше не воскрешает — встаю в ближнем городе"
            : "Воскресить некому — встаю в ближнем городе");
        (_toTown, _onSpot) = (true, false);
        return false;
    }

    // Случайная смерть: встаём, если включено и есть куда лететь. Убили снова вскоре после возвращения (или по пути) — пауза в городе
    private bool Accident(BrainContext c)
    {
        if (reviveOnly?.Invoke(c) == true)
            return _stay = true;
        if (!c.Settings.Target.ReviveAndReturn || home?.Invoke(c) is null)
            return false;

        var soon = _phase != Phase.Idle || _backAt is { } back && c.Now - back < QuietFarm;
        _streak = soon ? _streak + 1 : 0;
        _pause = TimeSpan.FromTicks(PauseStep.Ticks * _streak);
        if (_pause > TimeSpan.Zero)
        {
            var after = _backAt is { } b && _phase == Phase.Idle ? $"через {(c.Now - b).TotalMinutes:0} мин после возвращения" : "по пути на фарм";
            c.Log.Warning($"Убили снова {after} — встану и постою в городе {_pause.TotalMinutes:0} мин, потом полечу на фарм");
        }

        _accidentTrip = true;
        _whereTo = c => DrainSpot(c) ?? home(c) ?? new Spot(c.World.Host.Position, TripEnd.Ground);
        _cruise = c => (DrainSpot(c) is not null ? c.Settings.ExpDrain.FlightHeight : c.Settings.Target.TravelHeight) * 10;
        return true;
    }

    // Пора сливать опыт (или слив не закончен), а убили раньше, чем слив начался (по пути на точку для смертей), — на точку для
    // смертей, а не на фарм: слив начнётся там
    private static Spot? DrainSpot(BrainContext c) => ExpDrainBehavior.Due(c) ? ExpDrainBehavior.DeathSpot(c) : null;

    // Первый живой снимок после смерти: сколько опыта сняли
    private bool Revived(BrainContext c)
    {
        var host = c.World.Host;
        LastDeath = new DeathRecord(_expBefore, host.Exp, _percentBefore, host.ExpPercent, c.KilledByPlayer?.Invoke(_diedAt) == true);
        Deaths++;
        var where = _onSpot ? "Воскрешён на месте" : "Встал в городе";
        c.Log.Info(LastDeath.Lost is { } lost
            ? $"{where}: смерть сняла {lost} опыта ({_percentBefore:0.0} % → {host.ExpPercent:0.0} %)"
            : $"{where}, сколько опыта снято — не знаем");
        _phase = Phase.Revived;
        _since = c.Now;
        Status = _onSpot ? "воскрешён на месте" : "встал в городе";
        return true;
    }

    private bool AfterRevival(BrainContext c)
    {
        Status = _onSpot ? "воскрешён на месте" : "встал в городе";
        if (c.Now - _since < AfterRevive)
            return true;
        if (_stay)
        {
            c.Log.Info(_onSpot ? "Воскрешён на месте — дальше ведут задания" : "Встал — дальше ведут задания: догоняю группу");
            (_phase, _stay, Status) = (Phase.Idle, false, null);
            return false;
        }

        // После случайной смерти — на фарм: пета готовим здесь, пока ждём паузу
        if (_accidentTrip && _prep is null)
            _prep = new PetPrep(Habitat(_whereTo!(c).End), c.Now);
        var petReady = _prep?.Step(c) ?? true;
        var wait = AfterRevive + _pause - (c.Now - _since);
        if (wait > TimeSpan.Zero || !petReady)
        {
            if (_prep?.Status is { } pet)
                Status = pet;
            else if (_pause > TimeSpan.Zero)
                Status = $"жду в городе ещё {Math.Ceiling(wait.TotalMinutes):0} мин";
            return true;
        }

        _spot = _whereTo!(c);
        _trip = new Trip(c, _spot, _cruise!(c), what: "места");
        c.Log.Info($"{(_trip.Walking ? "Иду" : "Лечу")} на место, {c.World.Host.Position.HorizontalDistanceTo(_spot.Position):0} м");
        _phase = Phase.Return;
        return Return(c);
    }

    private bool Return(BrainContext c)
    {
        var left = c.World.Host.Position.HorizontalDistanceTo(_spot.Position);
        Status = $"{(_trip!.Walking ? "иду" : "лечу")} на место, {left:0} м";
        switch (_trip.Step(c))
        {
            case TripStep.Going:
                return true;
            case TripStep.Arrived:
                c.Log.Info("Вернулся на место");
                // После случайной смерти: отсюда считаем «отфармили спокойно»
                if (_accidentTrip)
                    _backAt = c.Now;
                _phase = Phase.Idle;
                _trip = null;
                Status = null;
                return false;
            default:
                _phase = Phase.Idle;
                return c.RequestStop($"после смерти {_trip.Failed}");
        }
    }

    // Среда места: какого пета готовить
    private static Habitat Habitat(TripEnd end) => end switch
    {
        TripEnd.Air => World.Habitat.Air,
        TripEnd.Water => World.Habitat.Water,
        _ => World.Habitat.Ground,
    };

    public void OnOutcome(BrainContext c, ActionOutcome outcome) => _trip?.OnOutcome(c, outcome);

    public void Reset()
    {
        _phase = Phase.Idle;
        _expected = false;
        _whereTo = null;
        _trip = null;
        _prep = null;
        _streak = 0;
        _pause = TimeSpan.Zero;
        (_accidentTrip, _stay) = (false, false);
        (_waitUntil, _reviver, _toTown, _onSpot, _accepts) = (null, null, false, false, 0);
        _backAt = null;
        _expAlive = _expBefore = null;
        _percentAlive = _percentBefore = null;
        Deaths = 0;
        LastDeath = null;
        Status = null;
    }
}
