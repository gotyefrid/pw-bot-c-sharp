using System.Collections.Generic;
using System.Linq;
using Notes.Core.Brain;
using Notes.Core.GameFiles;
using Notes.Core.World;
using Notes.Tests.Fakes;
using Xunit;

namespace Notes.Tests.Brain;

/// <summary>План заданий: ближайший шаг первым, пачкой у одного NPC, задание с лимитом подряд, «само» без сдачи.</summary>
public class QuestPlannerTests
{
    private const uint Elder = 100, Guard = 200, Wolf = 300, Bear = 400, Far = 500, Hunter = 600;

    // NPC и мобы на линии x: старейшина в 100 м, стражник в 6 м, охотник в 20 м (за волками), волки в 10 м, медведи в 110 м,
    // дальний моб в 500 м
    private readonly GuidePoints _guide = new(new Dictionary<int, List<Position>>
    {
        [(int)Elder] = [new Position(100, 0, 0)],
        [(int)Guard] = [new Position(6, 0, 0)],
        [(int)Hunter] = [new Position(20, 0, 0)],
        [(int)Wolf] = [new Position(10, 0, 0)],
        [(int)Bear] = [new Position(110, 0, 0)],
        [(int)Far] = [new Position(500, 0, 0)],
    });

    private readonly Dictionary<int, QuestCard> _cards = [];

    private QuestInfo Kill(int id, string name, uint giver, uint award, uint mob, int done = 0, bool byNpc = true, int limit = 0)
    {
        var q = new QuestInfo(id, name, 0, QuestGoals.Kill, award, [new QuestTarget(mob, 5, done)], []) { GiverNpc = giver, TimeLimit = limit };
        _cards[id] = new QuestCard(q) { ByNpc = byNpc };
        return q;
    }

    private readonly FakeWorld _world = new();

    private QuestPlan Plan(IEnumerable<QuestInfo> taken, IEnumerable<QuestInfo> offers, ICollection<int>? reached = null,
        System.Func<QuestInfo, bool>? skipped = null, System.Func<QuestInfo, int?>? urgent = null)
        => QuestPlanner.Plan(_world.Snapshot(), taken, offers, id => _cards.TryGetValue(id, out var c) ? c : null,
            (card, at) => QuestPlaces.Of(card, _guide, MineSources.Empty, at), new Position(0, 0, 0), reached, skipped, urgent);

    private static string[] Steps(QuestPlan plan) => plan.Steps.Select(s => s.What).ToArray();

    // Цель без числа (×0, «как можно больше за время»): игра засчитывает от одного убийства — до него «убить», не «сдать»
    [Fact]
    public void Kill_without_count_needs_one()
    {
        var dance = new QuestInfo(9, "Танец", 0, QuestGoals.Kill, Elder, [new QuestTarget(Wolf, 0, 0)], []) { GiverNpc = Elder };
        _cards[9] = new QuestCard(dance);

        Assert.Equal(["«Танец»: убить", "сдать «Танец»"], Steps(Plan([dance], [])));
        Assert.Equal(["сдать «Танец»"], Steps(Plan([dance with { Monsters = [new QuestTarget(Wolf, 0, 1)] }], [])));
    }

    // Смешанное «волки ×5 + медведи ×0»: как в игре — цель ×0 засчитана, когда у задания есть хоть одно убийство: медведей не ищем
    [Fact]
    public void Kill_without_count_next_to_counted_needs_no_own_kill()
    {
        var mixed = new QuestInfo(10, "Смесь", 0, QuestGoals.Kill, Elder, [new QuestTarget(Wolf, 5, 2), new QuestTarget(Bear, 0, 0)], [])
            { GiverNpc = Elder };
        _cards[10] = new QuestCard(mixed);

        var plan = Plan([mixed], []);
        Assert.Equal(["«Смесь»: убить", "сдать «Смесь»"], Steps(plan));
        Assert.Equal(Wolf, plan.Steps[0].Place!.Tid);

        Assert.Equal(["сдать «Смесь»"], Steps(Plan([mixed with { Monsters = [new QuestTarget(Wolf, 5, 5), new QuestTarget(Bear, 0, 0)] }], [])));

        // Медведей ×5 ещё ни одного, волки ×0 ближе — всё равно к медведям: цель ×0 своего убийства не требует
        plan = Plan([mixed with { Monsters = [new QuestTarget(Bear, 5, 0), new QuestTarget(Wolf, 0, 0)] }], []);
        Assert.Equal(["«Смесь»: убить", "сдать «Смесь»"], Steps(plan));
        Assert.Equal(Bear, plan.Steps[0].Place!.Tid);
    }

