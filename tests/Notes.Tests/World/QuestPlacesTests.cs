using System.Collections.Generic;
using System.Linq;
using Notes.Core.Brain;
using Notes.Core.GameFiles;
using Notes.Core.Settings;
using Notes.Core.World;
using Notes.Tests.GameFiles;
using Xunit;

namespace Notes.Tests.World;

/// <summary>Места задания: кто даёт, кому сдать, мобы, ресурсы для предметов цели, зоны — ближайшие к персонажу.</summary>
public class QuestPlacesTests
{
    private static readonly Position Here = new(0, 0, 0);

    private readonly GuidePoints _guide = new(new Dictionary<int, List<Position>>
    {
        [3725] = [new Position(100, 0, 0)],
        [1517] = [new Position(500, 0, 0), new Position(50, 0, 0)],
        [3079] = [new Position(-40, 0, 0)],
        [3200] = [new Position(0, 0, 70)],
    });

    // Металл даёт предмет 800; ресурс 3200 копается только со взятым заданием 1340
    private readonly MineSources _mines = new(new Dictionary<uint, List<uint>> { [800] = [3079] }, new Dictionary<int, List<uint>> { [1340] = [3200] });

    [Fact]
    public void Lists_giver_award_mobs_resources_nearest_first_point()
    {
        var quest = new QuestInfo(1340, "Загадка", 0, QuestGoals.Kill, 3725, [new QuestTarget(1517, 10, null)], [new QuestTarget(800, 5, null)])
            { GiverNpc = 3725 };

        var places = QuestPlaces.Of(new QuestCard(quest) { ByNpc = true }, _guide, _mines, Here);

        Assert.Equal([QuestPlaceKind.Giver, QuestPlaceKind.Award, QuestPlaceKind.Monster, QuestPlaceKind.Resource, QuestPlaceKind.Resource],
            places.Select(p => p.Kind));
        var mob = places[2];
        Assert.Equal((1517u, new Position(50, 0, 0), 2), (mob.Tid, mob.At!.Value, mob.Known));
        Assert.Equal((3079u, 800u), (places[3].Tid, places[3].ForItem));
        Assert.Equal((3200u, 0u), (places[4].Tid, places[4].ForItem));
    }

    [Fact]
    public void Self_finishing_quest_has_no_award_place_and_unknown_places_are_said()
    {
        var quest = new QuestInfo(58217, "Зона", 0, QuestGoals.Reach, 9999, [], []) { GiverNpc = 4242 };
        var zone = new QuestZone(new Position(480, -999, -7), new Position(597, 260, 77));

        var places = QuestPlaces.Of(new QuestCard(quest) { ByNpc = false, Zones = [zone], ZoneMap = 1 }, _guide, _mines, Here);

        Assert.Equal([QuestPlaceKind.Giver, QuestPlaceKind.Zone], places.Select(p => p.Kind));
        Assert.Equal((null, 0), (places[0].At, places[0].Known));
        Assert.Equal((zone.Center, 1), (places[1].At!.Value, places[1].Map!.Value));
    }

    // Волк — только в «норе» (106; в мире у него точка входа), сдать — NPC в мире
    private static readonly GuidePoints Cave = GuidePoints.OfMaps(GuidePoints.Parse(
        "6360\tworld\t-303.40\t310.85\t708.19\r\n" +
        "6360\ta06\t-200.00\t330.00\t250.00\r\n" +
        "6360\ta06\t-380.00\t335.00\t330.00\r\n" +
        "4100\tworld\t-250.00\t300.00\t800.00\r\n"), GameMapsTests.Sample());

    private static readonly QuestInfo Wolf = new(20183, "Безумный зверь", 0, QuestGoals.Kill, 4100, [new QuestTarget(6360, 10, null)], []);

    [Fact]
    public void Mob_in_dungeon_from_world_is_on_its_map_through_entrance()
    {
        var places = QuestPlaces.Of(new QuestCard(Wolf) { ByNpc = true }, Cave, MineSources.Empty, new Position(-250, 300, 790), "world");

        var mob = places.Single(p => p.Kind == QuestPlaceKind.Monster);
        Assert.Equal(106, mob.Map);
        Assert.Equal(new Position(-303.403748f, 310.850311f, 708.193115f), mob.Door);
        // Ближайшая — к месту, куда перенесёт вход, а не к персу в мире
        Assert.Equal(new Position(-380, 335, 330), mob.At);
        Assert.Equal(mob.Door, mob.Near);
        var award = places.Single(p => p.Kind == QuestPlaceKind.Award);
        Assert.Equal((null, null), (award.Map, award.Door));
        Assert.Equal("Волчья нора", QuestPlaces.Where(new QuestCard(Wolf) { ByNpc = true }, _ => null, Cave, MineSources.Empty).Elsewhere);
    }

