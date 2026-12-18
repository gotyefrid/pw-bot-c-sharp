using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.Logging;
using Notes.Core.Profiles;
using Notes.Core.World;

namespace Notes.Core.Brain.Follow;

/// <summary>
/// «Следовать», ассист: главный (или его пет) ударил моба или главный начал каст, а моб у него в цели, — просит бой
/// (заявка <see cref="FightRank.Together"/> на доске <see cref="FightState.Orders"/>) убить того же (WID у мобов общий на всех клиентах). Бьёт бой из «Общего» тем, что там
/// настроено. «Ударил» — в снимке главного есть удар (список ударов игры) от главного или его пета по этому мобу; «каст» — главный
/// кастует атаку или проклятие (тип скилла не знаем — любой каст), а в цели у него живой моб: так помощники начинают вместе с
/// кастом, а не после удара. HP моба и кого он бьёт — не в счёт: напавшего на главного, которого главный не бил, не трогаем.
/// Удар живёт в списке недолго — моба запоминаем и бьём, пока он жив, виден у себя и не убегает домой. Главный сам ударил другого
/// или начал каст по другому — переходим на него; удар его пета по другому — только когда своего моба нет (пет часто держит
/// одного, а главный бьёт другого).
/// <para>
/// Главный отменил каст — каст кончился, а его удара по мобу за <see cref="StrikeWait"/> так и нет, — отменяем и мы: моба,
/// взятого только по касту, забываем, свой каст по нему прерываем. Моба уже били главный или пет — отмена следующего каста
/// ничего не меняет; моб бьёт нас самих — от него отобьётся бой из «Общего», ассист каст не прерывает.
/// </para>
/// Смотрит каждый снимок (и когда ход занят боем), ход не занимает: только просьба бою, бой стоит раньше по порядку.
/// </summary>
public sealed class AssistBehavior(LeaderBoard board) : IBehavior, IWatchingBehavior
{
    /// <summary>
    /// Каст главного кончился — столько (по времени его снимков) ждём его удара по мобу, потом считаем каст отменённым. Удар
    /// попадает в список ударов игры с ответом сервера на конец каста, а не с попаданием (полёт снаряда — уже в жизни удара в
    /// списке, <see cref="AttackEvent"/>): между концом каста и ударом — пинг и снимки главного раз в 0,25 с (конец каста и удар
    /// бывают в разных снимках). 1 с — с запасом на пинг до ~0,5 с; больше — помощник дольше кастует впустую после отмены.
    /// </summary>
    public static readonly TimeSpan StrikeWait = TimeSpan.FromSeconds(1);

    // Новые удары в снимках главного: старый удар по прежнему мобу ещё в списке, а новый — по другому
    private readonly AttackTracker _strikes = new();
    // Кого главный бьёт (запомнили)
    private uint _prey;
    // По нему уже был удар главного или пета: отмена каста его не снимает
    private bool _struck;
    // Кого просили убить мы (заявка «вместе в одного»; своя строка на доске, чужие — заданий — не трогаем)
    private uint _asked;
    // Моб в цели главного, пока тот кастует по нему; 0 — не кастует по мобу
    private uint _castMob;
    // Каст главного по этому мобу кончился, удара ещё не было (0 — не ждём) и когда кончился
    private uint _endedMob;
    private DateTime _endedAt;

    public string Name => "ассист";
    public string? Status { get; private set; }

    public bool Tick(BrainContext c) => false;

    public void Observe(BrainContext c, IBehavior? acted)
    {
        Status = null;
        var mine = c.Settings.Follow.Assist ? Visible(c, _prey) : null;
        if (c.Settings.Follow.Assist && Leader.Of(c, board) is { } leader)
            mine = Watch(c, leader, mine);

        if (mine is null)
        {
            _prey = 0;
            _struck = false;
            if (_asked != 0)
                c.Fight.Orders.Withdraw(this);
            _asked = 0;
            return;
        }

        if (_asked != mine.Wid)
            c.Log.Info($"Ассист: {mine.Name} — {(_struck ? "главный ударил" : "главный кастует")}, бью вместе с ним");
        _prey = _asked = mine.Wid;
        c.Fight.Orders.Ask(new FightOrder(this, mine.Wid, FightRank.Together));
        Status = $"ассист: {mine.Name}";
    }

