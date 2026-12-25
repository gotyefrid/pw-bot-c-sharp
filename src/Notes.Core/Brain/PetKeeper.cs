using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.Logging;
using Notes.Core.Profiles;
using Notes.Core.World;

namespace Notes.Core.Brain;

/// <summary>
/// Хозяин пета, один на все поведения (<see cref="BrainContext.Pet"/>): только он призывает, воскрешает и отзывает. Поведения просят —
/// «нужен» (<see cref="Bring"/>) или «убрать» (<see cref="Dismiss"/>: слив опыта, уход от опасного моба; важнее, чем «нужен»), — а когда можно и сколько ждать после неудачи,
/// решает он. Падает ли перс и занято ли тело, смотрит исполнитель (<see cref="ActionRunner"/>). Ответы: <see cref="SubmitStatus.Busy"/> —
/// сейчас нельзя, спросить на следующем ходу; <see cref="SubmitStatus.Failed"/> — не выходит, дальше без этого.
/// </summary>
public sealed class PetKeeper
{
    /// <summary>
    /// «Только на время боя»: боя нет столько — отзываем. Не сразу: в заданиях 9 из 10 боёв начинаются раньше, а новый призыв — 4 с.
    /// </summary>
    public static readonly TimeSpan CalmBeforeRecall = TimeSpan.FromSeconds(60);

    // Перенесло или сменилась карта: игра может вернуть пета сама — столько не зовём
    private static readonly TimeSpan AfterJump = TimeSpan.FromSeconds(5);
    // Дальше за один снимок сам не дойдёт — перенесло, м
    private const float Jumped = 100f;
    // Просили убрать — столько после просьбы не зовём (просят каждый ход, пока убрать нужно)
    private static readonly TimeSpan DismissKeeps = TimeSpan.FromSeconds(1);

    // Пет нужен для боя — дольше после неудачи не ждём: призыв мог сбить удар, а минуты без пета — это смерть
    private static readonly TimeSpan NeededPause = TimeSpan.FromSeconds(30);
    // Сбор стоит и ждёт только пета (не дольше 20 с): успеть попробовать ещё раз-другой
    private static readonly TimeSpan AheadPause = TimeSpan.FromSeconds(3);

    // Неудачи призыва — у каждой клетки свои: летающий не призвался — наземного после посадки зовём сразу. Срочный отзыв — отдельно:
    // пауза обычного не должна оставить пета одного с опасным мобом
    private readonly Dictionary<int, Attempts> _bring = [];
    private readonly Attempts _recall = new();
    private readonly Attempts _urgent = new();
    private Position? _at;
    private MapInfo? _map;
    private DateTime _settled;
    private DateTime? _dismissedAt;
    private DateTime? _calmSince;

    /// <summary>Пет нужен для боя: кто-то бьёт перса или пета, идёт бой или лут, моб выбран (заявка на бой) или сбор позвал пета заранее
    /// (у ресурса агрессивные мобы).</summary>
    public static bool Needed(BrainContext c)
        => c.Aggressor is not null || c.Fight.Busy || c.PetAhead || c.Fight.Orders.Any;

    /// <summary>Сколько пет уже не нужен для боя.</summary>
    public TimeSpan Calm(BrainContext c) => _calmSince is { } since ? c.Now - since : TimeSpan.Zero;

    /// <summary>
    /// Перс занят делом, которое каст пета сорвал бы: копает, говорит с NPC, переносится. Напали — уже не помеха. Окно, которое игрок
    /// открыл и оставил, ждём не вечно.
    /// </summary>
    public static bool HandsBusy(BrainContext c)
        => c.Aggressor is null && (c.World.Host.Gather is { Active: true } || c.Teleport.Jumping
                                   || c.Talking && c.StrangeWindow < BrainContext.StrangeWindowWait);

    /// <summary>Каждый снимок, до хода поведений (мозг).</summary>
    public void Watch(BrainContext c)
    {
        var host = c.World.Host;
        if (_at is { } was && was.DistanceTo(host.Position) > Jumped || _map is not null && c.World.Map is { } map && map.Id != _map.Id)
        {
            _settled = c.Now + AfterJump;
            Forget();
        }
        (_at, _map) = (host.Position, c.World.Map ?? _map);

        if (c.World.Pet is { IsSummoned: true })
            _bring.Clear();
        else
        {
            _recall.Reset();
            _urgent.Reset();
        }
        foreach (var attempts in _bring.Values.Append(_recall).Append(_urgent))
            attempts.Moved(host.Position);
        _calmSince = Needed(c) ? null : _calmSince ?? c.Now;
    }

    /// <summary>Перс падает: «занято» — из-за этого, земля через секунду-другую.</summary>
    public static bool Falling(BrainContext c) => c.Executor.Falling(c.World);

    // Сколько самое большее ждать после неудачи: длинные паузы — только пока пет не нужен
    private static TimeSpan Limit(BrainContext c)
        => c.Fight.Busy || c.Aggressor is not null ? NeededPause : c.PetAhead ? AheadPause : Needed(c) ? NeededPause : TimeSpan.MaxValue;

