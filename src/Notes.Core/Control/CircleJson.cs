using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using Notes.Core.Brain;
using Notes.Core.Brain.Quests;
using Notes.Core.World;

namespace Notes.Core.Control;

/// <summary>Круг обменов («Гео») у персонажа — для страницы.</summary>
/// <param name="At">Где он по сумке заданий; null — ещё не прочитана.</param>
/// <param name="Giver">Кому нести: «NPC (x, y)» по номеру задания; не знаем — null.</param>
/// <param name="Running">Бот персонажа работает: то, что он сам сказал о круге (<see cref="QuestQueue.CircleOf"/>), — свежее.</param>
public sealed record CircleView(PreparedQuest Quest, ItemChainAt? At, Func<int, string?> Giver, bool Running)
{
    public ItemChain Chain => Quest.Chain!;
}

/// <summary>Строка круга обменов во вкладке «Очередь»: том, сколько осталось, что сейчас и что дальше; клетка участника группы.</summary>
public static class CircleJson
{
    /// <summary>Клетка того, кто ждёт остальных с наградой.</summary>
    public const string AtFinal = "ждёт на финале";

    internal static JObject Row(QueueFacts f, QuestQueueRow row, CircleView v, bool open)
    {
        var (kind, why) = State(f, row, v);
        var view = new JObject
        {
            ["id"] = row.Id, ["name"] = v.Quest.Title, ["lv"] = v.Quest.Levels.Label, ["chain"] = false, ["circle"] = true,
            ["n"] = v.At?.Tome ?? 0, ["of"] = v.Chain.Count, ["state"] = kind, ["why"] = why, ["cat"] = QueueJson.Cat(f.Card(v.Chain.Open)),
        };
        if (v.At is { } at)
            view["segs"] = new string(Enumerable.Range(1, v.Chain.Count).Select(n => n == at.Tome ? 'a' : Behind(f, at, n) == true ? 'd' : 'n').ToArray());
        if (QueueJson.PicksOf(f, row) is { Count: > 0 } picks)
            view["picks"] = picks;
        if (open)
            view["links"] = new JArray(Links(f, v).Select(l => new JObject { ["id"] = row.Id, ["name"] = l.Text, ["s"] = l.State }));
        return view;
    }

    internal static QueueCell Cell(QueueFacts f, QuestQueueRow row, CircleView v, IReadOnlyDictionary<int, uint>? refused)
    {
        if (v.Running && f.Queue.CircleOf(f.Nick).Aside is { } aside)
            return new QueueCell(aside.Kind, aside.Text, aside.Kind == "stuck" ? "red" : "", aside.Why);
        if (Stuck(f, v) is { } stuck)
            return new QueueCell("stuck", "застряла", "red", stuck);
        if (v.At is not { } at)
            return new QueueCell("wait", "ждёт", "warn", Unread);
        if (Refused(f, v, at, refused) is { } no)
            return new QueueCell("help", no.Text, "", $"{no.Why} — помогает");
        if (Ask(f, row, at))
            return new QueueCell("wait", "ждёт выбора", "warn", "награда на руках — выберите, какую");
        var why = $"{Text(v, at)} · {Next(f, v, at)}";
        return at.Stage switch
        {
            ItemChainStage.Final => new QueueCell("queued", AtFinal, "ok", why),
            ItemChainStage.Tomes => new QueueCell("queued", $"том {at.Tome}", "", why),
            _ => new QueueCell("queued", "начало круга", "blue", why),
        };
    }

    private const string Unread = "игра ещё грузит сумку заданий";

    private static (string Kind, string? Why) State(QueueFacts f, QuestQueueRow row, CircleView v)
    {
        if (Stuck(f, v) is { } stuck)
            return ("stuck", stuck);
        if (v.At is not { } at)
            return ("wait", Unread);
        var text = $"{Text(v, at)} · {Next(f, v, at)}";
        if (f.Running && f.Queue.Notes.TryGetValue(row.Id, out var note))
            return ("wait", note);
        if (f.Running && f.Queue.CircleOf(f.Nick) is { Doing: not null, Aside: null })
            return ("act", text);
        if (Refused(f, v, at, null) is { } no)
            return ("wait", no.Why);
        return Ask(f, row, at) ? ("wait", "награда на руках — выберите, какую") : ("queued", text);
    }

    private static string? Stuck(QueueFacts f, CircleView v)
        => f.Queue.IsStuck(v.Quest.Common, f.Now) && f.Queue.Stuck.TryGetValue(v.Quest.Common, out var s)
            ? "застряла: " + s.Why + (s.Until is { } until ? $", повтор в {until.ToLocalTime():HH:mm}" : "") : null;

