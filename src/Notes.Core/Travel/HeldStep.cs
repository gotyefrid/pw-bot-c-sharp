using System;
using System.Collections.Generic;
using System.Linq;
using DotRecast.Recast;
using Notes.Core.GameFiles;

namespace Notes.Core.Travel;

/// <summary>
/// Кромка тела не выше ступеньки, на которую шагом не подняться. Игра берёт ступеньку так: упёрся — поднимает коробку перса вверх и
/// пробует пройти дальше; задела что-нибудь на подъёме — шага нет, перс стоит. Бок тела, нависающий на волос (NH около −0,0001),
/// коробку на подъёме задевает: перс стоит в <see cref="Gap"/> от бока, а плоскость с высотой чуть надвигается. У бока, наклонённого
/// заметно, в файле есть отвесная плоскость-скос (<see cref="ConvexBrush.Plane.Bevel"/>): перс упирается в неё раньше, подъём
/// свободен. Почти отвесному скос не положен. Замер (Comeback 1.4.6, Город Драконов, плита (1632; 1151), выше площади на 0,24 м,
/// NH −0,000126): 21 застревание, все у этой кромки; у ступенек, которые расчёт пропускает, застреваний нет.
/// </summary>
internal sealed class HeldStep
{
    /// <summary>Место на кромке: где вдоль неё, пол перед ней и верх, м.</summary>
    public readonly record struct Point(float Along, float Foot, float Top);

    // Игра останавливает коробку перса на столько от плоскости, м
    private const float Gap = 0.03125f;
    // На столько игра поднимает перса, пробуя шаг, м (выше, чем берёт: дальше ей нужно место пройти)
    private const float Lift = 0.8f;
    // Полуширина и полурост коробок персов: обычный, широкий, самый большой. Задевает ли — решают доли миллиметра: у каждой свой ответ
    private static readonly (float Half, float Tall)[] Boxes = [(0.3f, 0.9f), (0.4f, 0.9f), (0.5f, 1.05f)];
    // Место держит, если держат почти все места ближе Around м: ответ от округления меняется участками, а где через одно — перс,
    // отскакивая, скоро поднимется
    private const float Share = 0.9f, Around = 2f;
    // Шаг мест вдоль кромки; пол ищем на столько от неё — перед ней и на ней; ниже MinRise — не ступенька; отвесный бок — горизонталь
    // нормали не меньше Upright
    private const float Step = 0.5f, Before = 1f, Behind = 0.6f, MinRise = 0.05f, Upright = 0.97f;

    private HeldStep(float nx, float ny, float offset, List<Point> points) => (NX, NY, Offset, Points) = (nx, ny, offset, points);

    /// <summary>Наружу от тела; кромка — где x·NX + y·NY = <see cref="Offset"/>, вдоль неё — −x·NY + y·NX.</summary>
    public float NX { get; }
    public float NY { get; }
    public float Offset { get; }

    /// <summary>Места, где кромка держит, по порядку вдоль неё (между ними бывают участки, где шаг проходит).</summary>
    public IReadOnlyList<Point> Points { get; }

    /// <summary>Точка в <paramref name="outward"/> м наружу от места кромки (минус — на теле).</summary>
    public (float X, float Y) At(Point p, float outward)
        => (NX * (Offset + outward) - NY * p.Along, NY * (Offset + outward) + NX * p.Along);

    /// <summary>Кромки тел, на которые не подняться. Каждая — целиком: ответ не зависит от того, какой кусок строится.</summary>
    public static List<HeldStep> Find(IEnumerable<ConvexBrush> bodies, Land land)
    {
        var found = new List<HeldStep>();
        foreach (var body in bodies)
        {
            if (body.Wire || body.Kind != BrushKind.Model || !body.Hull.Any(Leans))
                continue;
            var corners = body.Corners();
            foreach (var side in body.Hull.Where(Leans))
                if (Edge(body, side, corners, land) is { } step)
                    found.Add(step);
        }
        return found;
    }

    private static bool Leans(ConvexBrush.Plane p) => p.NH < 0 && Math.Sqrt(p.NX * p.NX + p.NY * p.NY) >= Upright;

