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

    /// <summary>Сдать попутно: задание из «не брать» выполнилось само, NPC рядом или по пути к следующему делу.</summary>
    public bool Along { get; init; }
}

/// <summary>
/// Порядок по очереди игрока (<see cref="QuestQueue"/>): место задания в очереди (<see cref="Rank"/>: 0 — верхняя строка, null — не в
/// очереди) и сдача, которую сейчас нельзя (<see cref="Hold"/>: отложена, нет места под награду) — она не в счёт «готовых сдать».
/// <see cref="Flushing"/> — бот уже сдаёт всё готовое (прошлый план, <see cref="QuestPlan.Flushing"/>): держится до нуля готовых, а не
/// до первой сдачи.
/// </summary>
public sealed record QueueOrder(Func<QuestInfo, int?> Rank, Func<QuestInfo, bool>? Hold = null, bool Flushing = false);

/// <summary>
/// План: шаги по порядку и заметки (что сделается само, чего бот не умеет, чьих мест не знаем). <see cref="Flushing"/> — первый шаг
/// плана по очереди — «сдать всё готовое» (передать в следующий план через <see cref="QueueOrder.Flushing"/>).
/// </summary>
public sealed record QuestPlan(IReadOnlyList<QuestPlanStep> Steps, IReadOnlyList<string> Notes)
{
    public bool Flushing { get; init; }
}

