using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using Notes.Core.Brain;
using Notes.Core.Brain.Group;
using Notes.Core.Brain.Team;
using Notes.Core.World;

namespace Notes.Core.Control;

/// <summary>
/// Блок <c>team</c> группы — задания группы с табло (<see cref="TeamBoard"/>) для страницы заданий и ответа канала <c>group</c>:
/// состояние и фаза общего шага, шаг с ролями (что делает, сколько до места), очередь группы, что группа не берёт, выпавшие,
/// участники (уровень, в заданиях ли), не общие задания («Задания группы»: кому нужно, у кого нет и почему) и таблица «задание ×
/// участник» — кому чего не хватает. Только чтение табло.
/// </summary>
public static class TeamJson
{
    // Коды проверки игры «можно взять» (QuestRefusals) — как в TeamPlanner
    private const uint JournalFull = 4, JournalFull2 = 5, Handed = 6, YoungLevel = 7, OldLevel = 8, WrongClass = 13, NotYet = 15;

    /// <summary>Сколько шагов очереди в кратком блоке (ответ агенту).</summary>
    public const int BriefQueue = 10;

    /// <summary>Сколько шагов очереди странице: дальше — только число (у живой группы очередь бывает на 120 шагов, ~25 КБ каждую секунду).</summary>
    public const int PageQueue = 15;

    /// <summary>Фаза прикидки, когда ботов группы в заданиях нет, а очередь посчитана по фактам без бота.</summary>
    public const string StandPhase = "прикидка: группа стоит — порядок можно готовить до «Старт»";

    /// <summary>Фаза прикидки, когда в заданиях один бот: остальные посчитаны по фактам без бота.</summary>
    public const string OnePhase = "прикидка: в заданиях один — общий шаг не начат";

