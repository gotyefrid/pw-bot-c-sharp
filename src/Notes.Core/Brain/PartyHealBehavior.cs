using System;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.Brain.Follow;
using Notes.Core.Logging;
using Notes.Core.Travel;

namespace Notes.Core.Brain;

/// <summary>
/// Лекарь пати: лечит и воскрешает участников своей пати по решению <see cref="PartyHeal.Decide"/> — скилл пакетом по WID участника
/// (цель боя не сбивается), дальше дальности — подойти автопутём (<see cref="DriveWalk.To"/>). Стоит выше боя: пока есть кого лечить,
/// ход у лечения; свой каст боя не прерывает (тело занято — ход дальше). Берётся воскресить — каждый ход обещание на табло окна
/// (<see cref="LeaderBoard.PromiseRevive"/>): погибший его видит и ждёт, а не встаёт в городе; другой лекарь этот труп не берёт.
/// Механика общая; где лечить, решает режим (<paramref name="on"/>): сейчас — только задания в группе.
/// </summary>
/// <param name="on">Лечить сейчас: режим и обстановка (в группе с двумя и больше в заданиях).</param>
public sealed class PartyHealBehavior(LeaderBoard leaders, Func<BrainContext, bool> on) : IBehavior
{
    /// <summary>Воскрешение — подготовка 6 с: столько ждём подтверждения каста.</summary>
    public static readonly TimeSpan ReviveCastWait = TimeSpan.FromSeconds(10);

    // Кому обещали воскрешение (снимаем, когда передумали); последнее записанное в лог — без повторов каждый ход
    private string? _promised;
    private string? _said;

    public string Name => "лечение пати";
    public string? Status { get; private set; }

    public bool Tick(BrainContext c)
    {
        Status = null;
        var me = c.World.Host.Name;
        if (!on(c) || c.World.Host.IsDead)
        {
            Drop(me);
            return false;
        }

        var plan = PartyHeal.Decide(c.World, c.Settings.PartyHeal, c.Skills, c.Aggressor is not null, dead => leaders.Reviver(dead, c.Now));
        if (plan.Corpse is { } corpse && leaders.PromiseRevive(me, corpse, c.Now))
        {
            if (_promised is not null && !string.Equals(_promised, corpse, StringComparison.OrdinalIgnoreCase))
                leaders.DropPromise(me, _promised);
            if (_promised is null || !string.Equals(_promised, corpse, StringComparison.OrdinalIgnoreCase))
                c.Log.Info($"Воскрешу {corpse}: обещание на табло");
            _promised = corpse;
        }
        else
            Drop(me);

        if (c.Mine.OfType<SkillAction>().Any())
        {
            Status = _said;
            return true;
        }
        if (plan.Act is not { } act)
        {
            if (c.Mine.OfType<DriveAction>().Any())
                DriveWalk.Forget(c);
            _said = null;
            return false;
        }

        switch (act.Kind)
        {
            case HealKind.ApproachWounded or HealKind.ApproachDead:
                var dead = act.Kind == HealKind.ApproachDead;
                Status = dead ? $"иду воскрешать {act.Nick}, {c.World.Host.Position.DistanceTo(act.At):0} м"
                    : $"иду лечить {act.Nick} (HP {act.Percent} %), {c.World.Host.Position.DistanceTo(act.At):0} м";
                Say(c, Status);
                return DriveWalk.To(c, act.At, new DriveOptions { Tolerance = Math.Max(1, act.Range - 2), What = dead ? $"трупу {act.Nick}" : act.Nick });

            default:
                var revive = act.Kind == HealKind.Revive;
                if (c.Mine.OfType<DriveAction>().Any())
                    DriveWalk.Forget(c);
                var cast = new SkillAction(act.Skill, act.Wid, approach: false, $"{act.SkillTitle} → {act.Nick}", revive ? ReviveCastWait : null);
                if (c.Send(cast) != SubmitStatus.Sent)
                    return false;
                Status = revive ? $"воскрешаю {act.Nick}" : $"лечу {act.Nick} (HP {act.Percent} %)";
                _said = Status;
                c.Log.Info(revive ? $"Воскрешаю {act.Nick}: {act.SkillTitle}" : $"Лечу {act.Nick} (HP {act.Percent} %): {act.SkillTitle}");
                return true;
        }
    }

    // Подход — одна строка в лог на цель, а не каждый ход
    private void Say(BrainContext c, string what)
    {
        var key = what.Substring(0, what.LastIndexOf(',') is var i && i > 0 ? i : what.Length);
        if (key == _said)
            return;
        _said = key;
        c.Log.Info(char.ToUpper(what[0]) + what.Substring(1));
    }

    private void Drop(string me)
    {
        if (_promised is null)
            return;
        leaders.DropPromise(me, _promised);
        _promised = null;
    }

    public void OnOutcome(BrainContext context, ActionOutcome outcome)
    {
        // Итог каста пишет исполнитель; не прошёл — на следующем ходу решим заново (тот же или другой скилл)
    }

    public void Reset()
    {
        (_promised, _said, Status) = (null, null, null);
    }
}
