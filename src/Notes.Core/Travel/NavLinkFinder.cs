using System;
using System.Collections.Generic;
using System.Linq;
using DotRecast.Recast;

namespace Notes.Core.Travel;

/// <summary>
/// Переходы куска (off-mesh связи) при постройке: спуск с края выше ступеньки (отвесный и прыжком вперёд) и прыжок (одинарный,
/// двойной) на уступ, камень, через стенку, через воду (с лодки на причал). Откуда — край проходимого после эрозии (клетки суши, у которых по одной из 4 сторон не пол), по точке на
/// <see cref="EdgeStep"/> м края; что за краем и куда сесть — по <see cref="Land"/> (те же файлы карты). Начало перехода — всегда
/// в своём куске, конец — где угодно ближе <see cref="Reach"/> м (свой или соседний кусок). Где сетки точно нет (проверка <c>off</c>
/// от строителя: Detour там конец не свяжет), начала и концы не берём. Пределы и шаги — константы: поменяли — +1 к версии склада
/// (<see cref="NavStore.FormatVersion"/>), иначе старые части не перестроятся.
/// <para>Из любых потоков: своё состояние — только в вызове, <see cref="Land"/> безопасна.</para>
/// </summary>
public sealed class NavLinkFinder(Land land, float ford = NavSettings.Ford)
{
    // Дуга прыжка карты (ускорение падения): на подземельях с ограничением прыжки ниже
    private readonly JumpArc _arc = land.Jumps;

    /// <summary>Точка края — одна на столько метров (сетка от угла карты: на стыке кусков одинаково), м.</summary>
    public const float EdgeStep = 1f;

    /// <summary>Что за краем — смотрим на столько и вдвое дальше наружу (край сетки — в 1 м от стены или обрыва), м.</summary>
    public const float Look = 1.25f;

    /// <summary>Спуск: место приземления не ближе этого к точке края, м.</summary>
    public const float DescentMin = 1.5f;

    /// <summary>Дальше этого переходов нет, м (кусок 32 м: конец — в своём или соседнем куске).</summary>
    public const float Reach = 16f;

    /// <summary>Шаг проверки бега и отвесного падения спуска, м.</summary>
    public const float Step = 0.25f;

    /// <summary>Радиус тела перса на дуге и при падении, м: коробка полушириной 0,5 по углам — 0,71.</summary>
    public const float Box = 0.75f;

    /// <summary>
    /// Место приземления — не ближе этого к краю своего пола, м: сетка отступает от края на 1 м, конец перехода дальше 0,5 м от
    /// неё Detour не свяжет.
    /// </summary>
    public const float Margin = 1.25f;

    /// <summary>Старт прыжка — на столько назад от края, шагом <see cref="BackStep"/> (вплотную дуга задевает край), м.</summary>
    public const float BackMin = 0.5f, BackMax = 6f, BackStep = 1f;

    /// <summary>Шаг дуги и предел времени в воздухе, с (двойной с вершины +9 м на ровное — ~3,4 с).</summary>
    public const float Dt = 0.05f, MaxTime = 4f;

    /// <summary>«С места»: вперёд — с этого времени после нажатия (бег даётся после отрыва), с. «С разбега» — сразу.</summary>
    public const float Liftoff = 0.15f;

    /// <summary>Переходы, у которых начала и концы ближе этого, — один, м.</summary>
    public const float Same = 1f;

    /// <summary>Больше переходов на кусок не кладём: Detour держит до 4096 многоугольников куска вместе с переходами.</summary>
    public const int MaxPerTile = 128;

    /// <summary>Сверх предела оставляем поровну по клеткам такого размера (по началу перехода), м.</summary>
    public const float Spread = 4f;

    /// <summary>Прыжок на тот же уровень — только если и в стольких метрах сбоку пешком не пройти, м.</summary>
    public const float Aside = 2f;

    /// <summary>Радиус концов перехода для Detour, м.</summary>
    public const float Radius = 0.5f;

    private const float Climb = HostBody.StepHeight;
    private const float Run = NavCosts.RunSpeed;

