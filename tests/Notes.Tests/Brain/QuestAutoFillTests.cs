using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Brain;
using Notes.Core.Brain.Quests;
using Notes.Core.GameFiles;
using Notes.Core.Settings;
using Notes.Core.World;
using Xunit;

namespace Notes.Tests.Brain;

/// <summary>Автосбор очереди: порядок плана, цепочки, подзадания, причины пропуска, дописывает в конец.</summary>
public class QuestAutoFillTests
{
    private static QuestInfo Q(int id, string name = "", int parent = 0, int goal = QuestGoals.Talk)
        => new(id, name.Length > 0 ? name : $"З{id}", parent, goal, 100, [], []) { GiverNpc = 100 };

    private static readonly QuestCategory Main = new(103, "Основные");

    private static QuestPlan Plan(params QuestInfo[] quests)
        => new(quests.Select(q => new QuestPlanStep(QuestStepKind.Take, q, null, "")).ToList(), []);

    // Цепочка 1 → 2 → 3
    private static IReadOnlyList<int> Chain(int id) => id is >= 1 and <= 3 ? [1, 2, 3] : [id];

    [Fact]
    public void Rows_follow_plan_order_chain_once_subquest_as_parent()
    {
        var parent = Q(50);
        var fill = QuestAutoFill.Fill(Plan(Q(2), Q(10), Q(3), Q(51, parent: 50)), _ => null, Chain, new HashSet<int>(), id => id == 50 ? parent : null);

        Assert.Equal([(2, true), (10, false), (50, false)], fill.Rows.Select(r => (r.Id, r.Chain)));
    }

    [Fact]
    public void Each_reason_is_said()
    {
        var rules = new QuestSettings { SkipNames = ["Не брать"] };
        Assert.Equal("в «не брать»", QuestAutoFill.Why(Q(1, "Не брать"), rules, null, false));
        Assert.Contains("бот её пока не делает", QuestAutoFill.Why(Q(1, goal: 9), rules, null, false));
        Assert.Equal("другая локация: Волчья нора", QuestAutoFill.Why(Q(1), rules, new QuestWhere("Волчья нора", false), false));
        Assert.Equal("место неизвестно", QuestAutoFill.Why(Q(1), rules, QuestWhere.NotKnown, false));
        Assert.StartsWith("застряло трижды", QuestAutoFill.Why(Q(1), rules, QuestWhere.World, true));
        Assert.Null(QuestAutoFill.Why(Q(1), rules, QuestWhere.World, false));
    }

    [Fact]
    public void Skipped_are_listed_and_queue_rows_are_not_taken_again()
    {
        var fill = QuestAutoFill.Fill(Plan(Q(10), Q(20), Q(30)), q => q.Id == 20 ? "место неизвестно" : null, Chain, new HashSet<int> { 30 }, _ => null);

        Assert.Equal([10], fill.Rows.Select(r => r.Id));
        Assert.Equal((20, "место неизвестно"), (fill.Skipped.Single().Id, fill.Skipped.Single().Why));
    }

    [Fact]
    public void Gather_appends_to_end_and_reports()
    {
        var queue = new QuestQueue();
        queue.Add(99, false, r => [r.Id], i => i.ToString());
        var fill = new QuestFill([new QuestQueueRow(10, false), new QuestQueueRow(99, false)], [new QuestSkip(20, "«З20»", "место неизвестно")]);

        var added = QuestAutoFill.Gather(queue, fill, r => [r.Id], i => i.ToString(), DateTime.UtcNow);

        Assert.Equal(1, added);
        Assert.Equal([99, 10], queue.State.Rows.Select(r => r.Id));
        Assert.Equal("Собрано строк: 1; не взяты: место неизвестно — 1", QuestAutoFill.Text(queue.Gathered!));
    }

