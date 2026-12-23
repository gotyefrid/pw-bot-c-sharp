using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Profiles;
using Notes.Core.Settings;
using Notes.Core.World;

namespace Notes.Core.Brain;

/// <summary>Что делать лекарю на этом ходу.</summary>
public enum HealKind
{
    /// <summary>Скилл лечения по участнику (он в дальности скилла).</summary>
    Heal,
    /// <summary>Подойти к раненому на дальность скилла.</summary>
    ApproachWounded,
    /// <summary>Скилл воскрешения по трупу участника.</summary>
    Revive,
    /// <summary>Подойти к трупу на дальность скилла воскрешения.</summary>
    ApproachDead,
}

/// <summary>
/// Действие лекаря: кого (<paramref name="Nick"/>, WID, где он), каким скиллом, с какой дальности и сколько у него HP в процентах.
/// </summary>
public sealed record HealAct(HealKind Kind, string Nick, uint Wid, Position At, int Skill, string SkillTitle, float Range, int Percent);

/// <summary>
/// Решение лекаря: <see cref="Act"/> — что делать сейчас (null — ничего, ход дальше); <see cref="Corpse"/> — кого лекарь берётся
/// воскресить (обещание на табло окна ставится, даже когда ход у лечения или боя); null — никого.
/// </summary>
public sealed record HealPlan(HealAct? Act, string? Corpse)
{
    public static readonly HealPlan None = new(null, null);
}

/// <summary>
/// Лечение и воскрешение участников своей пати — чистое решение по своему снимку (<see cref="PartyHealBehavior"/> только исполняет).
/// <list type="bullet">
/// <item>Лечение: строки сверху вниз (<see cref="PartyHealSettings.Rows"/>, нет — по умолчанию сервера), строка подходит, когда её
/// скилл выучен, готов и маны хватает, а у кого-то из пати (и у себя) HP ниже её порога; из таких — у кого меньше всего в процентах.
/// Лечим живых не дальше <see cref="HealReach"/>: дальше скилла — подойти.</item>
/// <item>Воскрешение: погибший участник пати не дальше <see cref="Revival.Range"/>, не обещанный другим лекарем, скилл воскрешения
/// выучен, готов и маны хватает — берёмся (обещание); живых лечить не надо и меня не бьют — подойти и читать.</item>
/// </list>
/// </summary>
public static class PartyHeal
{
    /// <summary>Раненых дальше этого не лечим (не бежим за ними через полкарты), м.</summary>
    public const float HealReach = 40;

    /// <summary>Дальность скилла, если игра её не сказала, м.</summary>
    public const float DefaultRange = 15;

    /// <summary>Строки лечения: свои, нет — по умолчанию сервера (<see cref="ClassSkills.Heal"/>).</summary>
    public static IReadOnlyList<HealRow> Rows(PartyHealSettings settings, ClassSkills skills)
        => settings.Rows.Count > 0 ? settings.Rows
            : skills.Heal.Select(h => new HealRow { SkillId = h.Skill, Below = h.Below }).ToList();

    /// <summary>Участник пати глазами лекаря: ник, WID, где, HP в процентах (у себя — из своего снимка), жив ли.</summary>
    private sealed record Mate(string Nick, uint Wid, Position At, int Percent, bool Dead);

