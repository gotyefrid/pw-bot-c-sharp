using System;
using System.Collections.Concurrent;
using Notes.Core.Actions;
using Notes.Core.Calls;
using Notes.Core.Clients;
using Notes.Core.Memory;
using Notes.Core.Profiles;

namespace Notes.Core.Session;

/// <summary>Как бот вызывает функции игры.</summary>
public enum CallTransport
{
    /// <summary>В главном потоке игры, через свой обработчик её окна (<see cref="WindowCallRunner"/>) — основной способ.</summary>
    Window,

    /// <summary>Отдельным потоком в игре — запасной: клиент 1.4.6 от него падал на стыке «работ» персонажа.</summary>
    Thread,
}

/// <summary>
/// Транспорт вызовов в игру: дескриптор с правом вызова, обработчик окна (или поток) и <see cref="GameCaller"/>. Только
/// транспорт: о ждущих действиях не знает — их держит <see cref="ActionRunner"/> того, кто вызывает (бот, Probe).
/// Память читается и пишется через тот же свой дескриптор.
/// </summary>
public sealed class GameCalls : IDisposable
{
    private static readonly ConcurrentDictionary<int, object> Attaching = new();
    private readonly GameProcess _exec;
    private readonly WindowCallRunner? _window;
    private readonly WindowLossWatch? _watch;
    private bool _disposed;

    private GameCalls(GameProcess exec, WindowCallRunner? window, WindowLossWatch? watch, GameCaller caller, CallTransport transport)
    {
        _exec = exec;
        _window = window;
        _watch = watch;
        Caller = caller;
        Transport = transport;
    }

    public CallTransport Transport { get; }

    /// <summary>Связь с окном игры потеряна (несколько вызовов подряд не дошли) — дальше вызывать бесполезно; null — всё в порядке.</summary>
    public string? Broken => _watch?.Broken;

    /// <summary>Действия вызовами функций клиента; что вызывать нельзя и почему — <see cref="GameCaller.Problems"/>.</summary>
    public GameCaller Caller { get; }

    public Capabilities Capabilities => Caller.Capabilities;

    /// <summary>Подключить вызовы. null — не вышло, причина для пользователя — в <paramref name="problem"/>.</summary>
    /// <param name="game">Подключённый клиент; для вызовов открывается свой дескриптор, с правом записи.</param>
    public static GameCalls? Open(GameProcess game, GameRoots roots, ProfileData profile, CallTransport transport, out string problem)
    {
        GameProcess exec;
        try
        {
            exec = GameProcess.Open(game.Pid, GameProcessRights.Execute);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            problem = "нет доступа к процессу игры: " + e.Message;
            return null;
        }

        WindowCallRunner? window = null;
        if (transport == CallTransport.Window)
        {
            // Страница спрашивает игру из нескольких фоновых потоков, а бот — из своего: разом поставили бы два обработчика
            lock (Attaching.GetOrAdd(game.Pid, _ => new object()))
                window = WindowCallRunner.Attach(exec, NativeWindows.FindMainWindow(game.Pid, includeHidden: true), out problem);
            if (window is null)
            {
                exec.Dispose();
                return null;
            }
        }

        problem = "";
        var watch = window is null ? null : new WindowLossWatch(window);
        // Память — тоже с правом записи: дескриптор game только читает, а перед изготовлением пишем в окно игры
        var caller = new GameCaller(exec, watch ?? (IRemoteRunner)new ThreadCallRunner(exec), game.MainModuleBase, roots, profile);
        return new GameCalls(exec, window, watch, caller, transport);
    }

    /// <summary>
    /// Снять обработчик окна игры (см. <see cref="WindowCallRunner.Remove"/>) — при отключении от клиента. Свой дескриптор с
    /// правом вызова на время снятия. true — снят; false — нет, почему — в <paramref name="details"/>.
    /// </summary>
    /// <param name="game">Дескриптор чтения клиента.</param>
    public static bool RemoveWindowHandler(GameProcess game, out string details)
    {
        try
        {
            using var exec = GameProcess.Open(game.Pid, GameProcessRights.Execute);
            return WindowCallRunner.Remove(exec, NativeWindows.FindMainWindow(game.Pid, includeHidden: true), out details);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            details = "нет доступа к процессу игры: " + e.Message;
            return false;
        }
    }

    /// <summary>
    /// Закрыть дескриптор с правом вызова. Обработчик окна остаётся: следующий «Старт» возьмёт его же, снимает его
    /// <see cref="RemoveWindowHandler"/>. Повторный вызов ничего не делает.
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _window?.Dispose();
        _exec.Dispose();
    }
}