    // Развилка: 1 сдано, после него ветки 2 → 4 и 3 → 5 (обе продолжаются) — выбирает игрок: автосбор не ставит ни одну, причина видна
    [Fact]
    public void Fork_branches_are_not_gathered_until_player_chooses()
    {
        var chains = new QuestChains([new QuestLink(1, 0, [], 0, []), new QuestLink(2, 0, [1], 0, []), new QuestLink(3, 0, [1], 0, []),
            new QuestLink(4, 0, [2], 0, []), new QuestLink(5, 0, [3], 0, [])]);
        var cards = new[] { Q(2), Q(3) }.ToDictionary(q => q.Id, q => new QuestCard(q) { ByNpc = true, Category = Main });
        GatherFacts Facts(params QuestInfo[] taken) => new(new Notes.Tests.Fakes.FakeWorld().Snapshot(), taken, [Q(2), Q(3)],
            id => cards.TryGetValue(id, out var c) ? c : null, (_, _) => [], new QuestSettings { SkipNames = [] }, _ => QuestWhere.World,
            new QuestQueue(), chains, new HashSet<int>(taken.Select(t => t.Id).Append(1)));

        var fill = QuestAutoFill.Collect(Facts());

        Assert.Empty(fill.Rows);
        Assert.All(fill.Skipped, s => Assert.Equal("развилка — выбираете вы: «З2» или «З3»", s.Why));
        Assert.Equal([2, 3], fill.Skipped.Select(s => s.Id).OrderBy(i => i));
        Assert.Equal("Собрать нечего; не взяты: развилка — выбираете вы — 2", QuestAutoFill.Text(new QuestGather(DateTime.UtcNow, 0, fill.Skipped)));
        // Игрок взял ветку 2 — выбор сделан: она в очереди
        Assert.Contains(QuestAutoFill.Collect(Facts(Q(2))).Rows, r => r.Id == 2);
    }

    // «Одно из»: выбирает игрок, как на развилке; по уровню подходит один вариант — выбирать нечего
    [Fact]
    public void One_of_is_left_to_player_unless_one_option_fits()
    {
        var hunt = Q(10, goal: QuestGoals.Parts) with { Options = [Q(11, parent: 10, goal: QuestGoals.Kill), Q(12, parent: 10, goal: QuestGoals.Kill)] };
        var exchange = Q(20, goal: QuestGoals.Parts) with { Options = [Q(21, parent: 20, goal: QuestGoals.Collect), Q(22, parent: 20, goal: QuestGoals.Instant)] };
        var cards = new[] { hunt, exchange }.ToDictionary(q => q.Id, q => new QuestCard(q) { ByNpc = false, Category = Main });
        cards[12] = new QuestCard(hunt.Options[1]) { MinLevel = 100 };

        var fill = QuestAutoFill.Collect(new(new Notes.Tests.Fakes.FakeWorld().Snapshot(), [], [hunt, exchange],
            id => cards.TryGetValue(id, out var c) ? c : null, (_, _) => [], new QuestSettings { SkipNames = [] }, _ => QuestWhere.World,
            new QuestQueue(), null, []));

        Assert.Equal([10], fill.Rows.Select(r => r.Id));
        Assert.Equal(20, Assert.Single(fill.Skipped).Id);
        Assert.StartsWith("развилка — выбираете вы: ", fill.Skipped[0].Why);
    }

    // «Гео» — часы дороги: ни начало, ни звено автосбор не ставит, причина видна
    [Theory]
    [InlineData(8397)]
    [InlineData(8359)]
    public void Circle_is_left_to_player(int id)
    {
        var geo = PreparedQuests.Embedded.For("comeback146").Single(q => q.Key == "geo");
        var quest = new QuestInfo(id, "Брошь", 0, QuestGoals.Instant, 0, [], []) { GiverNpc = 12970 };
        var fill = QuestAutoFill.Collect(new GatherFacts(new Notes.Tests.Fakes.FakeWorld { Level = 81, Quests = [] }.Snapshot(), [], [quest],
            q => q == id ? new QuestCard(quest) { ByNpc = false } : null, (_, _) => [], new QuestSettings { SkipNames = [] }, _ => QuestWhere.World, new QuestQueue(), null, new HashSet<int>())
            { Prepared = [geo] });

        Assert.Empty(fill.Rows);
        Assert.Equal("долгий круг — добавьте сами", Assert.Single(fill.Skipped).Why);
    }

