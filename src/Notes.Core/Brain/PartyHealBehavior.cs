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
/// зависает: вылечил — хозяин похода идёт дальше к той же цели. От NPC посреди разговора не уходит, подготовку переноса (<see cref="PortalJump"/>) бросает. Берётся воскресить — каждый ход обещание на табло окна (<see cref="LeaderBoard.PromiseRevive"/>): погибший его видит и ждёт, а не встаёт в городе; другой лекарь этот труп не берёт.
/// Механика общая; где лечить, решает режим (<paramref name="on"/>): сейчас — только задания в группе.
/// </summary>
/// <param name="on">Лечить сейчас: режим и обстановка (в группе с двумя и больше в заданиях).</param>
public sealed class PartyHealBehavior(LeaderBoard leaders, Func<BrainContext, bool> on) : IBehavior
{
    /// <summary>Воскрешение — подготовка 6 с: столько ждём подтверждения каста.</summary>
    public static readonly TimeSpan ReviveCastWait = TimeSpan.FromSeconds(10);

    /// <summary>
    /// По участнику не вышло (нет перезарядки за срок, отказ, не догнали) или его уже воскрешали — столько его не трогаем, никаким
    /// скиллом: иначе лекарь, у которого каст по чужому не проходит, держал бы ход вечно и задания стояли. 20 с — два-три цикла
    /// лечения: задания и бой успевают сдвинуться, а случайная помеха (цель за стеной, бежит) проходит быстро — пробуем снова.
    /// </summary>
    public static readonly TimeSpan FailPause = TimeSpan.FromSeconds(20);

    /// <summary>
    /// Столько раз за одну смерть пробуем воскресить (мёртвый ждёт 60 с — больше и не успеть): каст прошёл, а он не встал — без бота или
    /// не принимает. Встал и погиб снова — заново.
    /// </summary>
    public const int ReviveTries = 2;

    /// <summary>
    /// Раненый идёт так же быстро, как лекарь: за столько ни одного каста — <see cref="FailPause"/> не лечим всех, за кем ходили, иначе лекарь
    /// ходил бы за ними, а не по заданию. К погибшему (стоит на месте, до <see cref="Revival.Range"/>) идём дольше.
    /// </summary>
    public static readonly TimeSpan ChaseWounded = TimeSpan.FromSeconds(10), ChaseDead = TimeSpan.FromSeconds(60);

    // Догоняем (или ждём, пока сами встанем) раненых и мёртвых: с какого времени и кого — самый раненый меняется, а счёт один; каст
    // ушёл или лечить некого — пусто
    private readonly Dictionary<bool, (DateTime Since, HashSet<uint> Wids)> _chase = [];

    private readonly MateCast _cast = new();

    // Кому обещали воскрешение (снимаем, когда передумали); последнее записанное в лог — без повторов каждый ход
    private string? _promised;
    private string? _said;
    // WID участника (мёртвый отдельно: воскрешённого сразу лечим) — до какого времени его не трогаем; сколько раз воскрешали за эту смерть
    private readonly Dictionary<(uint Wid, bool Dead), DateTime> _paused = [];
    private readonly Dictionary<uint, int> _tries = [];

    public string Name => "лечение пати";
    public string? Status { get; private set; }

    public bool Tick(BrainContext c)
    {
        Status = null;
        var me = c.World.Host.Name;
        foreach (var alive in c.World.Party.Members.Where(m => m.Hp > 0))
        {
            _paused.Remove((alive.Wid, true));
            _tries.Remove(alive.Wid);
        }
        if (!on(c) || c.World.Host.IsDead)
        {
            Drop(me);
            _chase.Clear();
            return !c.World.Host.IsDead && _cast.Restore(c);
        }

        foreach (var gone in _paused.Where(f => f.Value <= c.Now).Select(f => f.Key).ToList())
            _paused.Remove(gone);
        var plan = PartyHeal.Decide(c.World, c.Settings.PartyHeal, c.Skills, c.Aggressor is not null, dead => leaders.Reviver(dead, c.Now),
            (wid, dead) => _paused.ContainsKey((wid, dead)), nick => Elsewhere(c, nick));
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
            _chase.Clear();
            return _cast.Restore(c);
        }

