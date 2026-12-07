using System;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.Logging;

namespace Notes.Core.Brain.Follow;

/// <summary>
/// «Следовать», окна NPC: окно разговора с NPC открыто дольше <see cref="OpenFor"/>, а свои дела с NPC (взять или сдать задание,
/// выучить скилл, телепорт — поведения раньше по порядку) не идут, — закрыть, как Esc. Так висят задания-сообщения, которые игра
/// выдаёт после сдачи («Позвольте заранее вас поздравить…»): закрыть — то же, что «Понятно.», задание идёт дальше (сверено в
/// игре). Ждём <see cref="OpenFor"/>, чтобы не закрыть окно, которое игра только что открыла. Закрываем только окно, которое
/// открылось вместе с переменой в журнале заданий (задание пришло или ушло — в пределах <see cref="Together"/>): так игра выдаёт
/// сообщение. Окно, открытое игроком руками (журнал тот же), не трогаем. Ход не занимает.
/// </summary>
public sealed class FollowDialogBehavior : IBehavior
{
    private static readonly TimeSpan OpenFor = TimeSpan.FromSeconds(1);

    // Ход нам не доставался дольше этого (дело с NPC, бой) — окно считаем открытым заново
    private static readonly TimeSpan Gap = TimeSpan.FromSeconds(2);

    // Окно и перемена журнала дальше этого друг от друга — окно не от игры
    private static readonly TimeSpan Together = TimeSpan.FromSeconds(3);

    private DateTime _openSince;
    private DateTime _lastTick;
    private string? _journal;
    private DateTime _journalChanged;

    public string Name => "окна NPC";
    public string? Status => null;

    public bool Tick(BrainContext c)
    {
        var skipped = c.Now - _lastTick > Gap;
        _lastTick = c.Now;
        if (c.World.Quests is { } quests)
        {
            var journal = string.Join(",", quests.Select(q => q.Id).OrderBy(id => id));
            if (_journal is not null && journal != _journal)
                _journalChanged = c.Now;
            _journal = journal;
        }

        if (c.World.NpcDialogOpen != true)
        {
            _openSince = default;
            return false;
        }

        if (_openSince == default || skipped)
            _openSince = c.Now;
        if (c.Now - _openSince < OpenFor || c.Runner.IsPending(ActionSlot.Bank))
            return false;
        if (_journalChanged == default || (_openSince - _journalChanged).Duration() > Together)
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
        _journal = null;
        _journalChanged = default;
    }
}