    // «Яшма»: взят вариант 79 ур., игра даёт и 81 — строка одна и не цепочка; мест у камней в справочнике нет — «место неизвестно» не ставим
    [Fact]
    public void Prepared_quest_is_one_row_with_known_place()
    {
        var jade = PreparedQuests.Embedded.For("comeback146").Single(q => q.Key == "jade");
        const int old = 7458, now = 7464, giver = 12970, trader = 4447;
        QuestInfo Top(int id) => new(id, "Безумный камень", 0, QuestGoals.Parts, 0, [], []) { GiverNpc = giver };
        QuestInfo Give(int id) => new(id + 1, "Отдать", id, QuestGoals.Collect, trader, [], jade.VariantOf(id)!.Items.Select(t => new QuestTarget(t, 1, null)).ToList());
        QuestCard? Card(int id) => id is old or now ? new QuestCard(Top(id)) { ByNpc = true, Parts = [Give(id)], Category = Main }
            : id is old + 1 or now + 1 ? new QuestCard(Give(id - 1)) { ByNpc = true } : null;
        var points = new GuidePoints(new Dictionary<int, List<Position>> { [giver] = [new Position(80, 0, 0)], [trader] = [new Position(60, 0, 0)] });
        GatherFacts Facts(QuestQueue queue, params QuestInfo[] taken) => new(new Notes.Tests.Fakes.FakeWorld { Level = 81, Quests = [.. taken] }.Snapshot(), taken, [Top(now)],
            Card, (card, at) => QuestPlaces.Of(card, points, MineSources.Empty, at), new QuestSettings { SkipNames = [] },
            id => Card(id) is { } c ? QuestPlaces.Where(c, Card, points, MineSources.Empty) : null, queue, null, new HashSet<int>(taken.Select(t => t.Id)))
            { Prepared = [jade] };

        Assert.Equal([new QuestQueueRow(now, false)], QuestAutoFill.Collect(Facts(new QuestQueue())).Rows);
        var both = QuestAutoFill.Collect(Facts(new QuestQueue(), Top(old), Give(old)));
        Assert.Equal([new QuestQueueRow(old, false)], both.Rows);
        Assert.Empty(both.Skipped);
        // Уже в очереди номером другого уровня
        var queued = new QuestQueue();
        queued.Add(7320, false, r => [r.Id], i => $"{i}");
        Assert.Empty(QuestAutoFill.Collect(Facts(queued)).Rows);
    }

    // Повторная покупка («Рейс» после полёта) — не сама: ни цепочкой, ни отдельной строкой; уже взятая — как любое взятое
    [Fact]
    public void Repurchase_is_not_gathered()
    {
        var chains = new QuestChains([new QuestLink(1, 0, [], 0, []), new QuestLink(2, 0, [1], 0, []) { Repurchase = true }]);
        QuestFill Collect(QuestInfo[] taken, params QuestInfo[] offers) => QuestAutoFill.Collect(new GatherFacts(new Notes.Tests.Fakes.FakeWorld().Snapshot(), taken, offers,
            id => new QuestCard(Q(id)) { ByNpc = true, Category = Main }, (_, _) => [], new QuestSettings { SkipNames = [] }, _ => QuestWhere.World,
            new QuestQueue(), chains, new HashSet<int>(taken.Select(t => t.Id))));

        Assert.Equal([new QuestQueueRow(1, false)], Collect([], Q(1)).Rows);
        var fill = Collect([], Q(2));
        Assert.Empty(fill.Rows);
        Assert.Equal((2, "повторная покупка за деньги"), (fill.Skipped.Single().Id, fill.Skipped.Single().Why));
        Assert.Contains(Collect([Q(2)]).Rows, r => r.Id == 2);
    }

    // Сбор: у задания id — раздел cat(id) (null — не прочитался); chain — цепочка по порядку
    private static QuestFill Gather(Func<int, string?> cat, int[] taken, int[] offers, int[]? chain = null, int[]? done = null, string? elsewhere = null, int[]? queue = null, int[]? redo = null)
    {
        var chains = chain is null ? null : new QuestChains(chain.Select((id, i) => new QuestLink(id, 0, i == 0 ? [] : [chain[i - 1]], 0, [])));
        var world = new Notes.Tests.Fakes.FakeWorld { QuestsDone = (done ?? []).Select(id => new QuestDone(id, false)).ToList() };
        var rows = new QuestQueue();
        foreach (var id in queue ?? [])
            rows.Add(id, false, r => [r.Id], i => $"{i}");
        return QuestAutoFill.Collect(new GatherFacts(world.Snapshot(), taken.Select(id => Q(id)).ToList(), offers.Select(id => Q(id)).ToList(),
            id => new QuestCard(Q(id)) { ByNpc = true, CanRedo = redo?.Contains(id), Category = new QuestCategory(id, cat(id)) }, (_, _) => [], new QuestSettings { SkipNames = [] },
            id => $"З{id}" == elsewhere ? new QuestWhere("Нора", false) : QuestWhere.World, rows, chains, new HashSet<int>(taken.Concat(done ?? []))));
    }

