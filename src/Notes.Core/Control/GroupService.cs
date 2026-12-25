using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using Notes.Core.Brain;
using Notes.Core.Brain.Follow;
using Notes.Core.Brain.Group;
using Notes.Core.Brain.Team;
using Notes.Core.Settings;
using Notes.Core.World;

namespace Notes.Core.Control;

/// <summary>Вкладка окна глазами групп: персонаж (null — ещё не выбран), сервер, подключён ли клиент, работает ли бот, что умеет сервер.</summary>
public sealed record GroupTabInfo(string? Nick, string Server, string ServerName, bool Connected, bool Running, bool Stopping, bool CanParty = true, bool CanLeader = true);

/// <summary>Свободный персонаж открытой вкладки (не состоит ни в одной группе).</summary>
public sealed record FreeCharacter(string Nick, string Server, string ServerName, bool Connected);

/// <summary>Что группам нужно от окна: вкладки, снимки их клиентов, запуск и остановка ботов, выход из пати при стоящем боте, лог.</summary>
public interface IGroupHost
{
    IReadOnlyList<GroupTabInfo> Tabs { get; }

    /// <summary>Свежий снимок персонажа; null — нет на связи.</summary>
    WorldState? Snapshot(string nick);

    /// <summary>Запустить бота на вкладке персонажа; null — запущен, иначе почему нет.</summary>
    string? Start(string nick);

    void Stop(string nick);

    /// <summary>Выйти из пати на вкладке, где бот стоит, а клиент подключён: вкладка шлёт команду сама (как окно агента), результат — в лог.</summary>
    void LeaveIdle(string nick);

    /// <summary>Строка в лог вкладки персонажа (нет такой вкладки — в лог любой).</summary>
    void Log(string? nick, string text);
}

