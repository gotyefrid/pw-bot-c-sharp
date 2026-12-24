using System;
using System.Threading;
using Notes.Core.Brain;
using Notes.Core.Logging;
using Notes.Core.Memory;
using Notes.Core.Settings;
using Notes.Core.Travel;
using Notes.Core.World;

namespace Notes.Core.Session;

/// <summary>
/// Работающий бот: на каждом снимке — ход мозга. Владеет мозгом и транспортом вызовов и закрывает их в правильном порядке.
/// <para>
/// Гарантия остановки: все вызовы в игру идут только из хода мозга, а он идёт под <c>_tick</c> и только пока бот не
/// останавливается. <see cref="Dispose"/> дожидается хода, который уже идёт (вызов в игру — до 5 с), и только потом закрывает
/// вызовы — после него в игру не уходит ни одного вызова. Отписки от ленты мало: событие копирует подписчиков до отписки,
/// и ход, начатый раньше, иначе прошёл бы параллельно с закрытием. Водитель нового пути шлёт команды из своего потока — его
/// останавливают («стоять», поток кончен) до закрытия вызовов.
/// </para>
/// </summary>
public sealed class RunningBot : IDisposable
{
    /// <summary>
    /// Столько ходов подряд сорвалось — бот не работает, а только числится запущенным: остановка. При снимке раз в 0,25 с это не меньше
    /// 10 с. Считаем ходы, а не время: пока грузится карта, мир не читается и ходов нет, такая пауза в счёт не идёт.
    /// </summary>
    public const int MaxFailures = 40;

    private readonly object _tick = new();
    private readonly IWorldFeed _feed;
    private readonly IBotRunner _brain;
    private readonly IDisposable _calls;
    private readonly Func<DateTime, GameMemoryState> _memory;
    // Чем был занят перс на прошлом ходу, пока ждём свободного момента для перезапуска
    private string? _waitingFor;
    private readonly Func<string?> _broken;
    private readonly ILogger _log;
    private readonly IDriver? _driver;
    private MapInfo? _map;
    private readonly Func<int, DateTime, bool> _ordered;
    private volatile bool _stopping;
    // Поток, который сейчас делает ход: Dispose из самого хода (подписчик StopRequested) не ждёт себя, а просит закрыть после хода
    private volatile Thread? _ticking;
    private bool _closeAfterTick;
    private int _disposed;
    private int _closed;
    // Бот сам попросил остановку или перезапуск (кончается память игры, потеряна связь с окном) — ходов больше нет
    private bool _halted;
    // Сорвалось ходов подряд
    private int _failures;
    private readonly Action<string>? _alert;

    /// <param name="calls">Транспорт вызовов (<see cref="GameCalls"/>); закрывается последним.</param>
    /// <param name="memory">Память игры по времени снимка (<see cref="GameMemoryGuard"/>): мало или критично — перезапуск клиента.</param>
    /// <param name="broken">После хода: вызовы больше не доходят (<see cref="GameCalls.Broken"/>) — причина; null — всё в порядке.</param>
    /// <param name="driver">Водитель нового пути на эти вызовы (<see cref="Driver"/>); останавливается и закрывается до них.</param>
    /// <param name="map">Карта, на которой запущен: перс ушёл на другую — остановка (места и путь у карт свои); null — не следить.</param>
    /// <param name="ordered">Перешёл ли перс на карту (номер) по заказу автопути (шёл к двери туда, <see cref="MapWay.Expects"/>): да — бот
    /// идёт дальше на новой карте (<see cref="MapChanged"/>); null — любая смена карты — остановка.</param>
    /// <param name="alert">Написать игроку, что бот встал из-за сбоев (Telegram); null — только в лог.</param>
    public RunningBot(IWorldFeed feed, IBotRunner brain, IDisposable calls, Func<DateTime, GameMemoryState>? memory = null,
        Func<string?>? broken = null, ILogger? log = null, IDriver? driver = null, MapInfo? map = null, Func<int, DateTime, bool>? ordered = null,
        Action<string>? alert = null)
    {
        _alert = alert;
        _map = map;
        _ordered = ordered ?? ((_, _) => false);
        _driver = driver;
        _feed = feed;
        _brain = brain;
        _calls = calls;
        _memory = memory ?? (_ => GameMemoryState.Ok);
        _broken = broken ?? (() => null);
        _log = log ?? NullLogger.Instance;
        brain.StatusChanged += status => StatusChanged?.Invoke(status);
        brain.StopRequested += reason => StopRequested?.Invoke(reason);
    }

    /// <summary>Мозг — для окна (номер точки маршрута); управлять им снаружи нельзя.</summary>
    public IBotRunner Brain => _brain;

    /// <summary>Водитель нового пути — для картинки «как видит бот» (его снимок); null — без водителя.</summary>
    public IDriver? Driver => _driver;

