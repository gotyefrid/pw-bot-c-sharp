using System;
using Notes.Core.Actions;
using Notes.Core.Logging;

namespace Notes.Core.Brain.Follow;

/// <summary>
/// «Следовать», окна NPC: окно разговора с NPC открыто дольше <see cref="OpenFor"/>, а свои дела с NPC (взять или сдать задание,
/// выучить скилл, телепорт — поведения раньше по порядку) не идут, — закрыть, как Esc. Так висят задания-сообщения, которые игра
/// выдаёт после сдачи («Позвольте заранее вас поздравить…»): закрыть — то же, что «Понятно.», задание идёт дальше (сверено в
/// игре). Ждём <see cref="OpenFor"/>, чтобы не закрыть окно, которое игра только что открыла. Ход не занимает.
/// </summary>
public sealed class FollowDialogBehavior : IBehavior
{
    private static readonly TimeSpan OpenFor = TimeSpan.FromSeconds(1);

    // Ход нам не доставался дольше этого (дело с NPC, бой) — окно считаем открытым заново
    private static readonly TimeSpan Gap = TimeSpan.FromSeconds(2);

    private DateTime _openSince;
    private DateTime _lastTick;

    public string Name => "окна NPC";
    public string? Status => null;

    public bool Tick(BrainContext c)
    {
        var skipped = c.Now - _lastTick > Gap;
        _lastTick = c.Now;
        if (c.World.NpcDialogOpen != true)
        {
            _openSince = default;
            return false;
        }

        if (_openSince == default || skipped)
            _openSince = c.Now;
        if (c.Now - _openSince < OpenFor || c.Runner.IsPending(ActionSlot.Bank))
            return false;

        if (c.Send(new NpcDialogCloseAction()) == SubmitStatus.Sent)
        {
            c.Log.Info("Закрываю окно NPC: его открыла игра, не я");
            _openSince = default;
        }

        return false;
    }

    public void OnOutcome(BrainContext c, ActionOutcome outcome)
    {
    }

    public void Reset()
    {
        _openSince = default;
        _lastTick = default;
    }
}