        // Подойти — потом, разговор — секунды (иначе NPC просить заново); лечить с места он не мешает
        if (act.Kind is HealKind.ApproachWounded or HealKind.ApproachDead && c.Talking || Chased(c, act))
            return _cast.Restore(c);
        // Улететь в город от раненого или погибшего нельзя: перенос потом решится заново
        if (c.Teleport.Jumping)
            c.Teleport.Cancel(c, $"нужен {act.Nick}");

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
                    _chase.Clear();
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
                        _chase.Clear();
                        return _cast.Restore(c);
                    case MateCastStep.Failed:
                        Pause(c, act.Wid, revive, $"{act.Nick}: игра не приняла {act.SkillTitle}");
                        return _cast.Restore(c);
                }
                _chase.Clear();
                Status = revive ? $"воскрешаю {act.Nick}" : $"лечу {act.Nick} (HP {act.Percent} %)";
                _said = Status;
                c.Log.Info(revive ? $"Воскрешаю {act.Nick}: {act.SkillTitle}" : $"Лечу {act.Nick} (HP {act.Percent} %): {act.SkillTitle}");
                return true;
        }
    }

    // Слишком долго без каста — пауза на всех, за кем ходили: ход у заданий
    private bool Chased(BrainContext c, HealAct act)
    {
        var dead = act.Kind is HealKind.ApproachDead or HealKind.Revive;
        if (!_chase.TryGetValue(dead, out var chase))
            _chase[dead] = chase = (c.Now, []);
        chase.Wids.Add(act.Wid);
        var limit = dead ? ChaseDead : ChaseWounded;
        if (c.Now - chase.Since < limit)
            return false;
        DriveWalk.Forget(c);
        _chase.Remove(dead);
        foreach (var wid in chase.Wids)
            Pause(c, wid, dead, $"Не догнал {NickOf(c, wid)} за {limit.TotalSeconds:0} с");
        return true;
    }

    // Не вышло или уже воскрешали — участника не трогаем FailPause; мёртвого после ReviveTries раз — до следующей смерти
    private void Pause(BrainContext c, uint wid, bool dead, string why)
    {
        var tries = dead ? _tries[wid] = (_tries.TryGetValue(wid, out var was) ? was : 0) + 1 : 0;
        var over = tries >= ReviveTries;
        if (over)
            leaders.GiveUpRevive(c.World.Host.Name, NickOf(c, wid), c.Now);
        _paused[(wid, dead)] = over ? DateTime.MaxValue : c.Now + FailPause;
        c.Log.Info(over ? $"{why} — это {tries}-я попытка, больше не воскрешаю"
            : $"{why} — {FailPause.TotalSeconds:0} с его не {(dead ? "воскрешаю" : "лечу")}");
    }

    private static string NickOf(BrainContext c, uint wid)
        => wid == c.World.Host.Wid ? c.World.Host.Name : c.World.Party.Members.FirstOrDefault(m => m.Wid == wid)?.Name ?? $"0x{wid:X8}";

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
        if (outcome.Action is not SkillAction { TargetWid: not 0 } cast)
            return;
        var revive = context.Skills.Revive.Contains(cast.Skill);
        if (outcome.Status is ActionStatus.Timeout or ActionStatus.Rejected)
            Pause(context, cast.TargetWid, revive, $"{cast.Title}: не прошло{(outcome.Details.Length > 0 ? $" ({outcome.Details})" : "")}");
        // Прошло — теперь дело за погибшим: принять
        else if (revive && outcome.Status == ActionStatus.Confirmed)
            Pause(context, cast.TargetWid, true, $"{cast.Title}: прошло, жду, пока встанет");
    }

    public void Reset()
    {
        (_promised, _said, Status) = (null, null, null);
        _chase.Clear();
        _paused.Clear();
        _tries.Clear();
        _cast.Reset();
    }
}