/// <summary>
/// Что брать, делать и сдавать — по порядку, без LLM. Каждый следующий шаг — ближайший к месту предыдущего из тех, что уже можно
/// делать (выполнить — после «взять», сдать — после «выполнить»): так задания с одним NPC берутся и сдаются пачкой, а цели в
/// одной стороне делаются за один заход. Перед походом к мобам — взять у NPC по пути задания на тех же мобов (крюк не больше
/// <see cref="AlongDetour"/>): убийства засчитаются сразу во все. Задание с лимитом времени: взял — дальше сразу его цель и сдача. Сдаётся само — шага
/// «сдать» нет. Цепочки: после сдачи задания сервер сразу выдаёт следующее (<see cref="QuestAward.NextQuest"/>) — за ним к NPC не
/// идём, его цель — в плане после сдачи прошлого; выдаётся само (<see cref="QuestCard.AutoDeliver"/>) — тоже не идём, а если только
/// в зоне — идём в зону. Задание из «не брать» (<c>skipped</c>), которое выполнилось само, — сдать, если NPC по пути
/// (<see cref="QuestPlanStep.Along"/>). Служебное задание без названия подписано номером.
/// </summary>
public static class QuestPlanner
{
    // Крюк к NPC по пути (взять задание на тех же мобов перед походом к ним, сдать выполненное из «не брать») — не больше, м:
    // ≈20 с бегом
    private const float AlongDetour = 100f;
    // Очередь: столько готовых к сдаче — идём сдавать все, ближайшие сначала, до нуля
    public const int FlushTurnIns = 5;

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
    /// персонаж уже побывал (игра это засчитала). <paramref name="skipped"/> — задание в списке «не брать» (само или родитель).
    /// <paramref name="urgent"/> — место задания среди важных (0 — первое), null — обычное: шаги важного
    /// и всё, без чего к нему не подойти, идут раньше остальных (кроме задания с лимитом, которое только что взяли).
    /// <paramref name="queue"/> — очередь игрока (вместо <paramref name="urgent"/>): взятое не из очереди не делается (готовое —
    /// сдаётся); главный шаг — у верхней строки, где есть что делать, по дороге к нему — готовый шаг другой строки или сдача, если крюк
    /// не больше <see cref="AlongDetour"/> (взять задание с лимитом или дневное — только главным); готовых сдать <see cref="FlushTurnIns"/>
    /// и больше — сдать все. Взятое из очереди с лимитом — первым.
    /// </summary>
    public static QuestPlan Plan(WorldState w, IEnumerable<QuestInfo> taken, IEnumerable<QuestInfo> offers, Func<int, QuestCard?> card,
        Func<QuestCard, Position, IReadOnlyList<QuestPlace>> places, Position from, ICollection<int>? reached = null,
        Func<QuestInfo, bool>? skipped = null, Func<QuestInfo, int?>? urgent = null, QueueOrder? queue = null)
    {
        var notes = new List<string>();
        var nodes = new List<Node>();
        var journal = taken.ToList();
        var offered = offers.Where(o => journal.All(t => t.Id != o.Id)).ToList();
        // Сдали — сервер сразу выдаёт следующее: номер следующего → последний шаг прошлого (null — у прошлого шагов нет)
        var chained = new Dictionary<int, Node?>();
        // Задания из «не брать» и те из них, что уже выполнены
        var skips = new HashSet<int>();
        var spare = new HashSet<int>();
        // Очередь: задания не из неё, которые делаются только попутно
        var alongOnly = new HashSet<int>();
        // Действует подзадание: у задания из подзаданий своей цели нет; следующее после сдачи бывает и у родителя
        foreach (var q in journal)
        {
            var c = card(q.Id);
            var done = Done(w, q, c, reached);
            var work = q.Goal == QuestGoals.Parts ? [] : Work(w, q, c, done, taken: null, notes);
            // Не из очереди: не делаем, а готовое (осталось только сдать — и «поговорить») сдаём
            if (queue is not null && queue.Rank(q) is null && (q.Goal == QuestGoals.Parts || work.Any(n => n.Kind != QuestStepKind.TurnIn)))
            {
                if (q.Goal != QuestGoals.Parts)
                    notes.Add($"{Title(q)}: не в очереди — не делаю");
                continue;
            }
            // «Поговорить» не из очереди (цели нет — сдать и есть дело) — только попутно: к его NPC отдельно не ходим
            if (queue is not null && queue.Rank(q) is null && !done)
                alongOnly.Add(q.Id);
            if (skipped?.Invoke(q) == true && skips.Add(q.Id) && done)
                spare.Add(q.Id);
            nodes.AddRange(work);
            if (c?.Award?.NextQuest is int next and not 0)
            {
                var name = offered.FirstOrDefault(o => o.Id == next) ?? card(next)?.Quest;
                notes.Add($"после сдачи {Title(q)} сразу придёт {(name is null ? $"задание {next}" : Title(name))}");
                chained[next] = work.LastOrDefault();
            }
        }
        foreach (var q in offered)
        {
            var c = card(q.Id);
            if (chained.TryGetValue(q.Id, out var previous))
            {
                // Взять не нужно — придёт само; его цель — после сдачи прошлого
                if (previous is not null && q.Goal != QuestGoals.Parts && q.Options.Count == 0)
                    nodes.AddRange(Work(w, q, c, done: false, taken: previous, notes));
                continue;
            }
            if (c?.AutoDeliver == true && c.DeliverZones is not { Count: > 0 })
            {
                notes.Add($"{Title(q)}: выдаётся само, к NPC не иду");
                continue;
            }
            // Выдаётся само при входе в зону — «взять» значит дойти туда
            var take = c?.AutoDeliver == true
                ? new Node(QuestStepKind.Take, q, c, $"взять {Title(q)}: выдаётся в зоне", p => p.Kind == QuestPlaceKind.Delivery)
                : new Node(QuestStepKind.Take, q, c, $"взять {Title(q)}", p => p.Kind == QuestPlaceKind.Giver);
            nodes.Add(take);
            if (q.Goal == QuestGoals.Parts || q.Options.Count > 0)
                notes.Add($"{Title(q)}: что делать, станет видно после взятия (подзадания выдаст игра)");
            else
                nodes.AddRange(Work(w, q, c, done: false, taken: take, notes));
        }

        var steps = Order(nodes, card, places, from, notes, skips, spare, queue?.Rank ?? urgent, queue, alongOnly, out var flushing);
        return new QuestPlan(steps, notes) { Flushing = flushing };
    }

    /// <summary>Название в кавычках; служебное задание без названия — «служебное» и номер.</summary>
    public static string Title(QuestInfo q) => string.IsNullOrWhiteSpace(q.Name) ? $"служебное {q.Id}" : $"«{q.Name}»";

