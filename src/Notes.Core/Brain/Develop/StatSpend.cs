using System;
using System.Threading.Tasks;
using Notes.Core.Actions;
using Notes.Core.Logging;
using Notes.Core.Session;
using Notes.Core.World;

namespace Notes.Core.Brain.Develop;

/// <summary>
/// Кнопка «Вложить сейчас» карточки «Развитие»: вкладывает то же, что вложил бы бот (<see cref="StatStep"/>), и при стоящем боте, и при
/// выключенной галочке. Нажать можно всегда: нельзя или нечего — «Ничего не изменилось» с причиной. Всё — в потоке окна, кроме самой отправки.
/// </summary>
public sealed class StatSpend(ILogger log)
{
    private readonly StatSteady _steady = new();
    private StatStep? _step;
    private WorldState? _world;
    private string? _nick;
    // Нажали (в том числе ещё висит вопрос); очки уже отправляем
    private bool _busy, _sending;
    // Характеристики ещё не устоялись — ждём снимка, где устоялись
    private TaskCompletionSource<bool>? _settling;
    private static readonly TimeSpan SettleLimit = TimeSpan.FromSeconds(15);
    private StatHold? _hold;

    private enum Outcome { Done, Nothing, Failed }

    // Чем кончилось, когда и при каких уровне и очках
    private (string Text, Outcome Outcome, DateTime Time, (int Level, int? Points) At)? _result;
    private static readonly TimeSpan DoneShown = TimeSpan.FromMinutes(1);

    /// <summary>Строка у кнопки: что вложу, почему нечего или чем кончилось.</summary>
    public DevelopNote Note { get; private set; } = NoHost;

    private static readonly DevelopNote NoHost = new("Вложить очки можно, когда персонаж в игре", DevelopNoteKind.Idle);

    /// <summary>Каждый снимок и правка настроек.</summary>
    /// <param name="world">Снимок персонажа, чьи это настройки; null — не в мире.</param>
    /// <param name="hold">Отправленное без ответа (<see cref="StatHold"/>) — то же, что у бота.</param>
    public void Look(WorldState? world, Func<WorldState, StatStep> step, StatHold? hold = null)
    {
        (_world, _hold) = (world, hold);
        _step = null;
        if (world is not null)
        {
            if (world.Host.Name != _nick)
                (_nick, _result) = (world.Host.Name, null);
            _steady.Look(world);
            _step = step(world);
        }
        if (world is null || _steady.Wait(world.Time) is null)
            _settling?.TrySetResult(true);
        Show();
    }

    // Почему вкладывать нельзя или нечего; null — есть что вложить
    private DevelopNote? Why()
        => _world is not { } w ? NoHost
            : w.Host.IsDead ? StatStep.Wait("персонаж погиб — нажмите, когда встанет")
            : StatStep.Unready(w)
              ?? (TargetSelector.Aggressor(w) is not null ? StatStep.Wait("идёт бой — нажмите, когда закончится") : StatStep.Busy(w, fight: false))
              ?? (_hold?.Why(w) is { } held ? StatStep.Wait(held) : null)
              // Расчёт не сошёлся — вещь могли сменить только что
              ?? (_step!.Refused is not null ? _steady.Wait(w.Time) : null) ?? (_step.Add is null ? _step.Note : null);

    private void Show()
    {
        var why = Why();
        // Удача на виду минуту, если нет ничего важнее; «ничего» — пока причина в силе, но не дольше; неудача — пока персонаж прежний
        if (_result is { } last && (last.Outcome == Outcome.Done
                ? why is null || _world is null || why.Kind == DevelopNoteKind.Problem || Old(last.Time)
                : last.At != At || last.Outcome == Outcome.Nothing && (why is null || Old(last.Time))))
            _result = null;
        var next = why ?? new DevelopNote($"Сейчас вложу: {StatBuild.Text(_step!.Add!)}{_step.Why}", DevelopNoteKind.Waiting);
        Note = _settling is not null ? new DevelopNote("Жду пару секунд, пока характеристики устоятся", DevelopNoteKind.Doing)
            : _sending ? new DevelopNote("Вкладываю…", DevelopNoteKind.Doing)
            : _result is not { } r ? next
            : r.Outcome switch
            {
                Outcome.Done => new DevelopNote(r.Text, DevelopNoteKind.Doing),
                // Причина — нынешняя; прошлые очки ещё могут уйти — «ничего не изменилось» не обещаем
                Outcome.Nothing => new DevelopNote(_world is { } w && _hold?.Why(w) is not null ? next.Text : Nothing(next.Text), DevelopNoteKind.Waiting),
                // И что дальше: когда можно снова и сколько вложу
                _ => new DevelopNote($"{r.Text}. {next.Text}", DevelopNoteKind.Problem),
            };
    }

    private bool Old(DateTime at) => _world is { } w && w.Time - at > DoneShown;

    private void End(string text, Outcome outcome) => _result = (text, outcome, _world?.Time ?? default, At);

    private static string Nothing(string why)
    {
        const string no = "Не вкладываю: ";
        return "Ничего не изменилось" + (why.StartsWith(no, StringComparison.Ordinal) ? ": " + why.Substring(no.Length) : ". " + why);
    }

    private (int, int?) At => (_world?.Host.Level ?? 0, _world?.Host.StatPoints);

