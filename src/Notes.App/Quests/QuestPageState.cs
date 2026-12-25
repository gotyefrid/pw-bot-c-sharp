using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Brain;
using Notes.Core.Brain.Follow;
using Notes.Core.Brain.Group;
using Notes.Core.Brain.Quests;
using Notes.Core.Brain.Team;
using Notes.Core.Control;
using Notes.Core.Logging;
using Notes.Core.Session;
using Notes.Core.Settings;
using Notes.Core.World;
using Newtonsoft.Json.Linq;

namespace Notes.App.Quests;

/// <summary>
/// Снимок для страницы заданий: то, что бот уже читает, — журнал, доступные, карточка текущего задания, награда по классу, пати и
/// хвост лога, — и правила игрока. План, отложенное и «не берутся» — настоящие, от работающего бота (<see cref="IQuestReport"/>);
/// бот стоит — прикидка по тем же правилам. Ничего не меняет и не ищет новых полей в клиенте. Персонаж в группе — страница группы:
/// блок <c>team</c> (<see cref="TeamJson"/>) в <c>party.group</c>, общий журнал группы; <c>who</c> — задания участника своей группы.
/// Страница одна на окно: кого показать, говорит <c>for</c> (<see cref="QuestPageFor"/>), что можно выбрать — <c>choices</c>.
/// Пока страница смотрит на персонажа (или его группу), журнал у них читается и без режима «Выполнение квестов» (просьба
/// <see cref="LeaderBoard.WantQuests"/> на каждый запрос состояния; закрыли страницу — через <see cref="LeaderBoard.QuestsWish"/> перестаёт).
/// Боты группы стоят — очередь группы прикидкой по фактам участников без бота (<see cref="QuestFacts.Estimate"/>).
/// </summary>
internal static class QuestPageState
{
    // Что берём из окна одним заходом в его поток: правила (копии — окно их правит), команды запуска и отчёт бота
    // Own — в Rules настройки персонажа вкладки (клиент в этом запуске подключался), иначе общие: списки не показываем
    // Crew — участники группы персонажа (и у страницы одного участника): для очереди группы; Group — номер группы (0 — нет), Server — сервер
    private sealed record UiState(QuestSettings Rules, QuestReport? Report, string Status, bool Running, string Mode, string Tab,
        IReadOnlyList<Mate> Mates, bool Own)
    {
        public IReadOnlyList<Mate> Crew { get; init; } = [];
        public int Group { get; init; }
        public bool GroupAuto { get; init; }
        public string Server { get; init; } = "";
    }

    // Участник группы страницы: вкладка (лог), клиент и копии его правил — для прикидки очереди группы, пока боты стоят; запущен ли бот
    private sealed record Mate(string Nick, CharacterTab Tab, ClientConnection? Conn, QuestSettings Rules, bool Own,
        bool Running = false);

    // Что выбрано: кого можно выбрать, чья вкладка собирает страницу (null — вкладки нет), чей ник, выбор как есть, отказ
    private sealed record Pick(JArray Choices, CharacterTab? Tab, string? Nick, string? For, string? Problem);

    /// <summary>Состояние страницы окна для параметров адреса: <c>for</c> — кого показать, <c>who</c> — участник выбранной группы.</summary>
    public static JObject Build(GroupService groups, IEnumerable<CharacterTab> tabs, IReadOnlyDictionary<string, string> query)
    {
        query.TryGetValue("for", out var asked);
        query.TryGetValue("who", out var who);
        // Раскрытые строки очереди (через запятую): звенья — только у них
        var open = query.TryGetValue("open", out var opened)
            ? opened.Split(',').Select(s => int.TryParse(s, out var id) ? id : 0).Where(id => id > 0).ToHashSet()
            : [];
        try
        {
            var pick = ControlCommands.OnUi(() =>
            {
                var choices = QuestPageFor.Choices(groups);
                try
                {
                    var (nick, chosen) = QuestPageFor.Tab(groups, asked);
                    var tab = tabs.FirstOrDefault(t => string.Equals(t.CharacterNick, nick, StringComparison.OrdinalIgnoreCase));
                    // Страница смотрит — журнал персонажа (всех из его группы с вкладками в окне) читается и без режима «Выполнение квестов»
                    foreach (var n in groups.Book.Of(nick)?.Members ?? [nick])
                        if (tabs.Any(t => string.Equals(t.CharacterNick, n, StringComparison.OrdinalIgnoreCase)))
                            LeaderBoard.Shared.WantQuests(n, DateTime.UtcNow);
                    return new Pick(choices, tab, nick, chosen, null);
                }
                catch (ControlException e)
                {
                    return new Pick(choices, null, null, asked, e.Message);
                }
            });
            var view = pick.Problem is { } problem ? Problem(problem)
                : pick.Tab is { } tab ? Build(tab, who, open)
                : NoTab(groups, pick.Nick!);
            view["for"] = pick.For;
            view["choices"] = pick.Choices;
            if (pick.Problem is null)
                view["run"] = RunState(groups, pick.For, who);
            return view;
        }
        catch (Exception e)
        {
            return Problem(e is ControlException ? e.Message : $"Не удалось собрать состояние: {e.Message}");
        }
    }

    // Кнопки «Старт» и «Стоп»; выбранного участника в группе уже нет — null
    private static JObject? RunState(GroupService groups, string? @for, string? who)
    {
        try
        {
            return ControlCommands.OnUi(() => groups.PageRunState(@for, who));
        }
        catch (ControlException)
        {
            return null;
        }
    }

    /// <summary>Вкладка персонажа (в потоке окна); нет — <see cref="ControlException"/>.</summary>
    internal static CharacterTab TabOf(IEnumerable<CharacterTab> tabs, string nick)
        => tabs.FirstOrDefault(t => string.Equals(t.CharacterNick, nick, StringComparison.OrdinalIgnoreCase))
           ?? throw new ControlException($"{nick}: вкладки персонажа в окне нет");

