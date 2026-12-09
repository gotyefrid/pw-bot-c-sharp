using System;
using DotRecast.Core.Numerics;
using DotRecast.Detour;

namespace Notes.Core.Travel;

/// <summary>
/// Цены поиска пути по земле и его пределы. Цена — в «ровных метрах» (сколько бы прошёл по ровной земле за то же время) и не
/// меньше длины: оценка остатка в A* — расстояние, иначе путь неточный. Числа — начальные, решит опыт.
/// </summary>
public sealed record NavCosts
{
    /// <summary>Метр вплавь: бег 5,1 м/с, вплавь ~3 м/с. Пруды не обходить любой ценой — только если обход не сильно дальше.</summary>
    public float Water { get; init; } = RunSpeed / SwimSpeed;

    /// <summary>Метр в полосе у стен (<see cref="NavArea.WallBand"/>): путь держится дальше от тел, где есть место.</summary>
    public float WallBand { get; init; } = 1.5f;

    /// <summary>Метр в агре моба (<see cref="NavArea.Aggro"/>).</summary>
    public float Aggro { get; init; } = 20;

    /// <summary>
    /// Вход в агр с другого вида пола, м крюка: драка с мобом дороже любого обхода. Шары одного моба и соседних мобов, слившиеся в
    /// одно пятно, — один вход (неточно: цепочка шаров одного моба — одна драка, а два моба рядом — тоже «одна»; принято).
    /// </summary>
    public float AggroEntry { get; init; } = 300;

    /// <summary>Склон дороже по времени: ×(1 + (dh/d)²); круче этого отношения (dh/d)² не считаем (дальше — длина отрезка).</summary>
    public float MaxSlopeSquare { get; init; } = 3;

    /// <summary>Переходы (спуск, прыжок — off-mesh связи) пропускать; пока их нет — нет.</summary>
    public bool Links { get; init; }

    /// <summary>Предел поиска, шагов A* (многоугольник за шаг): недостижимая цель иначе обходит все квадраты в памяти.</summary>
    public int MaxIterations { get; init; } = 40000;

    /// <summary>Предел поиска по времени (урок «74 с под волком»): не уложился — «не посчитался».</summary>
    public TimeSpan MaxTime { get; init; } = TimeSpan.FromMilliseconds(300);

    /// <summary>
    /// Цель ближе этого (по горизонтали) к сетке — путь до сетки и последний отрезок напрямик (ресурс у стены); дальше — «до ближайшего
    /// места», м. Меньше коробки NPC (1 м + полуширина перса): цель на самом NPC — до ближайшего места, а не напрямик в него.
    /// </summary>
    public float GoalSnap { get; init; } = 1.2f;

    /// <summary>Бег, м/с — оценка секунд пути.</summary>
    public const float RunSpeed = 5.1f;

    /// <summary>Вплавь, м/с.</summary>
    public const float SwimSpeed = 3f;

    /// <summary>Множитель метра по виду пола.</summary>
    public float Factor(NavArea area) => area switch
    {
        NavArea.Water => Water,
        NavArea.WallBand => WallBand,
        NavArea.Aggro => Aggro,
        _ => 1,
    };

    /// <summary>Отрезок по склону: длина по горизонтали × (1 + (dh/d)²), не меньше длины в 3D.</summary>
    public float Slope(float dx, float dh, float dy)
    {
        var flat = (float)Math.Sqrt(dx * dx + dy * dy);
        var full = (float)Math.Sqrt(dx * dx + dy * dy + dh * dh);
        return flat < 1e-3f ? full : Math.Max(full, flat * (1 + Math.Min(MaxSlopeSquare, dh * dh / (flat * flat))));
    }
}

/// <summary>Фильтр поиска: цены <see cref="NavCosts"/> (оси Recast: y — высота).</summary>
internal sealed class NavFilter(NavCosts costs) : IDtQueryFilter
{
    public NavCosts Costs { get; } = costs;

    public bool PassFilter(long refs, DtMeshTile tile, DtPoly poly)
        => poly.GetArea() != (int)NavArea.Null && (Costs.Links || poly.GetPolyType() != DtPolyTypes.DT_POLYTYPE_OFFMESH_CONNECTION);

    // Отрезок pa → pb лежит в curPoly; вход в агр — когда предыдущий многоугольник не агр
    public float GetCost(RcVec3f pa, RcVec3f pb, long prevRef, DtMeshTile prevTile, DtPoly prevPoly, long curRef, DtMeshTile curTile,
        DtPoly curPoly, long nextRef, DtMeshTile nextTile, DtPoly nextPoly)
    {
        var area = (NavArea)curPoly.GetArea();
        var cost = Costs.Slope(pb.X - pa.X, pb.Y - pa.Y, pb.Z - pa.Z) * Costs.Factor(area);
        if (area == NavArea.Aggro && prevPoly is not null && prevPoly.GetArea() != (int)NavArea.Aggro)
            cost += Costs.AggroEntry;
        return cost;
    }
}
