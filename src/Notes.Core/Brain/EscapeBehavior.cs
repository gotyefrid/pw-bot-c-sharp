using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.Logging;
using Notes.Core.Profiles;
using Notes.Core.World;

namespace Notes.Core.Brain;

/// <summary>
/// Обход ресурсов: напал опасный моб (<see cref="DangerZones.Flee"/>; с «Не драться» — любой) — не драться, а уйти вверх: отозвать пета, взлететь (если на
/// земле) и подниматься шагами по <see cref="ClimbStep"/> над своим местом, пока моб бьёт; перестал бить — висим. Отагр видим
/// сразу: моб «возвращается» (<see cref="NpcInfo.Returning"/>) или сбросил цель — тогда обход возвращается на последнюю
/// посещённую точку (моб, скорее всего, отошёл — ресурс мог освободиться). Цель у моба может застрять на нас (клиент не получил
/// отагр) — не бьёт <see cref="StaleAfter"/> — считаем отставшим и не трогаем его, пока снова не ударит.
/// Не вышло (полётника нет, полёта нет, моб всё бьёт через <see cref="GiveUpAfter"/>, поднялись на <see cref="MaxClimb"/>) — всё равно не
/// дерёмся (бой опасных не трогает), а бросаем точку и уходим к следующей. Стоит сразу после выживания: банки пьём и при подъёме.
/// Толпа: на перса и пета напали сразу больше <see cref="DangerZones.MaxCrowd"/> мобов (любых) — так же уходим вверх, пока не отстанут
/// все (не «пока их не станет двое»); потом — на точку, а там ресурс проверяется заново (толпа у него — пропустим).
/// </summary>
public sealed class EscapeBehavior(RouteBehavior route) : IBehavior
{
    private const float ClimbStep = 10f;
    private const float MaxClimb = 200f;
    private static readonly TimeSpan GiveUpAfter = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(30);
    // Ударил недавно — значит, всё ещё бьёт (между ударами моб «стоит» или «идёт»)
    private static readonly TimeSpan HitMemory = TimeSpan.FromSeconds(3);
    // Состояние «бьёт / кастует» у моба залипает, пока его цель — мы (клиент не узнал об отагре): дальше этого (по прямой, с
    // высотой) по состоянию не верим — иначе поднимались до потолка, хотя ударов давно нет. Настоящий удар с уроном — верим всегда
    private const float StateHitReach = 30f;

    private NpcInfo? _from;
    // Уходим от толпы: ждём, пока отстанут все напавшие
    private bool _crowd;
    private DateTime _since;
    private DateTime _lastHit;
    private float _startHeight;
    private bool _recallTried;
    // Уйти вверх не вышло — бросили точку, этого моба больше не обходим вверх, пока не отстанет
    private bool _gaveUp;
    private MoveAction? _climb;
    // Свой взлёт: по его итогу (не по чужому взлёту маршрута) решаем, уходить или драться
    private FlyAction? _fly;

    public string Name => "уход";
    public string? Status { get; private set; }