    /// <param name="who">Участник группы, чьи задания показать (null — эта вкладка, в группе — вся группа); не из группы — отказ.</param>
    public static JObject Build(CharacterTab tab, string? who = null, ISet<int>? open = null)
    {
        try
        {
            if (who is null)
                return BuildCore(tab, mine: true, open ?? new HashSet<int>());
            var found = ControlCommands.OnUi(() =>
            {
                var nick = tab.GroupService.PageMember(tab.CharacterNick ?? "", who);
                return Tuple.Create(nick, tab.AllTabs().FirstOrDefault(t => string.Equals(t.CharacterNick, nick, StringComparison.OrdinalIgnoreCase)));
            });
            var (member, target) = (found.Item1, found.Item2);
            if (target is null)
                return Problem($"{member}: вкладки персонажа в окне нет");
            var view = BuildCore(target, mine: false, open ?? new HashSet<int>());
            view["who"] = member;
            return view;
        }
        catch (ControlException e)
        {
            return Problem(e.Message);
        }
        catch (Exception e)
        {
            return Problem($"Не удалось собрать состояние: {e.Message}");
        }
    }

    private static JObject Problem(string text) => new() { ["ok"] = false, ["problem"] = text };

    // Группа, у участников которой нет вкладок в окне: только настройки группы
    private static JObject NoTab(GroupService groups, string nick)
    {
        var view = Problem("Вкладок участников группы в окне нет — работают только настройки группы");
        view["party"] = new JObject { ["group"] = ControlCommands.OnUi(() => Tuple.Create(groups.Reply(null, nick)["groups"]!.FirstOrDefault() as JObject)).Item1 };
        return view;
    }

    // Правила заданий и «Награда и бой» — в состояние страницы; общие настройки вместо своих (клиент не подключался) — не показываем
    private static void AddRules(JObject view, CharacterTab tab, UiState ui)
    {
        view["stoneChoices"] = new JArray(QuestSettings.StoneChoices);
        if (!ui.Own)
        {
            view["rulesProblem"] = "Клиент персонажа в этом запуске окна ещё не подключался — его списки появятся после подключения";
            return;
        }
        var mates = ui.Mates.Where(m => m.Own).ToList();
        // «Не брать» — тоже от низких к высоким; в настройках порядок прежний
        JArray Skips(IEnumerable<JObject> items)
        {
            var list = items.ToList();
            var levels = tab.Connection?.LevelsByName(list.Select(i => (string)i["name"]!)) ?? (_ => QuestLevels.None);
            foreach (var item in list)
                item["lv"] = levels((string)item["name"]!).Label;
            return new JArray(QuestLevels.Sort(list, i => levels((string)i["name"]!), i => (string?)i["name"]));
        }
        view["skips"] = Skips(ui.Rules.SkipNames.Select(n => new JObject { ["name"] = n.Trim() }));
        view["rules"] = QuestCommand.Rules(ui.Rules);
        view["members"] = Members(tab.CharacterNick ?? "", ui.Rules, mates);
        if (mates.Count > 0)
        {
            var rules = QuestCommand.GroupRules(mates.Select(m => (m.Nick, m.Rules)).ToList());
            rules["never"] = Skips(rules["never"]!.Children<JObject>());
            view["groupRules"] = rules;
        }
    }

