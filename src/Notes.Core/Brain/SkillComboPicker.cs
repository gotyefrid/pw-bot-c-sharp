using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Settings;
using Notes.Core.World;

namespace Notes.Core.Brain;

/// <summary>
/// Какую строку связки скиллов жать сейчас: строки сверху вниз, первая подходящая — включена, условия выполнены, правило
/// повтора разрешает, скилл изучен, хватает ярости и маны и он готов. Не хватает — строку пропускаем, как с невыполненным условием
/// (и в очереди «ждать» тоже): ждать ярость или ману на месте незачем, бьём тем, что есть.
/// Строки «ждать» (<see cref="ComboRow.WaitReady"/>) — очередь по кругу: из них в ход идёт только одна — следующая после
/// нажатой (с начала боя — верхняя); не выполнены её условия — следующая за ней. Она на перезарядке — поиск
/// останавливается, ждём её. Так «ждать» на всех строках — строго 1 → 2 → 3 → 1. Строки без «ждать» — как обычно, по месту.
/// Помнит, что жали, — для «раз за бой», «не чаще N с», «последним был» и очереди.
/// <para>
/// Строка «Обычная атака» (<see cref="CombatSettings.NormalAttack"/>) у перса всегда изучена и готова, ярость и ману не тратит;
/// в «последним был» не считается — она лишь заполняет паузы между скиллами.
/// </para>
/// <para>
/// Тот же выбор — у скиллов пета (<see cref="ForPet"/>): скиллы строк и проверок «готов / на перезарядке» — призванного пета,
/// ярость и ману не считаем. Моба может не быть (бафф, когда бьют пета): условия про моба тогда не выполнены.
/// </para>
/// </summary>
public sealed class SkillComboPicker
{
    private readonly Func<WorldState, int, SkillInfo?> _skillOf;
    private readonly bool _countCost;
    private readonly string _missing;

    private static readonly SkillInfo NormalAttack = new(CombatSettings.NormalAttack, 1, 0, 0, 0, CombatSettings.NormalAttackName);

    /// <summary>Связка перса: его изученные скиллы, ярость и мана.</summary>
    public SkillComboPicker() : this((w, id) => id == CombatSettings.NormalAttack ? NormalAttack : w.Skill(id), countCost: true, missing: "не изучен")
    {
    }

    private SkillComboPicker(Func<WorldState, int, SkillInfo?> skillOf, bool countCost, string missing)
    {
        _skillOf = skillOf;
        _countCost = countCost;
        _missing = missing;
    }

    /// <summary>Скиллы пета: скиллы призванного пета; ярость и ману перса не считаем.</summary>
    public static SkillComboPicker ForPet() => new((w, id) => w.Pet?.Summoned?.Skill(id), countCost: false, missing: "у пета нет");

    // Сколько после нажатия «Обычной атаки» её строка не мешает скиллам ниже: перс бьёт сам; ничего не подошло — бой и так
    // продолжает обычную атаку (CombatBehavior)
    private static readonly TimeSpan NormalAttackHold = TimeSpan.FromSeconds(5);

    // Когда жали строку: ключ — номер строки и скилл, чтобы после перестановки строк не путать
    private readonly Dictionary<(int Row, int Skill), DateTime> _pressed = [];
    private readonly HashSet<(int Row, int Skill)> _thisFight = [];

    // Очередь строк «ждать»: с какой строки искать следующую (после нажатой); с начала боя — сверху
    private int _queueFrom;

    /// <summary>Что связка нажала последним в этом бою; 0 — ничего.</summary>
    public int LastSkill { get; private set; }

    /// <summary>Новый моб: «раз за бой» и «последним был» — заново. «Не чаще N с» помнится и между боями.</summary>
    public void NewFight()
    {
        _thisFight.Clear();
        LastSkill = 0;
        _queueFrom = 0;
    }