    /// <param name="attacked">Лекаря бьют — воскрешение ждёт (обещание держим), лечение — нет.</param>
    /// <param name="promisedBy">Кто обещал воскресить этого погибшего (ник); null — никто.</param>
    /// <param name="skip">Участника (WID; мёртв ли) сейчас не трогать: недавно не вышло или уже воскрешали; null — никого не пропускать.</param>
    /// <param name="elsewhere">Участник на другой карте (подземелье): его координаты не наши — не лечим и не воскрешаем; null — не знаем.</param>
    public static HealPlan Decide(WorldState w, PartyHealSettings settings, ClassSkills skills, bool attacked, Func<string, string?> promisedBy,
        Func<uint, bool, bool>? skip = null, Func<string, bool>? elsewhere = null)
    {
        skip ??= (_, _) => false;
        var mates = Mates(w).Where(m => elsewhere?.Invoke(m.Nick) != true).ToList();
        var heal = settings.Enabled ? Heal(w, Rows(settings, skills), mates, skip) : null;

        var me = w.Host.Name;
        var revive = settings.Revive ? skills.Revive.Select(w.Skill).FirstOrDefault(s => s is not null) : null;
        var corpse = revive is null || !revive.IsReady || w.SkillShortage(revive) is not null ? null
            : mates.Where(m => m.Dead && w.Host.Position.DistanceTo(m.At) <= Revival.Range && !skip(m.Wid, true)
                               && (promisedBy(m.Nick) is not { } by || string.Equals(by, me, StringComparison.OrdinalIgnoreCase)))
                .OrderBy(m => w.Host.Position.DistanceTo(m.At)).FirstOrDefault();
        if (heal is not null || corpse is null || attacked)
            return new HealPlan(heal, corpse?.Nick);

        var range = revive!.Range ?? DefaultRange;
        var kind = w.Host.Position.DistanceTo(corpse.At) > range ? HealKind.ApproachDead : HealKind.Revive;
        return new HealPlan(new HealAct(kind, corpse.Nick, corpse.Wid, corpse.At, revive.Id, Title(revive), range, 0), corpse.Nick);
    }

    // Первая строка, у которой есть кого лечить и скилл можно жать; из раненых ниже порога — самый раненый (поровну — ближний)
    private static HealAct? Heal(WorldState w, IReadOnlyList<HealRow> rows, IReadOnlyList<Mate> mates, Func<uint, bool, bool> skip)
    {
        var alive = mates.Where(m => !m.Dead && w.Host.Position.DistanceTo(m.At) <= HealReach).ToList();
        foreach (var row in rows.Where(r => r.Enabled))
        {
            // Атака или проклятие в строке лечения (поставили по ошибке) — по своему не жмём
            if (w.Skill(row.SkillId) is not { IsReady: true } skill || skill.Kind.HitsEnemy() || w.SkillShortage(skill) is not null)
                continue;
            var target = alive.Where(m => m.Percent < row.Below && !skip(m.Wid, false))
                .OrderBy(m => m.Percent).ThenBy(m => w.Host.Position.DistanceTo(m.At)).FirstOrDefault();
            if (target is null)
                continue;
            var range = skill.Range ?? DefaultRange;
            var kind = w.Host.Position.DistanceTo(target.At) > range ? HealKind.ApproachWounded : HealKind.Heal;
            return new HealAct(kind, target.Nick, target.Wid, target.At, skill.Id, skill.Name is { Length: > 0 } name ? $"«{name}»" : row.Title, range, target.Percent);
        }

        return null;
    }

    private static string Title(SkillInfo skill) => skill.Name is { Length: > 0 } name ? $"«{name}»" : $"скилл {skill.Id}";

    // Своя пати и сам перс (вне пати — только он); место участника известно не всегда — без него не лечим
    private static IReadOnlyList<Mate> Mates(WorldState w)
    {
        var host = w.Host;
        var list = new List<Mate>();
        if (host.MaxHp > 0 && !host.IsDead)
            list.Add(new Mate(host.Name, host.Wid, host.Position, Math.Max(0, host.Hp) * 100 / host.MaxHp, false));
        foreach (var m in w.Party.Members.Where(m => m.Wid != host.Wid && m.MaxHp > 0 && m.Position is not null && m.Name.Length > 0))
            list.Add(new Mate(m.Name, m.Wid, m.Position!.Value, Math.Max(0, m.Hp) * 100 / m.MaxHp, m.Hp <= 0));
        return list;
    }
}