    private static bool Ask(QueueFacts f, QuestQueueRow row, ItemChainAt at) => at.Stage == ItemChainStage.Final && f.Picks(row).Any(p => p.Id == 0);

    private static (string Text, string Why)? Refused(QueueFacts f, CircleView v, ItemChainAt at, IReadOnlyDictionary<int, uint>? refused)
        => f.Level < v.Chain.MinLevel ? ("мал уровень", $"ждёт {v.Chain.MinLevel} уровня")
            : f.Level > v.Chain.MaxLevel ? ("перерос", $"уровень выше {v.Chain.MaxLevel} — награды уже нет")
            : at.Quest == v.Chain.Open && refused?.TryGetValue(at.Quest, out var code) == true && code == 21 ? ("сегодня уже прошёл", "сегодня круг уже пройден") : null;

    private static string Text(CircleView v, ItemChainAt at)
    {
        if (at.Stage == ItemChainStage.Final)
            return at.Taken ? "награда взята — осталось сдать" : "все тома пройдены";
        if (at.Stage == ItemChainStage.Start)
            return "начало круга";
        var left = v.Chain.Left(at.Tome);
        return $"том {at.Tome} из {v.Chain.Count} · осталось {(left.Min == left.Max ? $"{left.Min}" : $"{left.Min}–{left.Max}, обычно {left.Usual:0}")}";
    }

    private static string Next(QueueFacts f, CircleView v, ItemChainAt at)
    {
        var item = at.Item == 0 ? null : f.ItemName?.Invoke(at.Item) ?? (at.Tome > 0 ? $"том {at.Tome}" : null);
        return (at.Taken ? "сейчас: сдать награду" : item is null ? "сейчас: взять знак" : $"сейчас: отдать «{item}»")
               + (v.Giver(at.Quest) is { } npc ? $" — {npc}" : "");
    }

    // Том позади: пройден (true), перескочили (null); ещё впереди — false. Раньше первого, который бот видел на этом круге, — просто позади
    private static bool? Behind(QueueFacts f, ItemChainAt at, int tome)
    {
        if (at.Stage == ItemChainStage.Start || at.Stage == ItemChainStage.Tomes && tome >= at.Tome)
            return false;
        var seen = f.Queue.CircleOf(f.Nick).Tomes;
        return seen.Count == 0 || tome < seen[0] || seen.Contains(tome) || at.Stage == ItemChainStage.Tomes && !seen.Contains(at.Tome) ? true : null;
    }

    private static IEnumerable<(string Text, string State)> Links(QueueFacts f, CircleView v)
    {
        if (v.At is not { } at)
            yield break;
        var chain = v.Chain;
        string At(int quest) => v.Giver(quest) is { } npc ? $" — {npc}" : "";
        static string Name(IReadOnlyList<int> tomes) => $"{(tomes.Count == 1 ? "том" : "тома")} {string.Join(", ", tomes)}";
        yield return ($"начало круга{At(at.Stage == ItemChainStage.Start ? at.Quest : chain.Open)}", at.Stage == ItemChainStage.Start ? "act" : "done");
        var all = Enumerable.Range(1, chain.Count).ToList();
        var seen = f.Queue.CircleOf(f.Nick).Tomes;
        var passed = all.Where(n => Behind(f, at, n) == true).ToList();
        // Круг видели не с начала — какие из прежних прошли, а какие перескочили, не знаем
        var before = passed.Where(n => !seen.Contains(n)).ToList();
        if (before.Count > 0)
            yield return ($"{(before.Count == 1 ? $"том {before[0]}" : $"тома {before[0]}–{before[before.Count - 1]}")} позади", "done");
        if (passed.Except(before).ToList() is { Count: > 0 } done)
            yield return ($"{Name(done)} — {(done.Count == 1 ? "пройден" : "пройдены")}", "done");
        if (all.Where(n => Behind(f, at, n) is null).ToList() is { Count: > 0 } skipped)
            yield return ($"{Name(skipped)} — перескочили", "next");
        if (at.Tome > 0)
        {
            yield return ($"том {at.Tome}{At(at.Quest)}", "act");
            var next = chain.Next(at.Tome).Select(x => $"{x.Tome}{(x.Percent < 100 ? $" ({x.Percent} %)" : "")}").ToList();
            if (next.Count > 0)
                yield return ($"дальше том {(next.Count == 1 ? next[0] : $"{string.Join(", ", next.Take(next.Count - 1))} или {next[next.Count - 1]}")}", "next");
        }
        else if (at.Stage == ItemChainStage.Start)
            yield return ($"тома 1–{chain.Count}: за каждый — один из следующих", "next");
        yield return ($"награда{At(chain.FinalOf(f.Level))}", at.Stage == ItemChainStage.Final ? "act" : "next");
    }
}
