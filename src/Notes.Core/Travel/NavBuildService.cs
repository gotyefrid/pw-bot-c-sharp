using System;
using System.Diagnostics;
using System.Text;

namespace Notes.Core.Travel;

/// <summary>
/// Постройка квадратов на процесс: водитель без сетки просит квадрат — запускается строитель <c>Notes.exe --navmesh</c> (отдельный
/// процесс: своя память, мозг без пауз сборки мусора). Один строитель за раз; квадрат, запертый другим строителем (другая копия
/// бота), не трогается. Строитель доводит квадрат до конца и сам, если этот процесс закрыли.
/// </summary>
/// <param name="exe">Notes.exe, который запустить строителем (бот — свой exe, Probe — из сборки рядом).</param>
/// <param name="job">Сервер, папка игры, карта, склад, параметры; квадрат и ближняя точка — из просьбы.</param>
public sealed class NavBuildService(string exe, NavBuildJob job, Action<string>? log = null)
{
    private readonly object _gate = new();
    private Process? _running;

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
            if (_running is { HasExited: false })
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
