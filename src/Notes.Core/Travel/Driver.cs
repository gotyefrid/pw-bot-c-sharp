using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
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
}

/// <summary>Что вокруг для препятствий пути: NPC и мобы, нападающие сами.</summary>
public sealed record DriveWorld(IReadOnlyList<NavNpc> Npcs, IReadOnlyList<NavMob> Mobs);

/// <summary>
/// Водитель: свой поток, шаг ведения (<see cref="GroundDrive"/>) раз в 0,1 с — ход мозга 0,25 с: на 5,1 м/с это 1,3 м, перс
/// пробегал бы повороты. Перса читает через <c>host</c> каждый шаг, мир (NPC, агр) — раз в 0,5 с и отдаёт сетке препятствиями.
/// Мозг ставит цель (<see cref="Go"/>) и читает <see cref="State"/>; Probe и агент — <see cref="Run"/> до итога.
/// </summary>
public sealed class Driver : IDisposable
{
    public static readonly TimeSpan Tick = TimeSpan.FromSeconds(0.1);
    private static readonly TimeSpan ObstaclesEvery = TimeSpan.FromSeconds(0.5);
    // Шар агра при постройке пути — с запасом сверх настройки (путь вплотную к агру: каждый шаг моба — новый путь)
    private const float AggroExtra = 2;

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
    private DateTime _obstaclesAt;
    private bool _mobsSet;

    /// <param name="host">Перс сейчас; null — не прочитался (шаг пропускается).</param>
    /// <param name="world">Вокруг (NPC, мобы); null — препятствия не трогать.</param>
    /// <param name="build">Попросить построить квадрат (номер, где перс) — <see cref="NavBuildService.Request"/>.</param>
    /// <param name="air">Путь в воздухе (<see cref="DriveOptions.Air"/>); null — водитель только по земле.</param>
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

    /// <summary>Идти к цели (прежняя цель забывается, команда игре — со следующего шага).</summary>
    public void Go(Position goal, DriveOptions? options = null)
    {
        lock (_gate)
        {
            _drive = options?.Air is not null
                ? new AirDrive(_air ?? throw new InvalidOperationException("водителю не дан путь в воздухе"), _land, goal, options)
                : new GroundDrive(_map, _land, goal, options);
            _state = _drive.State;
            _obstaclesAt = default;
            _done.Reset();
        }
        _wake.Set();
    }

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
                (_drive, _state) = (null, drive.State with { Status = DriveStatus.Stopped, Reason = "остановлен" });
                _done.Set();
            }
        }
    }

    /// <summary>Идти и ждать итога (Probe, агент): дошёл, не дойти, предел <paramref name="limit"/> или отмена — «стоять».</summary>
    public DriveState Run(Position goal, DriveOptions? options, TimeSpan limit, CancellationToken cancel)
    {
        Go(goal, (options ?? new DriveOptions()) with { Limit = limit });
        try
        {
            _done.Wait(cancel);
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
                if (drive is AirDrive air)
                    air.SetMobs(drive.Options.AvoidAggro ? world.Mobs : []);
                else
                {
                    _map.SetNpcs(world.Npcs);
                    // Обход агра выключен — убрать шары, поставленные прошлым походом (сетка одна на процесс)
                    if (drive.Options.AvoidAggro || _mobsSet)
                        _map.SetMobs(drive.Options.AvoidAggro ? world.Mobs : [], drive.Options.AggroMargin + AggroExtra);
                    _mobsSet = drive.Options.AvoidAggro;
                }
            }
            Apply(host, drive.Tick(now, host));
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
        }
        if (step.Build is { } quad)
            _build?.Invoke(quad, host.At);
        foreach (var line in step.Log)
            Log?.Invoke(line);
        if (step != DriveStep.None)
            Stepped?.Invoke(host, step);
        _state = _drive!.State;
        if (_state.Done)
            _done.Set();
    }
}
