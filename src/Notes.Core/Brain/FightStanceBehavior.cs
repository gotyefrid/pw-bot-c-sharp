using System.Collections.Generic;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.Logging;
using Notes.Core.Profiles;
using Notes.Core.World;

namespace Notes.Core.Brain;

/// <summary>
/// Драться там, где живёт моб (по справочнику игры, <see cref="NpcInfo.Habitat"/>): наземный напал, а перс летит — сначала садимся;
/// летающий (на земле не живёт) напал, а перс на земле — взлетаем. Иначе пет летает выше, чем дотянется наземный моб, тот уходит
/// в «возврат» (неуязвим), и бой тянется без толку. Где живёт моб, не знаем — ничего не делаем.
/// От кого уходим (<see cref="DangerZones.Flee"/>: опасный, «не драться») — не трогаем: там решает уход.
/// В наборе — перед петом: пет зовётся по позе перса (на земле — наземный). Не сели/не взлетели дважды на этого моба — деремся как есть.
/// </summary>
public sealed class FightStanceBehavior : IBehavior
{
    private const int FailsToGiveUp = 2;

    // Моб, ради которого меняли позу, и сколько раз не вышло
    private uint _mob;
    private int _fails;
    private readonly HashSet<uint> _gaveUp = [];

    public string Name => "поза в бою";
    public string? Status { get; private set; }

    public bool Tick(BrainContext c)
    {
        Status = null;
        var w = c.World;
        if (Mob(c) is not { Habitat: not null } mob || w.Host.InWater == true || _gaveUp.Contains(mob.Wid)
            || DangerZones.Flee(mob, c.Settings.Route))
        {
            if (Mob(c) is null)
                _gaveUp.Clear();
            return false;
        }

        bool? up = w.Host.Flying == true && !mob.Lives(Habitat.Air) ? false
            : w.Host.Flying == false && mob.Lives(Habitat.Air) && !mob.Lives(Habitat.Ground) && w.HasFlyer != false
              && c.Runner.Capabilities.Has(Capability.FlyTo) ? true
            : null;
        if (up is not { } wantUp)
            return false;

        if (c.Mine.OfType<FlyAction>().Any())
        {
            Status = wantUp ? "взлетаю — моб летающий" : "сажусь — моб наземный";
            return true;
        }

        // Каст ещё идёт — игра «Полёт» не примет: сначала прервать
        if (w.Host.IsCasting)
        {
            Status = "прерываю каст, чтобы " + (wantUp ? "взлететь" : "сесть");
            return c.Send(new CancelAction("каст")) is not SubmitStatus.Failed;
        }

        var sent = c.Send(new FlyAction(wantUp) { Priority = ActionPriority.Normal });
        if (sent == SubmitStatus.Sent)
        {
            _mob = mob.Wid;
            c.Log.Info(wantUp
                ? $"{mob.Name} летающий, а я на земле — взлетаю, чтобы драться в воздухе"
                : $"{mob.Name} наземный, а я в воздухе — сажусь, чтобы драться на земле");
        }
        Status = wantUp ? "взлетаю — моб летающий" : "сажусь — моб наземный";
        return sent is not SubmitStatus.Failed;
    }

    // С кем деремся: напавший, иначе цель боя
    private static NpcInfo? Mob(BrainContext c)
        => TargetSelector.Aggressor(c.World)
           ?? (c.Fight.Phase == FightPhase.Fighting ? c.World.Mobs.FirstOrDefault(m => m.Wid == c.Fight.Mob && !m.IsDead) : null);

    public void OnOutcome(BrainContext c, ActionOutcome outcome)
    {
        if (outcome.Action is not FlyAction fly || _mob == 0)
            return;
        if (outcome.Status is ActionStatus.Confirmed)
        {
            _fails = 0;
            return;
        }
        if (outcome.Status is ActionStatus.Rejected or ActionStatus.Timeout or ActionStatus.Failed && ++_fails >= FailsToGiveUp)
        {
            _gaveUp.Add(_mob);
            _fails = 0;
            c.Log.Warning($"Не смог {(fly.Up ? "взлететь" : "сесть")} {FailsToGiveUp} раза ({outcome.Details}) — дерусь как есть");
        }
    }

    public void Reset()
    {
        _mob = 0;
        _fails = 0;
        _gaveUp.Clear();
        Status = null;
    }
}
