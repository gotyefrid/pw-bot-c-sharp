using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Calls;
using Notes.Core.Logging;
using Notes.Core.Profiles;
using Notes.Core.World;

namespace Notes.Core.Actions;

public enum ActionStatus
{
    /// <summary>Снимки подтвердили, что сработало.</summary>
    Confirmed,
    /// <summary>Игра не приняла (стопка не изменилась, цель сменилась…).</summary>
    Rejected,
    /// <summary>Не дождались подтверждения.</summary>
    Timeout,
    /// <summary>Не отправлено: условие не выполнено или вызов отказал.</summary>
    Failed,
    /// <summary>Больше не нужно (цель умерла раньше) — не ошибка.</summary>
    Cancelled,
}

public sealed record ActionOutcome(GameAction Action, ActionStatus Status, string Details, TimeSpan Elapsed)
{
    public override string ToString()
    {
        var mark = Status switch
        {
            ActionStatus.Confirmed => "✓",
            ActionStatus.Rejected => "✗ отказ",
            ActionStatus.Timeout => "✗ не подтвердилось",
            ActionStatus.Cancelled => "отменено",
            _ => "✗ не отправлено",
        };
        return $"{Action.Name}: {mark}{(Details.Length > 0 ? " — " + Details : "")}"
               + (Status == ActionStatus.Failed ? "" : $" ({Elapsed.TotalSeconds:0.0} с)");
    }
}

public enum SubmitStatus
{
    Sent,
    /// <summary>Такое же действие ещё ждёт подтверждения — второй раз не отправлено.</summary>
    AlreadyPending,
    /// <summary>Тело занято другим действием — не отправлено, это не ошибка: отправить позже.</summary>
    Busy,
    Failed,
}

/// <summary>Посланное действие: когда и который раз за запуск бота.</summary>
public sealed record SentAction(GameAction Action, DateTime At, int Times);

/// <param name="Busy">При <see cref="SubmitStatus.Busy"/> — чем занято тело («бег …», «персонаж кастует»).</param>
public sealed record SubmitResult(SubmitStatus Status, ActionOutcome? Outcome = null, string? Busy = null)
{
    public bool Sent => Status == SubmitStatus.Sent;
}

/// <summary>
/// Единственный исполнитель действий. Вызовы в игре идут строго по одному (lock), подтверждение — по снимкам
/// (<see cref="Update"/>), время — по меткам снимков. У каждого действия есть хозяин (<see cref="IActionOwner"/>) — кто его
/// отправил; итог (и «не отправлено», и «отменено») уходит в <see cref="Completed"/> вместе с ним.
/// Кто кого перебивает, решается здесь, по <see cref="GameAction.Priority"/>, два правила подряд:
/// <list type="bullet">
/// <item>слот (<see cref="GameAction.Key"/>): в нём ждёт своё же действие или в игре уже идёт то же самое
/// (<see cref="GameAction.SameInGame"/>) — «уже ждёт», чужое — см. ниже;</item>
/// <item>тело (<see cref="ActionResource.Body"/>) занимает одно действие за раз; пока персонаж кастует или копает — тоже занято.</item>
/// </list>
/// Каст пета (<see cref="GameAction.NeedsFooting"/>) в падении — «занято», какой бы ни была важность: игра его сбивает.
/// Чужое ждущее (в слоте или в теле) ниже по важности забывается — итог «отменено» его хозяину: игра сама заменит его работу
/// новой; такое же или важнее — «занято». Копание в игре прерывается отменой (как Esc) ради обычного и срочного, чужой
/// каст — только ради срочного и только если известно, какой скилл кастуется (свой же каст не сбиваем); каст пакетом
/// (<see cref="Casting"/>) не прерываем — ждём конца.
/// </summary>
public sealed class ActionRunner(GameControl control, ILogger log) : IPendingActions
{
    private readonly object _lock = new();
    private readonly List<Waiting> _pending = [];

    // Когда последний раз нажато действие группы ограничителя игры (GameRate)
    private readonly Dictionary<GameRate, DateTime> _rateSent = [];

    // Сколько ещё ждать ограничитель игры; null — можно слать
    private TimeSpan? RateWait(GameAction action, WorldState now)
        => action.Rate is { } rate && _rateSent.TryGetValue(rate, out var last) && now.Time - last < rate.Gap
            ? rate.Gap - (now.Time - last)
            : null;

    private void RateSent(GameAction action, WorldState now)
    {
        if (action.Rate is { } rate)
            _rateSent[rate] = now.Time;
    }