    // Страница строит план по всем «Доступным» (сотни): пока берём пачкой у одного NPC, места остальных заново не ищем
    [Fact]
    public void Many_offers_at_one_npc_look_for_places_once()
    {
        var offers = Enumerable.Range(1, 100).Select(id => new QuestInfo(id, $"Дело {id}", 0, QuestGoals.Parts, 0, [], []) { GiverNpc = Elder }).ToList();
        foreach (var q in offers)
            _cards[q.Id] = new QuestCard(q);
        var asked = 0;

        var plan = QuestPlanner.Plan(_world.Snapshot(), [], offers, id => _cards[id], (card, at) =>
        {
            asked++;
            return QuestPlaces.Of(card, _guide, MineSources.Empty, at);
        }, new Position(0, 0, 0));

        Assert.Equal(100, plan.Steps.Count);
        // Раз с места персонажа, раз — от NPC
        Assert.InRange(asked, 100, 200);
        // Точки вида на карте ищутся один раз
        Assert.Same(_guide.Find((int)Elder, GuidePoints.MainWorld).Points, _guide.Find((int)Elder, GuidePoints.MainWorld).Points);
    }

    [Fact]
    public void Nearest_first_and_same_npc_in_one_visit()
    {
        var wolves = Kill(1, "Волки", Elder, Elder, Wolf);
        var bears = Kill(2, "Медведи", Elder, Elder, Bear);
        var more = Kill(3, "Ещё волки", Elder, Elder, Wolf);

        var plan = Plan([wolves], [bears, more]);

        // Волки рядом → к старейшине: сдать и взять оба → медведи за ним, сдать по пути назад → к волкам → сдать
        Assert.Equal(["«Волки»: убить", "сдать «Волки»", "взять «Медведи»", "взять «Ещё волки»", "«Медведи»: убить", "сдать «Медведи»",
            "«Ещё волки»: убить", "сдать «Ещё волки»"], Steps(plan));
        Assert.Equal(10f, plan.Steps[0].Distance);
        Assert.Equal(0f, plan.Steps[3].Distance);
    }

    // Охотник за волками (крюк 20 м) — сначала взять у него задание на тех же волков, потом бить: убийства засчитаются в оба
    [Fact]
    public void Offer_on_same_mobs_near_the_way_is_taken_before_hunting()
    {
        var wolves = Kill(1, "Волки", Elder, Elder, Wolf);
        var more = Kill(2, "Ещё волки", Hunter, Hunter, Wolf);

        var plan = Plan([wolves], [more]);

        Assert.Equal(["взять «Ещё волки»", "«Волки»: убить", "«Ещё волки»: убить"], Steps(plan).Take(3));
    }

    [Fact]
    public void Offer_to_collect_drop_of_same_mobs_is_taken_before_hunting()
    {
        var wolves = Kill(1, "Волки", Elder, Elder, Wolf);
        var skins = new QuestInfo(2, "Шкуры", 0, QuestGoals.Collect, Hunter, [new QuestTarget(Wolf, 0, null) { DropItem = 77, DropNeed = 5 }], [])
            { GiverNpc = Hunter };
        _cards[2] = new QuestCard(skins);

        var plan = Plan([wolves], [skins]);

        Assert.Equal(["взять «Шкуры»", "«Волки»: убить", "«Шкуры»: собрать"], Steps(plan).Take(3));
    }

    // Выдающий далеко (крюк 180 м), моб другой или задание на время — как раньше: ближайшее первым
    [Fact]
    public void Offer_far_other_mobs_or_timed_is_not_taken_before_hunting()
    {
        var wolves = Kill(1, "Волки", Elder, Elder, Wolf);

        Assert.Equal("«Волки»: убить", Steps(Plan([wolves], [Kill(2, "Далеко", Elder, Elder, Wolf)]))[0]);
        Assert.Equal("«Волки»: убить", Steps(Plan([wolves], [Kill(3, "Медведи", Hunter, Hunter, Bear)]))[0]);
        Assert.Equal("«Волки»: убить", Steps(Plan([wolves], [Kill(4, "На время", Hunter, Hunter, Wolf, limit: 300)]))[0]);
    }