    // Наружу, вправо и влево на 45°
    private static readonly float Diagonal = (float)Math.Sqrt(0.5);

    /// <summary>
    /// Переходы куска с началом в прямоугольнике <paramref name="tile"/>: край — по эродированному <paramref name="chf"/> куска (без
    /// полосы геометрии вокруг). <paramref name="off"/> (x, y, h) — точно не на сетке: там начала и концы не берём. Без прорежения
    /// (<see cref="Thin"/>).
    /// </summary>
    public List<NavLink> Find(RcCompactHeightfield chf, (float MinX, float MinY, float MaxX, float MaxY) tile, Func<float, float, float, bool>? off = null)
    {
        var found = new List<NavLink>();
        var every = Math.Max(1, (int)Math.Round(EdgeStep / chf.cs));
        var border = chf.borderSize;
        for (var z = border; z < chf.height - border; z++)
            for (var x = border; x < chf.width - border; x++)
            {
                var cell = chf.cells[x + z * chf.width];
                for (var i = cell.index; i < cell.index + cell.count; i++)
                {
                    if (chf.areas[i] is not ((int)NavArea.Ground or (int)NavArea.WallBand))
                        continue;
                    var span = chf.spans[i];
                    for (var dir = 0; dir < 4; dir++)
                    {
                        int ox = RcRecast.GetDirOffsetX(dir), oz = RcRecast.GetDirOffsetY(dir);
                        // Вдоль края — по точке на метр: край вдоль y берём на каждом метре y, вдоль x — на каждом метре x
                        if ((ox != 0 ? z - border : x - border) % every != 0)
                            continue;
                        var con = RcRecast.GetCon(span, dir);
                        if (con != RcRecast.RC_NOT_CONNECTED && chf.areas[chf.cells[x + ox + (z + oz) * chf.width].index + con] != (int)NavArea.Null)
                            continue;
                        float ex = chf.bmin.X + (x + 0.5f) * chf.cs, ey = chf.bmin.Z + (z + 0.5f) * chf.cs;
                        FromEdge(ex, ey, chf.bmin.Y + span.y * chf.ch, ox, oz, tile, found, off);
                    }
                }
            }
        return found;
    }

    // Переходы с точки края (ex; ey) с полом около h, наружу — (nx; ny)
    private void FromEdge(float ex, float ey, float h, float nx, float ny, (float MinX, float MinY, float MaxX, float MaxY) tile, List<NavLink> found,
        Func<float, float, float, bool>? off)
    {
        if (land.Support(ex, ey, h) is not { Kind: not FloorKind.Water } foot)
            return;
        var h0 = foot.Height;
        float px = ex + nx * Look, py = ey + ny * Look, fx = ex + 2 * nx * Look, fy = ey + 2 * ny * Look;
        // Стена: тело, рельеф выше ступеньки (крутой склон поднимается не сразу за краем — смотрим и дальше) или встать некуда
        var wall = land.GroundAt(px, py) > h0 + Climb || land.GroundAt(fx, fy) > h0 + Climb || land.Blocked(px, py, h0)
                   || land.Support(px, py, h0) is null;
        // За краем вода ниже ступеньки (с лодки на причал, через протоку) — прыжок через неё, если сядет на пол
        var water = Swim(px, py, h0) || Swim(fx, fy, h0);
        // Выше вершины двойного тело или рельеф — не перепрыгнуть и не сесть
        var top = h0 + _arc.Peak(NavLinkKind.Jump2);
        var jumps = (wall || water) && !(land.GroundAt(px, py) > top || land.GroundAt(fx, fy) > top || land.Blocked(px, py, top, Box));
        for (var side = -1; side <= 1; side++)
        {
            float dx = side == 0 ? nx : (nx - side * ny) * Diagonal, dy = side == 0 ? ny : (ny + side * nx) * Diagonal;
            var descent = Descent(ex, ey, h0, dx, dy, off);
            if (descent is { } down)
            {
                found.Add(down);
                if (DescentJump(ex, ey, h0, dx, dy, tile, down, off) is { } leap)
                    found.Add(leap);
            }
            if (jumps && Jump(ex, ey, h0, dx, dy, tile, off) is { } jump)
                found.Add(jump);
        }
    }

