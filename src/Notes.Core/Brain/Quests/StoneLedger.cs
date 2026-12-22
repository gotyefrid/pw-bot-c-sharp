using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Newtonsoft.Json;
using Notes.Core.Logging;

namespace Notes.Core.Brain.Quests;

/// <summary>
/// Добыча камней подготовленного квеста за день: сколько камней 1 ур. заказано (до ответа сервера), сколько разговоров подряд не
/// вышло и почему добыча встала (null — не встала).
/// </summary>
public sealed record StoneDay(DateTime Day, int Ordered, int Failures, string? Blocked)
{
    public static StoneDay Fresh(DateTime day) => new(day, 0, 0, null);
}

/// <summary>
/// Учёт добычи камней персонажа по ключу квеста каталога (<see cref="PreparedQuest.Key"/>, не номер задания: у «Яшмы» номер свой
/// на каждый уровень): предел трат и остановки живут весь день — через «Стоп/Старт», рост уровня и перезапуск окна. Новый день —
/// с нуля (квест ежедневный). С путём — файл рядом с настройками персонажа (<c>characters\&lt;сервер&gt;\Ник.stones.json</c>),
/// без — только в памяти (тесты, персонаж не прочитан). Не прочитать или не записать — предупреждение в лог, учёт в памяти.
/// </summary>
public sealed class StoneLedger
{
    private readonly string? _path;
    private readonly ILogger _log;
    private readonly object _gate = new();
    private readonly Dictionary<string, StoneDay> _days;

    public StoneLedger(string? path = null, ILogger? log = null)
    {
        (_path, _log) = (path, log ?? NullLogger.Instance);
        _days = Load();
    }

    /// <summary>День по местному календарю: время снимка игры — UTC.</summary>
    public static DateTime DayOf(DateTime now) => (now.Kind == DateTimeKind.Local ? now : now.ToLocalTime()).Date;

    /// <summary>Учёт квеста <paramref name="quest"/> на сегодня (вчерашний — заново).</summary>
    public StoneDay Today(string quest, DateTime now)
    {
        var day = DayOf(now);
        lock (_gate)
            return _days.TryGetValue(quest, out var known) && known.Day == day ? known : StoneDay.Fresh(day);
    }

    /// <summary>Запомнить учёт квеста (и записать файл).</summary>
    public void Save(string quest, StoneDay day)
    {
        string text;
        lock (_gate)
        {
            _days[quest] = day;
            text = JsonConvert.SerializeObject(_days, Formatting.Indented);
        }
        if (_path is null)
            return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var bytes = Encoding.UTF8.GetBytes(text);
            using var file = new FileStream(_path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
            file.Write(bytes, 0, bytes.Length);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _log.Warning($"Камни: не записать учёт добычи ({Path.GetFileName(_path)}) — {e.Message}; до перезапуска окна учёт в памяти");
        }
    }

    private Dictionary<string, StoneDay> Load()
    {
        if (_path is null || !File.Exists(_path))
            return [];
        try
        {
            using var file = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            return JsonConvert.DeserializeObject<Dictionary<string, StoneDay>>(new StreamReader(file).ReadToEnd()) ?? [];
        }
        // Испорченный файл: учёт с нуля — но с пометкой в логе
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            _log.Warning($"Камни: учёт добычи ({Path.GetFileName(_path)}) не прочитать — {e.Message}; сегодня с нуля");
            return [];
        }
    }
}
