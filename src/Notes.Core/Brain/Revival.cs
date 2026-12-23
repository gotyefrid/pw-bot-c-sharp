using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Brain.Follow;
using Notes.Core.Brain.Team;

namespace Notes.Core.Brain;

/// <summary>
/// Воскрешение погибшего лекарем пати — что знает о нём мёртвый (<see cref="DeathReturnBehavior"/>): сколько ждать (настройка группы)
/// и кто воскрешает. Воскрешает тот, кто обещал на табло окна (<see cref="LeaderBoard.PromiseRevive"/>), а без обещания — живой
/// участник пати из этого окна на той же карте, у которого выучен скилл воскрешения, не дальше <see cref="Range"/>. Его бот в заданиях
/// говорит «Воскрешать» выключено (<see cref="QuestFacts.Revives"/>) или сдался (<see cref="LeaderBoard.GiveUpRevive"/>) — не ждём; бот молчит (стоит, другой режим) — жрецом может
/// воскрешать игрок, ждём.
/// </summary>
public sealed class Revival(LeaderBoard leaders, TeamBoard team, Func<BrainContext, TimeSpan> wait)
{
    /// <summary>Дальше этого от трупа лекарь не воскрешает (и мёртвый его не ждёт), м.</summary>
    public const float Range = 150;

    /// <summary>Сколько ждать воскрешения; 0 — не ждать.</summary>
    public TimeSpan Wait(BrainContext c) => wait(c);

    /// <summary>Кто воскрешает погибшего персонажа; null — некому.</summary>
    public string? Who(BrainContext c)
    {
        // Обещание живёт ещё 5 с после последнего: лекарь за это время мог погибнуть или выключить «Воскрешать»
        if (leaders.Reviver(c.World.Host.Name, c.Now) is { } promised && Can(c, promised) != false)
            return promised;
        return Mates(c).FirstOrDefault(nick => Can(c, nick) == true);
    }

    /// <summary>Про каждого в пати известно, что он не воскресит: ждать, не возьмётся ли кто, незачем. Пати не видно — не знаем.</summary>
    public bool Nobody(BrainContext c)
    {
        var mates = Mates(c);
        return mates.Count > 0 && mates.All(nick => Can(c, nick) == false);
    }

    private static List<string> Mates(BrainContext c)
        => c.World.Party.Members.Where(m => m.Wid != c.World.Host.Wid && m.Name.Length > 0).Select(m => m.Name).ToList();

    // Может ли воскресить сейчас; null — не знаем: он не в этом окне (или отключён), скиллы не прочитаны
    private bool? Can(BrainContext c, string nick)
    {
        if (leaders.Find(nick, c.Now) is not { } w)
            return null;
        var me = c.World;
        if (w.Host.IsDead || w.Map is { } his && me.Map is { } mine && his.Id != mine.Id
            || w.Host.Position.HorizontalDistanceTo(me.Host.Position) > Range
            || team.Of([nick], c.Now).Any(f => f.Revives == false || leaders.GaveUpRevive(nick, me.Host.Name, c.Now)))
            return false;
        return w.Skills.Count == 0 ? null : w.Skills.Any(s => c.Skills.Revive.Contains(s.Id));
    }
}
