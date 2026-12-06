using System;
using System.IO;
using System.Text;
using Notes.Core.Logging;

namespace Notes.Core.Brain;

/// <summary>
/// Отметка «слив опыта идёт» — переживает перезапуск бота: пока она есть, слив продолжается до цели, даже если опыт уже ниже
/// порога «сливать от» (<see cref="ExpDrainBehavior"/>). Ставится в начале слива, снимается, когда слили, слив выключили или
/// уровень уже не тот.
/// </summary>
public interface IExpDrainMark
{
    bool Active { get; }

    void Set(bool active);
}

/// <summary>
/// Отметка в файле рядом с настройками персонажа (<c>characters\&lt;сервер&gt;\Ник.drain.json</c>): файл есть — слив идёт.
/// Читается один раз при создании; не записать — предупреждение в лог, слив идёт как шёл.
/// </summary>
public sealed class ExpDrainMarkFile : IExpDrainMark
{
    private readonly string _path;
    private readonly ILogger _log;

    public ExpDrainMarkFile(string path, ILogger? log = null)
    {
        _path = path;
        _log = log ?? NullLogger.Instance;
        Active = File.Exists(path);
    }

    public bool Active { get; private set; }

    public void Set(bool active)
    {
        if (active == Active)
            return;

        Active = active;
        try
        {
            if (active)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                using var file = new FileStream(_path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
                var text = Encoding.UTF8.GetBytes($"{{ \"since\": \"{DateTime.Now:yyyy-MM-dd HH:mm:ss}\" }}\n");
                file.Write(text, 0, text.Length);
            }
            else if (File.Exists(_path))
                File.Delete(_path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _log.Warning($"Слив опыта: не записать отметку «слив идёт» ({Path.GetFileName(_path)}) — {e.Message}");
        }
    }
}