    // Только «Престиж» («Уважение») и «Основные» («Оснв.») — и взятое, и то, что можно взять; остальное — с названием раздела
    [Theory]
    [InlineData("Престиж", null)]
    [InlineData("Уважение", null)]
    [InlineData("Главная линия", "раздел «Главная линия» — добавьте сами")]
    [InlineData("Основные", null)]
    [InlineData("Оснв.", null)]
    [InlineData("Ежедневные", "раздел «Ежедневные» — добавьте сами")]
    [InlineData("Событие", "раздел «Событие» — добавьте сами")]
    [InlineData("Повторяется", "раздел «Повторяется» — добавьте сами")]
    [InlineData(null, "раздел не прочитался — добавьте сами")]
    public void Only_listed_sections_are_gathered(string? category, string? why)
    {
        foreach (var fill in new[] { Gather(_ => category, [], [10]), Gather(_ => category, [10], []) })
        {
            Assert.Equal(why is null ? [10] : Array.Empty<int>(), fill.Rows.Select(r => r.Id));
            Assert.Equal(why, fill.Skipped.SingleOrDefault()?.Why);
        }
        Assert.Equal("раздел не прочитался — добавьте сами", QuestAutoFill.SectionWhy(null));
    }

    // Цепочка со звеном чужого раздела — отдельными строками до него; своя — одной строкой, сданное чужое не мешает
    [Fact]
    public void Chain_stops_before_link_of_other_category()
    {
        string? Cat(int id) => id == 4 ? "Ежедневные" : "Основные";

        var cut = Gather(Cat, [], [2], chain: [1, 2, 3, 4, 5], done: [1]);
        Assert.Equal([new QuestQueueRow(2, false), new QuestQueueRow(3, false)], cut.Rows);
        Assert.Equal((4, "раздел «Ежедневные» — добавьте сами"), (Assert.Single(cut.Skipped).Id, cut.Skipped[0].Why));
        // Чужое сдано — остаток цепочки свой
        Assert.Equal([new QuestQueueRow(5, true)], Gather(Cat, [], [5], chain: [1, 2, 3, 4, 5], done: [1, 2, 3, 4]).Rows);
        // Чужое раньше задания, а сданным не записано (повторяемое) — только само задание
        Assert.Equal([new QuestQueueRow(5, false)], Gather(Cat, [], [5], chain: [4, 5, 6]).Rows);
        // Взято чужое звено — не ставим, цепочку от него не ведём
        Assert.Empty(Gather(Cat, [4], [], chain: [4, 5]).Rows);
        // До чужого своё звено в другой локации — останавливаемся на нём
        var away = Gather(Cat, [], [1], chain: [1, 2, 3, 4], elsewhere: "З3");
        Assert.Equal([1, 2], away.Rows.Select(r => r.Id));
        Assert.Equal("другая локация: Нора", Assert.Single(away.Skipped).Why);
        // Звено уже стоит в очереди — второй раз не ставим
        Assert.Equal([2], Gather(Cat, [], [2], chain: [1, 2, 3, 4], done: [1], queue: [3]).Rows.Select(r => r.Id));
    }

    // Группа, цепочка 1 → 2 («Ежедневные») → 3 → 4: Альфа чужое звено прошёл, Бета нет — ради строки Альфы его сделали бы у Беты
    [Fact]
    public void Merge_row_after_alien_link_of_laggard_is_not_gathered()
    {
        string? Cat(int id) => id == 2 ? "Ежедневные" : "Основные";
        int[] chain = [1, 2, 3, 4];
        QuestFill Merge(QuestFill alpha, QuestFill beta)
            => QuestAutoFill.Merge([new("Альфа", 10, alpha), new("Бета", 10, beta)], Notes.Core.Brain.Team.TeamScope.Any, id => new QuestCard(Q(id)));
        var alpha = Gather(Cat, [], [3], chain, done: [1, 2]);
        Assert.Equal([new QuestQueueRow(3, true)], alpha.Rows);

        // Бета перед чужим звеном: игра даёт ему ежедневное
        var fill = Merge(alpha, Gather(Cat, [], [2], chain, done: [1]));
        Assert.Empty(fill.Rows);
        Assert.Equal([(3, "раньше другой раздел: Бета — «З2», раздел «Ежедневные» — добавьте сами"), (2, "раздел «Ежедневные» — добавьте сами")], fill.Skipped.Select(s => (s.Id, s.Why)));
        Assert.Equal("Собрать нечего; не взяты: раньше другой раздел — 1, другие разделы (добавьте сами): «Ежедневные» — 1",
            QuestAutoFill.Text(new QuestGather(DateTime.UtcNow, 0, fill.Skipped)));
        // Бета ещё раньше — своё до чужого звена ставим
        Assert.Equal([new QuestQueueRow(1, false)], Merge(alpha, Gather(Cat, [], [1], chain)).Rows);
        // Чужое звено прошли оба или игра и так даёт задание (ежедневное в сданные не пишется) — ставим; во втором случае без цепочки
        Assert.Equal([new QuestQueueRow(3, true)], Merge(alpha, Gather(Cat, [], [3], chain, done: [1, 2])).Rows);
        Assert.Equal([new QuestQueueRow(3, false)], Merge(alpha, Gather(Cat, [], [3], chain, done: [1])).Rows);
        // Игрок сам поставил чужое звено — дотягивать через него согласен
        Assert.Equal([3], Merge(alpha, Gather(Cat, [], [2], chain, done: [1], queue: [2])).Rows.Select(r => r.Id));
    }