    /// <summary>
    /// Спуск с точки (ex; ey) с полом h0 в сторону (dx; dy): бег с края и отвесное падение. Место — первая точка дальше
    /// <see cref="DescentMin"/>, где пол ниже старта больше ступеньки и туда можно сесть (<see cref="Lands"/>; вода — можно); по дороге
    /// пол не выше старта + ступенька и тело не задевает тел ни на бегу, ни при падении. Пол на уровне старта дальше 2 ×
    /// <see cref="Look"/> — здесь не край, спуска нет.
    /// </summary>
    public NavLink? Descent(float ex, float ey, float h0, float dx, float dy, Func<float, float, float, bool>? off = null)
    {
        float drop = float.MaxValue, low = h0;
        for (var r = Step; r <= Reach; r += Step)
        {
            float x = ex + dx * r, y = ey + dy * r;
            if (land.GroundAt(x, y) is not { } g || g > h0 + Climb || land.Blocked(x, y, h0, Box))
                return null;
            // У края пол не нужен (опора по кругу ещё держит): только стены
            if (r < DescentMin)
                continue;
            if (land.Support(x, y, h0) is not { } floor)
                return null;
            // Пол на уровне старта: у края — ещё опора по кругу (край плиты держит), дальше — здесь не обрыв
            if (floor.Height >= h0 - Climb)
            {
                if (r > 2 * Look)
                    return null;
                continue;
            }
            // По круче предела съезжаем дальше — сесть негде; ближе Margin за обрывом — край нижнего пола (Lands не пустит)
            if (drop == float.MaxValue)
                low = floor.Height;
            drop = Math.Min(drop, r);
            // Понизу перс бежит по нижнему полу (вверх — на ступеньку): тело там ни во что не упирается (бок пандуса у плиты). У самого
            // обрыва — ещё падает мимо его стены
            low = land.Support(x, y, low)?.Height ?? low;
            if (r >= drop + Margin - Step / 2 && land.Blocked(x, y, low, Box))
                return null;
            if (floor is { Kind: FloorKind.Ground, Slope: > HostBody.MaxGroundSlope } || r < drop + Margin - Step / 2)
                continue;
            var end = Bottom(x, y, floor);
            if (Lands(x, y, floor, water: true) && FallClear(x, y, h0, end) && off?.Invoke(x, y, end) != true)
                return new NavLink(NavLinkKind.Descent, ex, h0, ey, x, end, y, Radius);
        }
        return null;
    }

    /// <summary>
    /// Спуск прыжком с края (ex; ey) с полом h0 в сторону (dx; dy), рядом с отвесным <paramref name="vertical"/>: старт на
    /// <see cref="BackMin"/>…<see cref="BackMax"/> м назад (в своём куске, на том же полу), дуга «с разбега» (<see cref="Arc"/>,
    /// <c>delay</c> 0) вниз. Место — где дуга сядет (<see cref="Lands"/>; вода — можно): ниже старта больше ступеньки, не дальше
    /// <see cref="Reach"/> м от старта (с высокого обрыва дуга улетает дальше — остаётся отвесный), не ближе <see cref="Same"/> к месту
    /// отвесного (выгоды нет). Ближайший годный старт.
    /// </summary>
    public NavLink? DescentJump(float ex, float ey, float h0, float dx, float dy, (float MinX, float MinY, float MaxX, float MaxY) tile,
        NavLink vertical, Func<float, float, float, bool>? off = null)
    {
        for (var back = BackMin; back <= BackMax + 1e-3f; back += BackStep)
        {
            float sx = ex - dx * back, sy = ey - dy * back;
            if (sx < tile.MinX || sx >= tile.MaxX || sy < tile.MinY || sy >= tile.MaxY)
                break;
            // Сзади стена, обрыв или вода — дальше назад не на этом полу
            if (land.Footing(sx, sy, h0) is not { } hs || Math.Abs(hs - h0) > Climb)
                break;
            if (off?.Invoke(sx, sy, hs) == true)
                continue;
            if (Arc(sx, sy, hs, dx, dy, NavLinkKind.Jump, 0, out _, water: true) is not { } end || end.H > hs - Climb
                || (end.X - sx) * (end.X - sx) + (end.Y - sy) * (end.Y - sy) > Reach * Reach
                || Near(vertical.ToX, vertical.ToH, vertical.ToY, end.X, end.H, end.Y) || off?.Invoke(end.X, end.Y, end.H) == true)
                continue;
            return new NavLink(NavLinkKind.DescentJump, sx, hs, sy, end.X, end.H, end.Y, Radius);
        }
        return null;
    }