    /// <param name="mob">С кем бой; null — моба нет (условия про моба не выполнены).</param>
    /// <param name="unusable">Почему скилл сейчас не нажать (скилл пета на моба, а моба нет); null — можно.</param>
    public ComboChoice Pick(IReadOnlyList<ComboRow> rows, WorldState world, NpcInfo? mob, TimeSpan fightTime, DateTime now,
        Func<SkillInfo, string?>? unusable = null)
    {
        var skipped = new List<string>();
        var lacks = new List<int>();
        var queue = QueueRow(rows, world, mob, fightTime, now);
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            if (!row.Enabled)
                continue;

            // «Обычная атака» в этом бою уже включена — перс бьёт сам; строку не держим, ниже — скиллы
            if (row.SkillId == CombatSettings.NormalAttack && _thisFight.Contains((i, row.SkillId))
                && _pressed.TryGetValue((i, row.SkillId), out var swung) && now - swung < NormalAttackHold)
            {
                skipped.Add($"{row.Title} — уже бьёт");
                continue;
            }

            if (row.WaitReady && i != queue)
            {
                if ((WhyNotNow(row, i, world, mob, fightTime, now) ?? Lack(row, world, lacks)) is { } blocked)
                    skipped.Add($"{row.Title} — {blocked}");
                else if (queue >= 0)
                    skipped.Add($"{row.Title} — очередь у {rows[queue].Title}");
                continue;
            }

            if ((WhyNotNow(row, i, world, mob, fightTime, now) ?? Lack(row, world, lacks)) is { } why)
            {
                skipped.Add($"{row.Title} — {why}");
                continue;
            }

            switch (_skillOf(world, row.SkillId))
            {
                case null:
                    skipped.Add($"{row.Title} — {_missing}");
                    continue;
                case { } skill when unusable?.Invoke(skill) is { } cannot:
                    skipped.Add($"{row.Title} — {cannot}");
                    continue;
                case { IsReady: false } skill when row.WaitReady:
                    return new ComboChoice(null, $"жду {row.Title}: перезарядка {skill.CooldownLeftMs / 1000.0:0.0} с", skipped) { Lacking = lacks };
                case { IsReady: false } skill:
                    skipped.Add($"{row.Title} — перезарядка {skill.CooldownLeftMs / 1000.0:0.0} с");
                    continue;
                default:
                    return new ComboChoice(row, null, skipped) { Index = i, Lacking = lacks };
            }
        }