    // mine — страница этой вкладки (в группе — «вся группа»: с общим журналом); иначе — участник, выбранный в полоске
    private static JObject BuildCore(CharacterTab tab, bool mine, ISet<int> open)
    {
        var ui = ControlCommands.OnUi(() =>
        {
            var crew = tab.GroupId > 0
                ? tab.AllTabs().Where(t => t.GroupId == tab.GroupId && t.CharacterNick is not null)
                    .Select(t => new Mate(t.CharacterNick!, t, t.Connection, Copy(t.Settings.Quests), t.HasOwnSettings, t.IsRunning)).ToList()
                : [];
            return new UiState(
                Copy(tab.Settings.Quests), tab.IsRunning ? tab.Connection?.Bot?.Brain.Part<IQuestReport>()?.Report : null,
                tab.BotState, tab.IsRunning, BotModes.Title(tab.Mode), tab.TabTitle, mine ? crew : [], tab.HasOwnSettings)
            {
                Crew = crew, Group = tab.GroupId, GroupAuto = tab.GroupId > 0 && tab.GroupService.Book.ById(tab.GroupId)?.AutoGather == true,
                Server = tab.Remembered.Server,
            };
        });
        // Клиента нет или мир не прочитан — заданий не показать, но настройки группы и правила (если они у вкладки свои) работают
        if (tab.Connection is not { } conn || conn.LastWorld is not { } world)
        {
            var empty = Problem(tab.Connection is null ? "Клиент не подключён" : "Мир ещё не прочитан — подключитесь и запустите бота");
            empty["updated"] = DateTime.Now.ToString("HH:mm:ss");
            empty["tab"] = ui.Tab;
            empty["party"] = new JObject { ["group"] = ControlCommands.OnUi(() => Tuple.Create(GroupOf(tab, null))).Item1 };
            AddRules(empty, tab, ui);
            return empty;
        }
        // Не у всех ботов группы есть живые факты — шаг группы прикидкой: живые факты, у остальных — прикидка по их правилам (считаем
        // не в потоке окна: план каждого участника)
        var live = TeamBoard.Shared.Of(ui.Mates.Select(m => m.Nick), DateTime.UtcNow).Where(f => f.Alive).ToList();
        var estimate = ui.Mates.Count > 0 && live.Count < ui.Mates.Count
            ? ui.Mates.Select(m => live.FirstOrDefault(f => string.Equals(f.Nick, m.Nick, StringComparison.OrdinalIgnoreCase))
                                   ?? ByQueue(m, QuestQueues.Shared.OfGroup(ui.Group.ToString()))).OfType<QuestFacts>().ToList()
            : null;
        var group = ControlCommands.OnUi(() => Tuple.Create(GroupOf(tab, estimate))).Item1;
        // «Все задания» группы — с категорией, как в окне игры, и уровнем
        var team = group?["team"] as JObject;
        QueueJson.AddCats(team?["quests"] as JArray, conn.QuestCard, "quest");
        // У отложенного виден только общий номер подготовленного квеста — уровни всего квеста
        TeamJson.AddLevels(team, (id, root) => conn.Prepared.FirstOrDefault(q => q.Common == id)?.Levels ?? conn.Levels(id, root));

        var view = new JObject
        {
            ["ok"] = true,
            ["mode"] = ui.Mode,
            ["status"] = ui.Status,
            ["running"] = ui.Running,
            ["tab"] = ui.Tab,
            ["fromBot"] = ui.Report is not null,
            ["updated"] = DateTime.Now.ToString("HH:mm:ss"),
            ["character"] = Character(world, ui.Tab),
            ["party"] = Party(world, group),
            ["log"] = Log(tab),
        };
        AddRules(view, tab, ui);
        if (ui.Mates.Count > 0)
            view["groupLog"] = GroupLog(ui.Mates);

        if (world.Quests is not { } taken)
        {
            view["ok"] = false;
            view["problem"] = conn.QuestsKnown
                ? "Журнал заданий ещё не прочитан — подождите пару секунд"
                : "На этом сервере журнал заданий не читается — заданий бот не видит";
            return view;
        }

        world = conn.WithOffers(world);
        var lookup = conn.Lookup();
        var chains = conn.Chains();
        var done = new HashSet<int>((world.QuestsDone ?? []).Where(d => !d.Failed).Select(d => d.Id));
        // Подзадание — по уровню верхнего: в записи родитель виден не на всех серверах, в журнале — на всех
        QuestLevels Levels(QuestInfo q) => conn.Levels(q.Id, PreparedQuests.Top(taken.FirstOrDefault(t => t.Id == q.Id) ?? q, taken));
        var marks = new Marks(ui.Rules, Levels, id => conn.QuestCard(id) is { } c ? conn.Where(c) : null,
            id => chains?.Path(id, world.Host.Class, done));
        var offers = (world.AvailableQuests ?? []).Where(q => !ui.Rules.Skips(q.Name)).ToList();
        var report = ui.Report;
        var plan = report?.Plan ?? QuestRules.Plan(world, taken, offers, conn.QuestCard, conn.QuestPlaces, ui.Rules);

        // Взятые — как в журнале игры: у задания с подзаданиями — текущее подзадание (его имя, цель, кому сдать), родитель — мелко рядом;
        // кнопки — по родителю (в очередь ставится оно, «не брать» — по его названию)
        // Списки — от низких уровней к высоким (план и очередь — в порядке дел)
        view["taken"] = new JArray(QuestLevels.Sort(taken.Where(q => q.ParentId == 0 || taken.All(p => p.Id != q.ParentId))
            .Select(q => (Quest: q, Part: QueueJson.CurrentPart(taken, q.Id))), x => Levels(x.Part ?? x.Quest), x => (x.Part ?? x.Quest).Name).Select(x =>
        {
            var q = x.Quest;
            if (x.Part is not { } part)
                return Brief(q, conn, world, lookup, marks);
            var brief = Brief(part, conn, world, lookup, marks);
            (brief["id"], brief["rule"], brief["partOf"], brief["never"]) = (q.Id, q.Name, q.Name, ui.Rules.Skips(q.Name));
            return brief;
        }));
        // Очередь: у персонажа без группы — своя, в группе — очередь группы (одна на всех)
        if (tab.CharacterNick is { } nick)
        {
            var own = QuestQueues.Shared.OfCharacter(ui.Server, nick);
            var shared = ui.Group > 0 ? QuestQueues.Shared.OfGroup(ui.Group.ToString()) : own;
            // Группа: «не в очереди» — взятое (кто на другом подзадании — своя строка) и «Доступные» всех участников
            var mates = ui.Group > 0
                ? ui.Crew.Where(m => !string.Equals(m.Nick, nick, StringComparison.OrdinalIgnoreCase))
                    .Select(m => MemberFacts(m, shared, DateTime.UtcNow)).OfType<(QueueFacts Facts, IReadOnlyList<QuestInfo> Journal, IReadOnlyList<QuestInfo> Available)>()
                    .Select(mf => (mf.Facts, (IEnumerable<QuestInfo>)mf.Journal, (IEnumerable<QuestInfo>)mf.Available)).ToList()
                : null;
            var queue = Queue(shared, conn, world, ui, open, lookup, mates);
            queue["owner"] = ui.Group > 0
                ? $"Очередь группы {ui.Group} — одна на всех: {string.Join(", ", ui.Crew.Select(m => m.Nick))}"
                  + (own.State.Rows.Count > 0 ? $". Своя очередь {nick} ({own.State.Rows.Count} стр.) ждёт: пока он в группе, действует очередь группы" : "")
                : $"Своя очередь {nick}";
            if (ui.Group > 0)
                Crew(queue, QuestQueues.Shared.OfGroup(ui.Group.ToString()), ui, open, nick);
            view["queue"] = queue;
        }
        IEnumerable<QuestHold> ByLevel(IEnumerable<QuestHold> holds) => QuestLevels.Sort(holds, h => Levels(HoldQuest(h)), h => h.Name);
        view["available"] = new JArray(QuestLevels.Sort(offers, Levels, q => q.Name).Select(q => Offer(q, conn, lookup, marks)));
        view["deferred"] = new JArray(ByLevel(report?.Deferred ?? []).Select(h => Hold(h, marks)));
        // Бот стоит — сами показываем то, что он не станет брать из-за цели
        view["notTaken"] = new JArray(ByLevel(report?.NotTaken ?? offers.Select(q => (Quest: q, Why: QuestRules.CannotDo(q, ui.Rules)))
            .Where(x => x.Why is not null).Select(x => new QuestHold(x.Quest.Id, x.Quest.Name, x.Why!, null)).ToList()).Select(h => Hold(h, marks)));
        view["gameRefused"] = new JArray((report?.GameRefused ?? []).Select(g => new JObject
        {
            ["why"] = g.Why,
            ["count"] = g.Quests.Count,
            ["quests"] = new JArray(QuestLevels.Sort(g.Quests, Levels, q => q.Name)
                .Select(q => new JObject { ["id"] = q.Id, ["name"] = q.Name, ["lv"] = Levels(q).Label })),
        }));

        if ((report?.Current ?? plan.Steps.FirstOrDefault()) is { } first)
        {
            var card = conn.QuestCard(first.Quest.Id);
            view["now"] = new JObject
            {
                ["step"] = Step(first, 1, lookup, marks),
                ["quest"] = card is null ? null : AgentView.Card(card, conn.QuestPlaces(card, world.Host.Position), world, lookup, null, null),
                ["reward"] = Reward(first.Quest, world, conn, lookup, ui.Rules.StoneNames),
                ["why"] = new JArray(Why(first, card, lookup, conn.Levels)),
                ["thenLv"] = card?.Award is { NextQuest: not 0 and var then } ? conn.Levels(then).Label : null,
            };
        }

        return view;
    }

