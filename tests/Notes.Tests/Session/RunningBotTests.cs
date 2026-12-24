using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Notes.Core.Brain;
using Notes.Core.Memory;
using Notes.Core.Session;
using Notes.Core.Settings;
using Notes.Core.Travel;
using Notes.Core.World;
using Notes.Tests.Fakes;
using Xunit;

namespace Notes.Tests.Session;

/// <summary>Остановка бота: ни одного вызова в игру после неё, даже если ход уже шёл или «Стоп» пришёл из самого хода.</summary>
public class RunningBotTests
{
    private static readonly TimeSpan Long = TimeSpan.FromSeconds(5);

    private readonly List<string> _events = [];
    private readonly Feed _feed = new();
    private readonly Calls _calls;
    private readonly Brain _brain;
    private readonly WorldState _world = new FakeWorld().Snapshot();

    public RunningBotTests()
    {
        _calls = new Calls(_events);
        _brain = new Brain(_events, _calls);
    }

    private sealed class Feed : IWorldFeed
    {
        public event Action<WorldState>? Updated;
        public event Action<string>? Failed
        {
            add { }
            remove { }
        }

        public void Push(WorldState world) => Updated?.Invoke(world);

        // Подписчики, скопированные до отписки, — как у события, которое уже начало рассылку
        public Action<WorldState>? Captured() => Updated;
    }

    private sealed class Calls(List<string> events) : IDisposable
    {
        public volatile bool Disposed;

        public void Call()
        {
            lock (events)
                events.Add(Disposed ? "вызов после закрытия!" : "вызов");
        }

        public void Dispose()
        {
            lock (events)
                events.Add("закрыты");
            Disposed = true;
        }
    }

    private sealed class Brain(List<string> events, Calls calls) : IBotRunner
    {
        public Action? DuringTick { get; set; }

        public string Status => "";
        public string? Busy { get; set; }
        public event Action<string>? StatusChanged;
        public event Action<string>? StopRequested;

        public void RequestStop(string reason) => StopRequested?.Invoke(reason);

        public void Tick(WorldState world)
        {
            StatusChanged?.Invoke("ход");
            DuringTick?.Invoke();
            calls.Call();
        }

        public void UpdateSettings(BotSettings settings)
        {
        }

        public void Reset()
        {
            lock (events)
                events.Add("сброс");
        }

        public T? Part<T>() where T : class => null;
    }

    // Водитель нового пути: свой поток шлёт команды на те же вызовы
    private sealed class Driver(List<string> events) : IDriver, IDisposable
    {
        public DriveState State => DriveState.Idle;

        public int Go(Position goal, DriveOptions? options = null) => 1;

        public void MoveGoal(Position goal)
        {
        }

        public void Stop()
        {
            lock (events)
                events.Add("водитель: стоять");
        }

        public void Release(int trip)
        {
        }

        public Task<(float? Ground, float? Air, float? Road)> Estimate(Position from, Position to, float reach = 0) => Task.FromResult<(float?, float?, float?)>(default);

        public void Dispose()
        {
            lock (events)
                events.Add("водитель закрыт");
        }
    }

    private RunningBot Start(Func<DateTime, GameMemoryState>? memory = null, Func<string?>? broken = null, IDriver? driver = null)
    {
        var bot = new RunningBot(_feed, _brain, _calls, memory, broken, driver: driver);
        bot.Start();
        return bot;
    }

    private string[] Events()
    {
        lock (_events)
            return _events.ToArray();
    }

    [Fact]
    public void EachSnapshotIsOneTick()
    {
        using var bot = Start();

        _feed.Push(_world);
        _feed.Push(_world);

        Assert.Equal(["вызов", "вызов"], Events());
    }

    [Fact]
    public void DisposeResetsBrainThenClosesCalls()
    {
        var bot = Start();
        _feed.Push(_world);

        bot.Dispose();
        _feed.Push(_world);

        Assert.Equal(["вызов", "сброс", "закрыты"], Events());
    }

