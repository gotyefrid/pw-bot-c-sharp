using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Brain;
using Notes.Core.Brain.Group;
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
/// бот стоит — прикидка по тем же правилам. Ничего не меняет и не ищет новых полей в клиенте.
/// </summary>
internal static class QuestPageState
{
    // Что берём из окна одним заходом в его поток: правила (копии — окно их правит), команды запуска и отчёт бота
    private sealed record UiState(QuestSettings Rules, QuestOrderState Orders, QuestReport? Report, string Status, bool Running, string Mode, string Tab, string Group);

    public static JObject Build(CharacterTab tab)
    {
        try
        {
            return BuildCore(tab);
        }
        catch (Exception e)
        {
            return Problem($"Не удалось собрать состояние: {e.Message}");
        }
    }

    private static JObject Problem(string text) => new() { ["ok"] = false, ["problem"] = text };

    private static JObject BuildCore(CharacterTab tab)
    {
        if (tab.Connection is not { } conn)
            return Problem("Клиент не подключён");
        if (conn.LastWorld is not { } world)
        {
            var empty = Problem("Мир ещё не прочитан — подключитесь и запустите бота");
            empty["updated"] = DateTime.Now.ToString("HH:mm:ss");
            return empty;
        }

        var ui = ControlCommands.OnUi(() => new UiState(
            Copy(tab.Settings.Quests), tab.QuestOrders.State, tab.IsRunning ? conn.Bot?.Brain.Part<IQuestReport>()?.Report : null,
            tab.BotState, tab.IsRunning, BotModes.Title(tab.Mode), tab.TabTitle, GroupBoard.Shared.GroupOf(tab.Nick ?? "")));

        var view = new JObject
        {
            ["ok"] = true,
            ["mode"] = ui.Mode,
            ["status"] = ui.Status,
            ["running"] = ui.Running,
            ["tab"] = ui.Tab,
            ["skips"] = new JArray(ui.Rules.SkipNames),
            ["fromBot"] = ui.Report is not null,
            ["rules"] = QuestCommand.Rules(ui.Rules, ui.Orders),
            ["updated"] = DateTime.Now.ToString("HH:mm:ss"),
            ["character"] = Character(world, ui.Tab),
            ["party"] = Party(world, ui.Group),
            ["log"] = Log(tab),
        };

        if (world.Quests is not { } taken)
        {
            view["ok"] = false;
            view["problem"] = "Задания не читаются: включите режим «Выполнение квестов»";
            return view;
        }

        var lookup = conn.Lookup();
        var orders = new QuestOrders { State = ui.Orders };
        var marks = new Marks(ui.Rules, orders, id => taken.FirstOrDefault(q => q.Id == id));
        var offers = (world.AvailableQuests ?? []).Where(q => !ui.Rules.Skips(q.Name)).ToList();
        var report = ui.Report;
        var plan = report?.Plan ?? QuestRules.Plan(world, taken, offers, conn.QuestCard, conn.QuestPlaces, ui.Rules, orders);

        view["plan"] = new JObject
        {
            ["steps"] = new JArray(plan.Steps.Select((s, i) => Step(s, i + 1, lookup, marks))),
            ["notes"] = new JArray(plan.Notes),
        };
        view["taken"] = new JArray(taken.Select(q => Brief(q, conn, world, lookup, marks)));
        view["available"] = new JArray(offers.Select(q => Offer(q, conn, lookup, marks)));
        view["deferred"] = new JArray((report?.Deferred ?? []).Select(h => Hold(h, marks)));
        // Бот стоит — сами показываем то, что он не станет брать из-за цели
        view["notTaken"] = new JArray((report?.NotTaken ?? offers.Select(q => (Quest: q, Why: QuestRules.CannotDo(q, ui.Rules, orders)))
            .Where(x => x.Why is not null).Select(x => new QuestHold(x.Quest.Id, x.Quest.Name, x.Why!, null)).ToList()).Select(h => Hold(h, marks)));
        view["gameRefused"] = new JArray((report?.GameRefused ?? []).Select(g => new JObject
        {
            ["why"] = g.Why,
            ["count"] = g.Quests.Count,
            ["quests"] = new JArray(g.Quests.Select(q => new JObject { ["id"] = q.Id, ["name"] = q.Name })),
        }));

        if ((report?.Current ?? plan.Steps.FirstOrDefault()) is { } first)
        {
            var card = conn.QuestCard(first.Quest.Id);
            view["now"] = new JObject
            {
                ["step"] = Step(first, 1, lookup, marks),
                ["quest"] = card is null ? null : AgentView.Card(card, conn.QuestPlaces(card, world.Host.Position), world, lookup, null, null),
                ["reward"] = Reward(first.Quest, world, conn, lookup, ui.Rules.StoneNames),
                ["why"] = new JArray(Why(first, card, lookup, marks)),
            };
        }

        return view;
    }

