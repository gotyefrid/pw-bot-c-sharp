using System;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.Logging;

namespace Notes.Core.Brain;

/// <summary>
/// Окна NPC, которые открыла игра («Следовать», «Выполнение квестов»): окно разговора с NPC открыто дольше <see cref="OpenFor"/>, а
/// свои дела с NPC (взять или сдать задание, выучить скилл, телепорт — поведения раньше по порядку или
/// <see cref="BrainContext.InMiddle"/>) не идут. Так игра выдаёт задания-сообщения («Позвольте заранее вас поздравить…», «Отправляйтесь
/// к Портовому городу…»). В окне один вариант («Хорошо.», «Понятно.») — отвечаем им: так задание идёт дальше (выдаёт следующее);
/// вариантов несколько — наугад не отвечаем: пишем в лог и закрываем, как Esc. Варианты не читаются — закрываем (то же, что
/// «Понятно.», сверено в игре). Каждое окно (текст и варианты) — один раз. Ждём <see cref="OpenFor"/>, чтобы не тронуть окно,
/// которое игра только что открыла. Трогаем только окно, которое открылось вместе с переменой в журнале заданий (задание пришло
/// или ушло — в пределах <see cref="Together"/>): так игра выдаёт сообщение; следующие страницы того же окна — тоже. Окно, открытое
/// игроком руками (журнал тот же), не трогаем. Ход не занимает. С <c>closeOnly</c> (публичная сборка: задания только из списка) не
/// отвечает никогда — только закрывает: ответ мог бы взять чужое задание.
/// </summary>
public sealed class GameDialogBehavior(bool closeOnly = false) : IBehavior
{
    private static readonly TimeSpan OpenFor = TimeSpan.FromSeconds(1);

    // Ход нам не доставался дольше этого (дело с NPC, бой) — окно считаем открытым заново
    private static readonly TimeSpan Gap = TimeSpan.FromSeconds(2);

    // Окно и перемена журнала дальше этого друг от друга — окно не от игры
    private static readonly TimeSpan Together = TimeSpan.FromSeconds(3);

    // Пока ждёт наш ответ (до 3 с) и чуть после, ход у других, которые ждут ответа NPC («Следовать»), — это не чужое дело
    private static readonly TimeSpan OwnWait = TimeSpan.FromSeconds(5);

    private DateTime _openSince;
    private DateTime _lastTick;
    private string? _journal;
    private DateTime _journalChanged;
    // Окно (пока не закрылось) — от игры: следующие его страницы тоже наши
    private bool _fromGame;
    // Какое окно (текст и варианты) уже трогали и что сделали: 1 — ответили, 2 — закрыли (больше не трогаем)
    private string? _handled;
    private int _done;
    private DateTime _sentAt;

    public string Name => "окна NPC";
    public string? Status => null;

    public bool Tick(BrainContext c)
    {
        var skipped = c.Now - _lastTick > Gap && c.Now - _sentAt > OwnWait;
        _lastTick = c.Now;
        if (c.World.Quests is { } quests)
        {
            var journal = string.Join(",", quests.Select(q => q.Id).OrderBy(id => id));
            if (_journal is not null && journal != _journal)
                _journalChanged = c.Now;
            _journal = journal;
        }

        if (c.World.NpcDialogOpen != true || c.InMiddle is not null)
        {
            (_openSince, _fromGame, _handled, _done) = (default, false, null, 0);
            return false;
        }

        if (_openSince == default || skipped)
            (_openSince, _fromGame) = (c.Now, false);
        if (c.Now - _openSince < OpenFor || c.Runner.IsPending(ActionSlot.Bank))
            return false;
        if (!_fromGame && (_journalChanged == default || (_openSince - _journalChanged).Duration() > Together))
            return false;
        _fromGame = true;

        var talk = c.World.NpcTalk;
        var window = talk is null ? "" : talk.Text + "\n" + string.Join("\n", talk.Options);
        if (window != _handled)
            (_handled, _done) = (window, 0);
        if (_done == 2)
            return false;

        if (_done == 0 && talk is { Options.Count: 1 } && !closeOnly)
        {
            if (c.Send(new NpcDialogChooseAction(0, talk.Options[0])) == SubmitStatus.Sent)
            {
                c.Log.Info($"Окно от игры: отвечаю «{talk.Options[0]}» ({Short(talk.Text)})");
                // Следующая страница — новое окно: снова ждём OpenFor
                (_done, _openSince, _sentAt) = (1, c.Now, c.Now);
            }
            return false;
        }

        if (c.Send(new NpcDialogCloseAction()) == SubmitStatus.Sent)
        {
            c.Log.Info(_done == 1 ? "Окно от игры не ушло после ответа — закрываю"
                : talk is { Options.Count: > 1 }
                    ? $"Окно от игры, вариантов {talk.Options.Count} ({string.Join(" / ", talk.Options.Select(o => $"«{o}»"))}) — наугад не отвечаю, закрываю ({Short(talk.Text)})"
                    : "Закрываю окно NPC: его открыла игра, не я");
            (_done, _sentAt) = (2, c.Now);
        }

        return false;
    }

    internal static string Short(string text) => text.Length > 60 ? text.Substring(0, 60) + "…" : text;

    public void OnOutcome(BrainContext c, ActionOutcome outcome)
    {
    }

    public void Reset()
    {
        _openSince = default;
        _lastTick = default;
        _journal = null;
        _journalChanged = default;
        _fromGame = false;
        _handled = null;
        _done = 0;
        _sentAt = default;
    }
}
