using System;
using System.Threading.Tasks;
using Notes.Core.Actions;
using Notes.Core.Logging;
using Notes.Core.Travel;
using Notes.Core.World;

namespace Notes.Core.Brain;

/// <summary>
/// «Использовать полёт» (вкладка «Общее», «Автопуть»): идти к цели или лететь — что быстрее по оценке водителя
/// (<see cref="IDriver.Estimate"/>: сетка и воздушная карта со скоростями перса и обходом агра) плюс взлёт. Одна на мозг
/// (<see cref="BrainContext.Flight"/>): поход спрашивает каждый ход, оценка — одна на цель; пока считается — пешком, посчитал
/// «лётом» — поход сменится на полёт (водитель взлетит сам). Уже в воздухе — лётом, как всегда. Не взлетел — <see cref="NoFlyFor"/>
/// пешком (на этой карте). Полёт к цели отказал (цель в теле, не долетел) — к ней <see cref="NoFlyFor"/> пешком (<see cref="Refused"/>: летящий
/// сначала садится, <see cref="DriveWalk.To"/>).
/// </summary>
public sealed class FlightChoice
{
    /// <summary>Ближе этого по горизонтали — пешком, не считая: взлёт и посадка не окупятся (к мобу, к луту, к пету), м.</summary>
    public const float MinDistance = 30f;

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
    private Task<(float? Ground, float? Air)>? _estimate;
    private DateTime _since;
    private DateTime _askedAt;
    private bool? _fly;
    private DateTime _noFlyUntil;
    // Карта, где не взлетели: сменил карту (вышел из подземелья) — запрет снят
    private int? _noFlyMap;
    // К этой цели полёт отказал — до срока к ней пешком
    private (Position Goal, DateTime Until)? _refused;

    /// <summary>
    /// Как идти к <paramref name="goal"/>: в воздухе — лётом; «Использовать полёт» включено, лететь можно и лётом заметно быстрее —
    /// лётом; иначе (и пока водитель считает) — null, пешком.
    /// </summary>
    public AirCosts? Air(BrainContext c, Position goal)
    {
        var host = c.World.Host;
        if (host.Flying == true)
            return new AirCosts();
        if (!c.Settings.Walk.UseFlight || host.InWater == true || NoFly(c) || !Trip.CanFly(c) || Refused(c, goal))
            return null;
        if (!Same(c, goal) && host.Position.HorizontalDistanceTo(goal) < MinDistance)
            return null;
        if (!Track(c, goal, out var ground, out var air))
            return null;
        if (_fly is null)
        {
            _fly = Faster(ground, air);
            var walk = ground is { } g ? $"пешком {g:0} с" : "пешком пути нет";
            var fly = air is { } a ? $"лётом {a + TakeOffSeconds:0} с" : "лётом пути нет";
            c.Log.Info($"До цели в {host.Position.HorizontalDistanceTo(goal):0} м: {walk}, {fly} — {(_fly == true ? "лечу" : "иду пешком")}");
        }
        return _fly == true ? new AirCosts() : null;
    }

    /// <summary>
    /// Время до <paramref name="goal"/> по оценке водителя: пешком, а с «Использовать полёт» — быстрейшее из пешком и лётом (со
    /// взлётом). false — водитель ещё считает (спросить на следующем ходу); <paramref name="seconds"/> null — оценки нет.
    /// </summary>
    /// <param name="useFlight">Как идёт тот, кто спрашивает: true — лётом, если можно (дальний поход режима летит всегда), false — только
    /// пешком; null — как велит «Использовать полёт».</param>
    public bool Seconds(BrainContext c, Position goal, out float? seconds, bool? useFlight = null)
    {
        seconds = null;
        if (!Track(c, goal, out var ground, out var air))
            return c.Now - _since >= EstimateWait;
        var byAir = Flies(c, useFlight) && air is { } a ? a + (c.World.Host.Flying == true ? 0 : TakeOffSeconds) : (float?)null;
        seconds = ground is { } g && (byAir is null || g < byAir) ? g : byAir;
        return true;
    }