    /// <summary>
    /// <c>state</c>: work | gather — группа делает шаг; hold — ждёт выпавших; stopped — остановлена (почему — в <c>phase</c>);
    /// estimate — прикидка (боты стоят или шаг ещё не выбран); idle — в заданиях меньше двух, каждый сам.
    /// <paramref name="estimate"/> — факты участников без бота (<see cref="QuestFacts.Estimate"/>): живых фактов на табло меньше двух —
    /// очередь считается по ним (живые факты важнее), <c>state</c> = estimate (или stopped); <c>stand</c> («группа стоит») — только когда
    /// живых фактов нет вовсе.
    /// <paramref name="full"/> — для страницы: очередь до <see cref="PageQueue"/> шагов и таблица заданий; иначе (ответ агенту) — очередь
    /// до <see cref="BriefQueue"/> шагов и без таблицы: у персонажей с сотней заданий она на сотни тысяч знаков. <c>queueCount</c> — сколько
    /// шагов всего.
    /// </summary>
    public static JObject Build(GroupViewModel view, TeamBoard team, DateTime now, bool full = true, Func<string, string?>? reviver = null,
        IReadOnlyList<QuestFacts>? estimate = null, TeamScope scope = TeamScope.Any, QuestQueue? groupQueue = null)
    {
        var group = view.Id.ToString();
        var nicks = view.Members.Select(m => m.Nick).ToList();
        var live = team.Of(nicks, now).Where(f => f.Alive).ToList();
        var guess = live.Count < 2 && estimate is not null;
        var stand = guess && live.Count == 0;
        var facts = guess
            ? nicks.Select(n => live.FirstOrDefault(f => Same(f.Nick, n)) ?? estimate!.FirstOrDefault(f => Same(f.Nick, n))).Where(f => f is not null).Select(f => f!).ToList()
            : live;
        var task = team.Current(group);
        var hold = team.Hold(group);
        var lost = team.Lost(group).Select(l => l.Reviving(reviver?.Invoke(l.Nick))).ToList();
        var trip = team.ShownTrip(group, now);
        var stopped = team.Stopped(group);
        // Начатые группой — как у бота: доводит, не «не общие»
        var choice = facts.Count >= 2 ? TeamPlanner.Choose(facts, scope, team.Started(group), groupQueue is not null) : null;
        var uncommon = choice?.Uncommon ?? [];
        var step = task?.Candidate ?? (hold is null && trip is null ? choice?.Step : null);
        var (state, phase) = task is not null ? (task.Phase == TeamPhase.Gather ? "gather" : "work", task.PhaseText)
            : trip is not null ? ("learn", trip.Text)
            : hold is { Joining: true } ? ("hold", "ждём, пока все войдут в задания — шаг не начинаем")
            : hold is not null ? ("hold", $"ждём выпавших до {hold.Until.ToLocalTime():HH:mm} — новый шаг не начинаем")
            : live.Count < 2 && stopped is not null ? ("stopped", $"группа остановлена: {stopped}")
            : groupQueue is { State.Rows.Count: 0 } ? ("estimate", TeamView.EmptyQueue)
            : facts.Count < 2 ? ("idle", "в заданиях меньше двух — каждый идёт своим планом")
            : groupQueue is not null && step is null ? ("estimate", TeamPlanner.ChoiceWait(facts) ?? TeamView.NothingInQueue)
            : guess ? ("estimate", stand ? StandPhase : OnePhase)
            : ("estimate", step is null ? "общих дел нет" : "прикидка: общий шаг ещё не начат");
        var at = task?.At ?? step?.Step.At;

        QuestFacts? FactsOf(string nick) => facts.FirstOrDefault(f => Same(f.Nick, nick));
        TeamLost? LostOf(string nick) => lost.FirstOrDefault(l => Same(l.Nick, nick));

        var block = new JObject
        {
            ["state"] = state,
            ["phase"] = phase,
            ["stand"] = stand && facts.Count >= 2,
            ["stopped"] = stopped,
            ["hold"] = hold is null ? null : new JObject
            {
                ["names"] = hold.Names, ["until"] = hold.Until.ToLocalTime().ToString("HH:mm"), ["joining"] = hold.Joining,
            },
            ["lost"] = new JArray(lost.Where(l => !l.Joining).Select(l => new JObject
            {
                ["nick"] = l.Nick,
                ["why"] = l.Why,
                ["until"] = l.Until.ToLocalTime().ToString("HH:mm"),
                ["waited"] = l.Waited(now),
            })),
            ["members"] = new JArray(nicks.Select(n => FactsOf(n) is { } f
                ? new JObject { ["nick"] = n, ["inQuests"] = live.Contains(f), ["level"] = f.Level, ["doing"] = f.Doing }
                : new JObject { ["nick"] = n, ["inQuests"] = false })),
            // Не общие — своим списком (uncommon), не в «не берёт»
            ["notTaken"] = new JArray((choice?.NotTaken ?? []).Where(x => uncommon.All(u => u.Text != x))),
            ["uncommonCount"] = uncommon.Count,
            ["uncommon"] = new JArray(uncommon.Take(full ? int.MaxValue : BriefQueue).Select(u => new JObject
            {
                ["quest"] = u.Quest,
                ["root"] = u.Root,
                ["name"] = NameOf(u.Title),
                ["title"] = u.Title,
                ["need"] = new JArray(u.Need),
                ["of"] = u.Of,
                ["lack"] = new JArray(u.Lack),
            })),
        };

        if (step is not null)
        {
            block["step"] = new JObject
            {
                ["what"] = step.Step.What,
                ["why"] = step.Why,
                ["row"] = RowText(step),
                ["quest"] = step.Step.Quest,
                ["root"] = step.Step.Root,
                ["name"] = NameOf(step.Step.Title),
                ["hold"] = step.Hold,
                ["progress"] = step.Progress,
                ["roles"] = new JArray(nicks.Select(n =>
                {
                    var f = FactsOf(n);
                    var role = step.Roles.FirstOrDefault(r => Same(r.Nick, n));
                    var (kind, text) = LostOf(n) is { } gone
                        ? (gone.Joining ? "off" : "lost", gone.Text(now))
                        : role is not null ? (KindName(role.Kind), role.Text)
                        : f is not null ? ("help", "помогает")
                        : ("off", "бот не в заданиях");
                    return new JObject
                    {
                        ["nick"] = n,
                        ["kind"] = kind,
                        ["text"] = text,
                        ["doing"] = f?.Doing,
                        ["distance"] = f is not null && at is { } place ? Math.Round(f.Position.HorizontalDistanceTo(place)) : null,
                    };
                })),
            };
        }

        var queue = choice?.Queue ?? [];
        block["queueCount"] = queue.Count;
        block["catchUp"] = queue.Count(c => c.Row == TeamRow.CatchUp);
        block["queue"] = new JArray(queue.Take(full ? PageQueue : BriefQueue).Select((c, i) => new JObject
        {
            ["n"] = i + 1,
            ["what"] = c.Step.What,
            ["why"] = c.Why,
            ["row"] = RowText(c),
            ["tone"] = c.Row switch { TeamRow.CatchUp or TeamRow.Timed => "warn", TeamRow.Common when RowText(c) == "вместе" => "ok", _ => "" },
            ["current"] = task is not null && c.Step.Root == task.Step.Root && TeamStep.Compare(c.Step, task.Step) == 0,
            ["quest"] = c.Step.Quest,
            ["root"] = c.Step.Root,
            ["name"] = NameOf(c.Step.Title),
            ["need"] = new JArray(c.Roles.Where(r => r.Kind == TeamRoleKind.Need).Select(r => r.Nick)),
            ["help"] = new JArray(c.Roles.Where(r => r.Kind is TeamRoleKind.Help or TeamRoleKind.Done).Select(r => r.Nick)),
            ["cannot"] = new JArray(c.Roles.Where(r => r.Kind == TeamRoleKind.Cannot).Select(r => $"{r.Nick}: {r.Why}")),
        }));
        if (full)
        {
            // «Не берёт» с номером задания — странице для уровня и порядка
            block["notTakenRows"] = new JArray((choice?.NotTaken ?? []).Select((text, i) => (Text: text, Root: choice!.NotTakenRoots[i]))
                .Where(x => uncommon.All(u => u.Text != x.Text)).Select(x => new JObject
                {
                    ["quest"] = x.Root,
                    ["name"] = x.Text.IndexOf("»:", StringComparison.Ordinal) is > 0 and var end ? NameOf(x.Text.Substring(0, end + 1)) : null,
                    ["text"] = x.Text,
                }));
            block["quests"] = Matrix(facts, nicks, uncommon.Select(u => u.Root).ToHashSet());
        }
        return block;
    }