    // Вкладка «Очередь»: строки (бот стоит — состояния считаем сами), «Доступные» и «взято» вне очереди, что бот делает
    private static JObject Queue(QuestQueue queue, ClientConnection conn, WorldState world, UiState ui, ISet<int> open, AgentLookup lookup,
        IReadOnlyList<(QueueFacts Facts, IEnumerable<QuestInfo> Taken, IEnumerable<QuestInfo> Available)>? mates)
    {
        // Карточки — один раз на ответ: названия и места нужны по нескольку раз
        var cards = new Dictionary<int, QuestCard?>();
        QuestCard? Card(int id) => cards.TryGetValue(id, out var card) ? card : cards[id] = conn.QuestCard(id);
        var current = ui.Running ? ui.Report?.Current : null;
        var journal = world.Quests ?? [];
        var chains = conn.Chains();
        var facts = new QueueFacts(queue, chains, world.Host.Class, world.Host.Level, QueueFacts.DoneOf(world.QuestsDone, queue, world.Host.Name, conn.ByJournal),
            journal.Select(q => q.Id).ToHashSet(), (world.AvailableQuests ?? []).Select(q => q.Id).ToHashSet(),
            Card, id => Card(id) is { } c ? conn.Where(c).Elsewhere : null, ui.Rules.Skips, ui.Running, DateTime.UtcNow,
            current is null ? null : current.Quest.ParentId != 0 ? current.Quest.ParentId : current.Quest.Id,
            id => journal.FirstOrDefault(q => q.Id == id) is { } q ? GoalProgress(QueueJson.CurrentPart(journal, id) ?? q, world, lookup) : null)
            { Nick = world.Host.Name, Current = id => QueueJson.CurrentPart(journal, id), Inside = id => Card(id) is { } c ? conn.Where(c).Inside : null,
                Prepared = PreparedQuests.Links(conn.Prepared, journal, world.Host.Level, world.QuestItems), Stones = Stones(conn, world), Circle = Circle(conn, world, lookup, ui.Running),
                ChainsReading = conn.ChainsKnown && chains is null, ItemName = lookup.Name };
        var view = QueueJson.Build(facts, open);
        var (available, taken) = QueueJson.Outside(facts, world.AvailableQuests ?? [], world.Quests ?? [], mates);
        view["available"] = available;
        view["takenOutside"] = taken;
        view["running"] = ui.Running;
        view["doing"] = current?.What;
        view["doingName"] = current?.Quest.Name;
        view["doingLv"] = current is null ? null : facts.Levels(current.Quest.ParentId != 0 ? current.Quest.ParentId : current.Quest.Id, current.Quest).Label;
        // Группа: делаем общий шаг — его и причину (строка очереди, кто нужен)
        if (ui.Running && ui.Group > 0 && TeamBoard.Shared.Current(ui.Group.ToString()) is { } task)
        {
            (view["doing"], view["doingWhy"]) = (task.Step.What, task.Candidate.Why);
            (view["doingName"], view["doingLv"]) = (task.Step.Title, conn.Levels(task.Step.Quest, task.Step.Root).Label);
        }
        view["autoGather"] = ui.Group > 0 ? ui.GroupAuto : ui.Rules.AutoGather;
        view["group"] = ui.Group > 0 ? ui.Group : null;
        view["emptiedByPlayer"] = queue.EmptiedByPlayer;
        if (current is not null && ui.Report is { } report)
            view["along"] = QueueJson.Along(facts, report.Plan.Steps, current.Quest.Id);
        return view;
    }

    // Камни подготовленного квеста строки: сколько монет и ячеек уйдёт
    private static Func<int, string?> Stones(ClientConnection conn, WorldState w)
        => id => conn.Prepared.FirstOrDefault(q => q.Has(id)) is { Chain: null } quest
            ? StoneSupply.Text(quest, PreparedQuests.Todo(quest, w.Quests, w.Host.Level), w, conn.CanMake) : null;

    // Круг обменов: где персонаж по сумке заданий; кому нести — место ближе к нему
    private static Func<int, CircleView?> Circle(ClientConnection conn, WorldState w, AgentLookup lookup, bool running)
        => id => conn.Prepared.FirstOrDefault(q => q.Has(id)) is { Chain: { } chain } quest
            ? new CircleView(quest, chain.At(w.QuestItems, w.Quests, w.Host.Level), q => conn.QuestCard(q)?.Quest.GiverNpc is { } npc and not 0
                ? lookup.Name(npc) + (conn.Guide.Nearest((int)npc, w.Host.Position) is { } at && MapCoords.From(at) is var map ? $" ({map.X:0}, {map.Y:0})" : "") : null, running)
            : null;

    // Колонки участников во «Очереди» (статусы считаются раз в CrewEvery на группу, между ними — прошлые): ответ страницы раз в секунду
    // не тяжелеет, бот не нагружается
    private static readonly TimeSpan CrewEvery = TimeSpan.FromSeconds(3);
    private static readonly Dictionary<int, (DateTime At, int Version, string Keys, JObject Data)> CrewCache = [];