    /// <summary>Пет нужен: живого — призвать, мёртвого — воскресить (готов ли скилл, проверяет просящий).</summary>
    public SubmitStatus Bring(BrainContext c, PetInCage pet)
    {
        if (_bring.TryGetValue(pet.Cage, out var fails) && fails.Paused(c.Now, Limit(c)))
            return SubmitStatus.Failed;
        if (c.Now < _settled || c.Now - _dismissedAt < DismissKeeps || HandsBusy(c))
            return SubmitStatus.Busy;
        return c.Send(pet.IsAlive ? new SummonPetAction(pet.Cage) : new RevivePetAction(pet.Cage, c.Skills.RevivePet));
    }

    /// <summary>Отошли на место, откуда пета должно быть можно призвать, — паузу после неудачи не ждать (счёт неудач остаётся).</summary>
    public void TryHere()
    {
        foreach (var attempts in _bring.Values)
            attempts.Skip();
    }

    /// <summary>Отозвать: сменить на другого или бой кончился.</summary>
    public SubmitStatus Recall(BrainContext c) => HandsBusy(c) ? SubmitStatus.Busy : Recall(c, ActionPriority.Normal);

    /// <summary>
    /// Убрать пета и пока не звать, просить — каждый ход, пока нужно. Срочно — не дожидаясь, пока перс освободится. Failed — пета и так
    /// нет или отозвать не выходит.
    /// </summary>
    public SubmitStatus Dismiss(BrainContext c, ActionPriority priority = ActionPriority.Normal)
    {
        _dismissedAt = c.Now;
        return priority != ActionPriority.Urgent && c.World.Pet is { IsSummoned: true } && HandsBusy(c) ? SubmitStatus.Busy : Recall(c, priority);
    }

    private Attempts RecallsOf(ActionPriority priority) => priority == ActionPriority.Urgent ? _urgent : _recall;

    private SubmitStatus Recall(BrainContext c, ActionPriority priority)
        => c.World.Pet is not { IsSummoned: true } || !c.Runner.Capabilities.Has(Capability.RecallPet) || RecallsOf(priority).Paused(c.Now, Limit(c))
            ? SubmitStatus.Failed
            : c.Send(new RecallPetAction { Priority = priority });

    /// <summary>
    /// Итог любого действия (мозг). Призыв или отзыв не подтвердился — пауза, с каждым разом длиннее. У воскрешения паузы нет: каст сбили —
    /// жмём снова сразу.
    /// </summary>
    public void OnOutcome(BrainContext c, ActionOutcome outcome)
    {
        if (outcome.Status is not (ActionStatus.Rejected or ActionStatus.Timeout))
            return;
        if (outcome.Action is SummonPetAction summon)
        {
            if (!_bring.TryGetValue(summon.Cage, out var fails))
                _bring[summon.Cage] = fails = new Attempts();
            c.Log.Info($"Пет не призвался — на этом месте зову снова через {Text(fails.Fail(c, Limit(c)))}");
        }
        else if (outcome.Action is RecallPetAction recall)
            c.Log.Info($"Пет не отозвался — пробую снова через {Text(RecallsOf(recall.Priority).Fail(c, Limit(c)))}");
    }

    private static string Text(TimeSpan pause) => pause < TimeSpan.FromMinutes(1) ? $"{pause.TotalSeconds:0} с" : $"{pause.TotalMinutes:0} мин";

    private void Forget()
    {
        _bring.Clear();
        _recall.Reset();
        _urgent.Reset();
    }

    public void Reset()
    {
        Forget();
        (_at, _map, _settled, _dismissedAt, _calmSince) = (null, null, default, null, null);
    }

    // Неудачи подряд на одном месте; счёт заново — получилось, отошли на Away или перенесло
    private sealed class Attempts
    {
        private static readonly TimeSpan[] Pauses =
            [TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5)];
        private const float Away = 20f;

        private int _fails;
        private DateTime _failedAt;
        private TimeSpan _pause;
        private Position _at;

        // Ждать не больше limit: понадобился посреди долгой паузы — считаем от неудачи
        public bool Paused(DateTime now, TimeSpan limit) => now - _failedAt < Shorter(limit);

        public TimeSpan Fail(BrainContext c, TimeSpan limit)
        {
            _pause = Pauses[Math.Min(_fails++, Pauses.Length - 1)];
            (_failedAt, _at) = (c.Now, c.World.Host.Position);
            return Shorter(limit);
        }

        private TimeSpan Shorter(TimeSpan limit) => _pause < limit ? _pause : limit;

        public void Skip() => _pause = default;

        public void Moved(Position to)
        {
            if (_fails > 0 && _at.DistanceTo(to) > Away)
                Reset();
        }

        public void Reset() => (_fails, _pause) = (0, default);
    }
}
