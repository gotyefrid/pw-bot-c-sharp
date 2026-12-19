using System;
using System.Linq;
using Notes.Core.Brain.Follow;

namespace Notes.Core.Brain;

/// <summary>
/// Воскрешение погибшего лекарем пати — что знает о нём мёртвый (<see cref="DeathReturnBehavior"/>): сколько ждать (настройка группы)
/// и кто воскрешает. Воскрешает тот, кто обещал на табло окна (<see cref="LeaderBoard.PromiseRevive"/>), а без обещания — живой
/// участник пати из этого окна, у которого выучен скилл воскрешения, не дальше <see cref="Range"/>: его бот может воскрешать
/// по своему ходу, а может стоять — тогда жрецом воскрешает игрок.
/// </summary>
public sealed class Revival(LeaderBoard leaders, Func<BrainContext, TimeSpan> wait)
{
    /// <summary>Дальше этого от трупа лекарь не воскрешает (и мёртвый его не ждёт), м.</summary>
    public const float Range = 150;

    /// <summary>Сколько ждать воскрешения; 0 — не ждать.</summary>
    public TimeSpan Wait(BrainContext c) => wait(c);

    /// <summary>Кто воскрешает погибшего персонажа; null — некому.</summary>
    public string? Who(BrainContext c)
    {
        var me = c.World.Host;
        if (leaders.Reviver(me.Name, c.Now) is { } promised)
            return promised;
        if (c.Skills.Revive.Count == 0)
            return null;
        foreach (var mate in c.World.Party.Members.Where(m => m.Wid != me.Wid && m.Name.Length > 0))
            if (leaders.Find(mate.Name, c.Now) is { Host.IsDead: false } w && w.Skills.Any(s => c.Skills.Revive.Contains(s.Id))
                && w.Host.Position.HorizontalDistanceTo(me.Position) <= Range)
                return mate.Name;
        return null;
    }
}
