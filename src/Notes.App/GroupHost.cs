using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Notes.App.Mvvm;
using Notes.Core.Actions;
using Notes.Core.Brain.Follow;
using Notes.Core.Control;
using Notes.Core.Logging;
using Notes.Core.Profiles;
using Notes.Core.Settings;
using Notes.Core.World;

namespace Notes.App;

/// <summary>
/// Вкладки окна для групп (<see cref="GroupService"/>): подробности про вкладку, снимки клиентов, запуск и остановка бота, выход из
/// пати при стоящем боте.
/// </summary>
internal sealed class GroupHost(Func<IReadOnlyList<CharacterTab>> tabs) : IGroupHost
{
    public IReadOnlyList<GroupTabInfo> Tabs => tabs().Select(t => new GroupTabInfo(t.CharacterNick is { Length: > 0 } nick ? nick : null,
        t.SelectedServer.Id, t.SelectedServer.Name, t.IsConnected, t.IsRunning, t.IsStopping,
        t.SelectedServer.Capabilities.Has(Capability.Party), t.SelectedServer.Capabilities.Has(Capability.PartyLeader),
        t.InWorld, t.Mode, t.BotState, t.IsReconnecting)).ToList();

    private CharacterTab? Of(string? nick)
        => nick is null ? null : tabs().FirstOrDefault(t => string.Equals(t.CharacterNick, nick, StringComparison.OrdinalIgnoreCase));

    public WorldState? Snapshot(string nick) => LeaderBoard.Shared.Find(nick, DateTime.UtcNow);

    public string? Start(string nick) => Of(nick)?.StartQuietly() ?? (Of(nick) is null ? "вкладки нет" : null);

    public void Stop(string nick) => Of(nick)?.Stop();

    public void ToQuests(string nick)
    {
        if (Of(nick) is { } tab)
            tab.Mode = BotMode.LevelUp;
    }

    public void LeaveIdle(string nick)
    {
        if (Of(nick) is not { Connection: { } connection } tab)
            return;
        _ = Task.Run(() =>
        {
            var result = connection.Act(new PartyLeaveAction());
            // «Не в пати» — уже вышел или пати не было: не ошибка
            UiThread.Run(() => tab.WindowLog.Info(result.Ok ? $"{nick}: вышел из пати" : $"{nick}: из пати не вышел — {result.Text}"));
        });
    }

    public void Log(string? nick, string text) => (Of(nick) ?? tabs().FirstOrDefault())?.WindowLog.Info(text);
}