    // «Все задания»: строка на задание (по ключу цепочки) из планов и отложенного участников, клетка на участника — что у него с ним
    private static JArray Matrix(IReadOnlyList<QuestFacts> facts, IReadOnlyList<string> nicks, HashSet<int> uncommon)
    {
        var rows = new List<(int Root, int Quest, string Title)>();
        foreach (var f in facts)
        {
            foreach (var s in f.Steps.Where(s => rows.All(r => r.Root != s.Root)))
                rows.Add((s.Root, s.Quest, s.Title));
            foreach (var h in f.Held.Where(h => rows.All(r => r.Root != h.Id && r.Quest != h.Id)))
                rows.Add((h.Id, h.Id, string.IsNullOrWhiteSpace(h.Name) ? $"служебное {h.Id}" : $"«{h.Name}»"));
        }

        return new JArray(rows.Select(r => new JObject
        {
            ["quest"] = r.Quest,
            ["root"] = r.Root,
            ["title"] = r.Title,
            ["name"] = NameOf(r.Title),
            ["taken"] = facts.Any(f => f.Journal.Contains(r.Root) || f.Journal.Contains(r.Quest)),
            ["uncommon"] = uncommon.Contains(r.Root),
            ["cells"] = new JArray(nicks.Select(n => facts.FirstOrDefault(f => Same(f.Nick, n)) is { } f ? Cell(f, r.Root, r.Quest) : new JObject
            {
                ["nick"] = n,
                ["text"] = "нет данных",
                ["tone"] = "",
            })),
        }));
    }

