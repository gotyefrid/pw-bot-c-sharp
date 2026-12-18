using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Notes.Core.GameFiles;
using Notes.Core.Logging;
using Notes.Core.Profiles;
using Notes.Core.World;
using Notes.Tests.Fakes;
using Xunit;

namespace Notes.Tests.World;

/// <summary>Ошибки сервера про пати из чата игры — в лог вкладки, без повторов подряд.</summary>
public class PartyErrorLogTests
{
    private const string ComebackVariable = "NOTES_COMEBACK146_DIR";
    private static readonly string ComebackDirectory = Environment.GetEnvironmentVariable(ComebackVariable) ?? "";

    private readonly FakeWorld _world = new();
    private readonly List<LogEntry> _log = [];
    private readonly List<ChatMessage> _chat = [new(100, 1, "^FFE400&Геранька&: Объединение не удалось", 0x0012_3456)];
    private readonly PartyErrorLog _errors;
    private DateTime _now;

    private sealed class ListSink(List<LogEntry> entries) : ILogSink
    {
        public void Write(LogEntry entry) => entries.Add(entry);
    }

    public PartyErrorLogTests()
    {
        _errors = new PartyErrorLog(new Logger().AddSink(new ListSink(_log)).For(LogSources.Brain),
            ["Приглашение не удалось", "Объединение не удалось"]);
        _now = _world.Snapshot().Time;
    }

    private void Say(string text, int channel = 10) => _chat.Add(new ChatMessage(_chat.Max(m => m.Number) + 1, channel, text, uint.MaxValue));

    private List<string> Lines(double afterSeconds = 0)
    {
        _now += TimeSpan.FromSeconds(afterSeconds);
        _errors.Observe(_world.Snapshot() with { Chat = _chat.ToList(), Time = _now });
        return _log.Select(e => e.Message).ToList();
    }

    [Fact]
    public void PartyErrorFromChatGoesToTheLogAsWarning()
    {
        Lines();
        Say("Объединение не удалось");

        Assert.Equal(["Пати: ответ сервера «Объединение не удалось»"], Lines());
        Assert.All(_log, e => Assert.Equal(LogLevel.Warning, e.Level));
    }

    [Fact]
    public void HistoryBeforeConnectingAndOtherMessagesAreNotLogged()
    {
        Say("Приглашение не удалось");
        Lines();
        Say("Инвентарь полон");
        Say("^FFE400&Геранька&: Приглашение не удалось", channel: 1);

        Assert.Empty(Lines());
    }

    [Fact]
    public void SameErrorInARowIsLoggedOncePerRepeatWindow()
    {
        Lines();
        Say("Объединение не удалось");
        Say("Объединение не удалось");
        Lines();
        Say("Объединение не удалось");
        Lines(10);
        Say("Приглашение не удалось");
        Say("Объединение не удалось");
        Lines(1);
        Say("Объединение не удалось");

        Assert.Equal(["Пати: ответ сервера «Объединение не удалось»", "Пати: ответ сервера «Приглашение не удалось»",
            "Пати: ответ сервера «Объединение не удалось»", "Пати: ответ сервера «Объединение не удалось»"],
            Lines(PartyErrorLog.Repeat.TotalSeconds));
    }

    [Fact]
    public void UnreadableClientFilesDoNotBreakConnecting()
    {
        var profile = new ProfileCatalog().Load("comeback146").Data;
        var log = new Logger().AddSink(new ListSink(_log)).For(LogSources.Brain);

        // Недопустимые символы пути — ArgumentException, а не ошибка ввода-вывода
        var errors = PartyErrorLog.ForClient(log, "C:\\игра<|>\\elementclient.exe", profile);
        errors.Observe(_world.Snapshot() with { Chat = _chat.ToList() });
        Say("Объединение не удалось");
        errors.Observe(_world.Snapshot() with { Chat = _chat.ToList() });

        Assert.Equal(LogLevel.Warning, Assert.Single(_log).Level);
        Assert.StartsWith("Ошибки пати из чата не пишу: ArgumentException", _log[0].Message);
    }

    [Fact]
    public void ServerErrorLinesAreParsedByNumber()
    {
        var errors = UiStrings.Parse("""
            //  Element server returned error messages.

            #_index
            #_begin

            10  "Приглашение не удалось"
            11  "Объединение не удалось"
            """);

        Assert.Equal("Объединение не удалось", errors.Get(11));
    }

    [Fact]
    public void ComebackPartyErrorsFromClient()
    {
        Assert.SkipUnless(Directory.Exists(ComebackDirectory), $"Не задана {ComebackVariable} — папка element клиента Comeback 1.4.6");

        var profile = new ProfileCatalog().Load("comeback146").Data;
        var errors = UiStrings.LoadServerErrors(ComebackDirectory, profile.GameFiles.Pck, out var problem);

        Assert.Null(problem);
        Assert.Equal(["Приглашение не удалось", "Объединение не удалось", "Вы уже сделали приглашение, повторите попытку через 30 секунд.",
            "Время приглашения истекло", "Отказ на запрос о создании группы"], profile.Chat.PartyErrors.Select(n => errors!.Get(n)));
    }
}