    // Очередь группы: у каждой строки и у заданий «не в очереди» — клетка на участника (как на «Все задания»: коротко, цвет, причина при
    // наведении), кто держит строку; у раскрытых строк — блок «Персонажи». Бот участника стоит — ответ игры «можно взять» спрашиваем в
    // фоне и редко (ClientConnection.PageChecks)
    private static void Crew(JObject view, QuestQueue queue, UiState ui, ISet<int> open, string lead)
    {
        var rows = view["rows"] as JArray ?? [];
        var outside = (view["available"] as JArray ?? []).Concat(view["takenOutside"] as JArray ?? []).OfType<JObject>().ToList();
        var stages = outside.Select(o => (Key: (string?)o["key"] ?? ((int)o["id"]!).ToString(), Root: (int)o["id"]!, Part: (int?)o["part"] ?? 0)).ToList();
        var keys = string.Join(",", stages.Select(x => x.Key));
        var now = DateTime.UtcNow;
        JObject data;
        lock (CrewCache)
        {
            if (!CrewCache.TryGetValue(ui.Group, out var cached) || now - cached.At >= CrewEvery || cached.Version != queue.State.Version || cached.Keys != keys)
                CrewCache[ui.Group] = cached = (now, queue.State.Version, keys, CrewData(queue, ui, stages, now));
            data = cached.Data;
        }
        view["crew"] = data["crew"];
        foreach (var row in rows.OfType<JObject>())
        {
            if (data["rows"]?[(string?)row["id"] ?? ""] is not JArray cells)
                continue;
            row["cells"] = cells;
            // Выбор — у каждого участника свой, а не только у того, чья страница
            row.Remove("picks");
            if (data["picks"]?[(string?)row["id"] ?? ""] is JArray { Count: > 0 } picks)
                row["picks"] = picks;
            // Делает сейчас или есть заметка бота — состояние строки уже общее
            if ((string?)row["state"] != "act" && !(ui.Running && queue.Notes.ContainsKey((int)row["id"]!)))
                QueueJson.GroupState(row, cells, data["crew"]!.Select(c => (string)c["nick"]!).ToList(), lead);
            // Название — этап самого отставшего (с него группа начнёт), а не того, чья страница
            if (data["titles"]?[(string?)row["id"] ?? ""] is JObject title)
                (row["name"], row["lv"], row["partOf"], row["other"], row["inside"]) = (title["name"], title["lv"], title["partOf"], title["other"], title["inside"]);
            if ((int?)row["id"] is { } id && open.Contains(id))
                row["members"] = new JArray(cells.OfType<JObject>().Select((c, n) => new JObject
                {
                    ["nick"] = data["crew"]![n]!["nick"], ["state"] = c["kind"], ["text"] = c["why"] ?? c["text"], ["bot"] = data["crew"]![n]!["bot"],
                }));
        }
        foreach (var item in outside)
            if (data["outside"]?[(string?)item["key"] ?? (string?)item["id"] ?? ""] is JArray cells)
                item["cells"] = cells;
    }

    // Статусы участников: строки очереди (у цепочки — о звене группы: самом раннем, на нём отставших дотягивают) и задания «не в очереди»
    // Факты участника для очереди (журнал, ход цели по текущему подзаданию, места); клиента или журнала нет — null
    private static (QueueFacts Facts, IReadOnlyList<QuestInfo> Journal, IReadOnlyList<QuestInfo> Available)? MemberFacts(Mate m, QuestQueue queue, DateTime now)
    {
        if (m.Conn is not { LastWorld: { Quests: { } journal } last } c)
            return null;
        var w = c.WithOffers(last);
        var lookup = c.Lookup();
        // Карточка — из памяти клиента: на один ответ читаем раз
        var cards = new Dictionary<int, QuestCard?>();
        QuestCard? Card(int id) => cards.TryGetValue(id, out var card) ? card : cards[id] = c.QuestCard(id);
        var chains = c.Chains();
        return (new QueueFacts(queue, chains, w.Host.Class, w.Host.Level, QueueFacts.DoneOf(w.QuestsDone, queue, w.Host.Name, c.ByJournal),
            journal.Select(q => q.Id).ToHashSet(), (w.AvailableQuests ?? []).Select(q => q.Id).ToHashSet(), Card,
            id => Card(id) is { } card ? c.Where(card).Elsewhere : null, m.Rules.Skips, false, now, null,
            id => journal.FirstOrDefault(q => q.Id == id) is { } q ? GoalProgress(QueueJson.CurrentPart(journal, id) ?? q, w, lookup) : null)
        {
            Nick = w.Host.Name,
            Current = id => QueueJson.CurrentPart(journal, id),
            Inside = id => Card(id) is { } card ? c.Where(card).Inside : null,
            Failed = (w.QuestsDone ?? []).Where(d => d.Failed).Select(d => d.Id).ToHashSet(),
            Status = w.Host.Status,
            Prepared = PreparedQuests.Links(c.Prepared, journal, w.Host.Level, w.QuestItems),
            Stones = Stones(c, w),
            Circle = Circle(c, w, lookup, m.Running),
            ChainsReading = c.ChainsKnown && chains is null,
            ItemName = lookup.Name,
        }, journal, w.AvailableQuests ?? []);
    }