    // Шаги взятого (или берущегося — после take) задания: цель, если не выполнена, и сдача NPC, если сдаётся NPC
    private static List<Node> Work(WorldState w, QuestInfo q, QuestCard? c, bool done, Node? taken, List<string> notes)
    {
        var steps = new List<Node>();
        // Что из цели ещё не набрано: мобы (их предметы) и предметы
        var mobs = q.Monsters.Where(m => !QuestBehavior.Enough(w, q, m)).Select(m => m.Tid).ToHashSet();
        var items = q.Items.Where(i => w.QuestItemHave(i) < i.Need).Select(i => i.Tid).ToHashSet();
        Node? work = null;
        if (!done)
        {
            work = q.Goal switch
            {
                QuestGoals.Kill => new Node(QuestStepKind.Do, q, c, $"{Title(q)}: убить",
                    p => p.Kind == QuestPlaceKind.Monster && mobs.Contains(p.Tid)) { After = taken },
                QuestGoals.Collect => new Node(QuestStepKind.Do, q, c, $"{Title(q)}: собрать",
                    p => (p.Kind == QuestPlaceKind.Resource && (p.ForItem == 0 || items.Contains(p.ForItem)))
                         || (p.Kind == QuestPlaceKind.Monster && mobs.Contains(p.Tid))) { After = taken },
                QuestGoals.Reach => new Node(QuestStepKind.Do, q, c, $"{Title(q)}: дойти до места", p => p.Kind == QuestPlaceKind.Zone) { After = taken },
                QuestGoals.Instant when c?.WaitSeconds is > 0 and var seconds =>
                    new Node(QuestStepKind.Wait, q, c, $"{Title(q)}: подождать {seconds} с", null) { After = taken },
                QuestGoals.Talk or QuestGoals.Instant => null,
                _ => new Node(QuestStepKind.Do, q, c, $"{Title(q)}: цель «{QuestGoals.Text(q.Goal)}» — бот её пока не делает", null) { After = taken },
            };
            if (work is not null)
                steps.Add(work);
        }

        if (c?.ByNpc != false && q.AwardNpc != 0)
            steps.Add(new Node(QuestStepKind.TurnIn, q, c, $"сдать {Title(q)}", p => p.Kind == QuestPlaceKind.Award) { After = work ?? taken });
        else if (done)
            notes.Add($"{Title(q)}: выполнено, засчитается само");
        return steps;
    }

    // Цель принятого задания выполнена: все мобы (или их предметы) и все предметы собраны; до места дошли (стоять в зоне мало —
    // засчитывает игра; зона во весь мир, как у служебных, — идти некуда); время ожидания прошло
    private static bool Done(WorldState w, QuestInfo q, QuestCard? c, ICollection<int>? reached) => q.Goal switch
    {
        QuestGoals.Kill or QuestGoals.Collect => q.Monsters.All(m => QuestBehavior.Enough(w, q, m)) && q.Items.All(i => w.QuestItemHave(i) >= i.Need),
        QuestGoals.Reach => reached?.Contains(q.Id) == true || c?.Zones?.Any(z => z.Everywhere) == true,
        QuestGoals.Instant => c?.WaitSeconds is > 0 and var seconds && q.TakenAt is { } at && w.Time >= at.UtcDateTime.AddSeconds(seconds),
        _ => false,
    };

