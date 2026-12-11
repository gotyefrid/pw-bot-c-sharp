using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.World;

namespace Notes.Core.Brain;

/// <summary>Шаг плана заданий: взять у NPC, выполнить цель, подождать, сдать NPC.</summary>
public enum QuestStepKind { Take, Do, Wait, TurnIn }

/// <summary>
/// Шаг плана: что сделать (<see cref="What"/> — словами), с каким заданием, где (<see cref="Place"/>; null — где угодно или места
/// не знаем) и сколько идти от предыдущего шага (по земле, м; null — места не знаем).
/// </summary>
public sealed record QuestPlanStep(QuestStepKind Kind, QuestInfo Quest, QuestPlace? Place, string What)
{
    public float? Distance { get; init; }
}

/// <summary>План: шаги по порядку и заметки (что сделается само, чего бот не умеет, чьих мест не знаем).</summary>
public sealed record QuestPlan(IReadOnlyList<QuestPlanStep> Steps, IReadOnlyList<string> Notes);

/// <summary>
/// Что брать, делать и сдавать — по порядку, без LLM. Каждый следующий шаг — ближайший к месту предыдущего из тех, что уже можно
/// делать (выполнить — после «взять», сдать — после «выполнить»): так задания с одним NPC берутся и сдаются пачкой, а цели в
/// одной стороне делаются за один заход. Задание с лимитом времени: взял — дальше сразу его цель и сдача. Сдаётся само — шага
/// «сдать» нет.
/// </summary>
public static class QuestPlanner
{
    private sealed class Node(QuestStepKind kind, QuestInfo quest, QuestCard? card, string what, Func<QuestPlace, bool>? where)
    {
        public QuestStepKind Kind { get; } = kind;
        public QuestInfo Quest { get; } = quest;
        public QuestCard? Card { get; } = card;
        public string What { get; } = what;
        // Какие места задания годятся для шага; null — шаг делается где угодно
        public Func<QuestPlace, bool>? Where { get; } = where;
        public Node? After { get; init; }
    }

    /// <summary>
    /// План для персонажа в <paramref name="from"/>: <paramref name="taken"/> — принятые задания (с прогрессом из снимка
    /// <paramref name="w"/>), <paramref name="offers"/> — которые можно взять. <paramref name="card"/> — карточка по номеру,
    /// <paramref name="places"/> — места задания, ближайшие к точке. <paramref name="reached"/> — задания «дойти до места», где
    /// персонаж уже побывал (игра это засчитала).
    /// </summary>
    public static QuestPlan Plan(WorldState w, IEnumerable<QuestInfo> taken, IEnumerable<QuestInfo> offers, Func<int, QuestCard?> card,
        Func<QuestCard, Position, IReadOnlyList<QuestPlace>> places, Position from, ICollection<int>? reached = null)
    {
        var notes = new List<string>();
        var nodes = new List<Node>();
        var journal = taken.ToList();
        // Действует подзадание: у задания из подзаданий своей цели нет
        foreach (var q in journal.Where(q => q.Goal != QuestGoals.Parts))
        {
            var c = card(q.Id);
            nodes.AddRange(Work(w, q, c, done: Done(w, q, c, reached), taken: null, notes));
        }
        foreach (var q in offers.Where(o => journal.All(t => t.Id != o.Id)))
        {
            var c = card(q.Id);
            var take = new Node(QuestStepKind.Take, q, c, $"взять «{q.Name}»", p => p.Kind == QuestPlaceKind.Giver);
            nodes.Add(take);
            if (q.Goal == QuestGoals.Parts || q.Options.Count > 0)
                notes.Add($"«{q.Name}»: что делать, станет видно после взятия (подзадания выдаст игра)");
            else
                nodes.AddRange(Work(w, q, c, done: false, taken: take, notes));
        }

        return new QuestPlan(Order(nodes, card, places, from, notes), notes);
    }

