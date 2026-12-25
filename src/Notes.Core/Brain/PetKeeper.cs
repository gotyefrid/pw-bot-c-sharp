using System;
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

    private readonly Attempts _bring = new();
    private readonly Attempts _recall = new();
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
            _bring.Reset();
            _recall.Reset();
        }
        (_at, _map) = (host.Position, c.World.Map ?? _map);

        var summoned = c.World.Pet is { IsSummoned: true };
        (summoned ? _bring : _recall).Reset();
        _bring.Moved(host.Position);
        _recall.Moved(host.Position);
        _calmSince = Needed(c) ? null : _calmSince ?? c.Now;
    }

    /// <summary>Пет нужен: живого — призвать, мёртвого — воскресить (готов ли скилл, проверяет просящий).</summary>
    public SubmitStatus Bring(BrainContext c, PetInCage pet)
    {
        if (_bring.Paused(c.Now))
            return SubmitStatus.Failed;
        if (c.Now < _settled || c.Now - _dismissedAt < DismissKeeps || HandsBusy(c))
            return SubmitStatus.Busy;
        return c.Send(pet.IsAlive ? new SummonPetAction(pet.Cage) : new RevivePetAction(pet.Cage, c.Skills.RevivePet));
    }

    /// <summary>Отошли на место, откуда пета должно быть можно призвать, — паузу после неудачи не ждать (счёт неудач остаётся).</summary>
    public void TryHere() => _bring.Skip();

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

    private SubmitStatus Recall(BrainContext c, ActionPriority priority)
        => c.World.Pet is not { IsSummoned: true } || !c.Runner.Capabilities.Has(Capability.RecallPet) || _recall.Paused(c.Now)
            ? SubmitStatus.Failed
            : c.Send(new RecallPetAction { Priority = priority });

    /// <summary>Итог любого действия (мозг). Не подтвердилось — пауза, с каждым разом длиннее.</summary>
    public void OnOutcome(BrainContext c, ActionOutcome outcome)
    {
        if (outcome.Status is not (ActionStatus.Rejected or ActionStatus.Timeout))
            return;
        if (outcome.Action is SummonPetAction)
            c.Log.Info($"Пет не призвался — на этом месте зову снова через {Text(_bring.Fail(c))}");
        else if (outcome.Action is RecallPetAction)
            c.Log.Info($"Пет не отозвался — пробую снова через {Text(_recall.Fail(c))}");
    }

    private static string Text(TimeSpan pause) => pause < TimeSpan.FromMinutes(1) ? $"{pause.TotalSeconds:0} с" : $"{pause.TotalMinutes:0} мин";

    public void Reset()
    {
        _bring.Reset();
        _recall.Reset();
        (_at, _map, _settled, _dismissedAt, _calmSince) = (null, null, default, null, null);
    }

    // Неудачи подряд на одном месте; счёт заново — получилось, отошли на Away или перенесло
    private sealed class Attempts
    {
        private static readonly TimeSpan[] Pauses =
            [TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5)];
        private const float Away = 20f;

        private int _fails;
        private DateTime _until;
        private Position _at;

        public bool Paused(DateTime now) => now < _until;

        public TimeSpan Fail(BrainContext c)
        {
            var pause = Pauses[Math.Min(_fails++, Pauses.Length - 1)];
            (_until, _at) = (c.Now + pause, c.World.Host.Position);
            return pause;
        }

        public void Skip() => _until = default;

        public void Moved(Position to)
        {
            if (_fails > 0 && _at.DistanceTo(to) > Away)
                Reset();
        }

        public void Reset() => (_fails, _until) = (0, default);
    }
}