    // Ближайший следующий шаг из тех, что можно делать; взятое задание с лимитом — его шаги подряд; важные задания — раньше остальных
    private static List<QuestPlanStep> Order(List<Node> nodes, Func<int, QuestCard?> card,
        Func<QuestCard, Position, IReadOnlyList<QuestPlace>> places, Position from, List<string> notes, HashSet<int> skips, HashSet<int> spare,
        Func<QuestInfo, int?>? urgent, QueueOrder? queue, HashSet<int> alongOnly, out bool flushing)
    {
        flushing = queue?.Flushing == true;
        // Место в очереди важных у шага важного задания и у шагов, без которых к нему не подойти (After — цепочка назад)
        var rank = new Dictionary<Node, int>();
        if (urgent is not null)
            foreach (var n in nodes)
                if (urgent(n.Quest) is { } r)
                    for (var p = n; p is not null; p = p.After)
                        if (!rank.TryGetValue(p, out var old) || r < old)
                            rank[p] = r;
        // Задание с лимитом времени, уже взятое (шага «взять» нет), важнее любого важного: его время идёт
        if (rank.Count > 0)
        {
            var offered = nodes.Where(n => n.Kind == QuestStepKind.Take).Select(n => n.Quest.Id).ToHashSet();
            foreach (var n in nodes.Where(n => n.Quest is { TimeLimit: > 0 } or { TimeLimitInside: > 0 } && !offered.Contains(n.Quest.Id) && !skips.Contains(n.Quest.Id)))
                for (var p = n; p is not null; p = p.After)
                    rank[p] = -1;
        }

        var steps = new List<QuestPlanStep>();
        var done = new HashSet<Node>();
        var here = from;
        Node? rush = null;
        var unknown = new HashSet<int>();
        // Очередь: идём сдавать всё готовое (набралось FlushTurnIns) — до нуля
        var flush = queue?.Flushing == true;
        while (done.Count < nodes.Count)
        {
            var ready = nodes.Where(n => !done.Contains(n) && (n.After is null || done.Contains(n.After))).ToList();
            // Остались только попутные, а пути, по которому они были бы попутно, нет — их не делаем
            if (ready.All(n => alongOnly.Contains(n.Quest.Id)))
                break;
            var rushing = rush is not null && ready.Any(n => n.Quest.Id == rush.Quest.Id);
            if (rushing)
                ready = ready.Where(n => n.Quest.Id == rush!.Quest.Id).ToList();
            else if (queue is null && ready.Where(rank.ContainsKey).ToList() is { Count: > 0 } important)
            {
                var top = important.Min(n => rank[n]);
                ready = important.Where(n => rank[n] == top).ToList();
            }
            var ranked = ready.Select(n => (Node: n, Place: Where(n, card, places, here)))
                .Select(x => (x.Node, x.Place, Distance: x.Node.Where is null ? 0f : x.Place?.Near is { } at ? at.HorizontalDistanceTo(here) : (float?)null))
                .OrderBy(x => x.Distance ?? float.MaxValue).ToList();
            var best = ranked.First();
            if (queue is not null && !rushing)
            {
                best = Queued(ranked, rank, queue, alongOnly, here, ref flush);
                if (steps.Count == 0)
                    flushing = flush;
            }
            // Перед походом к мобам — взять у NPC по пути задания на тех же мобов: одно убийство игра засчитает во все. С лимитом
            // времени — нет: его время пошло бы раньше; по очереди и дневное — нет
            if (best.Node.Kind == QuestStepKind.Do && !skips.Contains(best.Node.Quest.Id) && best.Place is { Kind: QuestPlaceKind.Monster, At: { } mobs } spot
                && ranked.Where(x => x.Node.Kind == QuestStepKind.Take && x.Node.Quest is { TimeLimit: 0, TimeLimitInside: 0 } && (queue is null || x.Node.Card?.Frequency is not > 0)
                                     && x.Node.Quest.Monsters.Any(m => m.Tid == spot.Tid)
                                     && x.Place is { Kind: QuestPlaceKind.Giver, At: { } giver } && Detour(here, giver, mobs) <= AlongDetour)
                    .FirstOrDefault() is { Node: not null } take)
                best = take;

            done.Add(best.Node);
            if (best.Node.Where is not null && best.Place?.At is null && unknown.Add(best.Node.Quest.Id))
                notes.Add($"{Title(best.Node.Quest)}: где {best.Node.What.Split(':').Last().Trim()} — места не знаем");
            // Из «не брать», а выполнилось само (бьём тех же мобов для другого) — сдать, если NPC по пути к ближайшему делу или рядом
            var along = best.Node.Kind == QuestStepKind.TurnIn && spare.Contains(best.Node.Quest.Id) && best.Place?.At is { } npc
                        && (ranked.FirstOrDefault(x => !skips.Contains(x.Node.Quest.Id) && x.Place?.At is not null).Place?.At is { } goal
                            ? Detour(here, npc, goal) : npc.HorizontalDistanceTo(here)) <= AlongDetour;
            steps.Add(new QuestPlanStep(best.Node.Kind, best.Node.Quest, best.Place, best.Node.What + (along ? " попутно: в «не брать», выполнено" : ""))
                { Distance = best.Distance, Along = along });
            if (best.Place is { NoDoor: false, At: { } next })
                here = next;
            rush = best.Node.Kind == QuestStepKind.Take && (best.Node.Quest.TimeLimit > 0 || best.Node.Quest.TimeLimitInside > 0) ? best.Node
                : rush is not null && best.Node.Quest.Id == rush.Quest.Id ? rush : null;
        }
        return steps;
    }

