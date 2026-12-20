using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.GameFiles;

namespace Notes.Core.World;

/// <summary>
/// Что за место у задания: кто даёт, кому сдать, где мобы цели, где ресурсы для предметов цели, зона «дойти до места», зона, где
/// задание выдаётся само.
/// </summary>
public enum QuestPlaceKind { Giver, Award, Monster, Resource, Zone, Delivery }

/// <summary>
/// Место задания: вид и tid (у зоны 0), ближайшая к персонажу точка (null — мест не знаем), сколько точек известно. У ресурса —
/// для какого предмета цели (<see cref="ForItem"/>, 0 — копается только со взятым заданием); у зоны — номер карты.
/// </summary>
public sealed record QuestPlace(QuestPlaceKind Kind, uint Tid, Position? At, int Known)
{
    public uint ForItem { get; init; }

    /// <summary>Номер карты места (<see cref="At"/> — в её координатах); null — основной мир (перс тоже в нём).</summary>
    public int? Map { get; init; }

    /// <summary>Место на другой карте — дверь на карте перса, через которую туда идти (центр ящика переноса); null — та же карта или не знаем.</summary>
    public Position? Door { get; init; }

    /// <summary>
    /// Место на другой карте, а двери туда с карты перса нет: туда пускает NPC (Куб судьбы, арены…) или дверь — с уровня выше перса.
    /// Бот туда не ходит.
    /// </summary>
    public bool NoDoor { get; init; }

    /// <summary>Куда идти с карты перса: дверь, если место на другой карте, иначе само место; двери нет — некуда (null).</summary>
    public Position? Near => NoDoor ? null : Door ?? At;
}

/// <summary>Где что у задания — по карточке, справочнику мест (coord_data) и ресурсам, которые дают предметы цели.</summary>
public static class QuestPlaces
{
    /// <summary>
    /// Места задания <paramref name="card"/>, ближайшие к <paramref name="from"/>: кто даёт, кому сдать (если сдаётся NPC), мобы
    /// цели, ресурсы для предметов цели и для самого задания, зоны, зоны, где задание выдаётся само. Перс на карте
    /// <paramref name="map"/> (папка; null — основной мир): мобы и NPC — на ней, нет — там, где они есть (<see cref="GuidePoints.Find"/>):
    /// у места на другой карте — её номер и дверь к ней на карте перса (двери с уровня выше <paramref name="level"/> — не путь; null —
    /// уровень не смотрим; двери нет — <see cref="QuestPlace.NoDoor"/>), ближайшая точка — к месту, где перенесёт.
    /// </summary>
    public static IReadOnlyList<QuestPlace> Of(QuestCard card, GuidePoints guide, MineSources mines, Position from, string? map = null, int? level = null)
    {
        var q = card.Quest;
        var places = new List<QuestPlace>();
        var here = map ?? MapInfo.MainWorld;
        var maps = guide.Maps;
        // Место на другой карте — дверь к нему или «двери нет»
        QuestPlace Way(QuestPlace p) => p.Map is { } to && maps.Id(here) is { } now && to != now
            ? maps.Door(now, to, from, level) is { } door ? p with { Door = door.Center } : p with { NoDoor = true }
            : p;
        QuestPlace Place(QuestPlaceKind kind, uint tid)
        {
            var (folder, points) = guide.Find((int)tid, here);
            var same = string.Equals(folder, here, StringComparison.OrdinalIgnoreCase);
            var id = same && IsWorld(here) ? null : maps.Id(folder);
            // На другой карте «ближе» — к месту, куда перенесёт вход в неё
            var origin = same ? from : maps.Transfers.FirstOrDefault(t => t.To == id && t.From != id)?.Target ?? from;
            var at = points.Count == 0 ? (Position?)null : points.OrderBy(p => p.HorizontalDistanceTo(origin)).First();
            return Way(new QuestPlace(kind, tid, at, points.Count) { Map = id });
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
            places.AddRange(zones.Select(z => Way(new QuestPlace(QuestPlaceKind.Zone, 0, z.Center, zones.Count) { Map = card.ZoneMap })));
        if (card.AutoDeliver == true && card.DeliverZones is { } delivery)
            places.AddRange(delivery.Select(z => Way(new QuestPlace(QuestPlaceKind.Delivery, 0, z.Center, delivery.Count) { Map = card.DeliverMap })));
        return places;
    }

    /// <summary>
    /// Задание в подземелье — цель (моб, ресурс, зона «дойти» или «взять в зоне») на карте не основного мира: название этой карты
    /// (не знаем названия — «карта N»); нет — null.
    /// </summary>
    public static string? Dungeon(IEnumerable<QuestPlace> places, GameMaps maps)
        => places.FirstOrDefault(p => p.Kind is QuestPlaceKind.Monster or QuestPlaceKind.Resource or QuestPlaceKind.Zone or QuestPlaceKind.Delivery
                                      && p.Map is { } id && id != GameMaps.WorldId)?.Map is { } map
            ? maps.Name(map) ?? $"карта {map}"
            : null;

    private static bool IsWorld(string map) => string.Equals(map, MapInfo.MainWorld, StringComparison.OrdinalIgnoreCase);
}
