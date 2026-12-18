using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Notes.App.Mvvm;
using Notes.Core.Actions;
using Notes.Core.Brain.Follow;
using Notes.Core.Brain.Group;
using Notes.Core.Control;
using Notes.Core.Logging;
using Notes.Core.Profiles;
using Notes.Core.Settings;
using Notes.Core.World;

namespace Notes.App;

/// <summary>Свободный персонаж открытой вкладки (не состоит ни в одной группе).</summary>
public sealed record FreeCharacter(string Nick, string Server, string ServerName, bool Connected);

/// <summary>
/// Всё, что окно, страница заданий и агент (MCP) делают с группами, — одно место (в потоке окна): состав и лидер в книге
/// (<see cref="GroupBook"/>), выход из пати убранных, старт и стоп ботов группы, состояние для показа (<see cref="GroupView"/>).
/// Про режимы бота не знает: группа — только сборка и удержание пати.
/// </summary>
public sealed class GroupController(Func<IReadOnlyList<CharacterTab>> tabs, GroupBook book)
{
    public GroupBook Book { get; } = book;

    private static DateTime Now => DateTime.UtcNow;

    internal CharacterTab? TabOf(string nick)
        => tabs().FirstOrDefault(t => string.Equals(t.CharacterNick, nick, StringComparison.OrdinalIgnoreCase));

    public TabState StateOf(string nick) => TabOf(nick) is { } t ? new TabState(true, t.IsConnected) : new TabState(false, false);

    private static WorldState? Snapshot(string nick) => LeaderBoard.Shared.Find(nick, Now);

    // Что заявлено в профиле сервера группы; вкладок этого сервера нет — считаем, что умеет (решит сторож по клиенту)
    private (bool Party, bool Leader) Can(string server)
    {
        var caps = tabs().FirstOrDefault(t => t.SelectedServer.Id == server)?.SelectedServer.Capabilities;
        return caps is null ? (true, true) : (caps.Has(Capability.Party), caps.Has(Capability.PartyLeader));
    }

    /// <summary>Группы окна для показа, по номерам.</summary>
    public IReadOnlyList<(GroupInfo Info, GroupViewModel View)> Views()
        => Book.Groups.Select(g =>
        {
            var (party, leader) = Can(g.Server);
            return (g, GroupView.Build(g, GroupBoard.Shared, Snapshot, StateOf, Now, party, leader));
        }).ToList();

