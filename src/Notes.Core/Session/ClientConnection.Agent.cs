using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using Notes.Core.Actions;
using Notes.Core.Calls;
using Notes.Core.GameFiles;
using Notes.Core.Navigation;
using Notes.Core.World;

namespace Notes.Core.Session;

/// <summary>Чем кончилось действие агента: подтвердили ли снимки, что сработало, и подробности.</summary>
public sealed record AgentResult(bool Ok, string Text);

/// <summary>
/// Руки агента (команды извне — tools/Notes.Mcp): одно действие в игру с проверкой результата, путь нашим умным путём. Только
/// пока бот на этом клиенте стоит — иначе агент и бот дёргали бы перса наперебой. Свои вызовы на время действия, как у Probe.
/// Звать не из потока окна: ждут ответа игры секундами.
/// </summary>
public sealed partial class ClientConnection
{
    private readonly object _agentGate = new();
    // Справочник мест читается секунды — свой замок: не ждать, пока агент идёт
    private readonly object _guideGate = new();
    private GuidePoints? _guide;

    /// <summary>Последний снимок мира (раз в 250 мс); null — ещё не читали.</summary>
    public WorldState? LastWorld => _lastWorld;

    /// <summary>Места мобов, NPC и ресурсов по tid (файл клиента поверх справочника бота) — читаются при первом вопросе.</summary>
    public GuidePoints Guide
    {
        get
        {
            lock (_guideGate)
                return _guide ??= LoadQuestGuide().Points;
        }
    }

    /// <summary>Действие в игру и ожидание подтверждения по снимкам (у действия свой срок).</summary>
    public AgentResult Act(GameAction action)
    {
        lock (_agentGate)
        {
            if (Refusal() is { } refused)
                return refused;

            var read = AgentReader();
            using var calls = GameCalls.Open(_game, _roots, _profile, CallTransport.Window, out var problem);
            if (calls is null)
                return new AgentResult(false, $"вызовы не подключились: {problem}");

            var runner = new ActionRunner(new GameControl(calls.Caller), _logger.For(Logging.LogSources.Window));
            var world = read();
            var submit = runner.Submit(new ActionOwner("агент"), action, world);
            if (!submit.Sent)
                return new AgentResult(false, $"не отправлено: {submit.Outcome?.Details ?? submit.Busy}");

            var clock = Stopwatch.StartNew();
            while (clock.Elapsed < action.Timeout + TimeSpan.FromSeconds(1))
            {
                Thread.Sleep(200);
                if (runner.Update(read()).FirstOrDefault() is { } outcome)
                    return new AgentResult(outcome.Status == ActionStatus.Confirmed, outcome.ToString());
            }
            return new AgentResult(false, $"{action.Name}: нет ответа за {clock.Elapsed.TotalSeconds:0} с");
        }
    }

    /// <summary>Идти нашим умным путём в точку мира, не дольше <paramref name="limit"/>.</summary>
    public AgentResult Go(Position goal, TimeSpan limit, float? mobMargin = null, CancellationToken cancel = default)
    {
        using var move = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        _move = move;
        try
        {
            return GoLocked(goal, limit, mobMargin, move.Token);
        }
        finally
        {
            Interlocked.CompareExchange(ref _move, null, move);
        }
    }

    /// <summary>Остановить «идти» агента (если идёт): перс встаёт на месте. false — никто не шёл.</summary>
    public bool StopMove()
    {
        if (Volatile.Read(ref _move) is not { } move)
            return false;
        try
        {
            move.Cancel();
            return true;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
    }

    private CancellationTokenSource? _move;

    private AgentResult GoLocked(Position goal, TimeSpan limit, float? mobMargin, CancellationToken cancel)
    {
        lock (_agentGate)
        {
            if (Refusal() is { } refused)
                return refused;
            if (Planner() is not { } planner)
                return new AgentResult(false, "наш путь недоступен: нет рельефа мира (лог «мозг»)");

            using var calls = GameCalls.Open(_game, _roots, _profile, CallTransport.Window, out var problem);
            if (calls is null)
                return new AgentResult(false, $"вызовы не подключились: {problem}");

            var result = SmartGo.Run(planner, AgentReader(), calls.Caller, goal, limit, cancel, mobMargin: mobMargin);
            return new AgentResult(result.Arrived, result.Text);
        }
    }

    // Агент не трогает перса, которого ведёт бот
    private AgentResult? Refusal()
    {
        if (_disposed)
            return new AgentResult(false, "отключено");
        lock (_lock)
            return _bot is not null ? new AgentResult(false, "на этом клиенте работает бот — сначала стоп") : null;
    }

    // Свой читатель: снимок раз в 250 мс для прыжков и подтверждений редок, читаем сами, когда нужно
    private Func<WorldState> AgentReader()
    {
        var reader = new WorldReader(_game, _roots, _profile, id => _skillNames.Get(id), id => _skillIcons.KindOf(id));
        var tracker = new NpcTracker();
        return () => tracker.Track(reader.Read());
    }
}