    [Fact]
    public void DriverStopsBeforeCallsClose()
    {
        // После «Стоп» в игру ни одного вызова — и от водителя: он встаёт и кончает поток до закрытия вызовов
        var bot = Start(driver: new Driver(_events));
        _feed.Push(_world);

        bot.Dispose();

        Assert.Equal(["вызов", "сброс", "водитель: стоять", "водитель закрыт", "закрыты"], Events());
    }

    [Fact]
    public void TickStartedBeforeUnsubscribeDoesNotRunAfterDispose()
    {
        // Событие скопировало подписчиков до отписки: такой «опоздавший» ход не должен дойти до мозга
        var bot = Start();
        var late = _feed.Captured()!;

        bot.Dispose();
        late(_world);

        Assert.Equal(["сброс", "закрыты"], Events());
    }

    [Fact]
    public void DisposeWaitsForCallInProgress()
    {
        // «Стоп» посреди вызова в игру: вызовы закрываются только после того, как ход закончился
        var bot = Start();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        _brain.DuringTick = () =>
        {
            entered.Set();
            release.Wait(Long);
        };
        var tick = Task.Run(() => _feed.Push(_world));
        Assert.True(entered.Wait(Long));

        var dispose = Task.Run(bot.Dispose);
        Assert.False(dispose.Wait(TimeSpan.FromMilliseconds(200)));
        Assert.False(_calls.Disposed);

        release.Set();
        Assert.True(dispose.Wait(Long));
        Assert.True(tick.Wait(Long));
        Assert.Equal(["вызов", "сброс", "закрыты"], Events());
    }

    [Fact]
    public void DisposeFromStopRequestedInsideTickClosesAfterTheTick()
    {
        // Подписчик StopRequested останавливает бота синхронно, посреди хода: не виснет и не закрывает вызовы, пока ход идёт
        var bot = Start();
        bot.StopRequested += _ => bot.Dispose();
        _brain.DuringTick = () => _brain.RequestStop("тест");

        var tick = Task.Run(() => _feed.Push(_world));

        Assert.True(tick.Wait(Long));
        _feed.Push(_world);
        Assert.Equal(["вызов", "сброс", "закрыты"], Events());
    }

    [Fact]
    public void SecondDisposeDoesNothing()
    {
        var bot = Start();

        bot.Dispose();
        bot.Dispose();

        Assert.Equal(["сброс", "закрыты"], Events());
    }

    [Fact]
    public void LostWindowAfterMoveAsksToStopOnceAndMakesNoMoreMoves()
    {
        // Связь с окном игры потеряна — бот не делает вид, что работает: просит остановку с причиной
        using var bot = Start(broken: () => "связь с окном игры потеряна");
        var reasons = new List<string>();
        bot.StopRequested += reasons.Add;

        _feed.Push(_world);
        _feed.Push(_world);

        Assert.Equal(["связь с окном игры потеряна"], reasons);
        Assert.Equal(["вызов"], Events());
    }

    // Каждый ход срывается — бот не числится запущенным: одна просьба остановиться, одно письмо, ходов больше нет, вызовы закрыты
    [Fact]
    public void EveryMoveFailsAsksToStopOnce()
    {
        var (reasons, alerts, moves) = (new List<string>(), new List<string>(), 0);
        var bot = new RunningBot(_feed, _brain, _calls, alert: alerts.Add);
        bot.Start();
        bot.StopRequested += reasons.Add;
        bot.StopRequested += _ => bot.Dispose();
        _brain.DuringTick = () =>
        {
            moves++;
            throw new InvalidOperationException("тест");
        };

        for (var i = 0; i < RunningBot.MaxFailures; i++)
        {
            Assert.Empty(reasons);
            Assert.Throws<InvalidOperationException>(() => _feed.Push(_world));
        }
        _feed.Push(_world);

        Assert.Contains("тест", Assert.Single(reasons));
        Assert.Contains("бот остановлен", Assert.Single(alerts));
        Assert.Equal(RunningBot.MaxFailures, moves);
        Assert.Equal(["сброс", "закрыты"], Events());
    }