    // Шаги взятого (или берущегося — после take) задания: цель, если не выполнена, и сдача NPC, если сдаётся NPC
    private static List<Node> Work(WorldState w, QuestInfo q, QuestCard? c, bool done, Node? taken, List<string> notes)
    {
        var steps = new List<Node>();
        // Что из цели ещё не набрано: мобы (их предметы) и предметы
        var mobs = q.Monsters.Where(m => !QuestBehavior.Enough(w, m)).Select(m => m.Tid).ToHashSet();
        var items = q.Items.Where(i => w.QuestItemHave(i) < i.Need).Select(i => i.Tid).ToHashSet();
        Node? work = null;
        if (!done)
        {
            work = q.Goal switch
            {
                QuestGoals.Kill => new Node(QuestStepKind.Do, q, c, $"«{q.Name}»: убить",
                    p => p.Kind == QuestPlaceKind.Monster && mobs.Contains(p.Tid)) { After = taken },
                QuestGoals.Collect => new Node(QuestStepKind.Do, q, c, $"«{q.Name}»: собрать",
                    p => (p.Kind == QuestPlaceKind.Resource && (p.ForItem == 0 || items.Contains(p.ForItem)))
                         || (p.Kind == QuestPlaceKind.Monster && mobs.Contains(p.Tid))) { After = taken },
                QuestGoals.Reach => new Node(QuestStepKind.Do, q, c, $"«{q.Name}»: дойти до места", p => p.Kind == QuestPlaceKind.Zone) { After = taken },
                QuestGoals.Instant when c?.WaitSeconds is > 0 and var seconds =>
                    new Node(QuestStepKind.Wait, q, c, $"«{q.Name}»: подождать {seconds} с", null) { After = taken },
                QuestGoals.Talk or QuestGoals.Instant => null,
                _ => new Node(QuestStepKind.Do, q, c, $"«{q.Name}»: цель «{QuestGoals.Text(q.Goal)}» — бот её пока не делает", null) { After = taken },
            };
            if (work is not null)
                steps.Add(work);
        }

        if (c?.ByNpc != false && q.AwardNpc != 0)
            steps.Add(new Node(QuestStepKind.TurnIn, q, c, $"сдать «{q.Name}»", p => p.Kind == QuestPlaceKind.Award) { After = work ?? taken });
        else if (done)
            notes.Add($"«{q.Name}»: выполнено, засчитается само");
        return steps;
    }

    // Цель принятого задания выполнена: все мобы (или их предметы) и все предметы собраны; до места дошли; время ожидания прошло
    private static bool Done(WorldState w, QuestInfo q, QuestCard? c, ICollection<int>? reached) => q.Goal switch
    {
        QuestGoals.Kill or QuestGoals.Collect => q.Monsters.All(m => QuestBehavior.Enough(w, m)) && q.Items.All(i => w.QuestItemHave(i) >= i.Need),
        QuestGoals.Reach => reached?.Contains(q.Id) == true,
        QuestGoals.Instant => c?.WaitSeconds is > 0 and var seconds && q.TakenAt is { } at && w.Time >= at.UtcDateTime.AddSeconds(seconds),
        _ => false,
    };

    // Ближайший следующий шаг из тех, что можно делать; взятое задание с лимитом — его шаги подряд
    private static List<QuestPlanStep> Order(List<Node> nodes, Func<int, QuestCard?> card,
        Func<QuestCard, Position, IReadOnlyList<QuestPlace>> places, Position from, List<string> notes)
    {
        var steps = new List<QuestPlanStep>();
        var done = new HashSet<Node>();
        var here = from;
        Node? rush = null;
        var unknown = new HashSet<int>();
        while (done.Count < nodes.Count)
        {
            var ready = nodes.Where(n => !done.Contains(n) && (n.After is null || done.Contains(n.After))).ToList();
            if (rush is not null && ready.Where(n => n.Quest.Id == rush.Quest.Id).ToList() is { Count: > 0 } chain)
                ready = chain;
            var best = ready.Select(n => (Node: n, Place: Where(n, card, places, here)))
                .Select(x => (x.Node, x.Place, Distance: x.Node.Where is null ? 0f : x.Place?.At is { } at ? at.HorizontalDistanceTo(here) : (float?)null))
                .OrderBy(x => x.Distance ?? float.MaxValue).First();

            done.Add(best.Node);
            if (best.Node.Where is not null && best.Place?.At is null && unknown.Add(best.Node.Quest.Id))
                notes.Add($"«{best.Node.Quest.Name}»: где {best.Node.What.Split(':').Last().Trim()} — места не знаем");
            steps.Add(new QuestPlanStep(best.Node.Kind, best.Node.Quest, best.Place, best.Node.What) { Distance = best.Distance });
            if (best.Place?.At is { } next)
                here = next;
            rush = best.Node.Kind == QuestStepKind.Take && (best.Node.Quest.TimeLimit > 0 || best.Node.Quest.TimeLimitInside > 0) ? best.Node
                : rush is not null && best.Node.Quest.Id == rush.Quest.Id ? rush : null;
        }
        return steps;
    }

    // Ближайшее подходящее место шага (null — шаг где угодно или мест не знаем)
    private static QuestPlace? Where(Node n, Func<int, QuestCard?> card, Func<QuestCard, Position, IReadOnlyList<QuestPlace>> places, Position here)
    {
        if (n.Where is null || (n.Card ?? card(n.Quest.Id)) is not { } c)
            return null;
        var fit = places(c with { Quest = n.Quest }, here).Where(n.Where).ToList();
        return fit.Where(p => p.At is not null).OrderBy(p => p.At!.Value.HorizontalDistanceTo(here)).FirstOrDefault() ?? fit.FirstOrDefault();
    }
}