    /// <summary>Ждущее действие: снимок при первой отправке, сколько раз уже нажато и когда последний раз.</summary>
    private sealed class Waiting(GameAction action, WorldState start)
    {
        public GameAction Action { get; } = action;
        public WorldState Start { get; } = start;
        public int Pressed { get; set; } = 1;
        public DateTime LastPress { get; set; } = start.Time;
    }

    /// <summary>Чем действия управляют игрой.</summary>
    public GameControl Control { get; } = control;

    public Capabilities Capabilities => Control.Calls.Capabilities;

    /// <summary>Последнее действие, которое бот послал игре (даже если игра его не взяла): на чём закрылся клиент.</summary>
    public SentAction? LastSent { get; private set; }

    // Сколько раз послано каждое действие (вид и номер, например скилла)
    private readonly Dictionary<(Type, ActionKey), int> _sent = [];

    /// <summary>Результат каждого действия (и неотправленного, и отменённого); хозяин — в <see cref="GameAction.Owner"/>.</summary>
    public event Action<ActionOutcome>? Completed;

    public bool IsPending(ActionKey key)
    {
        lock (_lock)
            return _pending.Any(p => p.Action.Key == key);
    }

    public bool IsPending(ActionSlot slot)
    {
        lock (_lock)
            return _pending.Any(p => p.Action.Slot == slot);
    }

    public IReadOnlyList<GameAction> PendingOf(IActionOwner owner)
    {
        lock (_lock)
            return _pending.Select(p => p.Action).Where(a => a.Owner == owner).ToList();
    }

    public GameAction? BodyAction
    {
        get
        {
            lock (_lock)
                return _pending.Select(p => p.Action).FirstOrDefault(a => a.Resource == ActionResource.Body);
        }
    }

    /// <summary>
    /// Каст пакетом дольше не идёт (самый долгий — воскрешение пета, ~11 с): номер скилла всё ещё виден — остался от сорванного каста.
    /// </summary>
    public static readonly TimeSpan LongestCast = TimeSpan.FromSeconds(20);

    // Каст пакетом: какой скилл и с какого времени его видим
    private int _castSkill;
    private DateTime _castSince;

    // Кастует ли. При касте пакетом байт «кастует» 0, виден только номер скилла — и ещё 0,6–3,5 с после начала перезарядки: до его
    // конца игра следующий каст молча не принимает
    private bool Casting(WorldState now)
    {
        lock (_lock)
        {
            var skill = now.Host.IsCasting ? 0 : now.Host.CastingSkillId ?? 0;
            if (skill != _castSkill)
                (_castSkill, _castSince) = (skill, now.Time);
            return now.Host.IsCasting || skill != 0 && now.Time - _castSince < LongestCast;
        }
    }

    // Падает ли — ради действий, которые в падении не проходят (NeedsFooting)
    private readonly FallWatch _fall = new();

    /// <summary>Перс падает: действия, которым нужна земля (<see cref="GameAction.NeedsFooting"/>), получат «занято».</summary>
    public bool Falling(WorldState now)
    {
        lock (_lock)
            return _fall.See(now);
    }

    public string? BodyBusy(WorldState now)
        => BodyAction is { } action ? action.Name
            : Casting(now) ? "персонаж кастует"
            : now.Host.Gather is { Active: true } ? "персонаж копает"
            : null;

    public IReadOnlyList<GameAction> Pending
    {
        get
        {
            lock (_lock)
                return _pending.Select(p => p.Action).ToList();
        }
    }

    /// <summary>
    /// Отправить вместо своего такого же ожидающего (тот же <see cref="GameAction.Key"/>) — например, новая точка, пока бежим
    /// к старой. Прежнее просто забывается: игра сама заменяет текущую работу новой. Чужое ждущее в слоте — как при
    /// <see cref="Submit"/>: уступит, только если новое важнее.
    /// </summary>
    public SubmitResult Replace(IActionOwner owner, GameAction action, WorldState now)
    {
        lock (_lock)
        {
            foreach (var old in _pending.Where(p => p.Action.Key == action.Key && p.Action.Owner == owner).ToList())
            {
                _pending.Remove(old);
                old.Action.Dropped(Control, stop: false);
                log.Debug($"↺ {action.Name}");
            }
            return Submit(owner, action, now);
        }
    }

    public SubmitResult Submit(IActionOwner owner, GameAction action, WorldState now)
    {
        var reports = new List<ActionOutcome>();
        SubmitResult result;
        action.Owner = owner;
        lock (_lock)
            result = SubmitLocked(action, now, reports);

        foreach (var outcome in reports)
            Report(outcome);
        return result;
    }

