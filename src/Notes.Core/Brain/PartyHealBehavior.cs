using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.Brain.Follow;
using Notes.Core.Logging;
using Notes.Core.Travel;

namespace Notes.Core.Brain;

/// <summary>
/// Лекарь пати: лечит и воскрешает участников своей пати по решению <see cref="PartyHeal.Decide"/> — взять в цель и скилл
/// (<see cref="MateCast"/>; прежнюю цель потом вернуть), дальше дальности — подойти автопутём (<see cref="DriveWalk.To"/>). Стоит выше боя: пока есть кого лечить,
/// ход у лечения; свой каст боя не прерывает (тело занято — ход дальше). Чужой поход (задания, бой, лут) останавливает, в воздухе —
/// зависает: вылечил — хозяин похода идёт дальше к той же цели. От NPC посреди разговора не уходит. Берётся воскресить — каждый ход обещание на табло окна (<see cref="LeaderBoard.PromiseRevive"/>): погибший его видит и ждёт, а не встаёт в городе; другой лекарь этот труп не берёт.
/// Механика общая; где лечить, решает режим (<paramref name="on"/>): сейчас — только задания в группе.
/// </summary>
/// <param name="on">Лечить сейчас: режим и обстановка (в группе с двумя и больше в заданиях).</param>
public sealed class PartyHealBehavior(LeaderBoard leaders, Func<BrainContext, bool> on) : IBehavior
{
    /// <summary>Воскрешение — подготовка 6 с: столько ждём подтверждения каста.</summary>
    public static readonly TimeSpan ReviveCastWait = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Скилл по участнику не прошёл (нет перезарядки за срок, отказ) — этот скилл по нему столько не пробуем: иначе лекарь, у
    /// которого каст по чужому не проходит, держал бы ход вечно и задания стояли. 20 с — два-три цикла лечения: задания и бой
    /// успевают сдвинуться, а случайная помеха (цель за стеной, бежит) проходит быстро — пробуем снова. Мёртвый ждёт 60 с: две попытки.
    /// </summary>
    public static readonly TimeSpan FailPause = TimeSpan.FromSeconds(20);

    /// <summary>
    /// Раненый идёт так же быстро, как лекарь: не догнали за столько — <see cref="FailPause"/> его не лечим, иначе лекарь ходил бы за
    /// ним, а не по заданию. К погибшему (стоит на месте, до <see cref="Revival.Range"/>) идём дольше.
    /// </summary>
    public static readonly TimeSpan ChaseWounded = TimeSpan.FromSeconds(10), ChaseDead = TimeSpan.FromSeconds(60);

    // Кого догоняем (или ждём, пока сами встанем) и с какого времени; каст ушёл или лечить некого — null
    private (uint Wid, bool Dead, DateTime Since)? _chase;

    private readonly MateCast _cast = new();

    // Кому обещали воскрешение (снимаем, когда передумали); последнее записанное в лог — без повторов каждый ход
    private string? _promised;
    private string? _said;
    // Скилл + WID участника, которые не прошли (скилл 0 — любой: не догнали), — до какого времени их не пробуем
    private readonly Dictionary<(int Skill, uint Wid), DateTime> _failed = [];

    public string Name => "лечение пати";
    public string? Status { get; private set; }

    public bool Tick(BrainContext c)
    {
        Status = null;
        var me = c.World.Host.Name;
        if (!on(c) || c.World.Host.IsDead)
        {
            Drop(me);
            _chase = null;
            return !c.World.Host.IsDead && _cast.Restore(c);
        }

        foreach (var gone in _failed.Where(f => f.Value <= c.Now).Select(f => f.Key).ToList())
            _failed.Remove(gone);
        var plan = PartyHeal.Decide(c.World, c.Settings.PartyHeal, c.Skills, c.Aggressor is not null, dead => leaders.Reviver(dead, c.Now),
            (skill, wid) => _failed.ContainsKey((skill, wid)) || _failed.ContainsKey((0, wid)), nick => Elsewhere(c, nick));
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
            (_said, _chase) = (null, null);
            return _cast.Restore(c);
        }