    // Чужое звено у Беты взято, а следующее задание игра уже даёт: бот дотягивал бы через взятое — строку не ставим
    [Fact]
    public void Merge_row_with_taken_alien_link_before_is_not_gathered()
    {
        string? Cat(int id) => id == 2 ? "Ежедневные" : "Основные";
        int[] chain = [1, 2, 3, 4];
        QuestFill Merge(int[]? queue) => QuestAutoFill.Merge([new("Альфа", 10, Gather(Cat, [], [3], chain, done: [1, 2], queue: queue)),
            new("Бета", 10, Gather(Cat, [2], [3], chain, done: [1], queue: queue))], Notes.Core.Brain.Team.TeamScope.Any, id => new QuestCard(Q(id)));

        var fill = Merge(null);
        Assert.Empty(fill.Rows);
        Assert.Contains(fill.Skipped, s => s.Id == 3 && s.Why == "раньше другой раздел: Бета — «З2», раздел «Ежедневные» — добавьте сами");
        // Взятое чужое игрок поставил в очередь сам — согласен
        Assert.Equal([3], Merge([2]).Rows.Select(r => r.Id));
    }

    // Чьего сбора нет: что у него сдано, не знаем — строку, до которой есть чужой раздел, не ставим; прочие — как обычно, в счёт он не идёт
    [Fact]
    public void Merge_unknown_member_blocks_only_rows_behind_other_section()
    {
        string? Cat(int id) => id == 2 ? "Ежедневные" : "Основные";
        var alpha = new MemberFill("Альфа", 10, Gather(Cat, [], [3, 10], [1, 2, 3, 4], done: [1, 2]));

        var fill = QuestAutoFill.Merge([alpha], Notes.Core.Brain.Team.TeamScope.Common, id => new QuestCard(Q(id)), unknown: ["Бета"]);

        Assert.Equal([10], fill.Rows.Select(r => r.Id));
        Assert.Equal((3, "раньше другой раздел: Бета (не проверен) — «З2», раздел «Ежедневные» — добавьте сами"), (Assert.Single(fill.Skipped).Id, fill.Skipped[0].Why));
    }

    // Повторяемое чужое звено записано в сданные: бот всё равно делал бы его снова — цепочкой не ставим
    [Fact]
    public void Redoable_alien_link_in_done_list_is_not_done()
        => Assert.Equal([new QuestQueueRow(3, false)], Gather(id => id == 2 ? "Ежедневные" : "Основные", [], [3], chain: [1, 2, 3, 4], done: [1, 2], redo: [2]).Rows);

    // Итог: другие разделы — одним куском, без «добавьте сами» у каждого
    [Fact]
    public void Text_other_sections_together()
    {
        QuestSkip Skip(int id, string why) => new(id, $"«З{id}»", why);
        Assert.Equal("Собрано строк: 2; не взяты: место неизвестно — 1, другие разделы (добавьте сами): «Ежедневные» — 2, «Сюжет» — 1",
            QuestAutoFill.Text(new QuestGather(DateTime.UtcNow, 2, [Skip(1, "раздел «Ежедневные» — добавьте сами"), Skip(2, "место неизвестно"),
                Skip(3, "раздел «Сюжет» — добавьте сами"), Skip(4, "раздел «Ежедневные» — добавьте сами")])));
    }

    // Ошибка фонового сбора — в итоге автосбора, а не прошлый итог
    [Fact]
    public void Text_Error()
        => Assert.Equal("Собрать не вышло: журнал не прочитан", QuestAutoFill.Text(new QuestGather(DateTime.UtcNow, 0, []) { Error = "журнал не прочитан" }));

