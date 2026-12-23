using System;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.World;

namespace Notes.Core.Brain;

/// <summary>Чем кончился ход каста по участнику пати (<see cref="MateCast.Step"/>).</summary>
public enum MateCastStep
{
    /// <summary>Останавливаюсь, стою или беру участника в цель — ход занят, звать снова.</summary>
    Preparing,
    /// <summary>Каст ушёл: итог придёт хозяину, как у любого действия.</summary>
    Sent,
    /// <summary>Тело занято другим (каст боя, копание) — ход свободен.</summary>
    Busy,
    /// <summary>Игра не приняла вызов (цель или скилл): сразу снова — то же самое, хозяин ставит паузу на участника.</summary>
    Failed,
}

/// <summary>
/// Каст по участнику пати или по себе посреди любого дела: остановить поход, чей бы он ни был (в воздухе — зависнуть), постоять
/// <see cref="Stand"/>, взять участника в цель, скилл. Без цели сервер каст по чужому молча не принимает: ни каста, ни перезарядки
/// (проверено в игре на 1.4.6, с земли и с воздуха). По себе и без цели (WID 0) — не нужна. Дело сделано — <see cref="Restore"/> вернёт прежнюю цель,
/// хозяин похода сам пойдёт дальше. Один на поведение.
/// </summary>
public sealed class MateCast
{
    /// <summary>Встал — столько до каста: «стоять» доходит до сервера позже и каст бы отменило (как у копания).</summary>
    public static readonly TimeSpan Stand = TimeSpan.FromSeconds(0.6);

    // Кого взяли в цель; кто был в ней до того (0 — никого)
    private uint _mate, _before;

    public MateCastStep Step(BrainContext c, SkillAction cast, string nick)
    {
        var stopped = DriveWalk.StopAll(c);
        // Копание каст прерывает (исполнитель), остальное — ждём: сменить цель посреди каста боя — сорвать его
        var digging = c.Runner.BodyAction is GatherAction || c.World.Host.Gather is { Active: true };
        if (!digging && c.Runner.BodyBusy(c.World) is not null)
            return MateCastStep.Busy;
        var target = c.World.Host.TargetWid;
        if (cast.TargetWid != 0 && cast.TargetWid != c.World.Host.Wid && target != cast.TargetWid)
        {
            if (_mate == 0 || target != _mate)
                _before = target;
            _mate = cast.TargetWid;
            return c.Send(new SelectPlayerAction(cast.TargetWid, nick)) == SubmitStatus.Failed ? MateCastStep.Failed : MateCastStep.Preparing;
        }
        if (stopped || !digging && c.Standing < Stand)
            return MateCastStep.Preparing;
        return c.Send(cast) switch
        {
            SubmitStatus.Sent => MateCastStep.Sent,
            SubmitStatus.Failed => MateCastStep.Failed,
            _ => digging ? MateCastStep.Preparing : MateCastStep.Busy,
        };
    }

    /// <summary>
    /// Кастовать больше нечего — вернуть цель, что была до нас: живого моба — в цель (бой продолжается с ним же), иначе — снять. true —
    /// ход занят. Цель уже сменил кто-то другой — не трогаем.
    /// </summary>
    public bool Restore(BrainContext c)
    {
        if (_mate == 0)
            return false;
        // Ещё берём в цель — дождаться, иначе участник в ней и останется
        if (c.Mine.OfType<SelectPlayerAction>().Any())
            return true;
        var (mate, before) = (_mate, _before);
        Reset();
        if (c.World.Host.TargetWid != mate)
            return false;
        return c.Submit(c.World.Mobs.FirstOrDefault(m => m.Wid == before && !m.IsDead) is { } mob ? new SelectTargetAction(mob) : new UnselectAction());
    }

    public void Reset() => (_mate, _before) = (0, 0);
}