    // Из «не брать», а выполнилось само: стражник по пути к волкам — сдать попутно; NPC в 500 м, а дел больше нет — нет
    [Fact]
    public void Skipped_done_quest_is_turned_in_only_along_the_way()
    {
        var wolves = Kill(1, "Волки", Elder, Elder, Wolf);
        var hero = Kill(2, "Путь героя", Guard, Guard, Bear, done: 5);
        var far = Kill(3, "Далёкий путь", Elder, Far, Bear, done: 5);
        var undone = Kill(4, "Не сделано", Guard, Guard, Bear);
        bool Skipped(QuestInfo q) => q.Id != 1;

        var near = Plan([wolves, hero], [], skipped: Skipped).Steps.Single(s => s.Quest.Id == 2);
        Assert.Equal(("сдать «Путь героя» попутно: в «не брать», выполнено", true), (near.What, near.Along));
        Assert.False(Plan([far], [], skipped: Skipped).Steps.Single().Along);
        Assert.DoesNotContain(Plan([undone], [], skipped: Skipped).Steps, s => s.Along);
    }

    [Fact]
    public void Timed_quest_is_done_right_after_taking()
    {
        var timed = Kill(1, "На время", Guard, Guard, Far, limit: 300);
        var near = Kill(2, "Рядом", Guard, Guard, Wolf);

        var plan = Plan([], [timed, near]);

        var take = Steps(plan).ToList().IndexOf("взять «На время»");
        Assert.Equal(["взять «На время»", "«На время»: убить", "сдать «На время»"], Steps(plan).Skip(take).Take(3));
    }

    [Fact]
    public void Done_self_finishing_quest_has_no_steps_and_turned_in_goes_to_npc()
    {
        var self = Kill(1, "Само", Guard, 0, Wolf, done: 5, byNpc: false);
        var ready = Kill(2, "Готово", Guard, Elder, Wolf, done: 5);

        var plan = Plan([self, ready], []);

        Assert.Equal(["сдать «Готово»"], Steps(plan));
        Assert.Equal(100f, plan.Steps[0].Distance);
        Assert.Contains("«Само»: выполнено, засчитается само", plan.Notes);
    }

    [Fact]
    public void Unknown_places_go_last_with_a_note()
    {
        var lost = Kill(1, "Потерянное", Guard, Guard, 999);
        var wolves = Kill(2, "Волки", Guard, Guard, Wolf);

        var plan = Plan([lost, wolves], []);

        Assert.Equal("«Потерянное»: убить", plan.Steps.Last(s => s.Kind == QuestStepKind.Do).What);
        Assert.Null(plan.Steps.Single(s => s.What == "«Потерянное»: убить").Distance);
        Assert.Contains(plan.Notes, n => n.StartsWith("«Потерянное»: где убить", System.StringComparison.Ordinal));
    }

    [Fact]
    public void Reached_place_goes_to_turn_in()
    {
        var q = new QuestInfo(1, "Дойти", 0, QuestGoals.Reach, Elder, [], []);
        _cards[1] = new QuestCard(q) { Zones = [new QuestZone(new Position(40, 0, -5), new Position(50, 10, 5))] };

        Assert.Equal(["«Дойти»: дойти до места", "сдать «Дойти»"], Steps(Plan([q], [])));
        Assert.Equal(45f, Plan([q], []).Steps[0].Distance);
        Assert.Equal(["сдать «Дойти»"], Steps(Plan([q], [], reached: [1])));
    }

    // Стоять в зоне мало: засчитывает игра (окно, перемена журнала) — пока не засчитано, шаг «дойти до места» остаётся
    [Fact]
    public void Standing_in_zone_is_not_reached()
    {
        var q = new QuestInfo(1, "Лагерь", 0, QuestGoals.Reach, 0, [], []);
        _cards[1] = new QuestCard(q) { ByNpc = false, Zones = [new QuestZone(new Position(-5, 0, -5), new Position(5, 10, 5))] };

        Assert.Equal(["«Лагерь»: дойти до места"], Steps(Plan([q], [])));
    }

    [Fact]
    public void Wait_ends_by_time_since_taken()
    {
        var q = new QuestInfo(1, "Ждать", 0, QuestGoals.Instant, Elder, [], []) { TakenAt = _world.Time };
        _cards[1] = new QuestCard(q) { WaitSeconds = 60 };

        Assert.Equal(["«Ждать»: подождать 60 с", "сдать «Ждать»"], Steps(Plan([q], [])));
        _world.Wait(61);
        Assert.Equal(["сдать «Ждать»"], Steps(Plan([q], [])));
    }