    /// <summary>
    /// Прыжок к краю (ex; ey) с полом h0 в сторону (dx; dy): старт на <see cref="BackMin"/>…<see cref="BackMax"/> м назад (в своём
    /// куске, на том же полу), обе дуги (<see cref="Arc"/> «с места» и «с разбега») садятся на один пол. Годен одинарный с какого-нибудь
    /// старта — он (ближний), иначе двойной с ближнего старта, где он годен.
    /// </summary>
    public NavLink? Jump(float ex, float ey, float h0, float dx, float dy, (float MinX, float MinY, float MaxX, float MaxY) tile,
        Func<float, float, float, bool>? off = null)
    {
        NavLink? twice = null;
        for (var back = BackMin; back <= BackMax + 1e-3f; back += BackStep)
        {
            float sx = ex - dx * back, sy = ey - dy * back;
            if (sx < tile.MinX || sx >= tile.MaxX || sy < tile.MinY || sy >= tile.MaxY)
                break;
            // Сзади стена, обрыв или вода — дальше назад не на этом полу
            if (land.Footing(sx, sy, h0) is not { } hs || Math.Abs(hs - h0) > Climb)
                break;
            // Старт по диагонали от края — бывает за сеткой (эрозия срезала угол): дальше назад
            if (off?.Invoke(sx, sy, hs) == true)
                continue;
            if (Pair(sx, sy, hs, dx, dy, NavLinkKind.Jump, out var end, out var aside, off) is { } single)
                return single;
            // Сел на тот же уровень, а пешком рядом пройти можно, — с других стартов так же: в эту сторону прыгать незачем
            if (aside)
                return twice;
            // Одинарный решился до второго нажатия — у двойного та же дуга
            if (twice is null && end > _arc.SecondTime)
                twice = Pair(sx, sy, hs, dx, dy, NavLinkKind.Jump2, out _, out _, off);
        }
        return twice;
    }

    // Обе дуги со старта — на один пол; переход — к месту «с места» (короче: водитель над ним встаёт и падает отвесно)
    // aside — сели на уровень старта, а пешком рядом пройти можно
    private NavLink? Pair(float sx, float sy, float hs, float dx, float dy, NavLinkKind kind, out float end, out bool aside,
        Func<float, float, float, bool>? off)
    {
        aside = false;
        if (Arc(sx, sy, hs, dx, dy, kind, Liftoff, out end) is not { } stand
            || Arc(sx, sy, hs, dx, dy, kind, 0, out _) is not { } run || Math.Abs(run.H - stand.H) > Climb)
            return null;
        // На тот же уровень — только через преграду поперёк (камень, стенка): по прямой и по прямым в Aside м сбоку пешком не пройти.
        // Иначе обход рядом (угол плиты, валун) — прыжок не нужен
        if (Math.Abs(stand.H - hs) <= Climb)
        {
            float px = -dy * Aside, py = dx * Aside;
            if (Walkable(sx, sy, stand.X, stand.Y, hs) || Walkable(sx + px, sy + py, stand.X + px, stand.Y + py, hs)
                || Walkable(sx - px, sy - py, stand.X - px, stand.Y - py, hs))
            {
                aside = true;
                return null;
            }
        }
        if (off?.Invoke(stand.X, stand.Y, stand.H) == true)
            return null;
        return new NavLink(kind, sx, hs, sy, stand.X, stand.H, stand.Y, Radius, stand.Model ? NavLinkFlags.OntoModel : NavLinkFlags.None);
    }

