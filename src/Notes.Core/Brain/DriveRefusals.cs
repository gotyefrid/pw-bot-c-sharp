using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.World;

namespace Notes.Core.Brain;

/// <summary>
/// Недавние отказы водителя («не дойти», «не долететь») и «дошёл, ближе нельзя»: тот же поход (то же «к кому», так же — лётом или
/// пешком, цель рядом с отказанной — моб ходит), пока перс не сдвинулся, <see cref="DriveWalk.To"/> не повторяет <see cref="Pause"/> —
/// отказ приходит за 0,3 с («ближе нельзя» — сразу), и поведение слало бы его каждый ход без паузы. Помнит все недавние: два
/// недостижимых моба иначе чередуются. Поведение, у которого есть другая цель, берёт её (<see cref="Refused"/>).
/// </summary>
public sealed class DriveRefusals
{
    /// <summary>Сколько не повторять отказанный поход.</summary>
    public static readonly TimeSpan Pause = TimeSpan.FromSeconds(10);

    // Цель ближе этого к отказанной — тот же поход; перс сдвинулся дальше Moved — отказы забыты, м
    private const float Near = 10f, Moved = 3f;

    // Начало причины «дошёл» у водителя, когда цель недостижима и он довёл до ближайшего места
    internal const string Nearest = "ближе нельзя";

    private sealed class Refusal(string what, bool air, Position goal, Position from, string why, DateTime until)
    {
        public readonly string What = what, Why = why;
        public readonly bool Air = air;
        public readonly Position Goal = goal, From = from;
        public readonly DateTime Until = until;
        public bool Told;
    }

    private readonly List<Refusal> _all = [];

    public void OnOutcome(BrainContext c, ActionOutcome outcome)
    {
        if (outcome.Action is DriveAction drive && (outcome.Status is ActionStatus.Rejected or ActionStatus.Failed or ActionStatus.Timeout
                                                    || outcome.Status == ActionStatus.Confirmed && outcome.Details.StartsWith(Nearest)))
        {
            Purge(c);
            _all.Add(new Refusal(drive.Options.What, drive.Options.Air is not null, drive.Goal, c.World.Host.Position, outcome.Details, c.Now + Pause));
        }
    }

    /// <summary>Почему поход к <paramref name="goal"/> («к <paramref name="what"/>») сейчас не начинать; null — можно.</summary>
    /// <param name="air">Лётом (true) или пешком (false); null — любой.</param>
    public string? Refused(BrainContext c, Position goal, string what, bool? air = null) => Find(c, goal, what, air)?.Why;

    /// <summary>Сказать в лог про паузу — раз на отказ.</summary>
    internal bool Tell(BrainContext c, Position goal, string what, bool? air = null)
    {
        if (Find(c, goal, what, air) is not { Told: false } refusal)
            return false;
        refusal.Told = true;
        return true;
    }

    private Refusal? Find(BrainContext c, Position goal, string what, bool? air)
    {
        Purge(c);
        return _all.LastOrDefault(r => r.What == what && (air is null || air == r.Air) && r.Goal.DistanceTo(goal) <= Near);
    }

    // Истёкшие и те, от места которых перс ушёл, — забыть (и в OnOutcome: отказы походов не через DriveWalk.To иначе копятся)
    private void Purge(BrainContext c)
    {
        var here = c.World.Host.Position;
        _all.RemoveAll(r => c.Now >= r.Until || r.From.DistanceTo(here) > Moved);
    }

    public void Reset() => _all.Clear();
}
