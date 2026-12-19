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
    /// <summary>Бег перса, м/с (из памяти, с бафами).</summary>
    public float Run { get; init; } = RunSpeed;

    /// <summary>Плавание перса, м/с (из памяти, с бафами); вся вода — вплавь, мелководье не отделяем.</summary>
    public float Swim { get; init; } = SwimSpeed;

    /// <summary>Метр вплавь — во сколько раз дольше бега. Пруды не обходить любой ценой — только если обход не сильно дальше.</summary>
    public float Water => Run / Swim;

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

    /// <summary>
    /// Переходы-прыжки (<see cref="NavArea.Jump"/>, <see cref="NavArea.Jump2"/>, <see cref="NavArea.SlopeJump"/>,
    /// <see cref="NavArea.DescentJump"/>): галочка «Прыгать».
    /// </summary>
    public bool Jumps { get; init; }

    /// <summary>
    /// Карта места ещё строится (или сетка не загрузилась) — идти напрямик; false — стоять и ждать карту: напрямик перс может
    /// забрести туда, откуда потом и по сетке не выйти. Настройка «Идти напрямик, пока строится карта».
    /// </summary>
    public bool DirectWhileBuilding { get; init; } = true;

    /// <summary>Переходы-спуски с края (<see cref="NavArea.Descent"/>): клавиша не нужна — по умолчанию да.</summary>
    public bool Descents { get; init; } = true;

    /// <summary>Дуга прыжка карты (ускорение падения) для цены переходов; ставит сетка по своей карте.</summary>
    public JumpArc Arc { get; init; } = JumpArc.Normal;

    /// <summary>Предел поиска, шагов A* (многоугольник за шаг): недостижимая цель иначе обходит все квадраты в памяти.</summary>
    public int MaxIterations { get; init; } = 40000;

    /// <summary>Предел поиска по времени (урок «74 с под волком»): не уложился — «не посчитался».</summary>
    public TimeSpan MaxTime { get; init; } = TimeSpan.FromMilliseconds(300);

    /// <summary>
    /// Глубокий поиск — когда обычный упёрся в предел, и для оценок: подъём из ущелья на плато в обход (1.4.6) — 163 тыс. шагов,
    /// 170 мс, 17 МБ узлов; обычные пересчёты раз в 0,5 с так дорого не считают. Предел — с запасом к этому, но не миллион: узлы
    /// ~105 байт на шаг, а процесс 32-битный (память после поиска NavMap отдаёт).
    /// </summary>
    public NavCosts Deep => this with { MaxIterations = DeepIterations, MaxTime = DeepTime };

    public const int DeepIterations = 400_000;
    public static readonly TimeSpan DeepTime = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Цель ближе этого (по горизонтали) к сетке — путь до сетки и последний отрезок напрямик (ресурс у стены); дальше — «до ближайшего
    /// места», м. Цель внутри коробки NPC не прилипает: до ближайшего места, а не напрямик в него.
    /// </summary>
    public float GoalSnap { get; init; } = 1.2f;

    /// <summary>Бег, м/с, когда скорость перса не известна.</summary>
    public const float RunSpeed = 5.1f;

    /// <summary>Вплавь, м/с, когда скорость перса не известна.</summary>
    public const float SwimSpeed = 3f;

    /// <summary>Цены со скоростями перса (null — не прочитана: остаётся как есть).</summary>
    public NavCosts WithSpeeds(float? run, float? swim)
        => run is null && swim is null ? this : this with { Run = run ?? Run, Swim = swim ?? Swim };

    /// <summary>Пропускает ли поиск переход этого вида (по <see cref="Jumps"/> и <see cref="Descents"/>).</summary>
    public bool Allows(NavLinkKind kind) => kind == NavLinkKind.Descent ? Descents : Jumps;

    /// <summary>Переход от a к b (dx, dh, dy): время по <see cref="Arc"/> с надбавками × бег, не меньше длины в 3D.</summary>
    public float Link(NavLinkKind kind, NavLinkFlags flags, float dx, float dh, float dy) => Arc.Cost(kind, flags, dx, dh, dy, Run);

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

/// <summary>
/// Фильтр поиска: цены <see cref="NavCosts"/> (оси Recast: y — высота). <paramref name="banned"/> — запрещён ли этот переход
/// (<see cref="NavMap.BanLink"/>); null — нет запретов.
/// </summary>
internal sealed class NavFilter(NavCosts costs, Func<DtMeshTile, DtPoly, bool>? banned = null) : IDtQueryFilter
{
    public NavCosts Costs { get; } = costs;

    // Переход — только с видом пола перехода (5…9), если такой вид разрешён и сам переход не запрещён
    public bool PassFilter(long refs, DtMeshTile tile, DtPoly poly)
        => poly.GetPolyType() == DtPolyTypes.DT_POLYTYPE_OFFMESH_CONNECTION
            ? NavLink.KindOf((NavArea)poly.GetArea()) is { } kind && Costs.Allows(kind) && banned?.Invoke(tile, poly) != true
            : poly.GetArea() != (int)NavArea.Null;

    // Отрезок pa → pb лежит в curPoly; вход в агр — когда предыдущий многоугольник не агр. У перехода — его вершины
    public float GetCost(RcVec3f pa, RcVec3f pb, long prevRef, DtMeshTile prevTile, DtPoly prevPoly, long curRef, DtMeshTile curTile,
        DtPoly curPoly, long nextRef, DtMeshTile nextTile, DtPoly nextPoly)
    {
        var area = (NavArea)curPoly.GetArea();
        if (curPoly.GetPolyType() == DtPolyTypes.DT_POLYTYPE_OFFMESH_CONNECTION && NavLink.KindOf(area) is { } kind)
        {
            // Концы — вершины многоугольника перехода, а не места узлов поиска: узел многоугольника, куда садятся два перехода, хранит
            // место, где его застал первый (цена второго считалась бы от чужого конца)
            if (curTile is null)
                return Costs.Link(kind, (NavLinkFlags)curPoly.flags, pb.X - pa.X, pb.Y - pa.Y, pb.Z - pa.Z);
            var v = curTile.data.verts;
            int a = curPoly.verts[0] * 3, b = curPoly.verts[1] * 3;
            return Costs.Link(kind, (NavLinkFlags)curPoly.flags, v[b] - v[a], v[b + 1] - v[a + 1], v[b + 2] - v[a + 2]);
        }
        var cost = Costs.Slope(pb.X - pa.X, pb.Y - pa.Y, pb.Z - pa.Z) * Costs.Factor(area);
        if (area == NavArea.Aggro && prevPoly is not null && prevPoly.GetArea() != (int)NavArea.Aggro)
            cost += Costs.AggroEntry;
        return cost;
    }
}
