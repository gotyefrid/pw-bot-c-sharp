using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

namespace Notes.Core.Travel;

/// <summary>
/// Замок склада сеток — файл с PID и временем: квадрат строит один процесс, index.json правит один. Замок мёртвого процесса или
/// не обновлявшийся дольше срока (строитель закрыли посреди постройки, PID заняли другие) — снимается.
/// </summary>
public sealed class NavLock : IDisposable
{
    private readonly string _path;

    private NavLock(string path) => _path = path;

    /// <summary>Взять замок; занят живым процессом — null.</summary>
    public static NavLock? TryTake(string path, TimeSpan stale)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
                {
                    var text = Encoding.ASCII.GetBytes(Stamp());
                    stream.Write(text, 0, text.Length);
                }
                return new NavLock(path);
            }
            catch (IOException) when (File.Exists(path))
            {
                if (!IsStale(path, stale))
                    return null;
                try
                {
                    File.Delete(path);
                }
                catch (IOException)
                {
                    return null;
                }
            }
        }
        return null;
    }

    /// <summary>Как <see cref="TryTake"/>, но подождать до <paramref name="wait"/> (index.json правится доли секунды).</summary>
    public static NavLock? Take(string path, TimeSpan stale, TimeSpan wait)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            if (TryTake(path, stale) is { } taken)
                return taken;
            if (clock.Elapsed > wait)
                return null;
            Thread.Sleep(50);
        }
    }

    /// <summary>Освежить время: постройка идёт (замок не сочтут брошенным).</summary>
    public void Touch() => File.WriteAllText(_path, Stamp(), Encoding.ASCII);

    public void Dispose()
    {
        try
        {
            File.Delete(_path);
        }
        catch (IOException)
        {
        }
    }

    private static string Stamp()
        => $"{Process.GetCurrentProcess().Id}\n{DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture)}";

    // Брошен: процесса с этим PID нет, или время старше срока, или файл не разобрать дольше секунд (записывался, когда процесс
    // упал; только что созданный другим процессом ещё пуст)
    private static bool IsStale(string path, TimeSpan stale)
    {
        string[] lines;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.ASCII);
            lines = reader.ReadToEnd().Split('\n');
        }
        catch (IOException)
        {
            return false;
        }
        if (lines.Length < 2 || !int.TryParse(lines[0], out var pid)
            || !DateTime.TryParse(lines[1], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var time))
            return DateTime.UtcNow - File.GetLastWriteTimeUtc(path) > TimeSpan.FromSeconds(5);
        return DateTime.UtcNow - time.ToUniversalTime() > stale || !Alive(pid);
    }

    private static bool Alive(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // Процесс есть, но закрыт от нас (запущен от администратора)
            return true;
        }
    }
}
