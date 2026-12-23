using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Notes.Core.World;

namespace Notes.Core.Travel;

/// <summary>
/// Команды водителя игре. Шлёт их только цикл водителя: владелец (поведение, Probe) помечает их как команды водителя — итог пути
/// знает водитель, а не отдельная команда.
/// </summary>
public interface IDriveControl
{
    void RunTo(Position point);

    /// <summary>Плыть в точку с её высотой (в игре — «лететь в точку»).</summary>
    void SwimTo(Position point);

    /// <summary>Стоять на месте: бежать в своё место.</summary>
    void Stand(Position at);

    /// <summary>Лететь в точку с её высотой.</summary>
    void FlyTo(Position point);

    /// <summary>«Полёт»: взлететь с земли, в воздухе — слезть с полётника.</summary>
    void ToggleFly();

    /// <summary>Прыжок; в воздухе — второй.</summary>
    void Jump();
}

/// <summary>
/// Что вокруг для препятствий пути: NPC и мобы, нападающие сами. <paramref name="Guards"/> — сторожа цели (<see cref="DriveWorldOf"/>):
/// путь их не обходит, но сесть рядом с ними нельзя; null — нет.
/// </summary>
public sealed record DriveWorld(IReadOnlyList<NavNpc> Npcs, IReadOnlyList<NavMob> Mobs, IReadOnlyList<NavMob>? Guards = null);

/// <summary>
/// Водитель: свой поток, шаг ведения (<see cref="GroundDrive"/>) раз в 0,1 с — ход мозга 0,25 с: на 5,1 м/с это 1,3 м, перс
/// пробегал бы повороты. Перса читает через <c>host</c> каждый шаг, мир (NPC, агр) — раз в 0,5 с и отдаёт сетке препятствиями.
/// Мозг ставит цель (<see cref="Go"/>) и читает <see cref="State"/>; Probe и агент — <see cref="Run"/> до итога.
/// </summary>
public sealed class Driver : IDriver, IDisposable
{
    public static readonly TimeSpan Tick = TimeSpan.FromSeconds(0.1);
    private static readonly TimeSpan ObstaclesEvery = TimeSpan.FromSeconds(0.5);
    // Run ждёт итог похода дольше его срока на столько (шаг, где срок проверяется, не идёт, пока перса не прочитать)
    public static readonly TimeSpan RunGrace = TimeSpan.FromSeconds(5);
    // Цель движется: новый путь, если сдвинулась дальше этого и с прошлого пути прошло столько
    private const float GoalMoved = 3;
    private static readonly TimeSpan GoalMoveEvery = TimeSpan.FromSeconds(1);
    // Шар агра при постройке пути — с запасом сверх настройки (путь вплотную к агру: каждый шаг моба — новый путь)
    public const float AggroExtra = 2;

    private readonly IDriveMap _map;
    private readonly Land _land;
    private readonly IDriveControl _control;
    private readonly Func<DriveHost?> _host;
    private readonly Func<DriveWorld?>? _world;
    private readonly Action<int, Position>? _build;
    private readonly object _gate = new();
    private readonly AutoResetEvent _wake = new(false);
    private readonly ManualResetEventSlim _done = new(true);
    private readonly Thread _thread;
    private volatile bool _quit;
    private IDrive? _drive;
    private readonly AirNav? _air;
    // Читают без замка: шаг держит замок, пока идёт вызов игры
    private volatile DriveState _state = DriveState.Idle;
    private DriveHost? _lastHost;
    // Цены земли последнего похода (прыжки по галочке поведения) — для оценки Estimate
    private NavCosts? _costs;
    private DateTime _obstaclesAt;
    // Номер похода и когда последний раз взят новый путь к цели
    private int _trip;
    private DateTime _goalAt;
    private bool _mobsSet;
    // Запас шаров агра последнего наземного похода (с AggroExtra) — для оценки Estimate
    private float _mobsMargin;
    // Последний поход через точки подхода, когда и где он шёл: новый к той же цели (после боя, перс там же) продолжает с его пройденных
    private ViaDrive? _via;
    private DateTime _viaAt;
    private Position _viaHost;

    /// <param name="host">Перс сейчас; null — не прочитался (шаг пропускается).</param>
    /// <param name="world">Вокруг (NPC, мобы); null — препятствия не трогать.</param>
    /// <param name="build">Попросить построить квадрат (номер, где перс) — <see cref="NavBuildService.Request"/>.</param>
    /// <param name="air">Путь в воздухе (<see cref="DriveOptions.Air"/>); null — карты нет: в воздухе напрямик.</param>
    public Driver(IDriveMap map, Land land, IDriveControl control, Func<DriveHost?> host, Func<DriveWorld?>? world = null,
        Action<int, Position>? build = null, AirNav? air = null)
    {
        (_map, _land, _control, _host, _world, _build, _air) = (map, land, control, host, world, build, air);
        _thread = new Thread(Loop) { IsBackground = true, Name = "Водитель" };
        _thread.Start();
    }