    // Копия правил из окна: страница читает их не в потоке окна, а окно может править их в это время
    private static QuestSettings Copy(QuestSettings q)
        => new() { SkipNames = q.SkipNames.ToList(), PinnedNames = q.PinnedNames.ToList(), ForceNames = q.ForceNames.ToList(), StoneNames = q.StoneNames.ToList() };

    // Правила у задания — для кнопок и пометок на странице: сейчас, закреплено (место), пропустить сейчас, не брать, всё равно брать
    private sealed class Marks(QuestSettings rules, QuestOrders orders, Func<int, QuestInfo?> parent)
    {
        public void Add(JObject view, QuestInfo q)
        {
            var urgent = QuestRules.Urgent(q, rules, orders, parent);
            view["now"] = urgent == 0;
            view["pin"] = urgent > 0 ? urgent : null;
            view["skipNow"] = orders.State.SkipNow.Contains(q.Id);
            view["never"] = rules.Skips(q.Name);
            view["force"] = rules.Forces(q.Name);
        }

        public int? Rank(QuestInfo q) => QuestRules.Urgent(q, rules, orders, parent);
    }

    private static JObject Hold(QuestHold h, Marks marks)
    {
        var view = new JObject
        {
            ["id"] = h.Id,
            ["name"] = h.Name,
            ["why"] = h.Why,
            ["until"] = h.Until?.ToLocalTime().ToString("HH:mm"),
        };
        marks.Add(view, new QuestInfo(h.Id, h.Name, 0, QuestGoals.Parts, 0, [], []));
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
    private static IEnumerable<string> Why(QuestPlanStep s, QuestCard? card, AgentLookup lookup, Marks marks)
    {
        yield return marks.Rank(s.Quest) switch
        {
            0 => "Вы нажали «пройти сейчас» — бот делает это задание первым.",
            { } pin => $"Закреплено первым (место {pin}) — бот делает такие задания раньше остальных.",
            _ => "Первый в плане: бот ставит вперёд срочные и ближайшие дела.",
        };
        if (s.Quest.TimeLimit > 0 || s.Quest.TimeLimitInside > 0)
            yield return "У задания лимит времени — такие бот делает первыми.";
        if (card?.Award?.NextQuest is int next and not 0)
        {
            var name = lookup.Card?.Invoke(next)?.Quest.Name;
            yield return name is { Length: > 0 }
                ? $"После сдачи сразу придёт «{name}» — цепочка."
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
            ["levelMin"] = card is { MinLevel: > 0 } ? card.MinLevel : null,
            ["levelMax"] = card is { MaxLevel: > 0 } ? card.MaxLevel : null,
            ["frequency"] = card?.FrequencyText,
            ["limit"] = q.TimeLimitInside > 0 ? q.TimeLimitInside : null,
            ["hasChoice"] = q.RewardChoices is { Count: > 1 },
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

    private static JObject Party(WorldState world, string group)
    {
        var party = world.Party;
        var ours = GroupBoard.Shared.Members(group).Select(t => t.Nick).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var status = GroupBoard.Shared.StatusOf(world.Host.Name);
        return new JObject
        {
            // Группа вкладок (сторож пати): имя, что делает, предупреждение, кого нет на связи; раздел лута — у собранной пати
            ["group"] = group.Length == 0 ? null : new JObject
            {
                ["name"] = group,
                ["line"] = status?.Line,
                ["warning"] = status?.Warning,
                ["missing"] = new JArray(status?.Missing ?? []),
            },
            ["loot"] = party.FreeLoot switch { true => "свободный", false => "случайный", null => null },
            ["members"] = new JArray(party.Members.Select(m => new JObject
            {
                // Посторонний — не вкладка группы (только если у этой вкладки есть группа)
                ["foreign"] = group.Length > 0 && m.Name.Length > 0 && !ours.Contains(m.Name),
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

    // Журнал: строки заданий из общего лога — тем же текстом, что бот пишет в окно и файл
    private static JArray Log(CharacterTab tab)
    {
        static bool QuestLine(LogEntry e) =>
            e.Message.StartsWith("Задание", StringComparison.Ordinal)
            || e.Message.StartsWith("Задания:", StringComparison.Ordinal)
            || e.Message.StartsWith("NPC ", StringComparison.Ordinal)
            || e.Message.StartsWith("Скрипт задания", StringComparison.Ordinal)
            || e.Message.IndexOf("не убить за", StringComparison.Ordinal) >= 0;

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