    /// <summary>Нажали.</summary>
    /// <param name="confirm">Спросить игрока; null — уже согласился (галочка «Вкладывать очки сам» включена).</param>
    /// <param name="send">Вложить столько, если персонаж всё ещё такой, как в снимке.</param>
    /// <param name="shown">Состояние сменилось — перерисовать.</param>
    public async Task Press(Func<string, bool>? confirm, Func<HostStats, WorldState, Task<AgentResult>> send, Action shown)
    {
        // Прошлое нажатие ещё не кончилось — второй раз не шлём
        if (_busy)
            return;
        var nick = _nick;
        (_busy, _result) = (true, null);
        try
        {
            // Числа только что сменились или прошлые очки ушли, а снимок ещё прежний — сначала дождаться верных
            if (_world is { } seen && _steady.Wait(seen.Time) is not null
                && (Why() is null || _hold?.Why(seen) is not null || _step!.Refused is not null))
            {
                // Продолжение — не внутри Look
                _settling = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                Show();
                shown();
                await Task.WhenAny(_settling.Task, Task.Delay(SettleLimit));
                _settling = null;
            }
            if (Why() is not null)
            {
                End("", Outcome.Nothing);
                return;
            }
            var (add, why) = (_step!.Add!, _step.Why);
            var text = StatBuild.Text(add);
            var same = _nick == nick;
            if (same && _steady.Wait(_world!.Time) is null)
            {
                if (confirm?.Invoke(StatQuestions.Now(add, why)) == false)
                    return;
                // Пока отвечали, снимки шли: согласие было на другие числа
                same = _nick == nick && _step?.Add == add;
            }
            if (!same || _world is not { } world || _steady.Wait(world.Time) is not null)
            {
                End(Nothing("Не вкладываю: персонаж или его характеристики за это время сменились — нажмите ещё раз"), Outcome.Failed);
                return;
            }
            // Пока ждём ответа, вкладка может отключиться — _hold станет другим
            var hold = _hold;
            _sending = true;
            Show();
            shown();
            AgentResult result;
            try
            {
                result = await send(add, world);
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                result = new AgentResult(false, e.Message);
            }
            if (result.Ok)
                log.Info($"Вложено кнопкой: {text}{why}");
            else
                log.Warning($"Кнопкой очки вложить не вышло ({text}): {result.Text}");
            // Персонажа за это время сменили — итог не про него
            if (_nick != nick)
                return;
            // Ушли ли очки, помнит StatHold: не ушли — точно ничего не изменилось
            if (result.Ok)
                End($"Вложено: {text}", Outcome.Done);
            else
                End(hold?.Why(world) is null ? Nothing("Не вкладываю: " + result.Text) : $"Очки вложить не вышло: {result.Text}", Outcome.Failed);
            // Снимок в окне ещё может быть прежним: следующее нажатие сначала дождётся нового
            _steady.Reset();
        }
        finally
        {
            _busy = _sending = false;
            _settling = null;
            Show();
            shown();
        }
    }
}

/// <summary>
/// «Вложить сейчас» у работающего бота: очки уходят через его же исполнитель, поэтому с собственным вложением бота
/// (<see cref="DevelopBehavior"/>) не встречаются. Во всех режимах, хода не занимает.
/// </summary>
public sealed class StatOrderBehavior : IBehavior
{
    private readonly object _lock = new();
    private (AddStatsAction Action, TaskCompletionSource<AgentResult> Done)? _order;
    private bool _sent;
    // Чего ждёт неотправленное
    private string? _waits;

    public string Name => "очки по кнопке";
    public string? Status => null;

    /// <summary>Вложить на ближайшем ходу; итог — когда игра ответит.</summary>
    public Task<AgentResult> Order(AddStatsAction action)
    {
        lock (_lock)
        {
            if (_order is not null)
                return Task.FromResult(new AgentResult(false, "прошлое нажатие ещё не кончилось"));
            // Продолжение окна не должно идти внутри хода мозга
            var done = new TaskCompletionSource<AgentResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            (_order, _sent, _waits) = ((action, done), false, null);
            return done.Task;
        }
    }

    /// <summary>Больше не ждать: неотправленное не уйдёт.</summary>
    public void Cancel(string why)
    {
        lock (_lock)
            End(new AgentResult(false, _sent ? "игра не ответила" : _waits ?? why));
    }

    public bool Tick(BrainContext c)
    {
        lock (_lock)
        {
            if (_order is not { } order || _sent)
                return false;
            _waits = c.Aggressor is not null || c.Fight.Busy ? "идёт бой" : c.World.NpcDialogOpen == true ? "открыт разговор с NPC"
                : c.InMiddle is { } busy ? $"бот занят: {busy}" : null;
            // Место занято (бот вкладывает сам) — на следующем ходу; отказ — в OnOutcome
            if (_waits is null)
                _sent = c.Send(order.Action) == SubmitStatus.Sent;
            return false;
        }
    }

    public void OnOutcome(BrainContext c, ActionOutcome outcome)
    {
        lock (_lock)
        {
            if (_order is { } order && ReferenceEquals(order.Action, outcome.Action))
                End(new AgentResult(outcome.Status == ActionStatus.Confirmed, outcome.Details));
        }
    }

    private void End(AgentResult result)
    {
        _order?.Done.TrySetResult(result);
        (_order, _sent) = (null, false);
    }

    public void Reset() => Cancel("бот остановлен, пока вкладывал");
}