    /// <summary>Начать ходить по снимкам. Отдельно от конструктора: сначала подписаться на события бота, потом пойдут ходы.</summary>
    public void Start()
    {
        if (!_stopping)
            _feed.Updated += OnWorld;
    }

    /// <summary>Что делает бот — из потока снимков.</summary>
    public event Action<string>? StatusChanged;

    /// <summary>Бот сам просит остановку (персонаж погиб, связь с окном игры потеряна) — из потока снимков, посреди хода.</summary>
    public event Action<string>? StopRequested;

    /// <summary>Перс перешёл на другую карту по заказу автопути, бот идёт дальше — из потока снимков, до хода на новой карте.</summary>
    public event Action<MapInfo>? MapChanged;

    /// <summary>
    /// У игры кончается память — бот просит закрыть клиент и войти заново (<see cref="GameMemoryGuard"/>): «мало» — после хода,
    /// когда перс свободен, «критично» — сразу. Из потока снимков, посреди хода, один раз; ходов после него нет.
    /// </summary>
    public event Action<string>? RestartRequested;

    public void UpdateSettings(BotSettings settings) => _brain.UpdateSettings(settings);

    private void OnWorld(WorldState world)
    {
        if (_stopping)
            return;

        try
        {
            Turn(world);
        }
        finally
        {
            // Остановили из самого хода, в том числе сорвавшегося
            if (_closeAfterTick)
                Close();
        }
    }

    private void Turn(WorldState world)
    {
        lock (_tick)
        {
            if (_stopping)
                return;

            _ticking = Thread.CurrentThread;
            try
            {
                var memory = _halted ? GameMemoryState.Ok : _memory(world.Time);
                if (_halted)
                {
                }
                else if (memory == GameMemoryState.Critical)
                {
                    Restart("у игры кончается память");
                }
                else if (_map is { } start && world.Map is { } now && now.Id != start.Id && !_ordered(now.Id, world.Time))
                {
                    _log.Warning($"Перс перешёл на другую карту: {start} → {now} — бот остановлен (места и путь у карт свои), нажмите «Старт»");
                    Halt($"перс перешёл на карту {now}");
                }
                else
                {
                    if (_map is { } was && world.Map is { } map && map.Id != was.Id)
                    {
                        _log.Info($"Перс перешёл на карту {map} — иду дальше по её сетке");
                        _map = map;
                        MapChanged?.Invoke(map);
                    }
                    _brain.Tick(world);
                    if (_broken() is { } why)
                    {
                        _log.Warning($"{char.ToUpper(why[0])}{why.Substring(1)} — бот остановлен, нажмите «Старт»");
                        Halt(why);
                    }
                    else if (memory == GameMemoryState.Low)
                    {
                        // Ждём хода, после которого перс ничем не занят; о том, чего ждём, — в лог при каждой смене
                        var busy = _brain.Busy;
                        if (busy is null)
                        {
                            _log.Info("Перс свободен — перезапускаю клиент: у игры мало памяти");
                            Restart("у игры мало памяти");
                        }
                        else if (busy != _waitingFor)
                        {
                            _log.Info($"Перезапуск клиента ждёт: {busy}");
                        }

                        _waitingFor = busy;
                    }
                }
                _failures = 0;
            }
            // Сам сбой пишет в лог лента снимков
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                if (!_halted && ++_failures >= MaxFailures)
                {
                    var why = $"ходы бота срываются {_failures} раз подряд: {e.Message}";
                    _log.Error($"{char.ToUpper(why[0])}{why.Substring(1)} — бот остановлен, нажмите «Старт»");
                    _alert?.Invoke($"{why} — бот остановлен");
                    Halt(why);
                }
                throw;
            }
            finally
            {
                _ticking = null;
            }
        }
    }

    // Просим остановку один раз; ходов больше нет — остановит тот, кто подписан
    private void Halt(string reason)
    {
        _halted = true;
        StopRequested?.Invoke(reason);
    }

    // Просим перезапуск клиента один раз; ходов больше нет — закроет клиент и войдёт заново тот, кто подписан
    private void Restart(string reason)
    {
        _halted = true;
        RestartRequested?.Invoke(reason);
    }

    /// <summary>
    /// Остановить: больше ни одного хода; дождаться хода, который идёт; сбросить мозг; остановить водителя; вернуть обработчик окна
    /// игры и закрыть дескриптор вызовов. Из самого хода (подписчик <see cref="StopRequested"/>) — не ждёт себя: закроет сразу после хода.
    /// Повторный вызов ничего не делает.
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _stopping = true;
        _feed.Updated -= OnWorld;
        if (_ticking == Thread.CurrentThread)
        {
            _closeAfterTick = true;
            return;
        }

        Close();
    }

    private void Close()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0)
            return;

        lock (_tick)
            _brain.Reset();
        // Водитель: «стоять», если шёл (ждёт шаг, который идёт), и поток кончен — после него в игру ни одной его команды
        _driver?.Stop();
        (_driver as IDisposable)?.Dispose();
        _calls.Dispose();
    }
}