    [Fact]
    public void Inside_dungeon_mob_is_here_and_world_npc_is_through_exit()
    {
        var places = QuestPlaces.Of(new QuestCard(Wolf) { ByNpc = true }, Cave, MineSources.Empty, new Position(-210, 330, 240), "a06");

        var mob = places.Single(p => p.Kind == QuestPlaceKind.Monster);
        Assert.Equal((106, (Position?)null, new Position(-200, 330, 250)), (mob.Map, mob.Door, mob.At!.Value));
        var award = places.Single(p => p.Kind == QuestPlaceKind.Award);
        Assert.Equal((1, new Position(-398.188690f, 336.496643f, 317.403717f)), (award.Map, award.Door));
        // Метка считается из мира: перс в норе — та же «Волчья нора», а не «в мире»
        Assert.Equal("Волчья нора", QuestPlaces.Where(new QuestCard(Wolf) { ByNpc = true }, _ => null, Cave, MineSources.Empty).Elsewhere);
    }

    [Fact]
    public void Mob_in_dungeon_without_door_has_no_way_and_no_distance()
    {
        // В нору не ведёт ни одна дверь (пускает NPC): место есть, а идти некуда — планировщик не меряет до него по чужим координатам
        var maps = new GameMaps(new Dictionary<int, (string, string)> { [1] = ("world", "Мир"), [106] = ("a06", "Волчья нора") }, []);
        var guide = GuidePoints.OfMaps(GuidePoints.Parse("6360\ta06\t-200.00\t330.00\t250.00\r\n"), maps);

        var mob = QuestPlaces.Of(new QuestCard(Wolf) { ByNpc = true }, guide, MineSources.Empty, new Position(-250, 300, 790), "world")
            .Single(p => p.Kind == QuestPlaceKind.Monster);

        Assert.Equal((106, (Position?)null, true), (mob.Map, mob.Door, mob.NoDoor));
        Assert.NotNull(mob.At);
        Assert.Null(mob.Near);
    }

    [Fact]
    public void World_quest_is_in_world_and_zone_on_dungeon_map_is_elsewhere()
    {
        var card = new QuestCard(new QuestInfo(1340, "Загадка", 0, QuestGoals.Kill, 3725, [new QuestTarget(1517, 10, null)], [])) { ByNpc = true };
        Assert.Equal(QuestWhere.World, QuestPlaces.Where(card, _ => null, _guide, _mines));

        var zone = new QuestZone(new Position(0, 0, 0), new Position(10, 10, 10));
        var reach = new QuestCard(new QuestInfo(58217, "Зона", 0, QuestGoals.Reach, 0, [], [])) { ByNpc = false, Zones = [zone], ZoneMap = 106 };
        Assert.Equal("Волчья нора", QuestPlaces.Where(reach, _ => null, Cave, MineSources.Empty).Elsewhere);
    }

    // Волк 6360 — только в норе, моб 5000 и NPC 4100 — в мире; ресурс 3079 — в норе, 3080 — в мире
    private static readonly GuidePoints Mixed = GuidePoints.OfMaps(GuidePoints.Parse(
        "6360\ta06\t-200.00\t330.00\t250.00\r\n" +
        "5000\tworld\t100.00\t300.00\t100.00\r\n" +
        "4100\tworld\t-250.00\t300.00\t800.00\r\n" +
        "3079\ta06\t-210.00\t330.00\t260.00\r\n" +
        "3080\tworld\t120.00\t300.00\t120.00\r\n"), GameMapsTests.Sample());

    // Предмет 800 — с обоих ресурсов, 801 — только с ресурса в норе
    private static readonly MineSources MixedMines = new(new Dictionary<uint, List<uint>> { [800] = [3079, 3080], [801] = [3079] }, new Dictionary<int, List<uint>>());

    private static QuestCard Kill(int id, params uint[] mobs)
        => new(new QuestInfo(id, "Охота", 0, QuestGoals.Kill, 4100, mobs.Select(m => new QuestTarget(m, 5, null)).ToList(), [])) { ByNpc = true };

    [Fact]
    public void All_needed_one_goal_elsewhere_is_enough()
    {
        Assert.Equal(QuestWhere.World, QuestPlaces.Where(Kill(1, 5000), _ => null, Mixed, MixedMines));
        Assert.Equal("Волчья нора", QuestPlaces.Where(Kill(1, 5000, 6360), _ => null, Mixed, MixedMines).Elsewhere);
    }

    [Fact]
    public void Mob_behind_another_dungeon_is_elsewhere()
    {
        // «Призрак в синем»: в мире у обитателей кургана одна точка на всех — вход, живут на другой карте; NPC — в мире
        var guide = GuidePoints.OfMaps(GuidePoints.Parse("4100\tworld\t-250.00\t300.00\t800.00\r\n" + string.Concat(Enumerable.Range(8240, 12).Select(tid =>
            $"{tid}\tworld\t1673.29\t244.04\t1932.46\r\n{tid}\ta08\t-32.89\t355.61\t89.29\r\n"))),
            new GameMaps(new Dictionary<int, (string, string)> { [1] = ("world", "Мир"), [108] = ("a08", "Курган") }, []));

        Assert.Equal("Курган", QuestPlaces.Where(Kill(1, 8245), _ => null, guide, MineSources.Empty).Elsewhere);
    }

