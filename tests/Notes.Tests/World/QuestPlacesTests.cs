using System.Collections.Generic;
using System.Linq;
using Notes.Core.GameFiles;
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
        Assert.Equal("Волчья нора", QuestPlaces.Dungeon(places, Cave.Maps));
    }

    [Fact]
    public void Inside_dungeon_mob_is_here_and_world_npc_is_through_exit()
    {
        var places = QuestPlaces.Of(new QuestCard(Wolf) { ByNpc = true }, Cave, MineSources.Empty, new Position(-210, 330, 240), "a06");

        var mob = places.Single(p => p.Kind == QuestPlaceKind.Monster);
        Assert.Equal((106, (Position?)null, new Position(-200, 330, 250)), (mob.Map, mob.Door, mob.At!.Value));
        var award = places.Single(p => p.Kind == QuestPlaceKind.Award);
        Assert.Equal((1, new Position(-398.188690f, 336.496643f, 317.403717f)), (award.Map, award.Door));
        Assert.Equal("Волчья нора", QuestPlaces.Dungeon(places, Cave.Maps));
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
    public void World_quest_is_not_in_dungeon()
    {
        var places = QuestPlaces.Of(new QuestCard(new QuestInfo(1340, "Загадка", 0, QuestGoals.Kill, 4100, [new QuestTarget(1517, 10, null)], []))
            { ByNpc = true }, _guide, _mines, Here);

        Assert.Null(QuestPlaces.Dungeon(places, GameMapsTests.Sample()));
        // Зона на карте подземелья — задание в подземелье
        var zone = new QuestPlace(QuestPlaceKind.Zone, 0, new Position(1, 2, 3), 1) { Map = 106 };
        Assert.Equal("Волчья нора", QuestPlaces.Dungeon([zone], GameMapsTests.Sample()));
    }
}