    /// <summary>Строки для лога (из потока водителя).</summary>
    public event Action<string>? Log;

    /// <summary>Каждый шаг с командой или строками: перс и шаг (Probe печатает ход).</summary>
    public event Action<DriveHost, DriveStep>? Stepped;

    public DriveState State => _state;

    /// <summary>Идти к цели (прежняя цель забывается, команда игре — со следующего шага). Номер похода — новый.</summary>
    public int Go(Position goal, DriveOptions? options = null)
    {
        lock (_gate)
        {
            _drive = NewDrive(goal, options);
            _costs = options?.Costs;
            (_trip, _goalAt) = (_trip + 1, DateTime.UtcNow);
            _state = _drive.State with { Trip = _trip, Near = _drive.Options.Near };
            _obstaclesAt = default;
            _done.Reset();
        }
        _wake.Set();
        return _trip;
    }

    /// <summary>
    /// Цель движется: путь к новой цели, если сдвиг больше 3 м и с прошлого пути прошла 1 с — иначе ничего (поведение зовёт каждый
    /// ход, новое место возьмётся позже). Поход, номер и старый путь те же: по нему идём, пока не найден новый.
    /// </summary>
    public void MoveGoal(Position goal)
    {
        lock (_gate)
        {
            var now = DateTime.UtcNow;
            if (_drive is not { Done: false } drive || drive.State.Goal.DistanceTo(goal) <= GoalMoved || now - _goalAt < GoalMoveEvery)
                return;
            drive.MoveGoal(goal);
            _goalAt = now;
            _state = drive.State with { Trip = _trip, Near = drive.Options.Near };
        }
        _wake.Set();
    }

    /// <summary>
    /// Сколько секунд от <paramref name="from"/> до <paramref name="to"/> пешком и лётом и сколько метров дорога пешком — по сетке и воздушной карте, скорости перса
    /// с последнего шага, цены земли (прыжки) и обход агра — последнего похода; перса не двигает. null — пути нет или не узнать (сетка не готова, полёта у водителя нет).
    /// </summary>
    public Task<(float? Ground, float? Air, float? Road)> Estimate(Position from, Position to, float reach = 0)
    {
        var host = _lastHost;
        var world = _world?.Invoke();
        // Препятствия — по миру сейчас, как поставил бы поход: с прошлого похода мобы ушли и пришли
        if (world is not null)
        {
            float? margin;
            lock (_gate)
                margin = _mobsSet ? _mobsMargin : null;
            _map.SetNpcs(world.Npcs);
            if (margin is { } m)
                _map.SetMobs(world.Mobs, m);
        }
        // Оценка — раз на решение (лететь ли, телепорт ли): глубоким поиском, обычный режет обходы гор («пути нет», а он есть)
        var ground = _map.FindPath(from, to, (_costs ?? new NavCosts()).WithSpeeds(host?.Run, host?.Swim).Deep);
        var mobs = world?.Mobs ?? [];
        var air = _air is { } nav
            ? Task.Run(() => nav.FindPath(from, to, mobs, new AirCosts { FlySpeed = host?.Fly ?? new AirCosts().FlySpeed }))
            : Task.FromResult(NavRoute.Fail(NavRouteStatus.NoMesh, "полёта нет"));
        return Task.WhenAll(ground, air).ContinueWith(_ => (Seconds(ground), Seconds(air), Seconds(ground) is null ? (float?)null : ground.Result.Length));

        float? Seconds(Task<NavRoute> route) => route.Status == TaskStatus.RanToCompletion ? route.Result.SecondsTo(to, reach) : null;
    }

    /// <summary>Поход <paramref name="trip"/> больше не нужен: кончить без «стоять», если он ещё текущий (под замком — шаг не идёт).</summary>
    public void Release(int trip)
    {
        lock (_gate)
        {
            if (trip != _trip || _drive is not { Done: false } drive)
                return;
            (_drive, _state) = (null, drive.State with { Status = DriveStatus.Stopped, Reason = "отпущен", Trip = _trip });
            _done.Set();
        }
    }

    private IDrive NewDrive(Position goal, DriveOptions? options)
        => options?.Via is { Count: > 0 } via
            ? _via = new ViaDrive(goal, options, NewDrive, ViaDrive.Resume(_via, _viaAt, _viaHost, (_host() ?? _lastHost)?.At, goal, via, DateTime.UtcNow))
            : options?.Air is not null
            ? new AirDrive(_air, _land, goal, options)
            : new GroundDrive(_map, _land, goal, options);

    /// <summary>Остановить: «стоять на месте».</summary>
    public void Stop()
    {
        lock (_gate)
        {
            if (_drive is not { Done: false } drive)
                return;
            if ((_host() ?? _lastHost) is { } host)
                Apply(host, drive.Stop(host));
            else
            {
                // Перса не прочитать — командовать нечем, но поход окончен
                (_drive, _state) = (null, drive.State with { Status = DriveStatus.Stopped, Reason = "остановлен", Trip = _trip });
                _done.Set();
            }
        }
    }