        return new ComboChoice(null, null, skipped) { Lacking = lacks };
    }

    /// <summary>Строку нажали (действие ушло в игру).</summary>
    public void Pressed(ComboChoice choice, DateTime now)
    {
        if (choice.Row is not { } row)
            return;
        var key = (choice.Index, row.SkillId);
        _pressed[key] = now;
        _thisFight.Add(key);
        if (row.SkillId != CombatSettings.NormalAttack)
            LastSkill = row.SkillId;
        if (row.WaitReady)
            _queueFrom = choice.Index + 1;
    }

    // Чья очередь среди строк «ждать»: первая по кругу от _queueFrom, у которой выполнены условия и повтор, скилл изучен и на него
    // хватает ярости и маны. Перезарядка не в счёт — её как раз и ждём. -1 — никого
    private int QueueRow(IReadOnlyList<ComboRow> rows, WorldState world, NpcInfo? mob, TimeSpan fightTime, DateTime now)
    {
        for (var step = 0; step < rows.Count; step++)
        {
            var i = (_queueFrom + step) % rows.Count;
            var row = rows[i];
            if (row.Enabled && row.WaitReady && _skillOf(world, row.SkillId) is { } skill && (!_countCost || world.SkillShortage(skill) is null)
                && WhyNotNow(row, i, world, mob, fightTime, now) is null)
                return i;
        }
        return -1;
    }

    // Не хватает ярости или маны — почему (и скилл в список для лога); null — хватает или не знаем
    private string? Lack(ComboRow row, WorldState world, List<int> lacks)
    {
        if (!_countCost || world.SkillShortage(row.SkillId) is not { } lack)
            return null;
        lacks.Add(row.SkillId);
        return lack;
    }

    // Правило повтора и условия; null — можно жать
    private string? WhyNotNow(ComboRow row, int index, WorldState world, NpcInfo? mob, TimeSpan fightTime, DateTime now)
    {
        var key = (index, row.SkillId);
        switch (row.Repeat)
        {
            case ComboRepeat.OncePerFight when _thisFight.Contains(key):
                return "уже был в этом бою";
            case ComboRepeat.Interval when _pressed.TryGetValue(key, out var last) && now - last < TimeSpan.FromSeconds(row.IntervalSeconds):
                return $"не чаще раза в {row.IntervalSeconds} с";
        }

        foreach (var condition in row.Conditions)
            if (Fails(condition, world, mob, fightTime) is { } why)
                return why;
        return null;
    }

    // От призванного пета до моба, с высотой (летающий пет над наземным мобом — не рядом); пета нет или не виден — null
    private static float? PetToMob(WorldState world, NpcInfo mob)
        => world.Pet is { ActiveWid: not 0 } pet && world.Npcs.FirstOrDefault(n => n.Wid == pet.ActiveWid) is { } petNpc
            ? petNpc.Position.DistanceTo(mob.Position)
            : null;

    // Сколько мобов вокруг бьют призванного пета — по тому же правилу, что «бьют нас» (WorldState.AttacksUs), только цель —
    // пет; не только наша цель. Пета нет — null
    private static float? PetAttackers(WorldState world)
        => world.Pet is { ActiveWid: not 0 } pet
            ? world.Mobs.Count(m => !m.IsDead && !m.Returning && m.TargetWid == pet.ActiveWid)
            : null;

    // Сколько мобов вокруг бьют перса — то же правило, что «бьют пета», только цель — перс; не только наша цель
    private static float MyAttackers(WorldState world)
        => world.Mobs.Count(m => !m.IsDead && !m.Returning && m.TargetWid != 0 && m.TargetWid == world.Host.Wid);

    // Бафы условия: свои — из снимка; моба — клиент знает их только у выделенной цели; моб не в цели или бафы не читаются — null
    private static IReadOnlyList<int>? BuffsOf(ComboCondition condition, WorldState world, NpcInfo? mob)
        => condition.Check == ComboCheck.MyBuff ? world.MyBuffs : mob is not null && world.Host.TargetWid == mob.Wid ? world.TargetBuffs : null;

    // HP призванного пета, %; пета нет — null
    private static float? PetHp(WorldState world) => world.Pet?.Summoned is { } pet ? pet.HpRatio * 100f : null;

    // Почему условие не выполнено; null — выполнено. Значение неизвестно (поле не найдено для сервера) — не выполнено
    private string? Fails(ComboCondition condition, WorldState world, NpcInfo? mob, TimeSpan fightTime)
    {
        if (mob is null && condition.AboutMob)
            return $"не выполнено «{condition.Text}» (моба нет)";

        var host = world.Host;
        float? value = condition.Check switch
        {
            ComboCheck.MobHp => mob!.MaxHp > 0 ? mob.Hp * 100f / mob.MaxHp : null,
            ComboCheck.MyHp => host.MaxHp > 0 ? host.Hp * 100f / host.MaxHp : null,
            ComboCheck.MyMp => host.MaxMp > 0 ? host.Mp * 100f / host.MaxMp.Value : null,
            ComboCheck.Distance => mob!.Offset.Direct,
            ComboCheck.FightSeconds => (float)fightTime.TotalSeconds,
            ComboCheck.PetDistance => PetToMob(world, mob!),
            ComboCheck.PetAttackers => PetAttackers(world),
            ComboCheck.MyAttackers => MyAttackers(world),
            ComboCheck.PetHp => PetHp(world),
            _ => null,
        };

        var met = condition.Check switch
        {
            ComboCheck.SkillReady => _skillOf(world, condition.SkillId) is { IsReady: true },
            ComboCheck.SkillCooling => _skillOf(world, condition.SkillId) is { IsReady: false },
            ComboCheck.LastSkill => LastSkill == condition.SkillId,
            ComboCheck.MobEffect => (condition.Value == 0 ? mob!.Effect != 0 : mob!.Effect == condition.Value) != condition.Below,
            ComboCheck.TargetBuff or ComboCheck.MyBuff => condition.Value > 0 && BuffsOf(condition, world, mob) is { } buffs
                && buffs.Contains(condition.Value) != condition.Below,
            _ => value is { } v && condition.Fits(v),
        };
        if (met)
            return null;
        if (condition.AboutSkill || condition.AboutEffect)
            return $"не выполнено «{condition.Text}»";
        if (condition.AboutBuff && condition.Value > 0 && BuffsOf(condition, world, mob) is null)
            return $"неизвестно для «{condition.Text}» ({(condition.Check == ComboCheck.MyBuff ? "мои бафы" : "бафы цели")} не читаются)";
        if (condition.AboutBuff)
            return $"не выполнено «{condition.Text}»";
        if (condition.Check is ComboCheck.PetDistance or ComboCheck.PetAttackers or ComboCheck.PetHp && value is null)
            return $"не выполнено «{condition.Text}» (пета нет)";
        // Для «=» — целую часть, как сравнивали: 30,7 при «= 31» — «сейчас 30», а не округлённое «31»
        return value is { } now
            ? $"не выполнено «{condition.Text}» (сейчас {(condition.Equal ? Math.Floor(now) : now):0})"
            : $"неизвестно для «{condition.Text}»";
    }
}

/// <summary>
/// Выбор связки: <see cref="Row"/> — что жать (null — нечего); <see cref="Waiting"/> — строка «ждать» на перезарядке;
/// <see cref="Skipped"/> — какие строки пропущены и почему (для лога).
/// </summary>
public sealed record ComboChoice(ComboRow? Row, string? Waiting, IReadOnlyList<string> Skipped)
{
    /// <summary>Номер выбранной строки (с 0).</summary>
    public int Index { get; init; } = -1;

    /// <summary>Скиллы строк, пропущенных из-за нехватки ярости или маны (для лога).</summary>
    public IReadOnlyList<int> Lacking { get; init; } = [];
}