    /// <summary>
    /// Переходы через ступеньку, на которую шагом не подняться (<see cref="HeldStep"/>): по месту на метр — прыжок вверх и спуск
    /// обратно, прямо поперёк кромки. С начала в <see cref="Look"/> м от неё (край сетки — в 1 м) до стольких же за ней.
    /// </summary>
    internal IEnumerable<NavLink> Over(HeldStep step, (float MinX, float MinY, float MaxX, float MaxY) tile, Func<float, float, float, bool>? off = null)
    {
        var last = float.MinValue;
        foreach (var point in step.Points)
        {
            if (point.Along - last < EdgeStep - 1e-3f)
                continue;
            last = point.Along;
            var (lx, ly) = step.At(point, Look);
            var (tx, ty) = step.At(point, -Look);
            bool low = Inside(lx, ly), high = Inside(tx, ty);
            if (!low && !high || land.Footing(lx, ly, point.Foot) is not { } foot || land.Footing(tx, ty, point.Top) is not { } top
                || Math.Abs(foot - point.Foot) > Climb || Math.Abs(top - point.Top) > Climb || off?.Invoke(lx, ly, foot) == true || off?.Invoke(tx, ty, top) == true)
                continue;
            if (low && Onto(Liftoff) && Onto(0))
                yield return new NavLink(NavLinkKind.Jump, lx, foot, ly, tx, top, ty, Radius, NavLinkFlags.OntoModel);
            if (high && Clear())
                yield return new NavLink(NavLinkKind.Descent, tx, top, ty, lx, foot, ly, Radius);

            bool Onto(float delay) => Arc(lx, ly, foot, -step.NX, -step.NY, NavLinkKind.Jump, delay, out _, 2 * Look) is { } end && Math.Abs(end.H - top) <= Climb;

            bool Clear()
            {
                for (var r = Step; r < 2 * Look; r += Step)
                    if (land.Blocked(tx + step.NX * r, ty + step.NY * r, top, Box))
                        return false;
                return true;
            }
        }

        bool Inside(float x, float y) => x >= tile.MinX && x < tile.MaxX && y >= tile.MinY && y < tile.MaxY;
    }

    /// <summary>
    /// Дуга прыжка со старта (sx; sy) с полом hs в сторону (dx; dy), вперёд — бегом с <paramref name="delay"/> с после нажатия; шаг
    /// <see cref="Dt"/>. Сели — ноги дошли до пола на спуске дуги не выше <see cref="JumpArc.MaxRise"/>, туда можно сесть
    /// (<see cref="Lands"/>; вода — только если <paramref name="water"/>). Нельзя:
    /// ноги дошли до пола модели на подъёме («врезался»; рельеф выше ног — не пускает вперёд, перс поднимается вдоль склона), коробка
    /// или голова в теле, дольше <see cref="MaxTime"/>. <paramref name="end"/> —
    /// время, когда всё решилось. Вперёд — не дальше <paramref name="reach"/> м, дальше отвесно (водитель над местом — «стоять»).
    /// </summary>
    public (float X, float Y, float H, bool Model)? Arc(float sx, float sy, float hs, float dx, float dy, NavLinkKind kind, float delay, out float end,
        float reach = float.MaxValue, bool water = false)
    {
        var before = hs;
        var run = 0f;
        for (var t = Dt; t <= MaxTime + 1e-3f; t += Dt)
        {
            end = t;
            var h = hs + _arc.Height(t, kind);
            var ahead = Math.Min(reach, run + Run * Math.Max(0, Math.Min(Dt, t - delay)));
            // На подъёме рельеф впереди выше ног — вперёд не пускает, перс поднимается вдоль склона (уступ владельца: двойной от подножия
            // стены 62° высотой 8 м, пик +9,5, сел на верх)
            if (ahead > run && _arc.RiseSpeed(t, kind) > 0 && land.GroundAt(sx + dx * ahead, sy + dy * ahead) >= h)
                ahead = run;
            run = ahead;
            float x = sx + dx * run, y = sy + dy * run;
            if (land.GroundAt(x, y) is not { } g)
                return null;
            // Пол, до которого дошли ноги: самый высокий не выше их прошлого и нынешнего места (между шагами падают до полуметра)
            var above = Math.Max(h, before);
            before = h;
            // Над рельефом и водой, тел рядом нет — ни пола, ни преграды
            if (g < h && land.Bare(x, y, Box, h, h + 0.5f + 2 * Box) && !(land.WaterSurface(x, y) >= h))
                continue;
            Floor? reached = land.Support(x, y, above - Climb) is { } f && f.Height >= h ? f
                : g >= h ? new Floor(g, FloorKind.Ground, 0, float.PositiveInfinity) : null;
            if (reached is not { } floor)
            {
                if (land.Blocked(x, y, h, Box))
                    return null;
                continue;
            }
            // Выше предела подъёма — у самой вершины дуги: в игре не долетит. Ноги встретили пол не выше, чем были за шаг (склон в гору
            // за шаг поднимается выше ног)
            if (_arc.RiseSpeed(t, kind) > 0 || Math.Min(floor.Height, above) - hs > _arc.MaxRise(kind, floor.Kind == FloorKind.Ground)
                || !Lands(x, y, floor, water))
                return null;
            return (x, y, Bottom(x, y, floor), floor.Kind == FloorKind.Model);
        }
        end = float.MaxValue;
        return null;
    }