    // Снимок главного: новые удары и каст. Кого бить дальше (mine — кого бьём сейчас); null — никого
    private NpcInfo? Watch(BrainContext c, WorldState leader, NpcInfo? mine)
    {
        var fresh = _strikes.Update(leader).OrderBy(a => a.LivedMs).ToList();
        var own = Targets(leader, fresh.Where(a => a.AttackerWid == leader.Host.Wid));
        var petWid = leader.Pet?.ActiveWid ?? 0;
        var byPet = petWid == 0 ? [] : Targets(leader, fresh.Where(a => a.AttackerWid == petWid));
        var cast = CastAt(leader);
        if (mine is not null && (own.Contains(mine.Wid) || byPet.Contains(mine.Wid)))
            _struck = true;

        // Каст главного отслеживаем каждый снимок, а не только пока моб наш: начало каста видно и до того, как взяли моба
        var cancelled = Cancelled(leader, cast, own);
        if (mine is not null && !_struck && cancelled == mine.Wid)
        {
            Drop(c, mine);
            mine = null;
        }

        // Каст главного — его свежий выбор: первым, за ним его удары этого снимка
        var leaders = cast != 0 ? own.Prepend(cast).Distinct().ToList() : own;
        var current = mine?.Wid ?? 0;
        var next = leaders.Count > 0 ? (leaders.Contains(current) ? current : leaders[0])
            : current != 0 ? current
            : byPet.FirstOrDefault();
        if (next == 0 || next == current)
            return mine;

        _struck = own.Contains(next) || byPet.Contains(next);
        return Visible(c, next);
    }

    // Каст главного по мобу (кто у него в цели): какой каст кончился без его удара за StrikeWait; 0 — никакой (ещё ждём,
    // ударил или снова кастует по нему)
    private uint Cancelled(WorldState leader, uint cast, List<uint> own)
    {
        if (_castMob != 0 && cast != _castMob)
        {
            _endedMob = _castMob;
            _endedAt = leader.Time;
        }
        _castMob = cast;

        if (_endedMob == 0)
            return 0;
        if (own.Contains(_endedMob) || cast == _endedMob)
        {
            _endedMob = 0;
            return 0;
        }
        if (leader.Time - _endedAt < StrikeWait)
            return 0;

        var mob = _endedMob;
        _endedMob = 0;
        return mob;
    }

    // Главный отменил каст по мобу, которого никто ещё не бил: забыть его, свой каст по нему — прервать (моб бьёт нас — бой не трогаем)
    private void Drop(BrainContext c, NpcInfo mob)
    {
        var w = c.World;
        var breaks = CastsAtEnemy(w) && w.Host.TargetWid == mob.Wid && !w.AttacksUs(mob) && c.Runner.Capabilities.Has(Capability.Cancel);
        c.Log.Info($"Ассист: {mob.Name} — главный отменил каст, не ударив{(breaks ? " — прерываю свой" : "")}, бросаю");
        if (!breaks)
            return;

        // Observe идёт вне хода, хозяина действий нет: отмену шлём от себя
        var owner = c.Owner;
        c.Owner = this;
        try
        {
            c.Send(new CancelAction("каст"));
        }
        finally
        {
            c.Owner = owner;
        }
    }

    // Главный кастует по мобу у себя в цели (живому): его WID; 0 — не кастует, цель не моб или каст не по врагу
    private static uint CastAt(WorldState leader)
    {
        var target = leader.Host.TargetWid;
        return target != 0 && CastsAtEnemy(leader) && leader.Mobs.Any(m => m.Wid == target && !m.IsDead) ? target : 0;
    }

    // Перс кастует атаку или проклятие; какой скилл кастуется или его тип не знаем — тоже (бафф и лечение — нет)
    private static bool CastsAtEnemy(WorldState w)
    {
        var h = w.Host;
        if (!h.IsCasting && h.CastingSkillId is not > 0)
            return false;
        var kind = h.CastingSkillId is int id && id > 0 ? w.Skill(id)?.Kind ?? SkillKind.Unknown : SkillKind.Unknown;
        return kind == SkillKind.Unknown || kind.HitsEnemy();
    }

    // Моб у себя: виден, жив и не убегает домой
    private static NpcInfo? Visible(BrainContext c, uint wid)
        => wid == 0 ? null : c.World.Mobs.FirstOrDefault(m => m.Wid == wid && !m.IsDead && !m.Returning);

    // Живые мобы (в снимке главного), по которым пришлись удары
    private static List<uint> Targets(WorldState leader, IEnumerable<AttackEvent> attacks)
        => attacks.SelectMany(a => a.Hits).Select(h => h.TargetWid).Where(wid => leader.Mobs.Any(m => m.Wid == wid)).Distinct().ToList();

    public void OnOutcome(BrainContext c, ActionOutcome outcome)
    {
    }

    public void Reset()
    {
        _prey = 0;
        _struck = false;
        _asked = 0;
        _castMob = 0;
        _endedMob = 0;
        Status = null;
    }
}
