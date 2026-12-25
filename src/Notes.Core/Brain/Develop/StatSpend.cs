using System;
using System.Threading.Tasks;
using Notes.Core.Actions;
using Notes.Core.Logging;
using Notes.Core.Session;
using Notes.Core.World;

namespace Notes.Core.Brain.Develop;

/// <summary>
/// Кнопка «Вложить сейчас» карточки «Развитие»: вкладывает то же, что вложил бы бот (<see cref="StatStep"/>), и при стоящем боте, и при
/// выключенной галочке. Всё — в потоке окна, кроме самой отправки.
/// </summary>
public sealed class StatSpend(ILogger log)
{
    private readonly StatSteady _steady = new();
    private StatStep? _step;
    private WorldState? _world;
    private string? _nick;
    // Нажали (в том числе ещё висит вопрос); очки уже отправляем
    private bool _busy, _sending;
    // Нажали, а характеристики ещё не устоялись — ждём снимка, где устоялись
    private TaskCompletionSource<bool>? _settling;
    private static readonly TimeSpan SettleLimit = TimeSpan.FromSeconds(15);
    // Только что отправили: снимок в окне ещё может быть прежним, со старыми числами кнопку не включать
    private bool _justSent;
    private StatHold? _hold;
    // Чем кончилось, когда и при каких уровне и очках
    private (string Text, bool Ok, DateTime Time, (int Level, int? Points) At)? _result;
    private static readonly TimeSpan DoneShown = TimeSpan.FromMinutes(1);

    /// <summary>Кнопку можно нажать: есть что вложить и расчёт верен.</summary>
    public bool Ready { get; private set; }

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
        {
            _justSent = false;
            _settling?.TrySetResult(true);
        }
        Show();
    }

    private void Show()
    {
        var why = _world is not { } w ? NoHost
            : w.Host.IsDead ? new DevelopNote("Персонаж погиб — очки вложу, когда встанет", DevelopNoteKind.Waiting)
            : StatStep.Unready(w) ?? StatStep.Busy(w, TargetSelector.Aggressor(w) is not null)
              ?? (_hold?.Why(w) is { } held ? StatStep.Wait(held) : null)
              // Есть что вложить — кнопка живая, устояться ждём после нажатия; расчёт не сошёлся — вещь могли сменить только что
              ?? (_justSent || _step!.Refused is not null ? _steady.Wait(w.Time) : null) ?? (_step!.Add is null ? _step.Note : null);
        Ready = !_busy && why is null;
        // Удача на виду минуту, если нет ничего важнее; неудача — пока персонаж прежний
        if (_result is { } last && _world is { } now
            && (last.Ok ? Ready || why?.Kind == DevelopNoteKind.Problem || now.Time - last.Time > DoneShown : last.At != At))
            _result = null;
        var next = why ?? new DevelopNote($"Сейчас вложу: {StatBuild.Text(_step!.Add!)}{_step.Why}", DevelopNoteKind.Waiting);
        // После неудачи — и что дальше: когда можно снова и сколько вложу
        Note = _settling is not null ? new DevelopNote("Сейчас вложу — жду пару секунд, пока характеристики устоятся", DevelopNoteKind.Doing)
            : _sending ? new DevelopNote("Вкладываю…", DevelopNoteKind.Doing)
            : _world is null || _result is not { } r ? next
            : r.Ok ? new DevelopNote(r.Text, DevelopNoteKind.Doing) : new DevelopNote($"{r.Text}. {next.Text}", DevelopNoteKind.Problem);
    }

    private (int, int?) At => (_world?.Host.Level ?? 0, _world?.Host.StatPoints);

    /// <summary>Нажали.</summary>
    /// <param name="confirm">Спросить игрока; null — уже согласился (галочка «Вкладывать очки сам» включена).</param>
    /// <param name="send">Вложить столько, если персонаж всё ещё такой, как в снимке.</param>
    /// <param name="shown">Состояние сменилось — перерисовать.</param>
    public async Task Press(Func<string, bool>? confirm, Func<HostStats, WorldState, Task<AgentResult>> send, Action shown)
    {
        if (!Ready || _step?.Add is not { } add)
            return;
        var (nick, why, text) = (_nick, _step.Why, StatBuild.Text(add));
        _busy = true;
        try
        {
            if (confirm?.Invoke(StatQuestions.Now(add, why)) == false)
                return;
            if (_world is { } seen && _steady.Wait(seen.Time) is not null)
            {
                // Продолжение — не внутри Look
                _settling = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                Show();
                shown();
                await Task.WhenAny(_settling.Task, Task.Delay(SettleLimit));
                _settling = null;
            }
            // Пока отвечали и ждали, снимки шли: согласие было на другие числа
            if (_nick != nick || _world is not { } world || _step?.Add != add || _steady.Wait(world.Time) is not null)
            {
                _result = ("Очки не вложены: персонаж или его характеристики за это время сменились — нажмите ещё раз", false, _world?.Time ?? default, At);
                return;
            }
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
            _result = (result.Ok ? $"Вложено: {text}" : $"Очки вложить не вышло: {result.Text}", result.Ok, world.Time, At);
            _steady.Reset();
            _justSent = true;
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
