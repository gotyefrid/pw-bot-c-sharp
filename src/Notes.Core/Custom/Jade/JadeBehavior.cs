using System;
using System.Threading.Tasks;
using Notes.Core.Actions;
using Notes.Core.Brain;
using Notes.Core.Logging;

namespace Notes.Core.Custom.Jade;

/// <summary>
/// Режим «Автояшма»: один тик оркестратора на снимке мира. Чтения и команды идут через
/// <see cref="JadeEngine"/>, память автомата — файловая (<see cref="JsonJadeStateStore"/>)
/// по серверу и RoleID, котобаза обновляется в фоне и не задерживает тик.
///
/// Без рантайма клиента (режим запущен без подключения) поведение сразу просит остановку,
/// чтобы нерабочий режим не висел.
/// </summary>
public sealed class JadeBehavior : IBehavior
{
    private readonly JadeSettings _settings;
    private readonly JadeRuntime? _runtime;
    private readonly JadeEngine? _engine;
    private readonly JadeOrchestrator _orchestrator;
    private readonly Options _options = new();

    private JadeMarket? _market;
    private Task<JadeShoppingPlan>? _marketTask;
    private DateTime _marketNextAt = DateTime.MinValue;
    private string _marketWarning = "";
    private bool _started;
    private string? _status;

    public JadeBehavior(JadeSettings settings, JadeRuntime? runtime = null)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _runtime = runtime;
        _engine = runtime is null ? null : new JadeEngine(runtime);
        ApplySettings();

        IJadeEngine engine = _engine is null ? new StubJadeEngine() : _engine;
        // Файловое состояние — по серверу и RoleID. Без живого профиля (тесты)
        // остаётся память процесса: путь к %AppData% тогда не нужен.
        IJadeStateStore store = runtime?.Profile is { Id.Length: > 0 } profile
            ? new JsonJadeStateStore(profile.Id)
            : new InMemoryJadeStateStore();
        _orchestrator = new JadeOrchestrator(
            engine,
            store,
            _options,
            new SystemJadeClock());
    }

    public JadeSettings Settings => _settings;

    /// <summary>Настройки, которые видит оркестратор (маппинг проверяется тестами).</summary>
    internal Options OrchestratorOptions => _options;

    public string Name => "Автояшма";

    public string? Status => _status ?? "ожидание";

    /// <summary>Последнее предупреждение котобазы; пусто — ошибок не было.</summary>
    public string MarketWarning => _market?.LastWarning ?? "";

    /// <summary>Последний план закупки; null — котобаза ещё не обновлялась.</summary>
    public JadeShoppingPlan? Plan => _market?.Plan;

    public bool Tick(BrainContext context)
    {
        if (_runtime is null || _engine is null)
            return context.RequestStop("Автояшма: нет подключения к клиенту — режим не запущен");

        ApplySettings();
        _engine.Context = context;
        // Журнал заданий нужен каждый тик: по нему оркестратор отличает «взят» от «сдан».
        context.Executor.Control.Requests.Quests = true;

        if (!_started)
        {
            _orchestrator.Start();
            _started = true;
        }

        RefreshMarket(context);
        _orchestrator.Update();
        _status = _orchestrator.Status;
        if (!_orchestrator.Running)
        {
            string reason = _status.Length > 0 ? _status : "остановлена";
            return context.RequestStop("Автояшма: " + reason);
        }

        // Режим один в мозге: пока оркестратор работает, ход всегда его.
        return true;
    }

    public void OnOutcome(BrainContext context, ActionOutcome outcome)
    {
        // Оркестратор принимает решения по фактам снимка, а не по итогам действий:
        // действие подтверждается чтением диалога/сумки/лавки на следующих тиках.
    }

    public void Reset()
    {
        _orchestrator.Stop();
        _engine?.AbortAction();
        _engine?.Context = null;
        _started = false;
        _status = null;
        _marketTask = null;
        _marketNextAt = DateTime.MinValue;
        _marketWarning = "";
    }

    private void ApplySettings()
    {
        // В окне этих настроек нет: автояшма всегда покупает все пять цветов, забирает награду
        // по правилу сервера и перечитывает котобазу сама. Цена ограничена планом рынка
        // (медиана + 10%) и прежними предохранителями в Options.MaxPriceByLevel.
        _options.TxMask = unchecked((uint)_settings.StageMask);
        _options.AllowedColorMask = 0x1Fu;
        _options.ClaimReward = true;
        _options.MarketRefreshMinutes = 5;
        _options.DialogSettleMs = 600;
    }

    private void RefreshMarket(BrainContext context)
    {
        _market ??= new JadeMarket(context.Log);

        if (_marketTask is { } running)
        {
            if (!running.IsCompleted)
                return;

            _marketTask = null;
            if (running.Status == TaskStatus.RanToCompletion)
            {
                _orchestrator.SetShoppingPlan(running.Result);
                int offers = 0;
                foreach (JadeItemPlan item in running.Result.Items)
                    offers += item.Offers.Count;
                context.Log.Info("Автояшма: котобаза обновлена, яшма уровня " +
                                 running.Result.JadeLevel.ToString() + ", предложений " +
                                 offers.ToString());
                // Сбой внутри JadeMarket возвращает прежний план с предупреждением:
                // тогда повторяем через 30 с, а при успехе ждём обычный интервал.
                _marketNextAt = _market.LastWarning.Length == 0
                    ? context.Now.AddMinutes(_options.MarketRefreshMinutes)
                    : context.Now.AddSeconds(30);
            }
            else
            {
                if (running.Exception is { } failure)
                {
                    context.Log.Warning("Автояшма: котобаза не обновилась: " +
                                        failure.GetBaseException().Message);
                }
                // Сбой сервиса: короткая пауза и повтор, не ждём весь интервал.
                _marketNextAt = context.Now.AddSeconds(30);
            }
        }

        string warning = _market.LastWarning;
        if (warning.Length > 0 && warning != _marketWarning)
        {
            _marketWarning = warning;
            context.Log.Warning("Автояшма: " + warning);
        }

        if (context.Now < _marketNextAt ||
            context.World.Host.Level < JadeIds.MinCharacterLevel)
        {
            return;
        }

        Vec3 player = JadeEngine.ToVec3(context.World.Host.Position);
        // Пришло время — перечитываем сеть, не глядя на внутренний кэш JadeMarket
        // (5 минут). Кэш остаётся для прямых вызовов Probe/тестов.
        _marketTask = _market.RefreshNowAsync(context.World.Host.Level, player);
        // Пока задача не завершилась, следующий тик вернётся по _marketTask.
        // Завершение поставит обычный интервал (или 30 с после сбоя).
        _marketNextAt = context.Now.AddSeconds(30);
    }
}