    /// <summary>
    /// Пойдёт ли перс лётом: уже в воздухе или лететь можно (полётник, сервер умеет, не в воде, не «не взлетел» недавно) и
    /// <paramref name="useFlight"/> (null — «Использовать полёт») разрешает.
    /// </summary>
    public bool Flies(BrainContext c, bool? useFlight = null)
        => c.World.Host.Flying == true
           || (useFlight ?? c.Settings.Walk.UseFlight) && !NoFly(c) && Trip.CanFly(c) && c.World.Host.InWater != true;

    /// <summary>Лётом (со взлётом) быстрее пешего хотя бы на <see cref="Gain"/>; пешком пути нет, а лётом есть — лететь.</summary>
    public static bool Faster(float? ground, float? air)
        => air is { } a && (ground is not { } g || g - (a + TakeOffSeconds) >= Gain);

    /// <summary>
    /// Итог похода (мозг отдаёт сюда все): сами выбрали полёт, а поход лётом не удался и перс не в воздухе (не взлетел) — пешком
    /// <see cref="NoFlyFor"/>.
    /// </summary>
    public void OnOutcome(BrainContext c, ActionOutcome outcome)
    {
        // Полёт к цели отказал, а перс в воздухе (взлетел — значит, не «не взлетел»): к ней — пешком, сначала сесть
        if (WalksOn(c, outcome) is { } refused && !Refused(c, refused.Goal))
        {
            _refused = (refused.Goal, c.Now + NoFlyFor);
            c.Log.Warning($"Не долететь к {refused.Options.What} ({outcome.Details}) — сяду и пойду пешком");
            return;
        }
        if (_fly != true || c.Now - _askedAt > Forget || outcome.Action is not DriveAction { Options.Air: not null }
            || outcome.Status is ActionStatus.Confirmed or ActionStatus.Cancelled || c.World.Host.Flying == true)
            return;
        (_noFlyUntil, _noFlyMap, _fly) = (c.Now + NoFlyFor, c.World.Map?.Id, false);
        c.Log.Warning($"Не взлетел ({outcome.Details}) — {NoFlyFor.TotalMinutes:0} мин хожу пешком");
    }

    /// <summary>
    /// Полёт к цели отказал, а перс в воздухе: к ней пойдём пешком (сначала сесть) — цель не «недостижимая», это решит пеший поход.
    /// null — не этот случай.
    /// </summary>
    public static DriveAction? WalksOn(BrainContext c, ActionOutcome outcome)
        => outcome is { Action: DriveAction { Options.Air: not null, Options.Land: false } refused, Status: ActionStatus.Rejected }
           && c.World.Host.Flying == true ? refused : null;

    // «Не взлетел» недавно и на той же карте
    private bool NoFly(BrainContext c) => c.Now < _noFlyUntil && c.World.Map?.Id == _noFlyMap;

    public void Reset() => (_goal, _estimate, _fly, _noFlyUntil, _refused) = (null, null, null, default, null);

    /// <summary>Перса перенесло: время до цели от старого места не годится.</summary>
    public void Moved() => (_goal, _estimate, _fly) = (null, null, null);

    /// <summary>К <paramref name="goal"/> полёт недавно отказал (<see cref="NoFlyFor"/>): идти пешком, летящему — сначала сесть.</summary>
    public bool Refused(BrainContext c, Position goal)
        => _refused is { } r && c.Now < r.Until && r.Goal.HorizontalDistanceTo(goal) <= SameGoal;

    // Оценка для этой цели уже есть или считается (спрашивали недавно)
    private bool Same(BrainContext c, Position goal)
        => _goal is { } g && g.HorizontalDistanceTo(goal) <= SameGoal && c.Now - _askedAt <= Forget;

    // Оценка до цели: та же цель — прежняя, другая — новая у водителя. false — ещё считает
    private bool Track(BrainContext c, Position goal, out float? ground, out float? air)
    {
        (ground, air) = (null, null);
        if (!Same(c, goal))
            (_goal, _estimate, _since, _fly) = (goal, c.Executor.Control.Driver?.Estimate(c.World.Host.Position, goal), c.Now, null);
        _askedAt = c.Now;
        if (_estimate is null)
            return true;
        if (!_estimate.IsCompleted)
            return false;
        if (_estimate.Status == TaskStatus.RanToCompletion)
            (ground, air) = _estimate.Result;
        return true;
    }
}