    private static JObject CrewData(QuestQueue queue, UiState ui, IReadOnlyList<(string Key, int Root, int Part)> outside, DateTime now)
    {
        var states = ui.Crew.Select(m =>
        {
            if (MemberFacts(m, queue, now) is not { } mf)
                return (m, Facts: (QueueFacts?)null, Checks: (IReadOnlyDictionary<int, uint>?)null);
            var facts = mf.Facts;
            return (m, Facts: (QueueFacts?)facts,
                Checks: m.Running ? null : m.Conn!.PageChecks(QueueJson.FirstLinks(facts).Concat(outside.Select(o => o.Root)).Distinct().ToList()));
        }).ToList();

        JArray Cells(QuestQueueRow row, int groupLink, IReadOnlyList<string?>? labels = null)
        {
            // Цепочка: кто отстал на звено — его дотягивают (держит строку), ушедшие вперёд ждут
            var (cells, lagging) = QueueJson.Lag(states.Select(s => s.Facts is { } f ? QueueJson.Status(f, row, s.Checks, groupLink) : null).ToList(),
                states.Select(s => s.Facts is { } f ? QueueJson.LinkIndex(f, row) : null).ToList(), states.Select(s => s.m.Nick).ToList());
            var nicks = states.Select(s => s.m.Nick).ToList();
            // Ждёт выбора ветки — обведён только тот, чей выбор нужен
            var holds = QueueJson.ForkHolders(queue.Notes.TryGetValue(row.Id, out var note) ? note : null, nicks)
                        ?? QueueJson.Holders(cells).Select((h, n) => h || lagging[n]).ToList();
            return new JArray(cells.Select((c, n) => c is null
                ? new JObject { ["kind"] = "off", ["text"] = "нет связи", ["tone"] = "", ["why"] = "клиент не подключён", ["hold"] = false }
                : Cell(c, holds[n], labels?[n])));
        }

        // Ответ раз в секунду — без пустых полей: «держит» только когда да, причина — только если она не то же, что коротко
        static JObject Cell(QueueCell c, bool hold, string? part = null)
        {
            var cell = new JObject { ["kind"] = c.Kind, ["text"] = c.Text, ["tone"] = c.Tone };
            // На другом этапе строки, чем группа, — его этап над статусом
            if (part is not null)
                cell["part"] = part;
            if (c.Why != c.Text)
                cell["why"] = c.Why;
            if (hold)
                cell["hold"] = true;
            return cell;
        }

        var rows = new JObject();
        var titles = new JObject();
        var picks = new JObject();
        foreach (var row in queue.State.Rows)
        {
            // Кто только помогает (не его класс, игра задание не даст) — тому выбирать нечего
            picks[row.Id.ToString()] = new JArray(states.Where(s => s.Facts is { } f && QueueJson.Status(f, row, s.Checks).Kind is not ("help" or "done"))
                .SelectMany(s => QueueJson.PicksOf(s.Facts!, row)));
            var group = states.Select(s => s.Facts is { } f && QueueJson.LinkIndex(f, row) is { } at ? (at.Index, Link: QueueJson.CurrentLink(f, row)) : (int.MaxValue, Link: 0))
                .OrderBy(x => x.Item1).First().Link;
            var title = QueueJson.GroupTitle(states.Select(s => s.Facts).ToList(), row);
            rows[row.Id.ToString()] = Cells(row, group, title?.Labels);
            if (title is { } t)
                titles[row.Id.ToString()] = new JObject { ["name"] = t.Name, ["lv"] = t.Level, ["partOf"] = t.PartOf, ["other"] = t.Other, ["inside"] = t.Inside };
        }
        // «Не в очереди» — по этапам: у кого другое подзадание того же задания — «сейчас: …»
        var others = new JObject();
        foreach (var (key, root, part) in outside.GroupBy(o => o.Key).Select(g => g.First()))
        {
            var cells = states.Select(s => s.Facts is { } f ? QueueJson.OutsideCell(f, root, part, s.Checks) : null).ToList();
            var holds = QueueJson.Holders(cells);
            others[key] = new JArray(cells.Select((c, n) => c is null
                ? new JObject { ["kind"] = "off", ["text"] = "нет связи", ["tone"] = "", ["why"] = "клиент не подключён", ["hold"] = false }
                : Cell(c, holds[n])));
        }
        return new JObject
        {
            ["crew"] = new JArray(states.Select(s => new JObject
            {
                ["nick"] = s.m.Nick, ["bot"] = s.Facts is null ? "нет связи" : s.m.Running ? null : "бот стоит",
            })),
            ["rows"] = rows,
            ["titles"] = titles,
            ["picks"] = picks,
            ["outside"] = others,
        };
    }

    // Ход цели одной строкой: «Мотыль: 6 из 10, Шкура: 2 из 5»; всё набрано — «готов к сдаче»; цели со счётом нет — null
    private static string? GoalProgress(QuestInfo q, WorldState w, AgentLookup lookup)
    {
        var parts = new List<string>();
        var all = true;
        foreach (var m in q.Monsters)
        {
            var (tid, need, have) = m.DropItem != 0 ? (m.DropItem, m.DropNeed, w.QuestItemCount(m.DropItem)) : (m.Tid, m.Need, m.Done ?? 0);
            if (need <= 0)
                continue;
            all &= have >= need;
            parts.Add($"{lookup.Name(tid)}: {Math.Min(have, need)} из {need}");
        }
        foreach (var i in q.Items.Where(i => i.Need > 0))
        {
            var have = w.QuestItemHave(i);
            all &= have >= i.Need;
            parts.Add($"{lookup.Name(i.Tid)}: {Math.Min(have, i.Need)} из {i.Need}");
        }
        return parts.Count == 0 ? null : all ? QueueFacts.ReadyText : string.Join(", ", parts);
    }

    // Факты участников без бота: план по правилам каждого («не брать» — свой)
    // Прикидка участника без бота по очереди группы — как сделает его бот (QuestFacts.EstimateByQueue)
    private static QuestFacts? ByQueue(Mate m, QuestQueue queue)
        => m.Conn is { LastWorld: { } w } c
            ? QuestFacts.EstimateByQueue(w, c.WithOffers(w).AvailableQuests ?? [], c.QuestCard, c.QuestPlaces, m.Rules, queue, c.Chains(), c.Prepared)
            : null;

    // Копия правил из окна: страница читает их не в потоке окна, а окно может править их в это время
    private static QuestSettings Copy(QuestSettings q)
        => new()
        {
            SkipNames = q.SkipNames.ToList(), StoneNames = q.StoneNames.ToList(),
            FightRadius = q.FightRadius, AutoGather = q.AutoGather,
        };

