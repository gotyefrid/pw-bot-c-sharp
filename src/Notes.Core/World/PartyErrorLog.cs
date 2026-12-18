using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Notes.Core.GameFiles;
using Notes.Core.Logging;
using Notes.Core.Profiles;

namespace Notes.Core.World;

/// <summary>
/// Ошибки сервера про пати («Объединение не удалось», «Приглашение не удалось»…) из чата игры — в лог вкладки, со временем записи.
/// Игра пишет в чат текст ошибки из configs\server_error.txt; какие номера — про пати, задаёт профиль (<see cref="ChatOffsets.PartyErrors"/>).
/// Та же ошибка, что и записанная последней, повторно пишется не раньше, чем через <see cref="Repeat"/>. Что было в чате до
/// подключения, не пишет.
/// </summary>
public sealed class PartyErrorLog(ILogger log, IReadOnlyCollection<string> phrases)
{
    /// <summary>Одна и та же ошибка подряд — не чаще.</summary>
    public static readonly TimeSpan Repeat = TimeSpan.FromSeconds(30);

    private readonly HashSet<string> _phrases = new(phrases);
    private int? _last;
    private (string Text, DateTime At)? _logged;

    /// <summary>Тексты ошибок пати из файлов клиента (папка exe игры); профиль их не знает или файл не прочитан — молчит (причина в лог).</summary>
    public static PartyErrorLog ForClient(ILogger log, string? exePath, ProfileData profile)
    {
        var numbers = profile.Chat.PartyErrors;
        if (numbers.Count == 0)
            return new PartyErrorLog(log, []);

        // Сломанный архив или путь не должны сорвать подключение вкладки: без журнала ошибок пати бот работает как прежде
        try
        {
            if (Path.GetDirectoryName(exePath ?? "") is not { Length: > 0 } directory)
                return new PartyErrorLog(log, []);
            var errors = UiStrings.LoadServerErrors(directory, profile.GameFiles.Pck, out var problem);
            if (errors is not null)
                return new PartyErrorLog(log, numbers.Select(n => errors.Get(n)).OfType<string>().ToList());
            log.Warning("Ошибки пати из чата не пишу: " + problem);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            log.Warning($"Ошибки пати из чата не пишу: {e.GetType().Name}: {e.Message}");
        }

        return new PartyErrorLog(log, []);
    }

    public void Observe(WorldState world)
    {
        if (_phrases.Count == 0 || world.Chat.Count == 0)
            return;

        var newest = world.Chat.Max(m => m.Number);
        // Первый снимок или номера пошли заново (перезаход в игру) — только запоминаем, где мы
        if (_last is not { } last || newest < last)
        {
            _last = newest;
            return;
        }

        foreach (var text in world.Chat.Where(m => m.Number > last).OrderBy(m => m.Number).Select(m => m.Plain))
        {
            if (!_phrases.Contains(text) || _logged is { } done && done.Text == text && world.Time - done.At < Repeat)
                continue;
            _logged = (text, world.Time);
            log.Warning($"Пати: ответ сервера «{text}»");
        }

        _last = newest;
    }
}