    // «Челнок»: после сдачи «Волков» сервер сам выдаёт «Медведей» — к их NPC за ними не ходим, их цель — сразу после сдачи
    [Fact]
    public void Quest_given_after_turn_in_is_not_taken_and_follows_turn_in()
    {
        var wolves = Kill(1, "Волки", Elder, Elder, Wolf);
        _cards[1] = _cards[1] with { Award = new QuestAward(0, 10, 0, 0) { NextQuest = 2 } };
        var bears = Kill(2, "Медведи", Guard, Guard, Bear);

        var plan = Plan([wolves], [bears]);

        Assert.Equal(["«Волки»: убить", "сдать «Волки»", "«Медведи»: убить", "сдать «Медведи»"], Steps(plan));
        Assert.Contains("после сдачи «Волки» сразу придёт «Медведи»", plan.Notes);
    }

    [Fact]
    public void Next_quest_without_record_is_named_by_number()
    {
        var wolves = Kill(1, "Волки", Elder, Elder, Wolf);
        _cards[1] = _cards[1] with { Award = new QuestAward(0, 10, 0, 0) { NextQuest = 1204 } };

        Assert.Contains("после сдачи «Волки» сразу придёт задание 1204", Plan([wolves], []).Notes);
    }

    [Fact]
    public void Auto_delivered_offer_is_not_taken_from_npc()
    {
        var bears = Kill(2, "Медведи", Guard, Guard, Bear);
        _cards[2] = _cards[2] with { AutoDeliver = true };

        var plan = Plan([], [bears]);

        Assert.Empty(plan.Steps);
        Assert.Contains("«Медведи»: выдаётся само, к NPC не иду", plan.Notes);
    }

    [Fact]
    public void Offer_given_in_zone_is_taken_by_walking_into_zone()
    {
        var bears = Kill(2, "Медведи", Guard, Guard, Bear);
        _cards[2] = _cards[2] with { AutoDeliver = true, DeliverZones = [new QuestZone(new Position(60, 0, -5), new Position(70, 0, 5))] };

        var plan = Plan([], [bears]);

        Assert.Equal(["взять «Медведи»: выдаётся в зоне", "«Медведи»: убить", "сдать «Медведи»"], Steps(plan));
        Assert.Equal((QuestPlaceKind.Delivery, 65f), (plan.Steps[0].Place!.Kind, plan.Steps[0].Distance));
    }

    // Как 2670 в игре: без названия, «дойти до места» с зоной во весь мир, сдаётся само
    [Fact]
    public void Service_quest_with_world_zone_is_done_and_named_by_number()
    {
        var q = new QuestInfo(2670, "", 2653, QuestGoals.Reach, 0, [], []);
        _cards[2670] = new QuestCard(q) { ByNpc = false, Zones = [new QuestZone(new Position(-9999, -9999, -9999), new Position(9999, 9999, 9999))] };

        var plan = Plan([q], []);

        Assert.Empty(plan.Steps);
        Assert.Contains("служебное 2670: выполнено, засчитается само", plan.Notes);
    }

    // Важные задания: «сейчас» — место 0, закреплённые — 1…; по номеру задания
    private static System.Func<QuestInfo, int?> Urgent(params int[] ids)
        => q => System.Array.IndexOf(ids, q.Id) is var i and >= 0 ? i : null;

    [Fact]
    public void Pinned_far_quest_goes_before_near_one()
    {
        var wolves = Kill(1, "Волки", Elder, Elder, Wolf);
        var bears = Kill(2, "Медведи", Elder, Elder, Bear);

        Assert.Equal("«Волки»: убить", Steps(Plan([wolves, bears], []))[0]);
        Assert.Equal(["«Медведи»: убить", "сдать «Медведи»", "«Волки»: убить", "сдать «Волки»"], Steps(Plan([wolves, bears], [], urgent: Urgent(2))));
    }

    [Fact]
    public void Two_pinned_go_by_list_order_not_distance()
    {
        var wolves = Kill(1, "Волки", Elder, Elder, Wolf);
        var bears = Kill(2, "Медведи", Elder, Elder, Bear);
        var far = Kill(3, "Дальние", Elder, Elder, Far);

        var steps = Steps(Plan([wolves, bears, far], [], urgent: Urgent(3, 2)));

        Assert.Equal(["«Дальние»: убить", "сдать «Дальние»", "«Медведи»: убить", "сдать «Медведи»", "«Волки»: убить", "сдать «Волки»"], steps);
    }

    [Fact]
    public void Now_goes_before_pinned()
    {
        var wolves = Kill(1, "Волки", Elder, Elder, Wolf);
        var bears = Kill(2, "Медведи", Elder, Elder, Bear);
        var far = Kill(3, "Дальние", Elder, Elder, Far);

        // «Сейчас» — дальние (место 0), закреплены медведи (1)
        Assert.Equal(["«Дальние»: убить", "сдать «Дальние»", "«Медведи»: убить"], Steps(Plan([wolves, bears, far], [], urgent: Urgent(3, 2))).Take(3));
    }

