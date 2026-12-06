using System.Collections.Generic;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.Logging;
using Notes.Core.World;

namespace Notes.Core.Brain.Follow;

/// <summary>
/// «Следовать», ассист: главный (или его пет) ударил моба — просит бой (<see cref="FightState.Prey"/>) убить того же (WID у мобов
/// общий на всех клиентах). Бьёт бой из «Общего» тем, что там настроено. «Ударил» — в снимке главного есть удар (список ударов
/// игры) от главного или его пета по этому мобу; цель главного, HP моба, каст и кого бьёт моб — не в счёт: напавшего на главного,
/// которого главный не бил, не трогаем. Удар живёт в списке недолго — моба запоминаем и бьём, пока он жив, виден у себя и не
/// убегает домой. Главный сам ударил другого — переходим на него; удар его пета по другому — только когда своего моба нет (пет
/// часто держит одного, а главный бьёт другого). Смотрит каждый снимок (и когда ход занят боем), ход не занимает: только
/// просьба бою, бой стоит раньше по порядку.
/// </summary>
public sealed class AssistBehavior(LeaderBoard board) : IBehavior, IWatchingBehavior
{
    // Новые удары в снимках главного: старый удар по прежнему мобу ещё в списке, а новый — по другому
    private readonly AttackTracker _strikes = new();
    // Кого главный ударил (запомнили)
    private uint _prey;
    // Кого просили убить мы (чужую просьбу — заданий — не снимаем)
    private uint _asked;

    public string Name => "ассист";
    public string? Status { get; private set; }

    public bool Tick(BrainContext c) => false;

    public void Observe(BrainContext c, IBehavior? acted)
    {
        Status = null;
        var mine = Visible(c, _prey);
        if (!c.Settings.Follow.Assist)
            mine = null;
        else if (Leader.Of(c, board) is { } leader && Struck(leader, mine?.Wid ?? 0) is var struck and not 0)
            mine = Visible(c, struck);

        if (mine is null)
        {
            _prey = 0;
            if (_asked != 0 && c.Fight.Prey == _asked)
                c.Fight.Prey = 0;
            _asked = 0;
            return;
        }

        if (_asked != mine.Wid)
            c.Log.Info($"Ассист: {mine.Name} — главный ударил, бью вместе с ним");
        _prey = _asked = mine.Wid;
        c.Fight.Prey = mine.Wid;
        Status = $"ассист: {mine.Name}";
    }

    // Моб у себя: виден, жив и не убегает домой
    private static NpcInfo? Visible(BrainContext c, uint wid)
        => wid == 0 ? null : c.World.Mobs.FirstOrDefault(m => m.Wid == wid && !m.IsDead && !m.Returning);

    // Кого бить по новым ударам этого снимка главного (свежие — первыми); current — кого бьём сейчас (0 — никого). 0 — ударов нет
    private uint Struck(WorldState leader, uint current)
    {
        var fresh = _strikes.Update(leader).OrderBy(a => a.LivedMs).ToList();
        var own = Targets(leader, fresh.Where(a => a.AttackerWid == leader.Host.Wid));
        if (own.Count > 0)
            return own.Contains(current) ? current : own[0];
        if (current != 0)
            return current;
        var pet = leader.Pet?.ActiveWid ?? 0;
        return pet == 0 ? 0 : Targets(leader, fresh.Where(a => a.AttackerWid == pet)).FirstOrDefault();
    }

    // Живые мобы (в снимке главного), по которым пришлись удары
    private static List<uint> Targets(WorldState leader, IEnumerable<AttackEvent> attacks)
        => attacks.SelectMany(a => a.Hits).Select(h => h.TargetWid).Where(wid => leader.Mobs.Any(m => m.Wid == wid)).Distinct().ToList();

    public void OnOutcome(BrainContext c, ActionOutcome outcome)
    {
    }

    public void Reset()
    {
        _prey = 0;
        _asked = 0;
        Status = null;
    }
}
