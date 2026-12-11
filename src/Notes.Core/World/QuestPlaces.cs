using System.Collections.Generic;
using System.Linq;
using Notes.Core.GameFiles;

namespace Notes.Core.World;

/// <summary>Что за место у задания: кто даёт, кому сдать, где мобы цели, где ресурсы для предметов цели, зона «дойти до места».</summary>
public enum QuestPlaceKind { Giver, Award, Monster, Resource, Zone }

/// <summary>
/// Место задания: вид и tid (у зоны 0), ближайшая к персонажу точка (null — мест не знаем), сколько точек известно. У ресурса —
/// для какого предмета цели (<see cref="ForItem"/>, 0 — копается только со взятым заданием); у зоны — номер карты.
/// </summary>
public sealed record QuestPlace(QuestPlaceKind Kind, uint Tid, Position? At, int Known)
{
    public uint ForItem { get; init; }
    public int? Map { get; init; }
}

/// <summary>Где что у задания — по карточке, справочнику мест (coord_data) и ресурсам, которые дают предметы цели.</summary>
public static class QuestPlaces
{
    /// <summary>
    /// Места задания <paramref name="card"/>, ближайшие к <paramref name="from"/>: кто даёт, кому сдать (если сдаётся NPC), мобы
    /// цели, ресурсы для предметов цели и для самого задания, зоны.
    /// </summary>
    public static IReadOnlyList<QuestPlace> Of(QuestCard card, GuidePoints guide, MineSources mines, Position from)
    {
        var q = card.Quest;
        var places = new List<QuestPlace>();
        QuestPlace Place(QuestPlaceKind kind, uint tid)
        {
            var points = guide.Of((int)tid);
            return new QuestPlace(kind, tid, guide.Nearest((int)tid, from), points.Count);
        }

        if (q.GiverNpc != 0)
            places.Add(Place(QuestPlaceKind.Giver, q.GiverNpc));
        if (card.ByNpc != false && q.AwardNpc != 0)
            places.Add(Place(QuestPlaceKind.Award, q.AwardNpc));
        places.AddRange(q.Monsters.Select(m => m.Tid).Distinct().Select(tid => Place(QuestPlaceKind.Monster, tid)));

        var resources = q.Items.SelectMany(i => mines.Giving(i.Tid).Select(mine => (Mine: mine, Item: i.Tid)))
            .Concat(mines.ForQuest(q.Id).Select(mine => (Mine: mine, Item: 0u)))
            .GroupBy(r => r.Mine).Select(g => g.First());
        places.AddRange(resources.Select(r => Place(QuestPlaceKind.Resource, r.Mine) with { ForItem = r.Item }));

        if (card.Zones is { } zones)
            places.AddRange(zones.Select(z => new QuestPlace(QuestPlaceKind.Zone, 0, z.Center, zones.Count) { Map = card.ZoneMap }));
        return places;
    }
}
