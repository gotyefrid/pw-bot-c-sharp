using System;
using Notes.Core.Actions;
using Notes.Core.World;

namespace Notes.Core.Brain;

/// <summary>
/// Последний отказ водителя («не дойти», «не долететь»): тот же поход (то же «к кому», так же — лётом или пешком, цель рядом с
/// отказанной — моб ходит), пока перс не сдвинулся, <see cref="DriveWalk.To"/> не повторяет <see cref="Pause"/> — отказ приходит за
/// 0,3 с, и поведение слало бы его каждый ход без паузы. Поведение, у которого есть другая цель, берёт её (<see cref="Refused"/>).
/// </summary>
public sealed class DriveRefusals
{
    /// <summary>Сколько не повторять отказанный поход.</summary>
    public static readonly TimeSpan Pause = TimeSpan.FromSeconds(10);

    // Цель ближе этого к отказанной — тот же поход; перс сдвинулся дальше Moved — снова можно, м
    private const float Near = 10f, Moved = 3f;

    private (string What, bool Air, Position Goal, Position From, string Why, DateTime Until)? _last;
    private bool _told;

    public void OnOutcome(BrainContext c, ActionOutcome outcome)
    {
        if (outcome.Action is DriveAction drive && outcome.Status is ActionStatus.Rejected or ActionStatus.Failed or ActionStatus.Timeout)
            (_last, _told) = ((drive.Options.What, drive.Options.Air is not null, drive.Goal, c.World.Host.Position, outcome.Details, c.Now + Pause), false);
    }

    /// <summary>Почему поход к <paramref name="goal"/> («к <paramref name="what"/>») сейчас не начинать; null — можно.</summary>
    /// <param name="air">Лётом (true) или пешком (false); null — любой.</param>
    public string? Refused(BrainContext c, Position goal, string what, bool? air = null)
        => _last is { } last && c.Now < last.Until && last.What == what && (air is null || air == last.Air) && last.Goal.DistanceTo(goal) <= Near
           && last.From.DistanceTo(c.World.Host.Position) <= Moved
            ? last.Why
            : null;

    /// <summary>Сказать в лог про паузу — раз на отказ.</summary>
    internal bool Tell()
    {
        var first = !_told;
        _told = true;
        return first;
    }

    public void Reset() => (_last, _told) = (null, false);
}