    // Автосбор группы: строки участников вместе; «Задания группы» и «мал уровень» действуют здесь, а не на строки игрока
    private static MemberFill Member(string nick, int level, int[] rows, params QuestSkip[] skipped)
        => new(nick, level, new QuestFill(rows.Select(id => new QuestQueueRow(id, false)).ToList(), skipped));

    [Theory]
    [InlineData(Notes.Core.Brain.Team.TeamScope.Any, new[] { 1, 2, 3 })]
    [InlineData(Notes.Core.Brain.Team.TeamScope.Most, new[] { 1, 2 })]
    [InlineData(Notes.Core.Brain.Team.TeamScope.Common, new[] { 1 })]
    public void Merge_by_scope(Notes.Core.Brain.Team.TeamScope scope, int[] rows)
    {
        var members = new[] { Member("Альфа", 10, [1, 2, 3]), Member("Бета", 10, [2, 1]), Member("Гамма", 10, [1]) };

        var fill = QuestAutoFill.Merge(members, scope, id => new QuestCard(Q(id)));

        Assert.Equal(rows, fill.Rows.Select(r => r.Id));
        if (scope == Notes.Core.Brain.Team.TeamScope.Common)
            Assert.Equal(["не общее: нужно Альфа, Бета (2 из 3)", "не общее: нужно Альфа (1 из 3)"], fill.Skipped.Select(s => s.Why));
    }

    [Fact]
    public void Merge_too_young_skipped_reasons_joined()
    {
        var members = new[]
        {
            Member("Альфа", 20, [1, 2], new QuestSkip(5, "«З5»", "в «не брать»"), new QuestSkip(6, "«З6»", "место неизвестно")),
            Member("Бета", 12, [1], new QuestSkip(5, "«З5»", "в «не брать»"), new QuestSkip(6, "«З6»", "другая локация: Нора")),
        };

        var fill = QuestAutoFill.Merge(members, Notes.Core.Brain.Team.TeamScope.Any, id => new QuestCard(Q(id)) { MinLevel = id == 2 ? 15 : 1 });

        Assert.Equal([1], fill.Rows.Select(r => r.Id));
        Assert.Equal(["мал уровень: Бета", "в «не брать»", "у участников разное: Альфа — место неизвестно; Бета — другая локация: Нора"],
            fill.Skipped.Select(s => s.Why));
        Assert.Equal("Собрать нечего; не взяты: мал уровень — 1, в «не брать» — 1, у участников разное — 1",
            QuestAutoFill.Text(new QuestGather(DateTime.UtcNow, 0, fill.Skipped)));
    }

    // Готовые к сдаче взятые — выше прочих: бот сдаёт только из очереди
    [Fact]
    public void Ready_taken_go_first()
    {
        var plan = new QuestPlan([new QuestPlanStep(QuestStepKind.Take, Q(1), null, ""), new QuestPlanStep(QuestStepKind.TurnIn, Q(5), null, "")], []);

        var fill = QuestAutoFill.Fill(plan, _ => null, Chain, new HashSet<int>(), _ => null);

        Assert.Equal([5, 1], fill.Rows.Select(r => r.Id));
    }

    // Подготовленный квест у разных уровней — одна строка; кому не по уровню, тот помогает и не в счёт; кто по уровню, а не нужен, — в счёт
    [Theory]
    [InlineData(new[] { 45, 52 }, new[] { true, true }, true)]
    [InlineData(new[] { 45, 52, 20 }, new[] { true, true, false }, true)]
    [InlineData(new[] { 45, 52, 60 }, new[] { true, true, false }, false)]
    public void Merge_prepared_variants_are_one_row(int[] levels, bool[] needs, bool common)
    {
        var jade = Notes.Core.Brain.Quests.PreparedQuests.Embedded.For("comeback146").Single(q => q.Key == "jade");
        int Id(int level) => jade.VariantAt(level)!.IdAt(level)!.Value;
        var members = levels.Select((l, i) => Member($"Н{i}", l, needs[i] ? [Id(l), 1] : [1])).ToList();

        var fill = QuestAutoFill.Merge(members, Notes.Core.Brain.Team.TeamScope.Common, id => new QuestCard(Q(id)) { MinLevel = jade.LevelOf(id) ?? 1 }, [jade]);

        Assert.Equal(common ? [Id(45), 1] : new[] { 1 }, fill.Rows.Select(r => r.Id));
        Assert.Equal(common ? [] : new[] { "не общее: нужно Н0, Н1 (2 из 3)" }, fill.Skipped.Select(s => s.Why));
    }
}
