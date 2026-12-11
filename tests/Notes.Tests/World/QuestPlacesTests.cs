using System.Collections.Generic;
using System.Linq;
using Notes.Core.GameFiles;
using Notes.Core.World;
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
}