    // «Награда и бой»: по строке на участника (у одиночки и у выбранного участника — одна) — камни души по важности и предел погони
    private static JArray Members(string nick, QuestSettings rules, IReadOnlyList<Mate> mates)
        => new((mates.Count > 0 ? mates.Select(m => (m.Nick, m.Rules)) : [(nick, rules)]).Select(m => new JObject
        {
            ["nick"] = m.Nick,
            ["stones"] = new JArray(m.Rules.StoneNames),
            ["chase"] = m.Rules.FightRadius,
        }));

    // Правила у задания — для кнопок и пометок на странице: не брать;
    // уровень; другая локация или «место неизвестно»; место в цепочке
    private sealed class Marks(QuestSettings rules, Func<QuestInfo, QuestLevels> levels, Func<int, QuestWhere?> where,
        Func<int, QuestChain?> chain)
    {
        // Одно задание бывает на странице несколько раз (план, взятые) — место и цепочку считаем раз
        private readonly Dictionary<int, (QuestWhere? Where, QuestChain? Chain)> _known = [];

        public void Add(JObject view, QuestInfo q)
        {
            if (!_known.TryGetValue(q.Id, out var known))
                _known[q.Id] = known = (where(q.Id), chain(q.Id));
            view["dungeon"] = known.Where?.Elsewhere;
            view["inside"] = known.Where?.Inside;
            view["placeUnknown"] = known.Where?.Unknown == true;
            view["chain"] = known.Chain is { Links.Count: > 1 } c
                ? new JObject { ["n"] = c.Links.ToList().IndexOf(q.Id) + 1, ["of"] = c.Links.Count, ["fork"] = c.End == QuestChainEnd.Fork }
                : null;
            view["never"] = rules.Skips(q.Name);
            view["lv"] = levels(q).Label;
        }
    }

    private static QuestInfo HoldQuest(QuestHold h) => new(h.Id, h.Name, 0, QuestGoals.Parts, 0, [], []);

    private static JObject Hold(QuestHold h, Marks marks)
    {
        var view = new JObject
        {
            ["id"] = h.Id,
            ["name"] = h.Name,
            ["why"] = h.Why,
            ["until"] = h.Until?.ToLocalTime().ToString("HH:mm"),
        };
        marks.Add(view, HoldQuest(h));
        return view;
    }

    private static JObject Character(WorldState world, string tab) => new()
    {
        ["name"] = string.IsNullOrWhiteSpace(world.Host.Name) ? tab : world.Host.Name,
        ["level"] = world.Host.Level,
        ["class"] = PlayerClasses.Name(world.Host.Class),
        ["tab"] = tab,
    };

    private static JObject Step(QuestPlanStep s, int n, AgentLookup lookup, Marks marks)
    {
        var view = StepCore(s, n, lookup);
        marks.Add(view, s.Quest);
        return view;
    }

    private static JObject StepCore(QuestPlanStep s, int n, AgentLookup lookup) => new()
    {
        ["n"] = n,
        ["kind"] = s.Kind switch
        {
            QuestStepKind.Take => "взять",
            QuestStepKind.TurnIn => "сдать",
            QuestStepKind.Wait => "подождать",
            _ => "выполнить",
        },
        ["what"] = s.What,
        ["questId"] = s.Quest.Id,
        ["questName"] = s.Quest.Name,
        ["walk"] = s.Distance is { } d ? Math.Round(d) : null,
        ["place"] = s.Place is { } p
            ? new JObject
            {
                ["kind"] = p.Kind switch
                {
                    QuestPlaceKind.Giver => "даёт",
                    QuestPlaceKind.Award => "сдать",
                    QuestPlaceKind.Monster => "моб",
                    QuestPlaceKind.Resource => "ресурс",
                    QuestPlaceKind.Delivery => "выдача",
                    QuestPlaceKind.Vendor => "продаёт",
                    _ => "место",
                },
                ["name"] = p.Tid == 0 ? null : lookup.Name(p.Tid),
            }
            : null,
        ["along"] = s.Along,
        ["limit"] = s.Quest.TimeLimit > 0 || s.Quest.TimeLimitInside > 0,
        ["secondsLeft"] = s.Quest.SecondsLeft(DateTimeOffset.UtcNow),
    };

    // Почему план поставил этот шаг первым — только то, что действительно известно: лимит, цепочка, попутность
    private static IEnumerable<string> Why(QuestPlanStep s, QuestCard? card, AgentLookup lookup, Func<int, int, QuestLevels> levels)
    {
        yield return "Первый в плане: бот ставит вперёд срочные и ближайшие дела.";
        if (s.Quest.TimeLimit > 0 || s.Quest.TimeLimitInside > 0)
            yield return "У задания лимит времени — такие бот делает первыми.";
        if (card?.Award?.NextQuest is int next and not 0)
        {
            var name = lookup.Card?.Invoke(next)?.Quest.Name;
            yield return name is { Length: > 0 }
                ? $"После сдачи сразу придёт «{name}»{(levels(next, 0).Label is { } lv ? $" {lv}" : "")} — цепочка."
                : $"После сдачи сразу придёт следующее задание ({next}).";
        }
        if (s.Along)
            yield return "Сдать попутно: NPC рядом или по пути.";
    }

    private static JObject? Reward(QuestInfo q, WorldState world, ClientConnection conn, AgentLookup lookup, IReadOnlyList<string> stones)
    {
        if (q.RewardChoices is not { Count: > 1 } choices)
            return null;
        // Тот же поиск вещи, что у бота (с украшениями, знаками и камнями): страница показывает ту награду, что он возьмёт
        var catalog = conn.GearCatalog();
        var (choice, why) = QuestRewards.Pick(choices, world.Host.Class, catalog.Wearable ?? catalog.Gear, conn.RewardGear, stones);
        return new JObject
        {
            ["choice"] = choice,
            ["why"] = why,
            ["items"] = new JArray(choices[choice].Select(r => new JObject
            {
                ["name"] = lookup.Name(r.Tid) ?? $"#{r.Tid}",
                ["count"] = r.Count,
            })),
        };
    }