    private static HeldStep? Edge(ConvexBrush body, ConvexBrush.Plane side, List<(double X, double H, double Y)> corners, Land land)
    {
        var on = corners.FindAll(c => Math.Abs(side.NX * c.X + side.NH * c.H + side.NY * c.Y - side.D) < 0.02);
        if (on.Count < 3)
            return null;
        var flat = (float)Math.Sqrt(side.NX * side.NX + side.NY * side.NY);
        float nx = side.NX / flat, ny = side.NY / flat;
        var step = new HeldStep(nx, ny, (float)on.Average(c => c.X * nx + c.Y * ny), []);
        float from = (float)on.Min(c => c.Y * nx - c.X * ny), to = (float)on.Max(c => c.Y * nx - c.X * ny);
        var points = new List<Point>();
        var held = new List<bool[]>();
        for (var along = from + Step / 2; along < to; along += Step)
        {
            var (ix, iy) = step.At(new Point(along, 0, 0), -Behind);
            var (ox, oy) = step.At(new Point(along, 0, 0), Before);
            if (Floor(land, ix, iy, body.MinHeight, body.MaxHeight + 0.02f, model: true) is not { } top
                || Floor(land, ox, oy, top - HostBody.StepHeight, top - MinRise, model: false) is not { } foot)
                continue;
            points.Add(new Point(along, foot, top));
            held.Add(Array.ConvertAll(Boxes, b => Holds(body, ox, oy, foot, nx, ny, b.Half, b.Tall)));
        }
        var kept = points.Where((p, at) =>
        {
            var near = Enumerable.Range(0, points.Count).Where(i => Math.Abs(points[i].Along - p.Along) <= Around).ToList();
            return Enumerable.Range(0, Boxes.Length).Any(box => held[at][box] && near.Count(i => held[i][box]) >= Share * near.Count);
        }).ToList();
        return kept.Count > 0 ? new HeldStep(nx, ny, step.Offset, kept) : null;
    }

    // Самый высокий пол для стояния (не вода) между low и high
    private static float? Floor(Land land, float x, float y, float low, float high, bool model)
    {
        float? best = null;
        foreach (var f in land.Floors(x, y))
            if (f.Standable && f.Height >= low && f.Height <= high && (model ? f.Kind == FloorKind.Model : f.Kind != FloorKind.Water)
                && !(best > f.Height))
                best = f.Height;
        return best;
    }

    // Перс из (x; y) бежит против нормали, упирается в тело, игра поднимает его на Lift — задел ли это же тело
    private static bool Holds(ConvexBrush body, float x, float y, float foot, float nx, float ny, float half, float tall)
    {
        const float run = 1.5f, above = 0.01f;
        float h = foot + above + tall, dx = -nx * run, dy = -ny * run;
        return Hit(body, x, h, y, dx, 0, dy, half, tall) is float f and > 0
            && Hit(body, x + dx * f, h, y + dy * f, 0, Lift, 0, half, tall) is not null;
    }

    /// <summary>
    /// Доля сдвига (dx; dh; dy), на которой коробка (центр x, h, y) упирается в тело; null — не задела. Счёт — в одинарной точности и в
    /// том же порядке, что в игре: у почти отвесного бока ответ решает последний знак (1 ulp у 1151 м — 0,12 мм), приведения к float
    /// не убирать.
    /// </summary>
    private static float? Hit(ConvexBrush body, float x, float h, float y, float dx, float dh, float dy, float half, float tall)
    {
        float x1 = (float)(x + dx), h1 = (float)(h + dh), y1 = (float)(y + dy), enter = -1, leave = 1;
        var outside = false;
        foreach (var p in body.Planes)
        {
            var dist = (float)(p.D - Dot(p.NX < 0 ? half : -half, p.NH < 0 ? tall : -tall, p.NY < 0 ? half : -half, p));
            float a = (float)(Dot(x, h, y, p) - dist), b = (float)(Dot(x1, h1, y1, p) - dist);
            outside |= a > 0;
            if (a > 0 && b >= a)
                return null;
            if (a <= 0 && b <= 0)
                continue;
            if (a > b)
                enter = Math.Max(enter, Math.Max(0, (float)((float)(a - Gap) / (float)(a - b))));
            else
                leave = Math.Min(leave, (float)((float)(a + Gap) / (float)(a - b)));
        }
        return !outside ? 0 : enter < leave && enter is > -1 and < 1 ? enter : null;

        static float Dot(float x, float h, float y, ConvexBrush.Plane p) => (float)((float)((float)(x * p.NX) + (float)(h * p.NH)) + (float)(y * p.NY));
    }