    // Шаг по очереди: готовых сдать FlushTurnIns и больше (не отложенных; чужое на другой карте не в счёт) — сначала готовое верхней
    // строки, дальше ближайшие, пока не сдадим все; иначе главный — ближайший шаг верхней строки, где есть что делать, а по дороге к нему — ближайший готовый шаг с
    // крюком не больше AlongDetour (взять с лимитом или дневное — нет). Строк с делом нет — ближайший из остального (сдать готовое);
    // «поговорить» не из очереди (alongOnly) — только попутно: не в счёт готовых и не «из остального»
    private static (Node Node, QuestPlace? Place, float? Distance) Queued(List<(Node Node, QuestPlace? Place, float? Distance)> ranked,
        Dictionary<Node, int> rank, QueueOrder queue, HashSet<int> alongOnly, Position here, ref bool flush)
    {
        var turnIns = ranked.Where(x => x.Node.Kind == QuestStepKind.TurnIn && queue.Hold?.Invoke(x.Node.Quest) != true && !alongOnly.Contains(x.Node.Quest.Id)
                                        && (rank.ContainsKey(x.Node) || x.Place is not ({ Door: not null } or { NoDoor: true }))).ToList();
        flush = turnIns.Count > 0 && (flush || turnIns.Count >= FlushTurnIns);
        // Сдаём все готовые: готовое верхней строки (самой верхней из тех, где есть шаг) — первым, остальные — ближайшие
        if (flush)
        {
            // Верхняя строка плана — по всем шагам (и уже поставленным): её готовое сдано — дальше только ближайшие
            var first = rank.Values.Where(r => r >= 0).DefaultIfEmpty(int.MaxValue).Min();
            return turnIns.FirstOrDefault(x => rank.TryGetValue(x.Node, out var r) && r == first) is { Node: not null } head ? head : turnIns[0];
        }
        if (ranked.Where(x => rank.ContainsKey(x.Node)).ToList() is not { Count: > 0 } queued)
            return ranked.First(x => !alongOnly.Contains(x.Node.Quest.Id));
        var top = queued.Min(x => rank[x.Node]);
        var main = queued.First(x => rank[x.Node] == top);
        // Взятое с лимитом (ранг −1) — без попутного: время идёт
        if (top < 0 || main.Place?.Near is not { } goal)
            return main;
        var along = ranked.Where(x => x.Node != main.Node && x.Place is { NoDoor: false, Near: { } at } && Detour(here, at, goal) <= AlongDetour
                                      && !(x.Node.Kind == QuestStepKind.Take && (x.Node.Quest is { TimeLimit: > 0 } or { TimeLimitInside: > 0 } || x.Node.Card?.Frequency > 0)))
            .ToList();
        return along.Count > 0 ? along[0] : main;
    }

    // Насколько путь здесь → точка → цель длиннее пути здесь → цель (по земле), м
    private static float Detour(Position here, Position via, Position goal)
        => here.HorizontalDistanceTo(via) + via.HorizontalDistanceTo(goal) - here.HorizontalDistanceTo(goal);

    // Ближайшее подходящее место шага (null — шаг где угодно или мест не знаем)
    private static QuestPlace? Where(Node n, Func<int, QuestCard?> card, Func<QuestCard, Position, IReadOnlyList<QuestPlace>> places, Position here)
    {
        if (n.Where is null || (n.Card ?? card(n.Quest.Id)) is not { } c)
            return null;
        var fit = places(c with { Quest = n.Quest }, here).Where(n.Where).ToList();
        // Место на другой карте — по двери к ней
        return fit.Where(p => p.Near is not null).OrderBy(p => p.Near!.Value.HorizontalDistanceTo(here)).FirstOrDefault() ?? fit.FirstOrDefault();
    }
}