    private static JObject Brief(QuestInfo q, ClientConnection conn, WorldState world, AgentLookup lookup, Marks marks)
    {
        var card = conn.QuestCard(q.Id);
        var view = new JObject
        {
            ["id"] = q.Id,
            ["name"] = q.Name,
            ["goal"] = QuestGoals.Text(q.Goal),
            ["limit"] = q.TimeLimit > 0 || q.TimeLimitInside > 0,
            ["secondsLeft"] = q.SecondsLeft(DateTimeOffset.UtcNow),
            ["monsters"] = new JArray(q.Monsters.Select(m => new JObject
            {
                ["name"] = lookup.Name(m.Tid),
                ["need"] = m.Need,
                ["done"] = m.Done ?? 0,
                ["dropName"] = m.DropItem == 0 ? null : lookup.Name(m.DropItem),
                ["dropNeed"] = m.DropItem == 0 ? null : m.DropNeed,
                ["dropHave"] = m.DropItem == 0 ? null : world.QuestItemCount(m.DropItem),
            })),
            ["items"] = new JArray(q.Items.Select(i => new JObject
            {
                ["name"] = lookup.Name(i.Tid),
                ["need"] = i.Need,
                ["have"] = world.QuestItemHave(i),
            })),
            ["awardNpc"] = q.AwardNpc == 0 ? null : lookup.Name(q.AwardNpc),
            ["turnInSelf"] = card is { ByNpc: false },
            ["cat"] = QueueJson.Cat(card),
            ["reward"] = card?.Award is { } award ? Award(award) : null,
            ["thenQuest"] = card?.Award?.NextQuest is int next and not 0
                ? new JObject { ["id"] = next, ["name"] = lookup.Card?.Invoke(next)?.Quest.Name }
                : null,
        };
        marks.Add(view, q);
        return view;
    }

    private static JObject Offer(QuestInfo q, ClientConnection conn, AgentLookup lookup, Marks marks)
    {
        var card = conn.QuestCard(q.Id);
        var view = new JObject
        {
            ["id"] = q.Id,
            ["name"] = q.Name,
            ["goal"] = QuestGoals.Text(q.Goal),
            ["giver"] = q.GiverNpc == 0 ? null : lookup.Name(q.GiverNpc),
            ["frequency"] = card?.FrequencyText,
            ["limit"] = q.TimeLimitInside > 0 ? q.TimeLimitInside : null,
            ["hasChoice"] = q.RewardChoices is { Count: > 1 },
            ["cat"] = QueueJson.Cat(card),
            ["reward"] = card?.Award is { } award ? Award(award) : null,
        };
        marks.Add(view, q);
        return view;
    }

    private static JObject Award(QuestAward a) => new()
    {
        ["exp"] = a.Exp,
        ["money"] = a.Money,
        ["spirit"] = a.Spirit,
        ["reputation"] = a.Reputation,
    };

    // Группа этого персонажа для страницы: итог, участники с состояниями, вопрос перед «убрать» (те же слова, что в окне)
    private static JObject? GroupOf(CharacterTab tab, IReadOnlyList<QuestFacts>? estimate)
        => tab.CharacterNick is { Length: > 0 } nick ? tab.GroupService.Reply(null, nick, estimate)["groups"]!.FirstOrDefault() as JObject : null;

    private static JObject Party(WorldState world, JObject? group)
    {
        var party = world.Party;
        var ours = group is null ? [] : group["members"]!.Select(m => (string)m["nick"]!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return new JObject
        {
            ["group"] = group,
            ["loot"] = party.FreeLoot switch { true => "свободный", false => "случайный", null => null },
            ["members"] = new JArray(party.Members.Select(m => new JObject
            {
                // Посторонний — не вкладка группы (только если у этой вкладки есть группа)
                ["foreign"] = group is not null && m.Name.Length > 0 && !ours.Contains(m.Name),
                ["name"] = m.Name,
                ["level"] = m.Level,
                ["class"] = PlayerClasses.Name(m.Class),
                ["hp"] = m.Hp,
                ["maxHp"] = m.MaxHp,
                ["mp"] = m.Mp,
                ["maxMp"] = m.MaxMp,
                ["leader"] = m.Wid == party.LeaderWid,
                ["self"] = m.Wid == world.Host.Wid,
                ["distance"] = m.Position is { } p ? Math.Round(p.HorizontalDistanceTo(world.Host.Position)) : null,
            })),
        };
    }

    // Журнал группы: строки заданий и общего шага («Группа N: …») всех участников, с ником, по времени
    private static JArray GroupLog(IReadOnlyList<Mate> mates)
    {
        var lines = mates.SelectMany(m => m.Tab.RecentLog(300).Where(e => QuestLine(e) || e.Message.StartsWith("Группа ", StringComparison.Ordinal))
                .Select(e => (m.Nick, Entry: e)))
            .OrderBy(x => x.Entry.Time).ToList();
        return new JArray(lines.Skip(Math.Max(0, lines.Count - 150)).Select(x => new JObject
        {
            ["time"] = x.Entry.Time.ToString("HH:mm"),
            ["level"] = x.Entry.Level.ToString(),
            ["who"] = x.Nick,
            ["text"] = x.Entry.Message,
        }));
    }

    private static bool QuestLine(LogEntry e) =>
            e.Message.StartsWith("Задание", StringComparison.Ordinal)
            || e.Message.StartsWith("Задания:", StringComparison.Ordinal)
            || e.Message.StartsWith("NPC ", StringComparison.Ordinal)
            || e.Message.StartsWith("Скрипт задания", StringComparison.Ordinal)
            || e.Message.IndexOf("не убить за", StringComparison.Ordinal) >= 0;

    // Журнал: строки заданий из общего лога — тем же текстом, что бот пишет в окно и файл
    private static JArray Log(CharacterTab tab)
    {
        var lines = tab.RecentLog(300).Where(QuestLine).ToList();
        return new JArray(lines.Skip(Math.Max(0, lines.Count - 100)).Select(e => new JObject
        {
            ["time"] = e.Time.ToString("HH:mm"),
            ["level"] = e.Level.ToString(),
            ["source"] = e.Source,
            ["text"] = e.Message,
        }));
    }
}