    /// <summary>
    /// Сесть в (x; y) на пол <paramref name="floor"/>: встать можно (<see cref="Land.Footing"/>: не круче предела, тело свободно), коробка
    /// свободна, и в <see cref="Margin"/> м вокруг (8 сторон) тот же пол — на ступеньку выше или ниже (рельеф — с поправкой на свою
    /// крутизну). Вода — только если <paramref name="water"/>.
    /// </summary>
    private bool Lands(float x, float y, Floor floor, bool water)
    {
        if (floor.Kind == FloorKind.Water)
        {
            if (!water)
                return false;
        }
        else if (land.Footing(x, y, floor.Height) is null || land.Blocked(x, y, floor.Height, Box))
            return false;
        var slope = floor.Kind == FloorKind.Ground ? land.Support(x, y, floor.Height)?.Slope ?? 0 : 0;
        var tolerance = Climb + Margin * (float)Math.Tan(Math.Min(slope, HostBody.MaxGroundSlope) * Math.PI / 180);
        // Верх модели держит перса и за краем на радиус опоры — смотрим дальше на него
        var reach = Margin + (floor.Kind == FloorKind.Model ? HostBody.FootRadius : 0);
        for (var k = 0; k < 8; k++)
        {
            var a = k * Math.PI / 4;
            float nx = x + reach * (float)Math.Cos(a), ny = y + reach * (float)Math.Sin(a);
            if (land.Support(nx, ny, floor.Height + tolerance - Climb) is not { } near || near.Height < floor.Height - tolerance
                || (near.Kind == FloorKind.Ground && near.Slope > HostBody.MaxGroundSlope))
                return false;
        }
        return true;
    }

    // Вода глубже брода (в броде идут по дну — там пол, не вода), по которой плывут
    private bool Swim(float x, float y, float h)
        => land.Support(x, y, h) is { Kind: FloorKind.Water } floor && (land.GroundAt(x, y) is not { } ground || floor.Height - ground >= ford);

    // Высота пола сетки у места посадки: в броде — дно, иначе пол как есть (вода глубже брода — поверхность)
    private float Bottom(float x, float y, Floor floor)
        => floor.Kind == FloorKind.Water && land.GroundAt(x, y) is { } ground && floor.Height - ground < ford ? ground : floor.Height;

    // Отвесное падение над (x; y) с from до пола to: тело не задевает тел
    private bool FallClear(float x, float y, float from, float to)
    {
        for (var h = from - Step; h > to; h -= Step)
            if (land.Blocked(x, y, h, Box))
                return false;
        return true;
    }