        // Подойти — потом, разговор — секунды (иначе NPC просить заново); лечить с места он не мешает
        if (act.Kind is HealKind.ApproachWounded or HealKind.ApproachDead && c.Talking || Chased(c, act))
            return _cast.Restore(c);

        switch (act.Kind)
        {
            case HealKind.ApproachWounded or HealKind.ApproachDead:
                var dead = act.Kind == HealKind.ApproachDead;
                // С земли — пешком и без телепорта: он один на мозг, и просьба к другой цели бросила бы телепорт заданий
                if (!c.Mine.OfType<DriveAction>().Any())
                    DriveWalk.StopAll(c);
                if (!DriveWalk.To(c, act.At, new DriveOptions { Tolerance = Math.Max(1, act.Range - 2), What = dead ? $"трупу {act.Nick}" : act.Nick },
                        choose: false, teleport: false))
                {
                    _chase = null;
                    return _cast.Restore(c);
                }
                Status = dead ? $"иду воскрешать {act.Nick}, {c.World.Host.Position.DistanceTo(act.At):0} м"
                    : $"иду лечить {act.Nick} (HP {act.Percent} %), {c.World.Host.Position.DistanceTo(act.At):0} м";
                Say(c, Status);
                return true;

            default:
                var revive = act.Kind == HealKind.Revive;
                var cast = new SkillAction(act.Skill, act.Wid, approach: false, $"{act.SkillTitle} → {act.Nick}", revive ? ReviveCastWait : null);
                switch (_cast.Step(c, cast, act.Nick))
                {
                    case MateCastStep.Preparing:
                        Status = $"останавливаюсь: {(revive ? "воскресить" : "лечить")} {act.Nick}";
                        return true;
                    case MateCastStep.Busy:
                        // Свой каст боя: ему нужна его цель
                        _chase = null;
                        return _cast.Restore(c);
                }
                _chase = null;
                Status = revive ? $"воскрешаю {act.Nick}" : $"лечу {act.Nick} (HP {act.Percent} %)";
                _said = Status;
                c.Log.Info(revive ? $"Воскрешаю {act.Nick}: {act.SkillTitle}" : $"Лечу {act.Nick} (HP {act.Percent} %): {act.SkillTitle}");
                return true;
        }
    }

    // Догоняем одного и того же слишком долго — пауза на него: ход у заданий
    private bool Chased(BrainContext c, HealAct act)
    {
        var dead = act.Kind is HealKind.ApproachDead or HealKind.Revive;
        if (_chase is not { } chase || chase.Wid != act.Wid || chase.Dead != dead)
        {
            _chase = (act.Wid, dead, c.Now);
            return false;
        }
        var limit = dead ? ChaseDead : ChaseWounded;
        if (c.Now - chase.Since < limit)
            return false;
        DriveWalk.Forget(c);
        (_chase, _failed[(0, act.Wid)]) = (null, c.Now + FailPause);
        c.Log.Info($"Не догнал {act.Nick} за {limit.TotalSeconds:0} с — {FailPause.TotalSeconds:0} с его не {(dead ? "воскрешаю" : "лечу")}");
        return true;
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

    // Участник на другой карте (подземелье) — по снимку его окна; чужой (не из этого окна) или карта не читается — не знаем
    private bool Elsewhere(BrainContext c, string nick)
        => c.World.Map is { } mine && leaders.Find(nick, c.Now)?.Map is { } theirs && theirs.Id != mine.Id;

    public void OnOutcome(BrainContext context, ActionOutcome outcome)
    {
        // Не прошёл — этот скилл по этому участнику на паузу: решим заново другим скиллом или по другому участнику
        if (outcome.Action is not SkillAction { TargetWid: not 0 } cast || outcome.Status is not (ActionStatus.Timeout or ActionStatus.Rejected))
            return;
        _failed[(cast.Skill, cast.TargetWid)] = context.Now + FailPause;
        context.Log.Info($"{cast.Name}: не прошло{(outcome.Details.Length > 0 ? $" ({outcome.Details})" : "")} — {FailPause.TotalSeconds:0} с этот скилл по нему не пробую");
    }

    public void Reset()
    {
        (_promised, _said, _chase, Status) = (null, null, null, null);
        _failed.Clear();
        _cast.Reset();
    }
}