    // Сбои, после которых ход прошёл, бота не останавливают, сколько бы их ни набралось
    [Fact]
    public void FailuresWithGoodMoveBetweenDoNotStop()
    {
        using var bot = Start();
        var reasons = new List<string>();
        bot.StopRequested += reasons.Add;

        for (var i = 1; i < 3 * RunningBot.MaxFailures; i++)
        {
            if (i % RunningBot.MaxFailures == 0)
            {
                _brain.DuringTick = null;
                _feed.Push(_world);
                continue;
            }
            _brain.DuringTick = () => throw new InvalidOperationException("тест");
            Assert.Throws<InvalidOperationException>(() => _feed.Push(_world));
        }

        Assert.Empty(reasons);
        Assert.Equal(["вызов", "вызов"], Events());
    }

    [Fact]
    public void OtherMapStopsWithoutMoves()
    {
        // Перс ушёл из подземелья в основной мир: места и путь бота — от прежней карты, ходов больше нет
        var dungeon = new MapInfo(108, "a08", "Подземелье");
        using var bot = new RunningBot(_feed, _brain, _calls, map: dungeon);
        bot.Start();
        var reasons = new List<string>();
        bot.StopRequested += reasons.Add;

        _feed.Push(_world with { Map = dungeon });
        _feed.Push(_world with { Map = new MapInfo(1, "world", "Мир") });
        _feed.Push(_world with { Map = dungeon });

        Assert.Equal(["перс перешёл на карту Мир (world)"], reasons);
        Assert.Equal(["вызов"], Events());
    }

    [Fact]
    public void OrderedMapChangeGoesOnAndUnorderedStillStops()
    {
        // Автопуть вёл к выходу из подземелья — переход в мир заказан: бот идёт дальше; потом незаказанный вход обратно — стоп
        var dungeon = new MapInfo(108, "a08", "Подземелье");
        var world = new MapInfo(1, "world", "Мир");
        using var bot = new RunningBot(_feed, _brain, _calls, map: dungeon, ordered: (map, _) => map == 1);
        bot.Start();
        var reasons = new List<string>();
        var changes = new List<MapInfo>();
        bot.StopRequested += reasons.Add;
        bot.MapChanged += changes.Add;

        _feed.Push(_world with { Map = dungeon });
        _feed.Push(_world with { Map = world });
        _feed.Push(_world with { Map = world });
        _feed.Push(_world with { Map = dungeon });
        _feed.Push(_world with { Map = dungeon });

        Assert.Equal([world], changes);
        Assert.Equal(["перс перешёл на карту Подземелье (a08)"], reasons);
        Assert.Equal(["вызов", "вызов", "вызов"], Events());
    }

    [Fact]
    public void CriticalMemoryAsksRestartAtOnceEvenWhenBusy()
    {
        _brain.Busy = "бой";
        using var bot = Start(memory: _ => GameMemoryState.Critical);
        var restarts = new List<string>();
        var stops = new List<string>();
        bot.RestartRequested += restarts.Add;
        bot.StopRequested += stops.Add;

        _feed.Push(_world);
        _feed.Push(_world);

        Assert.Equal(["у игры кончается память"], restarts);
        Assert.Empty(stops);
        Assert.Empty(Events());
    }

    [Fact]
    public void LowMemoryWaitsUntilCharacterIsFree()
    {
        // Мало памяти: бот работает дальше, пока перс занят; освободился — перезапуск после этого хода, дальше ходов нет
        _brain.Busy = "бой";
        using var bot = Start(memory: _ => GameMemoryState.Low);
        var restarts = new List<string>();
        bot.RestartRequested += restarts.Add;

        _feed.Push(_world);
        _feed.Push(_world);
        Assert.Empty(restarts);

        _brain.Busy = null;
        _feed.Push(_world);
        _feed.Push(_world);

        Assert.Equal(["у игры мало памяти"], restarts);
        Assert.Equal(["вызов", "вызов", "вызов"], Events());
    }
}