    /// <summary>Персонажи открытых вкладок, не состоящие ни в одной группе (по порядку вкладок).</summary>
    public IReadOnlyList<FreeCharacter> Free()
    {
        var open = tabs().Where(t => t.CharacterNick is { Length: > 0 }).ToList();
        var free = Book.Free(open.Select(t => t.CharacterNick!)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return open.Where(t => free.Contains(t.CharacterNick!)).GroupBy(t => t.CharacterNick!, StringComparer.OrdinalIgnoreCase).Select(g => g.First())
            .Select(t => new FreeCharacter(t.CharacterNick!, t.SelectedServer.Id, t.SelectedServer.Name, t.IsConnected)).ToList();
    }

    /// <summary>Сколько открыто вкладок, где персонаж ещё не выбран (в новую группу их не взять).</summary>
    public int Unnamed() => tabs().Count(t => string.IsNullOrEmpty(t.CharacterNick));

    /// <summary>Состояние для ответа канала и страницы: группы, свободные персонажи, что сделано.</summary>
    public JObject Reply(string? done, string? pageNick = null)
    {
        var views = Views().AsEnumerable();
        if (pageNick is not null)
        {
            var mine = Book.Of(pageNick)?.Id;
            views = views.Where(v => v.Info.Id == mine);
        }

        var reply = new JObject
        {
            ["groups"] = new JArray(views.Select(v => GroupCommand.Json(v.View, v.Info, n => StateOf(n).Connected))),
            ["free"] = new JArray(Free().Select(f => new JObject { ["nick"] = f.Nick, ["server"] = f.Server, ["connected"] = f.Connected })),
        };
        if (done is not null)
            reply["done"] = done;
        return reply;
    }

    /// <summary>
    /// Выполнить запрос группы (в потоке окна): ответ — <c>done</c>, <c>groups</c>, <c>free</c>. Ошибка — <see cref="ControlException"/> с
    /// понятным текстом (ничего не изменилось). <paramref name="pageNick"/> — просит страница заданий этого персонажа: ей можно только
    /// «лидером» и «убрать» в группе своего персонажа.
    /// </summary>
    /// <param name="who">Кто просит, для лога: «Окно», «Страница заданий», «Команда извне».</param>
    public JObject Run(GroupRequest r, string who, string? pageNick = null)
    {
        if (pageNick is not null && r.Do is not (GroupDo.State or GroupDo.Leader or GroupDo.Remove))
            throw new ControlException("Страница заданий может только делать лидером и убирать из группы своего персонажа");
        if (pageNick is not null && r.Do is GroupDo.Leader or GroupDo.Remove)
        {
            var mine = Book.Of(pageNick);
            if (mine is null || Book.Of(r.Nick)?.Id != mine.Id)
                throw new ControlException("Страница заданий меняет только группу своего персонажа");
        }

        var done = r.Do switch
        {
            GroupDo.State => null,
            GroupDo.Create => Create(r),
            GroupDo.Add => Add(r),
            GroupDo.Remove => Remove(r),
            GroupDo.Leader => Leader(r),
            GroupDo.Disband => Disband(r),
            GroupDo.Start => StartStop(r.Group, start: true),
            GroupDo.Stop => StartStop(r.Group, start: false),
            GroupDo.Wait => Check(Book.SetWait(r.Group, r.Minutes)),
            _ => null,
        };
        if (done is not null)
            Log(who, r, done);
        return Reply(done, pageNick);
    }

    private void Log(string who, GroupRequest r, string text)
    {
        var tab = (r.Nick.Length > 0 ? TabOf(r.Nick) : null) ?? (r.Group > 0 ? Book.ById(r.Group)?.Members.Select(TabOf).FirstOrDefault(t => t is not null) : null)
            ?? tabs().FirstOrDefault();
        tab?.WindowLog.Info($"{who}: группа — {text}");
    }

    private static string Check(GroupChange change) => change.Ok ? change.Text : throw new ControlException(change.Text);

    // Вкладка персонажа: он должен быть открыт на вкладке — оттуда берётся сервер
    private CharacterTab Tab(string nick)
        => TabOf(nick) ?? throw new ControlException($"{nick}: вкладки с этим персонажем нет — откройте её и подключитесь");

    private string Create(GroupRequest r)
    {
        var members = r.Nicks.Select(Tab).ToList();
        var server = members[0].SelectedServer;
        if (members.FirstOrDefault(t => t.SelectedServer.Id != server.Id) is { } other)
            throw new ControlException($"{other.CharacterNick}: другой сервер ({other.SelectedServer.Name}), а группа — на {server.Name}");
        return Check(Book.Create(server.Id, members.Select(t => t.CharacterNick!).ToList()));
    }

    private string Add(GroupRequest r)
    {
        var tab = Tab(r.Nick);
        return Check(Book.Add(r.Group, tab.SelectedServer.Id, tab.CharacterNick!));
    }

    private string Leader(GroupRequest r)
    {
        var text = Check(Book.MakeLeader(r.Nick));
        return text;
    }

    private string Remove(GroupRequest r)
    {
        var group = Book.Of(r.Nick) ?? throw new ControlException($"{r.Nick} не в группе");
        var leaving = Leaving(group, [r.Nick]);
        var change = Book.Remove(r.Nick);
        if (!change.Ok)
            throw new ControlException(change.Text);
        return string.Join("; ", new[] { change.Text }.Concat(leaving.Select(LeaveParty)));
    }

    private string Disband(GroupRequest r)
    {
        var group = Book.ById(r.Group) ?? throw new ControlException($"Нет группы {r.Group}");
        var leaving = Leaving(group, group.Members);
        var change = Book.Disband(r.Group);
        if (!change.Ok)
            throw new ControlException(change.Text);
        return string.Join("; ", new[] { change.Text }.Concat(leaving.Select(LeaveParty)));
    }

    // Кто из уходящих сейчас в пати вместе с кем-то из группы: только их выводим из пати (посторонних пати не трогаем)
    private IReadOnlyList<string> Leaving(GroupInfo group, IEnumerable<string> nicks)
    {
        var result = new List<string>();
        foreach (var nick in nicks)
        {
            if (Snapshot(nick) is not { Party.InParty: true } s)
            {
                if (StateOf(nick).Connected)
                    result.Add(nick); // снимка нет, но клиент подключён: пусть сторож или вкладка сами решат по свежему
                continue;
            }

            var mates = group.Members.Where(m => !string.Equals(m, nick, StringComparison.OrdinalIgnoreCase));
            if (mates.Any(m => s.Party.Members.Any(x => string.Equals(x.Name, m, StringComparison.OrdinalIgnoreCase)
                    || x.Wid != 0 && x.Wid == (Snapshot(m)?.Host.Wid ?? GroupBoard.Shared.WidOf(m) ?? 0))))
                result.Add(nick);
        }

        return result;
    }

    // Выйти из пати: бот запущен — приказ сторожу (он вышлет в свой ход); стоит, клиент подключён — вкладка шлёт сама, как окно агента
    private string LeaveParty(string nick)
    {
        var tab = TabOf(nick);
        if (tab is null)
            return $"{nick}: вкладка закрыта — из пати бот его не выведет";
        if (!tab.IsConnected || tab.Connection is not { } connection)
            return $"{nick}: клиент не подключён — из пати бот его не выведет";
        if (tab.IsRunning)
        {
            GroupBoard.Shared.OrderLeave(nick, Now);
            return $"{nick} выходит из пати";
        }

        _ = Task.Run(() =>
        {
            var result = connection.Act(new PartyLeaveAction());
            // «Не в пати» — уже вышел или пати не было: не ошибка
            UiThread.Run(() => tab.WindowLog.Info(result.Ok ? $"{nick}: вышел из пати" : $"{nick}: из пати не вышел — {result.Text}"));
        });
        return $"{nick} выходит из пати";
    }

    private string StartStop(int id, bool start)
    {
        var group = Book.ById(id) ?? throw new ControlException($"Нет группы {id}");
        var done = new List<string>();
        var skipped = new List<string>();
        foreach (var nick in group.Members)
        {
            var tab = TabOf(nick);
            if (tab is null)
                skipped.Add($"{nick} (вкладка закрыта)");
            else if (start && !tab.IsConnected)
                skipped.Add($"{nick} (клиент не подключён)");
            else if (start && (tab.IsRunning || tab.IsStopping))
                continue;
            else if (start)
            {
                if (tab.StartQuietly() is { } problem)
                    skipped.Add($"{nick} ({problem})");
                else
                    done.Add(nick);
            }
            else if (tab.IsRunning)
            {
                tab.Stop();
                done.Add(nick);
            }
        }

        var text = $"{(start ? "запущены" : "остановлены")}: {(done.Count > 0 ? string.Join(", ", done) : "никто")}";
        return skipped.Count > 0 ? $"{text}; {(start ? "не запущены" : "пропущены")}: {string.Join(", ", skipped)}" : text;
    }
}