    /// <summary>Что у участника с заданием (ключ <paramref name="root"/>): текст и цвет клетки, пояснение — причина.</summary>
    public static JObject Cell(QuestFacts f, int root, int quest)
    {
        var step = f.StepOf(root);
        uint? code = f.Refused.TryGetValue(root, out var c) ? c : null;
        var held = f.Held.FirstOrDefault(h => h.Id == root || h.Id == quest || h.Id == step?.Quest);
        var (text, tone, why) = held is not null ? (held.Until is { } until ? $"отложено до {until.ToLocalTime():HH:mm}" : "не берёт", "warn", held.Why)
            : step?.Kind == QuestStepKind.Take ? (step.Ready ? "можно взять" : "пока не взять", step.Ready ? "blue" : "", (string?)null)
            : step?.Kind == QuestStepKind.TurnIn ? ("готово к сдаче", "ok", null)
            : step?.Kind == QuestStepKind.Wait ? (step.Progress ?? "ждёт", "", null)
            : step is not null ? (step.Targets.Count > 0 ? step.Progress ?? "выполняет" : "делает", "warn", null)
            : code is { } refused ? (Refusal(refused).Text, Refusal(refused).Tone, QuestRefusals.Text(refused))
            : f.Journal.Contains(root) ? ("взято", "", null)
            : ("—", "", null);
        return new JObject { ["nick"] = f.Nick, ["text"] = text, ["tone"] = tone, ["why"] = why };
    }

    /// <summary>Отказ игры «можно взять» коротко и цвет клетки — одни слова для «Все задания» и колонок очереди.</summary>
    public static (string Text, string Tone) Refusal(uint code) => code switch
    {
        Handed => ("сдал", ""),
        YoungLevel => ("мал уровень", "red"),
        OldLevel => ("перерос", ""),
        NotYet => ("не дошёл", ""),
        JournalFull or JournalFull2 => ("журнал полон", "red"),
        WrongClass => ("не его класс", ""),
        _ => ("не дают", ""),
    };

    /// <summary>
    /// Для страницы: уровни (<c>lv</c>) шагу и всем спискам блока. Таблица, «не общие» и «не берёт» — по уровню; очередь шагов — порядок дел,
    /// её не сортируем.
    /// </summary>
    public static void AddLevels(JObject? team, Func<int, int, QuestLevels> levels)
    {
        foreach (var key in new[] { "quests", "uncommon", "notTakenRows" })
            QueueJson.AddLevels(team, key, levels, sort: true);
        QueueJson.AddLevels(team, "queue", levels, sort: false);
        if (team?["step"] is JObject step)
            step["lv"] = levels((int)step["quest"]!, (int)step["root"]!).Label;
    }

    // Метка строки очереди; общее, нужное одному (остальные помогают), — «только Ник»
    private static string RowText(TeamCandidate c) => c.Row switch
    {
        TeamRow.Timed => "идёт время",
        TeamRow.CatchUp => "догоняем",
        TeamRow.Common => c.Needers.ToList() is { Count: 1 } one && c.Roles.Count > 1 ? $"только {one[0]}" : "вместе",
        TeamRow.Flush => "сдаём готовое",
        TeamRow.Queued => "очередь",
        _ => "позже",
    };

    private static string KindName(TeamRoleKind kind) => kind switch
    {
        TeamRoleKind.Need => "need",
        TeamRoleKind.Done => "done",
        TeamRoleKind.Help => "help",
        _ => "cannot",
    };

    // Название для правила «не брать» из «Название» (у служебного названия нет — правило только по номеру)
    private static string? NameOf(string title)
        => title.Length > 2 && title[0] == '«' && title[title.Length - 1] == '»' ? title.Substring(1, title.Length - 2) : null;

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