    private SubmitResult SubmitLocked(GameAction action, WorldState now, List<ActionOutcome> reports)
    {
        var inSlot = _pending.FindIndex(p => p.Action.Key == action.Key);
        if (inSlot >= 0 && _pending[inSlot].Action is var holder && (holder.Owner == action.Owner || action.SameInGame(holder)))
            return new SubmitResult(SubmitStatus.AlreadyPending);

        // До вытеснения: ждать земли — не повод сбивать чужое
        if (action.NeedsFooting && _fall.See(now))
            return new SubmitResult(SubmitStatus.Busy, Busy: "персонаж падает");

        if (inSlot >= 0 && Displace(inSlot, action, now, reports) is { } slotBusy)
            return new SubmitResult(SubmitStatus.Busy, Busy: slotBusy);

        if (action.Resource == ActionResource.Body && FreeBody(action, now, reports) is { } busy)
            return new SubmitResult(SubmitStatus.Busy, Busy: busy);

        // Раньше порога игра команду молча выбросит — не шлём, пусть поведение попробует на следующем ходу
        if (RateWait(action, now) is { } wait)
            return new SubmitResult(SubmitStatus.Busy, Busy: $"{action.Rate!.Name}: ограничитель игры, ещё {wait.TotalMilliseconds:0} мс");

        ActionOutcome outcome;
        if (action.Precondition(now) is { } reason)
        {
            outcome = new ActionOutcome(action, ActionStatus.Failed, reason, TimeSpan.Zero);
        }
        else
        {
            var kind = (action.GetType(), action.Key);
            _sent[kind] = _sent.TryGetValue(kind, out var times) ? times + 1 : 1;
            LastSent = new SentAction(action, now.Time, _sent[kind]);
            CallResult call;
            try
            {
                call = action.Send(Control, now);
            }
            // Сбой команды — такой же отказ с причиной в логе: иначе он сорвал бы весь ход, и бот молча повторял бы его вечно
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                call = CallResult.Refused($"сбой: {e.Message}");
            }

            if (call.Ok)
            {
                RateSent(action, now);
                _pending.Add(new Waiting(action, now));
                log.Debug($"→ {action.Name}");
                return new SubmitResult(SubmitStatus.Sent);
            }

            outcome = new ActionOutcome(action, ActionStatus.Failed, call.Details, TimeSpan.Zero);
        }