    public bool Tick(BrainContext c)
    {
        Status = null;
        var w = c.World;
        var crowdStarts = !_crowd && Attackers(c).Count > DangerZones.MaxCrowd;
        if (crowdStarts)
            _crowd = true;
        var threat = Threat(c);
        if (threat is null)
        {
            if (_from is { } was)
                Shaken(c, was, _crowd ? "все" : w.Npcs.FirstOrDefault(n => n.Wid == was.Wid) is { } now
                    ? now.Returning ? "возвращается" : "бросил цель"
                    : "пропал из виду");
            return false;
        }

        if (_from is null || crowdStarts || !_crowd && _from.Wid != threat.Wid && !_gaveUp)
        {
            (_from, _since, _lastHit, _startHeight, _recallTried, _gaveUp, _climb, _fly) = (threat, c.Now, c.Now, w.Host.Position.Height, false, false, null, null);
            c.Fight.Abort();
            var attackers = Attackers(c);
            c.Log.Warning(_crowd
                ? $"Напали сразу {attackers.Count} моба ({string.Join(", ", attackers.Select(m => m.Name))}) — улетаю вверх, пока не отстанут все"
                : DangerZones.IsDangerous(threat, c.Settings.Route)
                    ? $"Напал опасный {threat.Name} (ур. {threat.Level}) — улетаю вверх"
                    : $"Напал {threat.Name} (ур. {threat.Level}), «Не драться» — улетаю вверх");
        }

        if (_gaveUp)
            return false;

        if (_crowd ? Attackers(c).Any(m => Hits(w, m)) : Hits(w, threat))
            _lastHit = c.Now;
        var climbed = w.Host.Position.Height - _startHeight;
        if (w.Host.Flying is null)
            return GiveUp(c, "не знаем, летит ли персонаж");
        // Без полётника «Полёт» не жмём: клиент молча ничего не делает, а моб бьёт 5 с, пока ждём взлёта
        if (w.Host.Flying == false && w.HasFlyer == false)
            return GiveUp(c, "полётника нет");
        if (climbed >= MaxClimb)
            return GiveUp(c, $"поднялись на {climbed:0} м");
        if (c.Now - _since > GiveUpAfter && c.Now - _lastHit < HitMemory)
            return GiveUp(c, $"бьёт {GiveUpAfter.TotalSeconds:0} с");
        if (c.Now - _lastHit > StaleAfter)
        {
            // Цель застряла на нас (клиент не узнал об отагре), а моб давно не бьёт — отстал (толпа — все разом)
            foreach (var mob in _crowd ? Attackers(c) : [threat])
                c.Fight.Shaken.Add(mob.Wid);
            Shaken(c, threat, $"не бьёт {StaleAfter.TotalSeconds:0} с");
            return false;
        }

        // Пет не должен остаться драться один
        if (w.Pet is { IsSummoned: true } && c.Runner.Capabilities.Has(Capability.RecallPet) && !_recallTried)
        {
            Status = "отзываю пета";
            var recall = c.Send(new RecallPetAction { Priority = ActionPriority.Urgent });
            _recallTried = recall is not SubmitStatus.Busy;
            if (recall is SubmitStatus.Sent or SubmitStatus.AlreadyPending)
                return true;
        }

        if (w.Host.Flying == false)
        {
            Status = $"взлетаю — напал {threat.Name}";
            var fly = new FlyAction(up: true) { Priority = ActionPriority.Urgent };
            var takeoff = c.Send(fly);
            // Свой — и ушедший, и не отправленный (его отказ тоже придёт в OnOutcome); «уже ждёт» — это прежний свой или взлёт
            // маршрута (второй раз «Полёт» не жмём: он бы взлёт отменил)
            if (takeoff is SubmitStatus.Sent or SubmitStatus.Failed)
                _fly = fly;
            return takeoff is SubmitStatus.Sent or SubmitStatus.AlreadyPending;
        }

        if (_climb is not null && c.Mine.Contains(_climb))
        {
            Status = $"ухожу вверх от {threat.Name}, +{climbed:0} м";
            return true;
        }

        // Бьёт (или только что бил) — выше; не бьёт — висим, ждём отагра
        if (c.Now - _lastHit >= HitMemory)
        {
            Status = $"вишу на +{climbed:0} м — жду, пока {threat.Name} отстанет";
            return true;
        }

        var p = w.Host.Position;
        _climb = new MoveAction(new Position(p.X, p.Height + ClimbStep, p.Y), 2f, fly: true) { Priority = ActionPriority.Urgent };
        Status = $"ухожу вверх от {threat.Name}, +{climbed:0} м";
        var sent = c.Replace(_climb);
        return sent is SubmitStatus.Sent or SubmitStatus.AlreadyPending;
    }

