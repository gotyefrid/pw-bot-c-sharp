using System;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.Logging;
using Notes.Core.World;

namespace Notes.Core.Brain;

/// <summary>
/// Скиллы пета по строкам из настроек (<see cref="Settings.PetSettings.Skills"/>): как связка скиллов — строки сверху вниз, жмётся
/// первая, у которой выполнены условия, повтор разрешает и скилл у призванного пета есть и готов (<see cref="SkillComboPicker.ForPet"/>).
/// Например, бафф «Прочная шкура», когда пета бьют больше двух мобов.
/// <para>
/// Моб для условий — с кем бот в бою; боя нет — кто бьёт пета или перса (ближайший). Никого — условия про моба не выполнены, а
/// скиллы на пета (бафф) жать можно. Атаку и проклятие пет жмёт на моба, остальное — на себя, как кнопка панели пета; тип скилла
/// неизвестен — на моба, если он есть.
/// </para>
/// Ход не занимает: приказ пету идёт вместе с боем и кастами перса. За раз ждёт подтверждения один скилл пета (строка без «Ждать
/// подтверждения» не ждёт).
/// </summary>
public sealed class PetSkillBehavior : IBehavior
{
    private readonly SkillComboPicker _picker = SkillComboPicker.ForPet();

    // С кем «бой» для «раз за бой», «последним был» и «бой идёт, с»: сменился моб — бой новый
    private uint _mob;
    private DateTime _fightStarted;

    public string Name => "скиллы пета";
    public string? Status => null;

    public bool Tick(BrainContext c)
    {
        var settings = c.Settings.Pet;
        var w = c.World;
        if (!settings.Enabled || !settings.UseSkills || settings.Skills.Count == 0
            || w.Pet is not { } pets || pets.Summoned is not { IsAlive: true } pet || pet.Skills.Count == 0 || c.Mine.Count > 0)
            return false;

        var mob = Mob(c, pets.ActiveWid);
        if ((mob?.Wid ?? 0) != _mob)
        {
            _mob = mob?.Wid ?? 0;
            _fightStarted = c.Now;
            _picker.NewFight();
        }

        var choice = _picker.Pick(settings.Skills, w, mob, c.Now - _fightStarted, c.Now,
            skill => OnEnemy(skill, mob) && mob is null ? "моба нет" : null);
        if (choice.Row is not { } row)
        {
            if (choice.Skipped.Count > 0)
                c.Say("pet-skills-none", "Скиллы пета: ничего не подходит — " + string.Join("; ", choice.Skipped), LogLevel.Debug, 10);
            return false;
        }

        var skill = pet.Skill(row.SkillId)!;
        var onEnemy = OnEnemy(skill, mob);
        var petNpc = w.Npcs.FirstOrDefault(n => n.Wid == pets.ActiveWid);
        var target = onEnemy ? mob!.Wid : pets.ActiveWid;
        var distance = onEnemy && petNpc is not null ? petNpc.Position.DistanceTo(mob!.Position) : (float?)null;
        // Строку считаем нажатой, только когда приказ ушёл; без «Ждать подтверждения» — и сразу не ждём его: следующий ход свободен
        var order = new PetSkillAction(row.SkillId, row.Title, target, distance);
        if ((row.WaitConfirm ? c.Send(order) : c.SendUnconfirmed(order)) != SubmitStatus.Sent)
            return false;

        _picker.Pressed(choice, c.Now);
        var when = row.Conditions.Count == 0 ? "" : $" ({string.Join(", ", row.Conditions.Select(x => x.Text))})";
        c.Log.Info($"Скилл пета {row.Title} → {(onEnemy ? mob!.Name : "на пета")}{when}");
        return false;
    }

    // Бьёт врага — на моба; тип неизвестен (не прочитали описания скиллов) — на моба, если он есть
    private static bool OnEnemy(SkillInfo skill, NpcInfo? mob)
        => skill.Kind.HitsEnemy() || skill.Kind == SkillKind.Unknown && mob is not null;

    // С кем бой: бот бьёт моба — он; нет — кто бьёт пета, иначе кто бьёт перса (ближайший)
    private static NpcInfo? Mob(BrainContext c, uint petWid)
    {
        var w = c.World;
        if (c.Fight.Phase == FightPhase.Fighting && w.Npcs.FirstOrDefault(n => n.Wid == c.Fight.Mob && !n.IsDead) is { } fight)
            return fight;
        return w.Mobs.Where(m => !m.IsDead && !m.Returning && m.TargetWid == petWid).OrderBy(m => m.Offset.Direct).FirstOrDefault()
               ?? TargetSelector.Aggressor(w);
    }

    // Итог приказа пишет в лог исполнитель; не подтвердился — строка снова подойдёт на следующем ходу
    public void OnOutcome(BrainContext context, ActionOutcome outcome)
    {
    }

    public void Reset()
    {
        _mob = 0;
        _picker.NewFight();
    }
}