/// <summary>
/// Всё, что окно, страница заданий и агент (MCP) делают с группами, — одно место: состав и лидер в книге (<see cref="GroupBook"/>),
/// выход из пати убранных, старт и стоп ботов группы, состояние для показа (<see cref="GroupView"/>). Про режимы бота не знает:
/// группа — только сборка и удержание пати. Прикидку общего шага заданий добавляет табло заданий (<paramref name="team"/>, null — без неё),
/// кто воскрешает погибшего — табло снимков окна (<paramref name="leaders"/>, null — общее).
/// </summary>
/// <param name="queues">Очереди заданий: прикидка шага группы — по очереди группы; null — без очереди.</param>
public sealed class GroupService(GroupBook book, IGroupHost host, GroupBoard board, Func<DateTime>? clock = null, TeamBoard? team = null,
    LeaderBoard? leaders = null, QuestQueues? queues = null)
{
    public GroupBook Book { get; } = book;

    private DateTime Now => clock?.Invoke() ?? DateTime.UtcNow;

    private string? Reviver(string nick) => (leaders ?? LeaderBoard.Shared).Reviver(nick, Now);

    private GroupTabInfo? TabOf(string nick)
        => host.Tabs.FirstOrDefault(t => t.Nick is not null && string.Equals(t.Nick, nick, StringComparison.OrdinalIgnoreCase));

    public TabState StateOf(string nick) => TabOf(nick) is { } t ? new TabState(true, t.Connected, t.Running) : new TabState(false, false);

    private WorldState? Snapshot(string nick) => host.Snapshot(nick);

    /// <summary>Группы окна для показа, по номерам.</summary>
    public IReadOnlyList<(GroupInfo Info, GroupViewModel View)> Views()
        => Book.Groups.Select(g =>
        {
            // Что умеет сервер группы — по вкладке этого сервера; вкладок нет — считаем, что умеет (решит сторож по клиенту)
            var tab = host.Tabs.FirstOrDefault(t => t.Server == g.Server);
            var view = GroupView.Build(g, board, Snapshot, StateOf, Now, tab?.CanParty ?? true, tab?.CanLeader ?? true);
            return (g, team is null ? view : TeamView.Add(view, team, Now, Reviver, TeamScopes.Valid(g.Scope), queues?.OfGroup(g.Id.ToString())));
        }).ToList();

    /// <summary>Персонажи открытых вкладок, не состоящие ни в одной группе (по порядку вкладок).</summary>
    public IReadOnlyList<FreeCharacter> Free()
    {
        var open = host.Tabs.Where(t => !string.IsNullOrEmpty(t.Nick)).ToList();
        var free = Book.Free(open.Select(t => t.Nick!)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return open.Where(t => free.Contains(t.Nick!)).GroupBy(t => t.Nick!, StringComparer.OrdinalIgnoreCase).Select(g => g.First())
            .Select(t => new FreeCharacter(t.Nick!, t.Server, t.ServerName, t.Connected)).ToList();
    }

    /// <summary>Сколько открыто вкладок, где персонаж ещё не выбран (в новую группу их не взять).</summary>
    public int Unnamed() => host.Tabs.Count(t => string.IsNullOrEmpty(t.Nick));

    /// <summary>
    /// Состояние для ответа канала и страницы: группы, свободные персонажи, что сделано. <paramref name="estimate"/> — факты участников
    /// группы <paramref name="pageNick"/> без бота (<see cref="TeamJson.Build"/>): очередь группы, пока боты стоят.
    /// </summary>
    public JObject Reply(string? done, string? pageNick = null, IReadOnlyList<QuestFacts>? estimate = null)
    {
        var views = Views().AsEnumerable();
        if (pageNick is not null)
        {
            var mine = Book.Of(pageNick)?.Id;
            views = views.Where(v => v.Info.Id == mine);
        }

        var reply = new JObject
        {
            ["groups"] = new JArray(views.Select(v =>
            {
                var json = GroupCommand.Json(v.View, v.Info, n => StateOf(n).Connected);
                if (team is not null)
                    json["team"] = TeamJson.Build(v.View, team, Now, full: pageNick is not null, reviver: Reviver, estimate: estimate,
                        scope: TeamScopes.Valid(v.Info.Scope), groupQueue: queues?.OfGroup(v.Info.Id.ToString()));
                return json;
            })),
            ["free"] = new JArray(Free().Select(f => new JObject { ["nick"] = f.Nick, ["server"] = f.Server, ["connected"] = f.Connected })),
        };
        if (done is not null)
            reply["done"] = done;
        return reply;
    }

    /// <summary>
    /// Чьи задания показывает страница группы персонажа <paramref name="pageNick"/> (<c>who</c> в запросе): null или пусто — всей
    /// группы (null), иначе — ник из его группы (как в книге) или он сам. Чужой — <see cref="ControlException"/>: страница видит и
    /// меняет только свою группу.
    /// </summary>
    public string? PageMember(string pageNick, string? who)
    {
        if (string.IsNullOrWhiteSpace(who))
            return null;
        var members = Book.Of(pageNick)?.Members ?? [pageNick];
        return members.FirstOrDefault(m => string.Equals(m, who!.Trim(), StringComparison.OrdinalIgnoreCase))
               ?? throw new ControlException("Страница показывает только свою группу");
    }

    /// <summary>
    /// Выполнить запрос группы (в потоке окна): ответ — <c>done</c>, <c>groups</c>, <c>free</c>. Ошибка — <see cref="ControlException"/> с
    /// понятным текстом (ничего не изменилось). <paramref name="pageNick"/> — просит страница заданий этого персонажа: ей можно только
    /// «лидером» и «убрать» в группе своего персонажа и настройки заданий своей группы («Задания группы», «Сбор перед боем», «Ждать
    /// воскрешения»); старт, стоп, состав и роспуск — только в окне.
    /// </summary>
    /// <param name="who">Кто просит, для лога: «Окно», «Страница заданий», «Команда извне».</param>
    public JObject Run(GroupRequest r, string who, string? pageNick = null)
    {
        if (pageNick is not null && r.Do is not (GroupDo.State or GroupDo.Leader or GroupDo.Remove or GroupDo.Scope or GroupDo.Gather or GroupDo.Revive))
            throw new ControlException("Страница заданий может только делать лидером и убирать из группы своего персонажа и менять настройки заданий группы");
        if (pageNick is not null && r.Do is GroupDo.Scope or GroupDo.Gather or GroupDo.Revive && Book.Of(pageNick)?.Id != r.Group)
            throw new ControlException("Страница заданий меняет только группу своего персонажа");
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
            GroupDo.Leader => Leader(r.Nick),
            GroupDo.KeepLeader => Check(Book.SetKeepLeader(r.Group, r.On)),
            GroupDo.Disband => Disband(r),
            GroupDo.Start => StartStop(r.Group, start: true),
            GroupDo.Stop => StartStop(r.Group, start: false),
            GroupDo.Wait => Check(Book.SetWait(r.Group, r.Minutes)),
            GroupDo.Gather => Check(Book.SetGather(r.Group, r.Meters)),
            GroupDo.Revive => Check(Book.SetReviveWait(r.Group, r.Seconds)),
            GroupDo.Scope => Check(Book.SetScope(r.Group, r.Scope)),
            _ => null,
        };
        if (done is not null)
            host.Log(r.Nick.Length > 0 ? r.Nick : r.Nicks.FirstOrDefault(), $"{who}: группа — {done}");
        return Reply(done, pageNick);
    }

    private static string Check(GroupChange change) => change.Ok ? change.Text : throw new ControlException(change.Text);

    /// <summary>Галка очереди группы «собирать автоматически по окончании» (команда очереди страницы и агента); текст итога.</summary>
    public string SetAutoGather(int group, bool on) => Check(Book.SetAutoGather(group, on));


    // «Лидером»: порядок в книге и явная просьба сторожу — передать лидерство в игре, даже если автовозврат выключен
    private string Leader(string nick)
    {
        var text = Check(Book.MakeLeader(nick));
        board.RequestLeader(board.GroupOf(nick), Now);
        return text;
    }

    /// <summary>Приказы «выйти из пати», что не исполнились за срок (персонаж мёртв, слот занят), — в лог; зовёт окно раз в секунду.</summary>
    public void ReportExpiredLeaves()
    {
        foreach (var nick in board.TakeExpiredLeaves(Now))
            host.Log(nick, $"{nick}: из пати не вышел — приказ не исполнен за {GroupBoard.LeaveOrderLife.TotalSeconds:0} с (бот не ходил); выйдите из пати сами");
    }

    // Вкладка персонажа: он должен быть открыт на вкладке — оттуда берётся сервер
    private GroupTabInfo Tab(string nick)
        => TabOf(nick) ?? throw new ControlException($"{nick}: вкладки с этим персонажем нет — откройте её и подключитесь");

    private string Create(GroupRequest r)
    {
        var members = r.Nicks.Select(Tab).ToList();
        if (members.FirstOrDefault(t => t.Server != members[0].Server) is { } other)
            throw new ControlException($"{other.Nick}: другой сервер ({other.ServerName}), а группа — на {members[0].ServerName}");
        return Check(Book.Create(members[0].Server, members.Select(t => t.Nick!).ToList()));
    }

    private string Add(GroupRequest r)
    {
        var tab = Tab(r.Nick);
        return Check(Book.Add(r.Group, tab.Server, tab.Nick!));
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
        var result = new List<(string Nick, WorldState World)>();
        foreach (var nick in nicks)
        {
            if (Snapshot(nick) is not { Party.InParty: true } s)
                continue; // не в пати (или нет свежего снимка) — выходить нечем и незачем

            var mates = group.Members.Where(m => !string.Equals(m, nick, StringComparison.OrdinalIgnoreCase));
            if (mates.Any(m => s.Party.Members.Any(x => string.Equals(x.Name, m, StringComparison.OrdinalIgnoreCase)
                    || x.Wid != 0 && x.Wid == (Snapshot(m)?.Host.Wid ?? board.WidOf(m) ?? 0))))
                result.Add((nick, s));
        }

        // Лидер пати, из которой выходят все остальные, сам не выходит: игра распускает пати, когда в ней остаётся один. Выйди он
        // вместе с ними — при трёх и больше игра отдаёт лидерство второму, его выход разминётся с передачей, и он ~15 с лидер пати-призрака
        var wids = result.Select(x => x.World.Host.Wid).ToHashSet();
        return result.Where(x => x.World.Party.LeaderWid != x.World.Host.Wid || !x.World.Party.Members.All(m => wids.Contains(m.Wid)))
            .Select(x => x.Nick).ToList();
    }

    // Выйти из пати: бот запущен — приказ сторожу (он вышлет в свой ход); стоит, клиент подключён — вкладка шлёт сама, как окно агента
    private string LeaveParty(string nick)
    {
        var tab = TabOf(nick);
        if (tab is null)
            return $"{nick}: вкладка закрыта — из пати бот его не выведет";
        if (!tab.Connected)
            return $"{nick}: клиент не подключён — из пати бот его не выведет";
        if (tab.Running)
            board.OrderLeave(nick, Now);
        else
            host.LeaveIdle(nick);
        return $"{nick} выходит из пати";
    }

    /// <summary>«Старт группы» есть кого запускать: клиент подключён, а бот стоит. Нет такой группы — нет.</summary>
    public bool CanStart(int id) => TabsOf(id).Any(t => t.Connected && !t.Running && !t.Stopping);

    /// <summary>«Стоп группы» есть кого останавливать.</summary>
    public bool CanStop(int id) => TabsOf(id).Any(t => t.Running);

    private IEnumerable<GroupTabInfo> TabsOf(int id) => (Book.ById(id)?.Members ?? []).Select(TabOf).OfType<GroupTabInfo>();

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
            else if (start && !tab.Connected)
                skipped.Add($"{nick} (клиент не подключён)");
            else if (start && (tab.Running || tab.Stopping))
                continue;
            else if (start)
            {
                if (host.Start(nick) is { } problem)
                    skipped.Add($"{nick} ({problem})");
                else
                    done.Add(nick);
            }
            else if (tab.Running)
            {
                host.Stop(nick);
                done.Add(nick);
            }
        }

        var text = $"{(start ? "запущены" : "остановлены")}: {(done.Count > 0 ? string.Join(", ", done) : "никто")}";
        return skipped.Count > 0 ? $"{text}; {(start ? "не запущены" : "пропущены")}: {string.Join(", ", skipped)}" : text;
    }
}