        reports.Add(outcome);
        return new SubmitResult(SubmitStatus.Failed, outcome);
    }

    /// <summary>
    /// Освободить тело для <paramref name="action"/> по важности. null — свободно, можно слать; иначе чем занято
    /// (в том числе «прерываю …» — отмена каста или копания ушла, тело освободится через миг).
    /// </summary>
    private string? FreeBody(GameAction action, WorldState now, List<ActionOutcome> reports)
    {
        var index = _pending.FindIndex(p => p.Action.Resource == ActionResource.Body);
        if (index >= 0 && Displace(index, action, now, reports) is { } holder)
            return holder;

        var digging = now.Host.Gather is { Active: true };
        if (!Casting(now) && !digging)
            return null;

        // Хозяин отмены — тот, ради чьего действия прерываем
        var cancel = new CancelAction(digging ? "копание" : "каст") { Owner = action.Owner };
        if (_pending.Any(p => p.Action.Slot == ActionSlot.Cancel))
            return $"прерываю {cancel.What}";

        // Свой же каст не сбиваем; чужой — только срочным и только зная, что кастуется (вдруг это и есть наше лечение)
        var casting = now.Host.CastingSkillId ?? 0;
        if (!digging && action.CastsSkill != 0 && casting == action.CastsSkill)
            return "кастуется этот же скилл";
        var canBreak = digging ? action.Priority > ActionPriority.Background : action.Priority == ActionPriority.Urgent && casting != 0 && now.Host.IsCasting;
        if (!canBreak || !Capabilities.Has(Capability.Cancel))
            return digging ? "персонаж копает" : "персонаж кастует";

        var call = cancel.Send(Control, now);
        if (!call.Ok)
        {
            reports.Add(new ActionOutcome(cancel, ActionStatus.Failed, call.Details, TimeSpan.Zero));
            return digging ? "персонаж копает" : "персонаж кастует";
        }

        _pending.Add(new Waiting(cancel, now));
        log.Info($"Прерываю {cancel.What} ради «{action.Name}»");
        return $"прерываю {cancel.What}";
    }

    /// <summary>
    /// Ждущее (в слоте или в теле) такое же по важности или важнее нового — его имя: «занято». Иначе оно забывается — итог
    /// «отменено» его хозяину — и null.
    /// </summary>
    private string? Displace(int index, GameAction action, WorldState now, List<ActionOutcome> reports)
    {
        var waiting = _pending[index];
        var holder = waiting.Action;
        if (holder.Priority >= action.Priority)
            return holder.Name;

        _pending.RemoveAt(index);
        // До отправки нового: водитель не пошлёт «бежать» поверх каста
        holder.Dropped(Control, stop: false);
        reports.Add(new ActionOutcome(holder, ActionStatus.Cancelled, $"важнее: {action.Name}", now.Time - waiting.Start.Time));
        return null;
    }

    /// <summary>Проверяет ждущие действия по новому снимку. Возвращает завершившиеся.</summary>
    public IReadOnlyList<ActionOutcome> Update(WorldState now)
    {
        var done = new List<ActionOutcome>();
        lock (_lock)
        {
            Casting(now);
            _fall.See(now);
            for (var i = _pending.Count - 1; i >= 0; i--)
            {
                var waiting = _pending[i];
                var action = waiting.Action;
                // Ещё не все нажатия: жмём снова, когда прошла пауза; проверять — только после последнего
                if (waiting.Pressed < action.Presses)
                {
                    if (now.Time - waiting.LastPress >= action.PressInterval && RateWait(action, now) is null)
                        PressAgain(waiting, now);
                    continue;
                }

                var elapsed = now.Time - waiting.Start.Time;
                var verdict = action.Check(waiting.Start, now);
                ActionOutcome? outcome = verdict.Kind switch
                {
                    VerdictKind.Confirmed => new(action, ActionStatus.Confirmed, verdict.Details, elapsed),
                    VerdictKind.Rejected => new(action, ActionStatus.Rejected, verdict.Details, elapsed),
                    VerdictKind.Cancelled => new(action, ActionStatus.Cancelled, verdict.Details, elapsed),
                    _ when now.Time - waiting.LastPress >= action.Timeout => new(action, action.TimeoutStatus,
                        action.TimeoutStatus == ActionStatus.Rejected ? "игра не приняла" : $"нет подтверждения за {action.Timeout.TotalSeconds:0} с", elapsed),
                    _ => null,
                };

                if (outcome is null)
                    continue;

                _pending.RemoveAt(i);
                if (verdict.Kind == VerdictKind.Pending)
                    action.Dropped(Control, stop: false);
                done.Add(outcome);
            }
        }

        done.Reverse();
        foreach (var outcome in done)
            Report(outcome);
        return done;
    }

    /// <summary>
    /// Повторное нажатие ждущего действия. Не ушло (условие, вызов отказал) — больше не жмём, ждём итога уже отправленных.
    /// </summary>
    private void PressAgain(Waiting waiting, WorldState now)
    {
        var action = waiting.Action;
        var call = action.Precondition(now) is { } reason ? CallResult.Refused(reason) : action.Send(Control, now);
        if (!call.Ok)
        {
            log.Warning($"{action.Name}: нажатие {waiting.Pressed + 1} не ушло — {call.Details}");
            waiting.Pressed = action.Presses;
            return;
        }

        RateSent(action, now);
        waiting.Pressed++;
        waiting.LastPress = now.Time;
        log.Debug($"→ {action.Name}: нажатие {waiting.Pressed}");
    }

    /// <summary>
    /// Больше не ждать этого действия: стало не нужно (моб отстал, пока поднимались). В игре его работу заменит следующее действие.
    /// </summary>
    public void Forget(GameAction action)
    {
        lock (_lock)
        {
            if (_pending.RemoveAll(p => p.Action == action) > 0)
            {
                action.Dropped(Control, stop: true);
                log.Debug($"✕ {action.Name}");
            }
        }
    }

    /// <summary>
    /// Забыть всё ожидающее (бот остановлен): поход водителя — «стоять», иначе игра довела бы перса до последней точки команды (10.12
    /// после «Стоп» летел дальше к точке маршрута).
    /// </summary>
    public void Clear()
    {
        lock (_lock)
        {
            foreach (var waiting in _pending)
                waiting.Action.Dropped(Control, stop: true);
            _pending.Clear();
        }
    }

    private void Report(ActionOutcome outcome)
    {
        var level = outcome.Status switch
        {
            ActionStatus.Confirmed => outcome.Action.Quiet ? LogLevel.Debug : LogLevel.Info,
            ActionStatus.Cancelled => LogLevel.Info,
            _ => LogLevel.Warning,
        };
        log.Log(level, outcome.ToString());
        Completed?.Invoke(outcome);
    }
}
