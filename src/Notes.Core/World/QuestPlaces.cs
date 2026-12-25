using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.GameFiles;

namespace Notes.Core.World;

/// <summary>
/// Что за место у задания: кто даёт, кому сдать, где мобы цели, где ресурсы для предметов цели, зона «дойти до места», зона, где
/// задание выдаётся само, торговец с предметом цели, который бот купит.
/// </summary>
public enum QuestPlaceKind { Giver, Award, Monster, Resource, Zone, Delivery, Vendor }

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
    /// <param name="sellers">У кого бот купит предмет цели сам (tid, сколько нужно); такой предмет не копаем. null — не покупаем.</param>
    public static IReadOnlyList<QuestPlace> Of(QuestCard card, GuidePoints guide, MineSources mines, Position from, string? map = null, int? level = null,
        Func<uint, int, IReadOnlyList<Vendor>>? sellers = null)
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

        var bought = new HashSet<uint>();
        foreach (var item in q.Items)
        {
            if (sellers?.Invoke(item.Tid, item.Need) is not { Count: > 0 } vendors)
                continue;
            bought.Add(item.Tid);
            // Торговцы — основного мира
            var world = IsWorld(here);
            var origin = world ? from : maps.Transfers.FirstOrDefault(t => t.To == GameMaps.WorldId && t.From != GameMaps.WorldId)?.Target ?? from;
            var near = vendors.OrderBy(v => v.At.HorizontalDistanceTo(origin)).First();
            places.Add(Way(new QuestPlace(QuestPlaceKind.Vendor, (uint)near.Tid, near.At, vendors.Count) { ForItem = item.Tid, Map = world ? null : GameMaps.WorldId }));
        }

        var resources = q.Items.Where(i => !bought.Contains(i.Tid)).SelectMany(i => mines.Giving(i.Tid).Select(mine => (Mine: mine, Item: i.Tid)))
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
    /// Где задание целиком — с подзаданиями вглубь (карточки — <paramref name="cards"/>), считая из основного мира: ответ не зависит
    /// от того, где стоит перс. Нужное всё (мобы, NPC, подзадания по порядку) — хватает одного не в мире; «одно из» (ресурсы одного
    /// предмета, зоны, варианты подзаданий) — только если все варианты не в мире. Места не знаем — «неизвестно», если ничего не
    /// в другой локации. Моб цели стоит в мире, но живёт и на другой карте — <see cref="QuestWhere.Inside"/>.
    /// </summary>
    public static QuestWhere Where(QuestCard card, Func<int, QuestCard?> cards, GuidePoints guide, MineSources mines, int depth = 0)
    {
        var maps = guide.Maps;
        string Name(int id) => maps.Name(id) ?? $"карта {id}";
        QuestWhere One(QuestPlace p) => p.Known == 0 ? QuestWhere.NotKnown
            : p.Map is { } id && id != GameMaps.WorldId ? new QuestWhere(Name(id), false)
            : p.Kind == QuestPlaceKind.Monster && guide.AlsoOn((int)p.Tid) is { } inside ? QuestWhere.World with { Inside = Name(inside) }
            : QuestWhere.World;

        var parts = Of(card, guide, mines, default)
            .GroupBy(p => p.Kind switch
            {
                // Один предмет с разных ресурсов, любая из зон — «одно из»; остальное нужно каждое
                QuestPlaceKind.Resource => $"r{p.ForItem}",
                QuestPlaceKind.Zone or QuestPlaceKind.Delivery => p.Kind.ToString(),
                _ => $"{p.Kind}{p.Tid}",
            })
            .Select(g => QuestWhere.Any(g.Select(One))).ToList();
        // Глубже подзаданий не бывает: дальше — запись с ошибкой
        if (depth < 8)
        {
            // «Одно из»: выбор игрока (chooseOne) или случайное подзадание от сервера
            var options = card.Quest.Options.Count > 0 || card.RandomOne == true;
            var children = (card.Quest.Options.Count > 0 ? card.Quest.Options : card.Parts).Select(c => cards(c.Id)).OfType<QuestCard>()
                .Select(c => Where(c, cards, guide, mines, depth + 1)).ToList();
            if (children.Count > 0)
                parts.Add(options ? QuestWhere.Any(children) : QuestWhere.All(children));
        }
        return QuestWhere.All(parts);
    }

    private static bool IsWorld(string map) => string.Equals(map, MapInfo.MainWorld, StringComparison.OrdinalIgnoreCase);
}

/// <summary>Где задание: в мире (<see cref="World"/>), в другой локации (<see cref="Elsewhere"/> — её название) или место не знаем.</summary>
public sealed record QuestWhere(string? Elsewhere, bool Unknown)
{
    /// <summary>
    /// Бот пойдёт в мир (или места не знаем), но моб цели живёт и в другой локации, или туда ведёт другой вариант из «одно из», — её название: только для плашки, на выбор заданий и
    /// цепочки не влияет. Нет такого или задание и так в другой локации — null.
    /// </summary>
    public string? Inside { get; init; }

    public static readonly QuestWhere World = new(null, false);
    public static readonly QuestWhere NotKnown = new(null, true);

    /// <summary>Нужно всё: хватает одного в другой локации; иначе одного неизвестного.</summary>
    public static QuestWhere All(IEnumerable<QuestWhere> parts)
    {
        var list = parts.ToList();
        return list.FirstOrDefault(p => p.Elsewhere is not null) ?? (list.Any(p => p.Unknown) ? NotKnown : World) with { Inside = InsideOf(list) };
    }

    /// <summary>Нужно одно из: в мире, если хоть один вариант в мире; иначе неизвестно, если такой вариант есть; иначе другая локация.</summary>
    public static QuestWhere Any(IEnumerable<QuestWhere> parts)
    {
        var list = parts.ToList();
        return list.Count == 0 || list.Any(p => p.Elsewhere is null && !p.Unknown) ? World with { Inside = InsideOf(list) }
            : list.Any(p => p.Unknown) ? NotKnown with { Inside = InsideOf(list) } : list[0];
    }

    // Вариант «одного из» целиком в другой локации — тоже «есть и там» (у «нужно всё» такой до сюда не доходит)
    private static string? InsideOf(List<QuestWhere> parts) => parts.Select(p => p.Inside ?? p.Elsewhere).FirstOrDefault(i => i is not null);
}