    /// <summary>
    /// Идти и ждать итога (Probe, агент): дошёл, не дойти, предел <paramref name="limit"/> или отмена — «стоять». Срок похода водитель
    /// проверяет в шаге, а шаг не идёт, пока перс не читается (клиент закрыт, экран загрузки): итога нет и после срока — ждём ещё
    /// <paramref name="grace"/> (по умолчанию <see cref="RunGrace"/>), потом «стоять» и провал.
    /// </summary>
    public DriveState Run(Position goal, DriveOptions? options, TimeSpan limit, CancellationToken cancel, TimeSpan? grace = null)
    {
        Go(goal, (options ?? new DriveOptions()) with { Limit = limit });
        // Срок может прийти отрицательным (остаток после телепорта) — ожидание не меньше нуля, иначе Wait бросает исключение
        var wait = TimeSpan.FromTicks(Math.Max(0, (limit + (grace ?? RunGrace)).Ticks));
        try
        {
            if (_done.Wait(wait, cancel))
                return State;
            Stop();
            var state = State;
            return state.Status == DriveStatus.Stopped ? state with { Status = DriveStatus.Failed, Reason = $"поход не кончился за {wait.TotalSeconds:0} с" } : state;
        }
        catch (OperationCanceledException)
        {
            Stop();
        }
        return State;
    }

    public void Dispose()
    {
        _quit = true;
        _wake.Set();
        _thread.Join(TimeSpan.FromSeconds(2));
    }

    private void Loop()
    {
        var clock = Stopwatch.StartNew();
        while (!_quit)
        {
            var started = clock.Elapsed;
            try
            {
                Step();
            }
            catch (Exception e)
            {
                Log?.Invoke($"Водитель: ошибка — {e.Message}");
            }
            var rest = Tick - (clock.Elapsed - started);
            _wake.WaitOne(rest > TimeSpan.Zero ? rest : TimeSpan.Zero);
        }
    }

    // «Камень грез» дальше этого полёту не помеха: чем дальше шар, тем длиннее участок, который ищется заново из-за мобов, м
    private const float StoneRange = 40f;

    /// <summary>Шары для пути в воздухе: агр мобов (если обходим) и камни рядом — их обходим всегда.</summary>
    internal static IReadOnlyList<NavMob> AirBalls(DriveWorld world, DriveOptions options, Position at)
        => [.. options.AvoidAggro ? world.Mobs : [],
            .. world.Npcs.Where(n => n.Stone && n.Feet.HorizontalDistanceTo(at) <= StoneRange).Select(n => n.AirBall(options.AggroMargin))];

    private void Step()
    {
        lock (_gate)
        {
            if (_drive is not { Done: false } drive)
                return;
            if (_host() is not { } host)
                return;
            _lastHost = host;
            var now = DateTime.UtcNow;
            if (now - _obstaclesAt >= ObstaclesEvery && _world?.Invoke() is { } world)
            {
                _obstaclesAt = now;
                if ((drive is ViaDrive via ? via.Current : drive) is AirDrive air)
                    air.SetMobs(AirBalls(world, drive.Options, host.At), drive.Options.LandAwayFromGuard ? world.Guards ?? [] : []);
                else
                {
                    _map.SetNpcs(world.Npcs);
                    // Обход агра выключен — убрать шары, поставленные прошлым походом (сетка одна на процесс)
                    if (drive.Options.AvoidAggro || _mobsSet)
                        _map.SetMobs(drive.Options.AvoidAggro ? world.Mobs : [], drive.Options.AggroMargin + AggroExtra);
                    (_mobsSet, _mobsMargin) = (drive.Options.AvoidAggro, drive.Options.AggroMargin + AggroExtra);
                }
            }
            Apply(host, drive.Tick(now, host));
            if (drive is ViaDrive)
                (_viaAt, _viaHost) = (now, host.At);
        }
    }

    // Под замком: команда игре, строки, постройка, снимок, итог
    private void Apply(DriveHost host, DriveStep step)
    {
        switch (step.Command)
        {
            case { Move: DriveMove.Run } c:
                _control.RunTo(c.To);
                break;
            case { Move: DriveMove.Swim } c:
                _control.SwimTo(c.To);
                break;
            case { Move: DriveMove.Stand } c:
                _control.Stand(c.To);
                break;
            case { Move: DriveMove.Fly } c:
                _control.FlyTo(c.To);
                break;
            case { Move: DriveMove.TakeOff or DriveMove.Land }:
                _control.ToggleFly();
                break;
            case { Move: DriveMove.Jump }:
                _control.Jump();
                break;
        }
        if (step.Build is { } quad)
            _build?.Invoke(quad, host.At);
        foreach (var line in step.Log)
            Log?.Invoke(line);
        if (step != DriveStep.None)
            Stepped?.Invoke(host, step);
        _state = _drive!.State with { Trip = _trip, Near = _drive.Options.Near };
        if (_state.Done)
            _done.Set();
    }
}