    [Fact]
    public void Mob_outside_and_inside_is_in_world_with_dungeon_named()
    {
        // Волк — и снаружи норы, и внутри: бот идёт в мир (автосбор берёт), плашка — с норой; то же — из подзадания
        var guide = GuidePoints.OfMaps(GuidePoints.Parse("4100\tworld\t-250.00\t300.00\t800.00\r\n5000\tworld\t1.00\t300.00\t1.00\r\n" +
            "6360\tworld\t500.00\t300.00\t500.00\r\n6360\ta06\t-200.00\t330.00\t250.00\r\n7777\ta06\t-200.00\t330.00\t250.00\r\n"), GameMapsTests.Sample());
        QuestWhere Of(QuestCard card) => QuestPlaces.Where(card, id => id == 11 ? Kill(11, 6360) : null, guide, MineSources.Empty);

        Assert.Equal(new QuestWhere(null, false) { Inside = "Волчья нора" }, Of(Kill(1, 5000, 6360)));
        Assert.Equal("Волчья нора", Of(new QuestCard(new QuestInfo(10, "Испытание", 0, QuestGoals.Parts, 0, [], [])) { ByNpc = false, Parts = [Kill(11, 6360).Quest] }).Inside);
        Assert.Null(QuestAutoFill.Why(Kill(1, 6360).Quest, new QuestSettings(), Of(Kill(1, 6360)), false));
        // Другой моб — только в норе: бот пойдёт туда, это и говорим
        Assert.Equal(new QuestWhere("Волчья нора", false), Of(Kill(1, 6360, 7777)));
        // Место одного не знаем, другой есть и в норе — видно и то и другое
        Assert.Equal((true, "Волчья нора"), Of(Kill(1, 6360, 9999)) is var w ? (w.Unknown, w.Inside) : default);
        Assert.Null(Of(Kill(1, 5000)).Inside);
    }

    [Fact]
    public void One_of_resources_in_world_is_world()
    {
        QuestCard Collect(uint item) => new(new QuestInfo(2, "Сбор", 0, QuestGoals.Collect, 4100, [], [new QuestTarget(item, 5, null)])) { ByNpc = true };

        // Второй ресурс — в норе: бот копает в мире, плашка с норой
        Assert.Equal(QuestWhere.World with { Inside = "Волчья нора" }, QuestPlaces.Where(Collect(800), _ => null, Mixed, MixedMines));
        Assert.Equal("Волчья нора", QuestPlaces.Where(Collect(801), _ => null, Mixed, MixedMines).Elsewhere);
    }

    [Fact]
    public void Goal_in_nested_part_counts_and_options_need_all_elsewhere()
    {
        var cards = new[] { Kill(11, 5000), Kill(12, 6360) }.ToDictionary(c => c.Quest.Id);
        QuestCard? Card(int id) => cards.TryGetValue(id, out var c) ? c : null;
        var parent = new QuestInfo(10, "Испытание", 0, QuestGoals.Parts, 0, [], []);

        // Подзадания по порядку — нужно всё
        var parts = new QuestCard(parent) { ByNpc = false, Parts = [cards[11].Quest, cards[12].Quest] };
        Assert.Equal("Волчья нора", QuestPlaces.Where(parts, Card, Mixed, MixedMines).Elsewhere);
        // «Одно из подзаданий» — одно в мире: задание в мире, но плашка есть — другое в норе
        var options = new QuestCard(parent with { Options = [cards[11].Quest, cards[12].Quest] }) { ByNpc = false, Parts = [cards[11].Quest, cards[12].Quest] };
        Assert.Equal(QuestWhere.World with { Inside = "Волчья нора" }, QuestPlaces.Where(options, Card, Mixed, MixedMines));
        // Место первого не знаем, второе в норе
        cards[11] = Kill(11, 9999);
        Assert.Equal(QuestWhere.NotKnown with { Inside = "Волчья нора" }, QuestPlaces.Where(options, Card, Mixed, MixedMines));
    }

    [Fact]
    public void Unknown_place_is_said_unless_something_is_elsewhere()
    {
        Assert.Equal(QuestWhere.NotKnown, QuestPlaces.Where(Kill(1, 5000, 9999), _ => null, Mixed, MixedMines));
        Assert.Equal("Волчья нора", QuestPlaces.Where(Kill(1, 9999, 6360), _ => null, Mixed, MixedMines).Elsewhere);
    }
}
