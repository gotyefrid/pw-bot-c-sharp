using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;

namespace Notes.Core.Travel;

/// <summary>
/// Постройка квадратов на процесс: водитель без сетки просит квадрат — запускается строитель <c>Notes.exe --navmesh</c> (отдельный
/// процесс: своя память, мозг без пауз сборки мусора). Один строитель за раз; квадрат, запертый другим строителем (другая копия
/// бота), не трогается. Строитель доводит квадрат до конца и сам, если этот процесс закрыли. Квадрат, на котором строитель
/// провалился, заново не строится <see cref="RetryPause"/>: водитель просит его каждые 10 с, и строитель падал бы по кругу.
/// </summary>
/// <param name="exe">Notes.exe, который запустить строителем (бот — свой exe, Probe — из сборки рядом).</param>
/// <param name="job">Сервер, папка игры, карта, склад, параметры; квадрат и ближняя точка — из просьбы.</param>
/// <param name="now">Часы (тесты — свои); null — настоящие.</param>
public sealed class NavBuildService(string exe, NavBuildJob job, Action<string>? log = null, Func<DateTime>? now = null)
{
    /// <summary>Сколько не строить заново квадрат, на котором строитель провалился: хватает, чтобы не грузить процессор по кругу.</summary>
    public static readonly TimeSpan RetryPause = TimeSpan.FromMinutes(5);

    private readonly object _gate = new();
    private readonly Dictionary<int, DateTime> _pausedUntil = [];
    private readonly Func<DateTime> _now = now ?? (() => DateTime.UtcNow);
    private Process? _running;

    /// <summary>Не на паузе ли после провала квадрат (<see cref="RetryPause"/>) — можно запускать строитель.</summary>
    internal bool CanStart(int quad)
    {
        lock (_gate)
            return !_pausedUntil.TryGetValue(quad, out var until) || _now() >= until;
    }

    /// <summary>Строитель кончил квадрат с кодом выхода: «готово» и «занят другим процессом» — не провал, остальное — пауза.</summary>
    internal void Finished(int quad, int code)
    {
        if (code is NavBuildJob.Ok or NavBuildJob.Busy)
            return;
        lock (_gate)
            _pausedUntil[quad] = _now() + RetryPause;
        log?.Invoke($"Строитель карты: квадрат {quad} не построился (код {code}) — повтор через {RetryPause.TotalMinutes:0} мин");
    }

    /// <summary>Строитель этого процесса ещё работает.</summary>
    public bool Busy
    {
        get
        {
            lock (_gate)
                return _running is { HasExited: false };
        }
    }

    /// <summary>
    /// Построить квадрат, части у (x; y) — первыми. false — не запущен: строитель уже работает (этот или другой квадрат), квадрат
    /// заперт другим процессом или exe не запустился.
    /// </summary>
    public bool Request(int quad, float x, float y)
    {
        lock (_gate)
        {
            if (_running is { HasExited: false } || !CanStart(quad))
                return false;
            var store = new NavStore(job.StoreRoot ?? NavStore.DefaultRoot);
            // Замок берёт сам строитель; здесь — только проверка, не строит ли квадрат другой процесс
            using (var probe = store.LockQuad(job.Server, job.Map, quad))
                if (probe is null)
                    return false;
            var task = job with { Quad = quad, NearX = x, NearY = y };
            var start = new ProcessStartInfo(exe, task.CommandLine())
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                StandardOutputEncoding = Encoding.UTF8,
                CreateNoWindow = true,
            };
            try
            {
                var process = new Process { StartInfo = start, EnableRaisingEvents = true };
                process.OutputDataReceived += (_, e) =>
                {
                    if (e.Data is { Length: > 0 } line)
                        log?.Invoke($"Строитель карты: {line}");
                };
                process.Exited += (_, _) =>
                {
                    try
                    {
                        Finished(quad, process.ExitCode);
                    }
                    catch (InvalidOperationException)
                    {
                    }
                };
                process.Start();
                process.BeginOutputReadLine();
                _running = process;
                log?.Invoke($"Строитель карты: квадрат {quad} — запущен (PID {process.Id})");
                return true;
            }
            catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                log?.Invoke($"Строитель карты не запустился: {e.Message}");
                return false;
            }
        }
    }
}