    // Пешком по прямой от старта до места на том же уровне: везде, начиная со старта, через полметра можно встать на полу не
    // дальше ступеньки от прошлого
    private bool Walkable(float ax, float ay, float bx, float by, float h)
    {
        if (land.Footing(ax, ay, h) is not { } start || Math.Abs(start - h) > Climb)
            return false;
        h = start;
        var length = (float)Math.Sqrt((bx - ax) * (bx - ax) + (by - ay) * (by - ay));
        var steps = (int)Math.Ceiling(length / 0.5f);
        for (var i = 1; i <= steps; i++)
        {
            float k = (float)i / steps, x = ax + (bx - ax) * k, y = ay + (by - ay) * k;
            if (land.Footing(x, y, h) is not { } next || Math.Abs(next - h) > Climb)
                return false;
            h = next;
        }
        return true;
    }

    /// <summary>
    /// Одинаковые (начала и концы ближе <see cref="Same"/>) — один, дешёвый; не больше <see cref="MaxPerTile"/> — самые дешёвые
    /// относительно прямой каждого вида в каждой клетке <see cref="Spread"/> м по началу. Порядок не зависит от потоков: по цене, при равной — по
    /// месту.
    /// </summary>
    internal static List<NavLink> Thin(List<NavLink> found, JumpArc? arc = null)
    {
        var ranked = new List<(NavLink Link, float Rank)>(found.Count);
        foreach (var l in found)
        {
            float dx = l.ToX - l.FromX, dh = l.ToH - l.FromH, dy = l.ToY - l.FromY;
            var length = Math.Max(0.01f, (float)Math.Sqrt(dx * dx + dh * dh + dy * dy));
            ranked.Add((l, (arc ?? JumpArc.Normal).Cost(l.Kind, l.Flags, dx, dh, dy, Run) / length));
        }
        ranked.Sort((a, b) => a.Rank != b.Rank ? a.Rank.CompareTo(b.Rank)
            : a.Link.FromX != b.Link.FromX ? a.Link.FromX.CompareTo(b.Link.FromX)
            : a.Link.FromY != b.Link.FromY ? a.Link.FromY.CompareTo(b.Link.FromY)
            : a.Link.FromH != b.Link.FromH ? a.Link.FromH.CompareTo(b.Link.FromH)
            : a.Link.ToX != b.Link.ToX ? a.Link.ToX.CompareTo(b.Link.ToX)
            : a.Link.ToY != b.Link.ToY ? a.Link.ToY.CompareTo(b.Link.ToY)
            : a.Link.ToH.CompareTo(b.Link.ToH));
        var kept = new List<NavLink>();
        foreach (var (link, _) in ranked)
            if (!kept.Exists(k => Near(k.FromX, k.FromH, k.FromY, link.FromX, link.FromH, link.FromY) && Near(k.ToX, k.ToH, k.ToY, link.ToX, link.ToH, link.ToY)))
                kept.Add(link);
        if (kept.Count <= MaxPerTile)
            return kept;
        // Сверх предела — по кругу по клеткам начала и видам: сперва самый дешёвый каждого вида в каждой клетке, потом вторые… Иначе
        // при равных ценах (плита, у которой все стороны одинаковы) остался бы один её край, а короткие спуски (дороги относительно
        // своей длины) уступили бы все места прыжкам
        return kept.Select((link, index) => (Link: link, Index: index))
            .GroupBy(x => (Math.Floor(x.Link.FromX / Spread), Math.Floor(x.Link.FromY / Spread), x.Link.Kind))
            .SelectMany(g => g.Select((x, round) => (x.Link, x.Index, Round: round)))
            .OrderBy(x => x.Round).ThenBy(x => x.Index).Take(MaxPerTile)
            .OrderBy(x => x.Index).Select(x => x.Link).ToList();
    }

    private static bool Near(float ax, float ah, float ay, float bx, float bh, float by)
        => (ax - bx) * (ax - bx) + (ah - bh) * (ah - bh) + (ay - by) * (ay - by) < Same * Same;
}
