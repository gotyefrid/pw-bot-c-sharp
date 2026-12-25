using System.Collections.Generic;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.Logging;
using Notes.Core.Profiles;
using Notes.Core.Travel;
using Notes.Core.World;

namespace Notes.Core.Brain;

/// <summary>
/// Драться там, где живёт моб (по справочнику игры, <see cref="NpcInfo.Habitat"/>): наземный напал, а перс летит — сначала садимся;
/// летающий (на земле не живёт) напал, а перс на земле — взлетаем. Иначе пет летает выше, чем дотянется наземный моб, тот уходит
/// в «возврат» (неуязвим), и бой тянется без толку. Где живёт моб, не знаем — ничего не делаем.
/// От кого уходим (<see cref="DangerZones.Flee"/>: опасный, «не драться») — не трогаем: там решает уход.
/// В наборе — перед петом: пет зовётся по позе перса (на земле — наземный). Садится водитель (сначала остановиться, не в воду: под нами
/// вода — к ближайшей суше), взлёт — «Полёт» на месте; каст сначала прервать. Не сели/не взлетели дважды на этого моба — деремся как есть.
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
        // Слезли, но ещё падаем — ход держим и когда бьют: удар и каст пета в падении только подвешивают перса
        if (_land.Landing(c))
        {
            Status = "сажусь — моб наземный";
            return true;
        }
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
            Status = "взлетаю — моб летающий";
            return true;
        }

        // Каст ещё идёт — игра «Полёт» не примет: сначала прервать
        if (w.Host.IsCasting && !_land.Active)
        {
            Status = "прерываю каст, чтобы " + (wantUp ? "взлететь" : "сесть");
            return c.Send(new CancelAction("каст")) is not SubmitStatus.Failed;
        }

        if (!wantUp)
            return Land(c, mob);

        var sent = c.Send(new FlyAction(up: true) { Priority = ActionPriority.Normal });
        if (sent == SubmitStatus.Sent)
        {
            _mob = mob.Wid;
            c.Log.Info($"{mob.Name} летающий, а я на земле — взлетаю, чтобы драться в воздухе");
        }
        Status = "взлетаю — моб летающий";
        return sent is not SubmitStatus.Failed;
    }

    // Сесть здесь водителем: остановиться, не в воду (под нами вода — к ближайшей суше; в воде наземного пета не призвать, а бой без
    // пета — смерть, 03.12). Место — одно на посадку
    private readonly DriveWalk _land = new();

    private bool Land(BrainContext c, NpcInfo mob)
    {
        var starting = !_land.Active;
        var options = new DriveOptions { What = "посадки", Air = new AirCosts(), Land = true, Costs = DriveWalk.Costs(c) };
        switch (_land.Step(c, _land.Goal ?? c.World.Host.Position, options))
        {
            case DriveStatus.Walking:
                if (starting && _land.Active)
                {
                    _mob = mob.Wid;
                    c.Log.Info($"{mob.Name} наземный, а я в воздухе — сажусь, чтобы драться на земле");
                }
                Status = "сажусь — моб наземный";
                return true;
            case DriveStatus.Failed:
                if (++_fails >= FailsToGiveUp)
                {
                    _gaveUp.Add(mob.Wid);
                    _fails = 0;
                    c.Log.Warning($"Не смог сесть {FailsToGiveUp} раза ({_land.Failure}) — дерусь как есть");
                }
                return false;
            default:
                _fails = 0;
                return false;
        }
    }

    // С кем деремся: напавший (не отставший с застрявшей целью), иначе цель боя, а до боя — моб самой важной заявки (задание, ассист):
    // садимся до первого каста — бой каст начнёт раньше, мы его прервём, а неподтверждённый скилл держит перса ещё 5 с. Заявку «пет
    // первым» (сторож у ресурса) не трогаем: там посадку решает сбор
    private static NpcInfo? Mob(BrainContext c)
        => c.Aggressor
           ?? (c.Fight.Phase == FightPhase.Fighting ? c.World.Mobs.FirstOrDefault(m => m.Wid == c.Fight.Mob && !m.IsDead)
               : c.Fight.Phase == FightPhase.Idle && c.Fight.Orders.ByImportance().FirstOrDefault() is { PetFirst: false } order
                   ? c.World.Mobs.FirstOrDefault(m => m.Wid == order.Wid && !m.IsDead) : null);

    public void OnOutcome(BrainContext c, ActionOutcome outcome)
    {
        _land.OnOutcome(c, outcome);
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
        _land.Reset();
        _mob = 0;
        _fails = 0;
        _gaveUp.Clear();
        Status = null;
    }
}