    // Взятое задание с лимитом — подряд, даже если у другого важного место в очереди то же: ближайшее («Медведи» в 110 м) не вклинивается
    [Fact]
    public void Timed_quest_after_taking_goes_in_a_row_despite_pinned()
    {
        var bears = Kill(2, "Медведи", Elder, Elder, Bear);
        var timed = Kill(1, "На время", Guard, Guard, Far, limit: 300);

        var steps = Steps(Plan([bears], [timed], urgent: q => 0));

        Assert.Equal(["взять «На время»", "«На время»: убить", "сдать «На время»", "«Медведи»: убить", "сдать «Медведи»"], steps);
    }

    [Fact]
    public void Pinned_offer_is_taken_done_and_turned_in_in_a_row()
    {
        var wolves = Kill(1, "Волки", Elder, Elder, Wolf);
        var bears = Kill(2, "Медведи", Guard, Guard, Bear);

        var steps = Steps(Plan([wolves], [bears], urgent: Urgent(2)));

        Assert.Equal(["взять «Медведи»", "«Медведи»: убить", "сдать «Медведи»", "«Волки»: убить", "сдать «Волки»"], steps);
    }

    // «Медведи» придут сами после сдачи «Волков»: сначала шаги «Волков», потом «Медведи», и только после — ближнее
    [Fact]
    public void Pinned_quest_coming_after_another_goes_after_that_ones_steps()
    {
        var wolves = Kill(1, "Волки", Elder, Elder, Bear);
        _cards[1] = _cards[1] with { Award = new QuestAward(0, 10, 0, 0) { NextQuest = 2 } };
        var bears = Kill(2, "Медведи", Guard, Guard, Far);
        var near = Kill(3, "Ближнее", Guard, Guard, Wolf);

        Assert.Equal("«Ближнее»: убить", Steps(Plan([wolves, near], [bears]))[0]);
        Assert.Equal(["«Волки»: убить", "сдать «Волки»", "«Медведи»: убить", "сдать «Медведи»", "«Ближнее»: убить"],
            Steps(Plan([wolves, near], [bears], urgent: Urgent(2))).Take(5));
    }

    [Fact]
    public void Without_rules_plan_is_the_same()
    {
        var wolves = Kill(1, "Волки", Elder, Elder, Wolf);
        var bears = Kill(2, "Медведи", Elder, Elder, Bear);
        var more = Kill(3, "Ещё волки", Elder, Elder, Wolf);

        Assert.Equal(Steps(Plan([wolves], [bears, more])), Steps(Plan([wolves], [bears, more], urgent: _ => null)));
    }

    // Общий план по правилам (страница при остановленном боте, агент): непонятная цель не берётся
    [Fact]
    public void Rules_plan_drops_goals_the_bot_cannot_do()
    {
        var wolves = Kill(1, "Волки", Elder, Elder, Wolf);
        var bears = Kill(2, "Медведи", Elder, Elder, Bear);
        var escort = new QuestInfo(3, "Проводить купца", 0, 9, Elder, [], []) { GiverNpc = Elder };
        var settings = new Notes.Core.Settings.QuestSettings { SkipNames = [] };

        var plan = QuestRules.Plan(_world.Snapshot(), [wolves, bears], [escort], id => _cards.TryGetValue(id, out var c) ? c : null,
            (card, at) => QuestPlaces.Of(card, _guide, MineSources.Empty, at), settings);

        Assert.Contains("«Медведи»: убить", Steps(plan));
        Assert.DoesNotContain(plan.Steps, s => s.Quest.Id == 3);
    }

    // Уже взятое задание с лимитом не перебивает ни закреплённое, ни «сейчас»: его шаги идут первыми
    [Fact]
    public void Taken_timed_quest_goes_before_pinned_and_now()
    {
        var wolves = Kill(1, "Волки", Elder, Elder, Wolf);
        var bears = Kill(2, "Медведи", Elder, Elder, Bear);
        var timed = Kill(3, "На время", Guard, Guard, Far, limit: 300);

        var steps = Steps(Plan([wolves, bears, timed], [], urgent: Urgent(2)));

        Assert.Equal(["«На время»: убить", "сдать «На время»", "«Медведи»: убить"], steps.Take(3));
        // Без важных план прежний: ближайшее первым
        Assert.Equal("«Волки»: убить", Steps(Plan([wolves, bears, timed], []))[0]);
    }
}
