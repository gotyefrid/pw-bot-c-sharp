using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Notes.Core.GameFiles;
using Notes.Core.Memory;
using Notes.Core.Navigation;
using Notes.Core.Profiles;
using Notes.Core.World;

namespace Notes.Probe;

/// <summary>
/// Полы по файлам клиента (<see cref="IFloorSpace"/>): рельеф, вода и верх моделей — карта вокруг точки или профиль по линии.
/// Клиент — только чтобы найти его папку: в игре ничего не читается и не вызывается.
/// </summary>
internal static class FloorCommand
{
    public const string Usage =
        "  floor X Y [R]  карта полов вокруг точки мира по файлам клиента (метр — символ, R — радиус, 15 м): . рельеф, ~ вода,\n"
        + "            , модель ниже 0,5 м над рельефом, 1…9 — модель на столько м выше, = два пола и больше (мост, навес), # — встать\n"
        + "            нельзя; затем полы столба в точке; --speed — замер скорости полов и опоры с кешем и без;\n"
        + "            --bodies — тела моделей в круге: коробка, толщина, крутизна верха, тросы (--planes — и плоскости);\n"
        + "  floor X1 Y1 X2 Y2  профиль полов по линии через 0,25 м (высота, вид, крутизна, просвет), опора перса, идущего по ней,\n"
        + "            упор телом и ближайшее тело над ногами (тросы, балки)";

    private const float DefaultRadius = 15;
    private const float LineStep = 0.25f;

    public static int Run(ServerProfile profile, GameProcess game, string[] args)
    {
        var pid = game.Pid.ToString(CultureInfo.InvariantCulture);
        var numbers = new List<float>();
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--server")
                i++;
            else if (args[i] != pid && Number(args[i]) is { } n)
                numbers.Add(n);
        }

        if (numbers.Count is not (2 or 3 or 4))
        {
            Console.WriteLine(Usage);
            return 1;
        }

        var line = numbers.Count == 4;
        var radius = numbers.Count == 3 ? Math.Max(1, Math.Min(100, numbers[2])) : DefaultRadius;
        var (minX, minY, maxX, maxY) = line
            ? (Math.Min(numbers[0], numbers[2]), Math.Min(numbers[1], numbers[3]), Math.Max(numbers[0], numbers[2]), Math.Max(numbers[1], numbers[3]))
            : (numbers[0] - radius, numbers[1] - radius, numbers[0] + radius, numbers[1] + radius);

        var timer = Stopwatch.StartNew();
        if (AirMap.Open(Path.GetDirectoryName(game.MainModulePath)!, GuidePoints.MainWorld, profile.Data.GameFiles.Pck, out var problem,
                Console.WriteLine) is not { } map)
        {
            Console.WriteLine($"❌ {problem}");
            return 2;
        }
        const float margin = 5;
        var space = map.Space(minX - margin, minY - margin, maxX + margin, maxY + margin);
        Console.WriteLine($"Место прочитано за {timer.ElapsedMilliseconds} мс: тел {space.Brushes.Count}, из них деревьев "
                          + $"{space.Brushes.Count(b => b.Kind == BrushKind.Tree)}");

