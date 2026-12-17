using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Settings;
using Notes.Core.World;

namespace Notes.Core.Brain;

/// <summary>Насколько моб опасен для нас — по нему выбирается, с кем драться. Больше — важнее.</summary>
public enum Threat
{
    /// <summary>Никого из нас не бьёт (или правило «сначала тех, кто бьёт» выключено).</summary>
    None,
    /// <summary>Бьёт перса или пета.</summary>
    HitsUs,
    /// <summary>Бьёт пета, а пет его ещё ни разу не ударил: лечение пета переведёт его на перса — пет должен ударить его первым.</summary>
    PetUntouched,
    /// <summary>Бьёт самого перса, а пет может его снять (правило «снимать мобов с меня петом»).</summary>
    HitsMe,
}

/// <summary>Выбор цели.</summary>
public static class TargetSelector
{
    /// <summary>Опасность моба при этих правилах.</summary>
    /// <param name="hitsUsFirst">«Сначала тех, кто бьёт меня или пета».</param>
    /// <param name="petTakesAggro">«Снимать мобов с меня петом» (и пет призван).</param>
    /// <param name="petHit">Пет в бою: ударил ли он уже этого моба (<see cref="PetTags"/>); null — пета нет, правила пета не действуют.</param>
    public static Threat ThreatOf(NpcInfo mob, WorldState w, bool hitsUsFirst, bool petTakesAggro, Func<uint, bool>? petHit = null)
    {
        if (!w.AttacksUs(mob))
            return Threat.None;
        if (petTakesAggro && mob.TargetWid == w.Host.Wid)
            return Threat.HitsMe;
        if (!hitsUsFirst)
            return Threat.None;

        return petHit is not null && mob.TargetWid == w.Pet?.ActiveWid && !petHit(mob.Wid) ? Threat.PetUntouched : Threat.HitsUs;
    }

    /// <summary>
    /// Важнее ли <paramref name="mob"/>, чем <paramref name="other"/>: сначала по <see cref="Threat"/>; при равной — моб с эффектом
    /// из «бить первыми» (<paramref name="first"/>: «Усиленная атака», «Берсерк»), даже с полным HP; дальше с петом
    /// (<paramref name="weakestFirst"/>) среди тех, кого пет уже держит (<see cref="Threat.HitsUs"/>), — добитый (<see cref="IsWeak"/>),
    /// из двух добитых — у кого меньше процент HP: добить скорее, чтобы меньше бил; иначе — ближайший (по прямой, с высотой).
    /// </summary>
    public static bool Before(NpcInfo mob, Threat threat, NpcInfo other, Threat otherThreat, bool weakestFirst, Func<NpcInfo, bool>? first = null)
    {
        if (threat != otherThreat)
            return threat > otherThreat;
        if (First(mob, first) != First(other, first))
            return First(mob, first);
        if (weakestFirst && threat == Threat.HitsUs && (IsWeak(mob) || IsWeak(other)) && HpRatio(mob) != HpRatio(other))
            return Weaker(mob, other);
        return mob.Offset.Direct < other.Offset.Direct;
    }

    /// <summary>
    /// Бросить текущего ради другого: другой опаснее; при равной — у него эффект из «бить первыми», а у текущего нет; при равных
    /// и тут — с петом он добит (<see cref="IsWeak"/>) и слабее текущего по проценту HP (из тех, кого пет держит). Просто ближе
    /// или чуть слабее (90 % против 95 %) — не повод: иначе бой мечется между двумя, а пета лишний раз переводить.
    /// </summary>
    public static bool Switch(NpcInfo other, Threat otherThreat, NpcInfo current, Threat currentThreat, bool weakestFirst,
        Func<NpcInfo, bool>? first = null)
    {
        if (otherThreat != currentThreat)
            return otherThreat > currentThreat;
        if (First(other, first) != First(current, first))
            return First(other, first);
        return weakestFirst && otherThreat == Threat.HitsUs && IsWeak(other) && Weaker(other, current);
    }

    /// <summary>Порог «добит», в процентах HP: только такого моба бьём раньше других ради того, чтобы добить.</summary>
    public const int WeakPercent = 40;

    /// <summary>Моб добит: жив и HP меньше <see cref="WeakPercent"/> % (максимум HP известен).</summary>
    public static bool IsWeak(NpcInfo mob) => HpRatio(mob) is { } r && r < WeakPercent / 100.0;

    /// <summary>Доля HP; null — HP или максимум неизвестны.</summary>
    private static double? HpRatio(NpcInfo mob) => mob.Hp > 0 && mob.MaxHp > 0 ? (double)mob.Hp / mob.MaxHp : null;

    /// <summary><paramref name="mob"/> слабее по проценту HP; неизвестный процент — как полный.</summary>
    private static bool Weaker(NpcInfo mob, NpcInfo other) => (HpRatio(mob) ?? 1) < (HpRatio(other) ?? 1);

    private static bool First(NpcInfo mob, Func<NpcInfo, bool>? first) => first?.Invoke(mob) == true;

    /// <summary>
    /// Опасный эффект: из тех, кто бьёт перса или пета, такого моба бьём первым, даже с полным HP — «Усиленная атака», «Берсерк».
    /// </summary>
    public static bool HasFirstEffect(NpcInfo mob) => mob.Effect is MobEffects.StrongAttack or MobEffects.Berserk;

    /// <summary>Самый опасный моб (<see cref="Before"/>). null — никто из мобов нас не бьёт.</summary>
    public static NpcInfo? MostDangerous(WorldState w, bool hitsUsFirst, bool petTakesAggro, out Threat threat, Func<uint, bool>? petHit = null,
        Func<NpcInfo, bool>? first = null)
    {
        threat = Threat.None;
        NpcInfo? best = null;
        foreach (var mob in w.Mobs)
        {
            var t = ThreatOf(mob, w, hitsUsFirst, petTakesAggro, petHit);
            if (t != Threat.None && (best is null || Before(mob, t, best, threat, petHit is not null, first)))
                (best, threat) = (mob, t);
        }

        return best;
    }

    /// <summary>
    /// Живой моб, который напал на перса или пета (<see cref="WorldState.AttacksUs"/>). Ближайший из таких (по прямой, с высотой).
    /// Белый список для него не важен. <paramref name="skip"/> — кого не считать напавшим (отставшие с застрявшей целью).
    /// </summary>
    public static NpcInfo? Aggressor(WorldState w, ICollection<uint>? skip = null)
        => w.Mobs
            .Where(m => w.AttacksUs(m) && skip?.Contains(m.Wid) != true)
            .OrderBy(m => m.Offset.Direct)
            .FirstOrDefault();

    /// <summary>Можно ли нападать на этого моба по настройкам (жив, моб, название из списка).</summary>
    public static bool IsAllowed(NpcInfo mob, TargetSettings target)
        => mob.Kind == NpcKind.Mob && !mob.IsDead && MobNameFilter.Allows(target, mob.Name);

    /// <summary>
    /// Ближайший живой моб, разрешённый настройками и в радиусе фарма, кроме брошенных. Ближайший — по прямой, с высотой: моб
    /// в 10 м по карте, но на 29 м выше (летает), дальше моба в 15 м на земле.
    /// </summary>
    public static NpcInfo? Nearest(WorldState w, TargetSettings target, ICollection<uint> skip, Func<NpcInfo, bool>? inArea = null)
        => w.Mobs
            .Where(m => IsAllowed(m, target) && !skip.Contains(m.Wid) && (inArea?.Invoke(m) ?? true))
            .OrderBy(m => m.Offset.Direct)
            .FirstOrDefault();
}
