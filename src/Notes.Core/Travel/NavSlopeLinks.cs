using System;
using System.Collections.Generic;

namespace Notes.Core.Travel;

/// <summary>
/// Прыжки по крутому склону (<see cref="NavLinkKind.SlopeJump"/>): бегом по склону перс медленнее (по горизонтали ×cos²), в прыжке —
/// как по ровному. Откуда — решётка <see cref="Cell"/> м от угла карты: рельеф круче <see cref="MinSlope"/>° и не круче
/// <see cref="HostBody.MaxGroundSlope"/>° (круче — край, это <see cref="NavLinkFinder"/>). Куда — одинарный вверх и вниз по склону
/// (по уклону и ±45°), место — где сядут обе дуги (<see cref="NavLinkFinder.Arc"/>) на рельеф. Переход — только если он дешевле бега
/// по рельефу до того же места (<see cref="NavCosts.Slope"/>): иначе поиск его всё равно не возьмёт, а место в куске занято.
/// Константы поменяли — +1 к версии склада (<see cref="NavStore.FormatVersion"/>).
/// <para>Из любых потоков: своё состояние — только в вызове.</para>
/// </summary>
public sealed class NavSlopeLinks(Land land, NavLinkFinder finder)
{
    /// <summary>Шаг решётки начал, м (от угла карты: куски по 32 м — на стыках одинаково).</summary>
    public const float Cell = 4f;

    /// <summary>Положе этого — бег почти не медленнее прыжка, градусы.</summary>
    public const float MinSlope = 25f;

    /// <summary>Шаг, которым считаем бег до места по рельефу, м.</summary>
    public const float Profile = 0.5f;

    private const float Climb = HostBody.StepHeight;

    // Цены бега по склону — по умолчанию (бег 5,1 — как у дуги и цены перехода)
    private static readonly NavCosts Costs = new();

    private static readonly float MinTan = (float)Math.Tan(MinSlope * Math.PI / 180);
    private static readonly float MaxTan = (float)Math.Tan(HostBody.MaxGroundSlope * Math.PI / 180);
    private static readonly float Diagonal = (float)Math.Sqrt(0.5);

    /// <summary>
    /// Прыжки по склону с началом в прямоугольнике куска <paramref name="tile"/> (без прорежения — <see cref="NavLinkFinder.Thin"/>);
    /// <paramref name="off"/> (x, y, h) — точно не на сетке: там начала и концы не берём.
    /// </summary>
    public List<NavLink> Find((float MinX, float MinY, float MaxX, float MaxY) tile, Func<float, float, float, bool>? off = null)
    {
        var found = new List<NavLink>();
        for (var y = tile.MinY + Cell / 2; y < tile.MaxY; y += Cell)
            for (var x = tile.MinX + Cell / 2; x < tile.MaxX; x += Cell)
                From(x, y, found, off);
        return found;
    }

    private void From(float x, float y, List<NavLink> found, Func<float, float, float, bool>? off)
    {
        // Рельеф под ногами (не вода, не верх модели), встать можно
        if (land.GroundAt(x, y) is not { } g || land.WaterSurface(x, y) >= g || land.Footing(x, y, g) is not { } h || Math.Abs(h - g) > 0.1f)
            return;
        const float d = 0.5f;
        if (land.GroundAt(x - d, y) is not { } w || land.GroundAt(x + d, y) is not { } e || land.GroundAt(x, y - d) is not { } s
            || land.GroundAt(x, y + d) is not { } n)
            return;
        float gx = (e - w) / (2 * d), gy = (n - s) / (2 * d);
        var tan = (float)Math.Sqrt(gx * gx + gy * gy);
        if (tan < MinTan || tan > MaxTan || off?.Invoke(x, y, h) == true)
            return;
        // Вверх по уклону — (ux; uy); вниз — обратно
        float ux = gx / tan, uy = gy / tan;
        for (var way = -1; way <= 1; way += 2)
            for (var side = -1; side <= 1; side++)
            {
                float fx = way * ux, fy = way * uy;
                float dx = side == 0 ? fx : (fx - side * fy) * Diagonal, dy = side == 0 ? fy : (fy + side * fx) * Diagonal;
                if (Jump(x, y, h, dx, dy, off) is { } link)
                    found.Add(link);
            }
    }

    /// <summary>
    /// Прыжок по склону со старта (x; y) с полом h в сторону (dx; dy): «с места» сел на рельеф, переход дешевле бега туда же по
    /// рельефу, «с разбега» сел на тот же пол.
    /// </summary>
    public NavLink? Jump(float x, float y, float h, float dx, float dy, Func<float, float, float, bool>? off = null)
    {
        const NavLinkKind kind = NavLinkKind.SlopeJump;
        if (finder.Arc(x, y, h, dx, dy, kind, NavLinkFinder.Liftoff, out _) is not { Model: false } stand)
            return null;
        float ax = stand.X - x, ah = stand.H - h, ay = stand.Y - y;
        if (RunCost(x, y, stand.X, stand.Y) is not { } run || land.Jumps.Cost(kind, NavLinkFlags.None, ax, ah, ay, NavCosts.RunSpeed) >= run)
            return null;
        if (finder.Arc(x, y, h, dx, dy, kind, 0, out _) is not { } far || Math.Abs(far.H - stand.H) > Climb
            || off?.Invoke(stand.X, stand.Y, stand.H) == true)
            return null;
        return new NavLink(kind, x, h, y, stand.X, stand.H, stand.Y, NavLinkFinder.Radius);
    }

    // Бег по прямой от a до b по рельефу, «ровные» м (NavCosts.Slope по шагам Profile); где-то круче предела склона — null: там не
    // бег, а стена или съезд (переходы NavLinkFinder)
    private float? RunCost(float ax, float ay, float bx, float by)
    {
        var length = (float)Math.Sqrt((bx - ax) * (bx - ax) + (by - ay) * (by - ay));
        var steps = Math.Max(1, (int)Math.Ceiling(length / Profile));
        var step = length / steps;
        if (land.GroundAt(ax, ay) is not { } before)
            return null;
        var cost = 0f;
        for (var i = 1; i <= steps; i++)
        {
            float k = (float)i / steps;
            if (land.GroundAt(ax + (bx - ax) * k, ay + (by - ay) * k) is not { } next || Math.Abs(next - before) > MaxTan * step)
                return null;
            cost += Costs.Slope(step, next - before, 0);
            before = next;
        }
        return cost;
    }
}