        if (line)
            Line(space, numbers[0], numbers[1], numbers[2], numbers[3]);
        else
        {
            Map(space, numbers[0], numbers[1], radius);
            if (args.Contains("--bodies"))
                Bodies(space, numbers[0], numbers[1], radius, args);
            if (args.Contains("--speed"))
                Speed(numbers[0], numbers[1], radius, map, minX - margin, minY - margin, maxX + margin, maxY + margin);
        }
        return 0;
    }

    private static void Map(AirSpace space, float cx, float cy, float radius)
    {
        var r = (int)Math.Round(radius);
        Console.WriteLine($"Карта полов {2 * r + 1}×{2 * r + 1} м, север сверху; запад x {cx - r:0}, центр ({cx:0.0}; {cy:0.0}) — v и <, восток x {cx + r:0}");
        Console.WriteLine($"{"",7}{new string(' ', r)}v");
        for (var dy = r; dy >= -r; dy--)
        {
            var y = cy + dy;
            var row = new StringBuilder();
            for (var dx = -r; dx <= r; dx++)
                row.Append(Symbol(space, cx + dx, y));
            Console.WriteLine($"{y,6:0} {row}{(dy == 0 ? " <" : "")}");
        }

        Console.WriteLine($"Столб ({cx:0.00}; {cy:0.00}): рельеф {Fmt(space.Ground(cx, cy))}, вода {Fmt(space.WaterSurface(cx, cy))}");
        foreach (var floor in space.Floors(cx, cy))
            Console.WriteLine($"   {Describe(floor)}; стоя на нём — опора {Fmt(space.Support(cx, cy, floor.Height)?.Height)}");
    }

    private static char Symbol(AirSpace space, float x, float y)
    {
        var floors = space.Floors(x, y).Where(f => f.Standable).ToList();
        if (floors.Count == 0)
            return space.Ground(x, y) is null ? '?' : '#';
        if (floors.Count > 1)
            return '=';
        var floor = floors[0];
        if (floor.Kind != FloorKind.Model)
            return floor.Kind == FloorKind.Water ? '~' : '.';
        var under = space.Ground(x, y) is { } g ? Math.Max(g, space.WaterSurface(x, y) ?? g) : floor.Height;
        var above = floor.Height - under;
        return above < 0.5f ? ',' : (char)('0' + Math.Min(9, (int)Math.Round(above)));
    }

    private static void Line(AirSpace space, float ax, float ay, float bx, float by)
    {
        var length = (float)Math.Sqrt((bx - ax) * (bx - ax) + (by - ay) * (by - ay));
        var steps = Math.Max(1, (int)Math.Round(length / LineStep));
        Console.WriteLine($"Профиль ({ax:0.00}; {ay:0.00}) → ({bx:0.00}; {by:0.00}), {length:0.0} м, через {length / steps:0.00} м — только перемены");
        Console.WriteLine("   полы: высота, вид (р — рельеф, в — вода, м — модель), крутизна, просвет; «нельзя» — встать нельзя");

        // Перс идёт по линии: начинает на нижнем полу, где можно стоять, дальше — на опоре с прежней высоты
        float? feet = space.Floors(ax, ay).Where(f => f.Standable).Select(f => (float?)f.Height).FirstOrDefault();
        string? last = null;
        for (var i = 0; i <= steps; i++)
        {
            float t = (float)i / steps, x = ax + (bx - ax) * t, y = ay + (by - ay) * t;
            var floors = string.Join(" | ", space.Floors(x, y).Select(Short));
            var support = feet is { } h ? space.Support(x, y, h) : null;
            if (support is { } s)
                feet = s.Height;
            // Тело перса на опоре — тремя шарами 0,6 м, как путь по земле (колени — грудь — голова)
            var body = feet is { } f && space.Blocked(x, y, 0.6f, f + 1.1f, f + 1.15f, f + 1.2f) ? "  упор телом" : "";
            // Ближайшее тело над опорой (шаром 0,1 м — тонкий трос тоже): на какой высоте над ногами, до 3 м
            if (feet is { } feet0)
                for (var up = 0.1f; up <= 3; up += 0.05f)
                    if (space.Blocked(x, feet0 + up, y, 0.1f))
                    {
                        body += $"  тело над ногами +{up:0.00}";
                        break;
                    }
            var text = $"{floors}   опора {(support is { } o ? $"{o.Height:0.00}{Letter(o.Kind)}" : "нет")}{body}";
            if (text != last || i == steps)
                Console.WriteLine($"  {length * t,6:0.00} м ({x:0.00}; {y:0.00}): {text}");
            last = text;
        }
    }

    // Тела моделей, чья коробка задевает круг: где, размер, сколько тело толщиной по вертикали (у троса — сантиметры) и уклон верха
    private static void Bodies(AirSpace space, float cx, float cy, float radius, string[] args)
    {
        var near = space.Brushes
            .Where(b => b.Kind == BrushKind.Model && b.MaxX >= cx - radius && b.MinX <= cx + radius && b.MaxY >= cy - radius && b.MinY <= cy + radius)
            .OrderBy(b => b.MinHeight)
            .ToList();
        Console.WriteLine($"Тела моделей в круге {radius:0} м: {near.Count} (x, y, высота — от и до; толщина — наибольшая по вертикали; верх — крутизна)");
        foreach (var b in near)
        {
            // Сетка не реже 5 см: тонкое наклонное тело (трос) иначе проскакивает между точками
            var thick = 0f;
            var slope = 0f;
            var hits = 0;
            int nx = Math.Min(400, (int)Math.Ceiling((b.MaxX - b.MinX) / 0.05f)), ny = Math.Min(400, (int)Math.Ceiling((b.MaxY - b.MinY) / 0.05f));
            for (var i = 0; i <= nx; i++)
                for (var j = 0; j <= ny; j++)
                    if (b.VerticalSpan(b.MinX + (b.MaxX - b.MinX) * i / Math.Max(1, nx), b.MinY + (b.MaxY - b.MinY) * j / Math.Max(1, ny), out var s) is { } span)
                    {
                        thick = Math.Max(thick, span.High - span.Low);
                        slope = Math.Max(slope, s);
                        hits++;
                    }
            Console.WriteLine($"   x {b.MinX:0.00}…{b.MaxX:0.00}  y {b.MinY:0.00}…{b.MaxY:0.00}  h {b.MinHeight:0.00}…{b.MaxHeight:0.00}  "
                              + $"размер {b.MaxX - b.MinX:0.00}×{b.MaxY - b.MinY:0.00}×{b.MaxHeight - b.MinHeight:0.00}  толщина {thick:0.00}  "
                              + $"верх до {slope:0}°  сверху видно {hits * 100f / ((nx + 1) * (ny + 1)):0} % коробки  плоскостей {b.Planes.Count}{(b.Wire ? $"  ТРОС: раздут на {ConvexBrush.WirePad:0.0} м" : "")}");
            if (args.Contains("--planes"))
                foreach (var p in b.Planes)
                    Console.WriteLine($"        n ({p.NX:R}; {p.NY:R}; h {p.NH:R})  d {p.D:R}");
        }
    }

    private static void Speed(float cx, float cy, float radius, AirMap map, float minX, float minY, float maxX, float maxY)
    {
        // Точки сетки 0,25 м в квадрате; «без кеша» — те же точки, сдвинутые с сетки на 1 см (кеш только на узлах)
        var points = new List<(float X, float Y)>();
        for (var x = (float)Math.Ceiling((cx - radius) * 4) / 4; x <= cx + radius; x += 0.25f)
            for (var y = (float)Math.Ceiling((cy - radius) * 4) / 4; y <= cy + radius; y += 0.25f)
                points.Add(((float)Math.Round(x * 4) / 4, (float)Math.Round(y * 4) / 4));

        var space = map.Space(minX, minY, maxX, maxY);
        var before = GC.GetTotalMemory(true);
        var uncached = Time(() => { foreach (var (x, y) in points) space.Floors(x + 0.01f, y + 0.01f); });
        var fill = Time(() => { foreach (var (x, y) in points) space.Floors(x, y); });
        var cached = Time(() => { foreach (var (x, y) in points) space.Floors(x, y); });
        var memory = GC.GetTotalMemory(true) - before;
        GC.KeepAlive(space);

        var fresh = map.Space(minX, minY, maxX, maxY);
        var supportCold = Time(() => { foreach (var (x, y) in points) fresh.Support(x, y, fresh.Ground(x, y) ?? 0); });
        var supportWarm = Time(() => { foreach (var (x, y) in points) fresh.Support(x, y, fresh.Ground(x, y) ?? 0); });
        var supportOff = Time(() => { foreach (var (x, y) in points) fresh.Support(x + 0.01f, y + 0.01f, fresh.Ground(x, y) ?? 0); });

        // Точки через 2 м: круги опоры не делят узлов — каждый столб считается заново
        var sparse = points.Where(p => Math.Abs(p.X * 0.5f - Math.Round(p.X * 0.5f)) < 1e-3f && Math.Abs(p.Y * 0.5f - Math.Round(p.Y * 0.5f)) < 1e-3f).ToList();
        var lone = map.Space(minX, minY, maxX, maxY);
        var supportAlone = Time(() => { foreach (var (x, y) in sparse) lone.Support(x, y, lone.Ground(x, y) ?? 0); });

        double Per(TimeSpan t) => t.TotalMilliseconds * 1000 / points.Count;
        Console.WriteLine($"Скорость на {points.Count} точках сетки 0,25 м:");
        Console.WriteLine($"   полы столба: без кеша {Per(uncached):0.00} мкс, первый раз на узле (с записью в кеш) {Per(fill):0.00} мкс, из кеша {Per(cached):0.000} мкс");
        Console.WriteLine($"   опора: кеш пуст {Per(supportCold):0.00} мкс, кеш полон {Per(supportWarm):0.00} мкс, центр не на узле {Per(supportOff):0.00} мкс");
        Console.WriteLine($"   опора, где соседи не помогают (точки через 2 м, все столбы круга заново): {supportAlone.TotalMilliseconds * 1000 / sparse.Count:0.00} мкс");
        Console.WriteLine($"   память кеша после заполнения: {memory / 1024} КБ");
    }

    private static TimeSpan Time(Action action)
    {
        var timer = Stopwatch.StartNew();
        action();
        return timer.Elapsed;
    }

    private static string Describe(Floor floor)
        => $"пол {floor.Height:0.00} {Name(floor.Kind)}, крутизна {floor.Slope:0}°, просвет {Clear(floor.Clearance)}"
           + (floor.Standable ? "" : " — встать нельзя");

    private static string Short(Floor floor)
        => $"{floor.Height:0.00}{Letter(floor.Kind)} {floor.Slope:0}°"
           + (float.IsPositiveInfinity(floor.Clearance) ? "" : $" ↑{floor.Clearance:0.0}") + (floor.Standable ? "" : " нельзя");

    private static string Name(FloorKind kind) => kind switch
    {
        FloorKind.Water => "вода",
        FloorKind.Model => "модель",
        _ => "рельеф",
    };

    private static string Letter(FloorKind kind) => kind switch
    {
        FloorKind.Water => "в",
        FloorKind.Model => "м",
        _ => "р",
    };

    private static string Clear(float clearance) => float.IsPositiveInfinity(clearance) ? "без потолка" : $"{clearance:0.00} м";

    private static string Fmt(float? v) => v is { } x ? x.ToString("0.00") : "нет";

    private static float? Number(string s)
        => float.TryParse(s.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var f) ? f : null;
}