    // Бьёт: его удар с уроном по персу или пету в списке ударов игры — или он «бьёт / кастует» и близко
    private static bool Hits(WorldState w, NpcInfo mob)
    {
        var pet = w.Pet?.ActiveWid ?? 0;
        return w.Attacks.Any(a => a.AttackerWid == mob.Wid
                                  && a.Hits.Any(h => h.Damage > 0 && (h.TargetWid == w.Host.Wid || pet != 0 && h.TargetWid == pet)))
               || mob.State is NpcState.Attacking or NpcState.Casting && mob.Offset.Direct <= StateHitReach;
    }

    // Опасный моб бьёт перса или пета: не возвращается (тот уже не наш), не «отставший» с застрявшей целью — пока снова не ударит
    private NpcInfo? Threat(BrainContext c)
    {
        var w = c.World;
        var petWid = w.Pet?.ActiveWid ?? 0;
        foreach (var back in w.Mobs.Where(m => c.Fight.Shaken.Contains(m.Wid) && (Hits(w, m) || m.TargetWid != w.Host.Wid && m.TargetWid != petWid)).ToList())
            c.Fight.Shaken.Remove(back.Wid);
        return Attackers(c)
            .Where(m => _crowd || DangerZones.Flee(m, c.Settings.Route))
            .OrderBy(m => m.Offset.Horizontal)
            .FirstOrDefault();
    }

    // Кто сейчас нападает на перса или пета (кроме отставших с застрявшей целью)
    private List<NpcInfo> Attackers(BrainContext c)
        => c.World.Mobs.Where(m => c.World.AttacksUs(m) && !c.Fight.Shaken.Contains(m.Wid)).ToList();

    // Отстал — недолетевший подъём забываем (держал бы тело) и снова к последней посещённой точке
    private void Shaken(BrainContext c, NpcInfo mob, string how)
    {
        // Отставшего бой больше не берёт — а мог взять раньше: бой с ним обрываем, цель с него снимаем
        var fight = c.Fight;
        if (fight.Phase == FightPhase.Fighting && fight.Shaken.Contains(fight.Mob))
            fight.Abort();
        if (fight.Shaken.Contains(c.World.Host.TargetWid))
            c.Submit(new UnselectAction());

        // Точку у него уже бросили — назад к ней не возвращаемся, обход идёт дальше
        if (_gaveUp)
        {
            c.Log.Info(_crowd ? $"Мобы отстали ({how})" : $"{mob.Name} отстал ({how})");
            Forget();
            return;
        }

        c.Log.Info($"{(_crowd ? "Мобы отстали" : $"{mob.Name} отстал")} ({how}) на высоте +{c.World.Host.Position.Height - _startHeight:0} м — возвращаюсь на точку");
        if (_climb is not null)
            c.Forget(_climb);
        route.BackToLastVisited(c);
        Forget();
    }

    private bool GiveUp(BrainContext c, string why)
    {
        _gaveUp = true;
        c.Log.Warning($"Не ушёл вверх от {(_crowd ? "толпы" : _from!.Name)} ({why}) — не дерусь, ухожу к следующей точке");
        if (_climb is not null)
            c.Forget(_climb);
        c.Fight.Abort();
        route.Skip(c, _crowd ? "напала толпа" : $"напал {_from!.Name}");
        return false;
    }

    public void OnOutcome(BrainContext c, ActionOutcome outcome)
    {
        if (_from is null || _gaveUp)
            return;
        // Только свои действия: взлёт маршрута — не наш. Взлёт не вышел — значит, бой. Без полётника клиент на кнопку
        // «Полёт» молча ничего не делает: вызов проходит, а взлёта нет — итог «нет подтверждения» за 5 с, не «не отправлено»
        if (outcome.Action == _fly && outcome.Status is ActionStatus.Failed or ActionStatus.Rejected or ActionStatus.Timeout)
            GiveUp(c, outcome.Details);
        // Подъём не отправился (не в воздухе, нельзя лететь в точку)
        else if (outcome.Action == _climb && outcome.Status == ActionStatus.Failed)
            GiveUp(c, outcome.Details);
    }

    private void Forget()
    {
        _from = null;
        _crowd = false;
        _gaveUp = false;
        _climb = null;
        _fly = null;
    }

    public void Reset()
    {
        Forget();
        Status = null;
    }
}