    /// <summary>
    /// Разорвать сетку вдоль кромки, как у стены: соседние клетки, одна из которых накрыта телом, а другая — нет, не соединены.
    /// Делать до эрозии: она отступит от кромки, как от стены и обрыва.
    /// </summary>
    public void Cut(RcCompactHeightfield chf)
    {
        // Растеризация считает верхом тела каждую клетку, которую оно задевает
        float cs = chf.cs, edge = cs / 2 * (Math.Abs(NX) + Math.Abs(NY));
        float first = Points[0].Along - Step, last = Points[Points.Count - 1].Along + Step;
        var ends = new[] { At(new Point(first, 0, 0), 0), At(new Point(last, 0, 0), 0) };
        int x0 = Cell(ends.Min(e => e.X) - 2 * cs - chf.bmin.X, chf.width), x1 = Cell(ends.Max(e => e.X) + 2 * cs - chf.bmin.X, chf.width);
        int z0 = Cell(ends.Min(e => e.Y) - 2 * cs - chf.bmin.Z, chf.height), z1 = Cell(ends.Max(e => e.Y) + 2 * cs - chf.bmin.Z, chf.height);
        for (var z = z0; z <= z1; z++)
            for (var x = x0; x <= x1; x++)
            {
                var outside = Out(x, z) > edge;
                float along = (chf.bmin.Z + (z + 0.5f) * cs) * NX - (chf.bmin.X + (x + 0.5f) * cs) * NY;
                if (Math.Abs(Out(x, z)) > 2 * cs || along < first || along > last || Nearest(along) is not { } point)
                    continue;
                var cell = chf.cells[x + z * chf.width];
                for (var i = cell.index; i < cell.index + cell.count; i++)
                {
                    // Клетка высоты — вверх до целой: пол бывает выше настоящего на неё
                    var h = chf.bmin.Y + chf.spans[i].y * chf.ch;
                    if (h < point.Foot - chf.ch || h > point.Top + 2 * chf.ch)
                        continue;
                    for (var dir = 0; dir < 4; dir++)
                    {
                        int nx = x + RcRecast.GetDirOffsetX(dir), nz = z + RcRecast.GetDirOffsetY(dir);
                        var con = RcRecast.GetCon(chf.spans[i], dir);
                        if (con == RcRecast.RC_NOT_CONNECTED || Out(nx, nz) > edge == outside)
                            continue;
                        var other = chf.cells[nx + nz * chf.width].index + con;
                        Disconnect(ref chf.spans[i], dir);
                        Disconnect(ref chf.spans[other], (dir + 2) & 3);
                    }
                }
            }

        float Out(int x, int z) => (chf.bmin.X + (x + 0.5f) * cs) * NX + (chf.bmin.Z + (z + 0.5f) * cs) * NY - Offset;

        static void Disconnect(ref RcCompactSpan span, int dir)
        {
            var open = RcCompactSpanBuilder.NewBuilder(ref span);
            RcRecast.SetCon(open, dir, RcRecast.RC_NOT_CONNECTED);
            span = open.Build();
        }

        int Cell(float at, int size) => Math.Max(0, Math.Min(size - 1, (int)Math.Floor(at / cs)));
    }

    // Место кромки у along (дальше шага — там кромка не ступенька: стена, обрыв или её нет)
    private Point? Nearest(float along)
    {
        Point? best = null;
        foreach (var p in Points)
            if (Math.Abs(p.Along - along) <= Step && !(best is { } b && Math.Abs(b.Along - along) <= Math.Abs(p.Along - along)))
                best = p;
        return best;
    }
}
