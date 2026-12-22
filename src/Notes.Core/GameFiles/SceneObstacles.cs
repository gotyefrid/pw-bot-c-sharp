using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace Notes.Core.GameFiles;

/// <summary>Откуда тело: модель сцены (камень, дом, мост) или дерево. Верх модели — пол, на нём стоят; верх дерева — нет (крона).</summary>
public enum BrushKind
{
    Model,
    Tree,
}

/// <summary>
/// Выпуклое тело столкновений («кирпич», CConvexHullData клиента): игра не пускает персонажа внутрь. Координаты мира:
/// X, Y — по земле (как у позиций в памяти), Height — высота. Внутри — где для всех плоскостей n·p ≤ d.
/// </summary>
public sealed class ConvexBrush
{
    private readonly Plane[] _planes;
    // Без скосов (Plane.Bevel): само тело — для точки и вершин
    private readonly Plane[] _hull;
    // Плоскости _planes подряд по Stride чисел: нормаль (x, высота, y), d, длина нормали (раздутие на grow — сдвиг плоскости на
    // grow × длину), |nx| + |ny| и |nh| (проекция коробки на нормаль). Карта полёта спрашивает тело миллионы раз — не считать заново
    private readonly float[] _flat;
    private const int Stride = 7;

    /// <param name="wire">Трос ли (<see cref="Wire"/>) — уже известно (склад); null — посчитать по плоскостям (у тела с сотней плоскостей —
    /// долго: тройки плоскостей).</param>
    public ConvexBrush(float minX, float minHeight, float minY, float maxX, float maxHeight, float maxY, IReadOnlyList<Plane> planes,
        bool? wire = null)
    {
        MinX = minX;
        MinHeight = minHeight;
        MinY = minY;
        MaxX = maxX;
        MaxHeight = maxHeight;
        MaxY = maxY;
        _planes = planes.ToArray();
        _hull = _planes.Where(p => !p.Bevel).ToArray();
        _flat = _planes.SelectMany(p => new[] { p.NX, p.NH, p.NY, p.D, Length(p), Math.Abs(p.NX) + Math.Abs(p.NY), Math.Abs(p.NH) }).ToArray();
        Wire = wire ?? IsWire();
    }

    // Трос: среди плоскостей есть пара встречных без зазора (зазор — у середины коробки: d считается от начала мира, у почти
    // встречных нормалей сумма d ничего не значит), а тело длиннее WireLength, тоньше WireWidth и не стоит столбом. Вершин нет
    // вовсе (плоскости друг другу противоречат) — трос, если пар без зазора две непараллельных (линия: вдоль неё — их векторное
    // произведение, длина — диагональ коробки); одна — плита, не трос
    private bool IsWire()
    {
        float cx = (MinX + MaxX) / 2, ch = (MinHeight + MaxHeight) / 2, cy = (MinY + MaxY) / 2;
        Plane? first = null, second = null;
        for (var i = 0; i < _planes.Length && second is null; i++)
            for (var j = i + 1; j < _planes.Length && second is null; j++)
            {
                Plane a = _planes[i], b = _planes[j];
                float la = Length(a), lb = Length(b);
                if (la < 1e-6f || lb < 1e-6f || a.NX * b.NX + a.NH * b.NH + a.NY * b.NY > OppositeDot * la * lb
                    || (a.D - a.NX * cx - a.NH * ch - a.NY * cy) / la + (b.D - b.NX * cx - b.NH * ch - b.NY * cy) / lb > WireGap)
                    continue;
                if (first is not { } f)
                    first = a;
                else if (Math.Abs(f.NX * a.NX + f.NH * a.NH + f.NY * a.NY) < 0.99f * Length(f) * la)
                    second = a;
            }
        if (first is null)
            return false;

        // Со скосами — как подбирались пороги тросов
        var corners = Corners(_planes);
        double length, width, up;
        if (corners.Count >= 2)
            (length, width, up) = Shape(corners);
        else if (second is { } s && first is { } f)
        {
            double ux = f.NH * s.NY - f.NY * s.NH, uh = f.NY * s.NX - f.NX * s.NY, uy = f.NX * s.NH - f.NH * s.NX;
            length = Math.Sqrt(Sq(MaxX - MinX, MaxHeight - MinHeight, MaxY - MinY));
            width = 0;
            up = uh / Math.Max(1e-9, Math.Sqrt(Sq(ux, uh, uy)));
        }
        else
            return false;
        return length >= WireLength && width < WireWidth && Math.Abs(up) < WireUp;
    }

    // Вершины тела: пересечения троек плоскостей без скосов, которые внутри всех таких плоскостей (с запасом 1 см)
    internal List<(double X, double H, double Y)> Corners() => Corners(_hull);

    private static List<(double X, double H, double Y)> Corners(Plane[] planes)
    {
        var corners = new List<(double X, double H, double Y)>();
        var n = planes.Length;
        for (var i = 0; i < n; i++)
            for (var j = i + 1; j < n; j++)
                for (var k = j + 1; k < n; k++)
                {
                    Plane p = planes[i], q = planes[j], r = planes[k];
                    var det = Det(p.NX, p.NH, p.NY, q.NX, q.NH, q.NY, r.NX, r.NH, r.NY);
                    if (Math.Abs(det) < 1e-6)
                        continue;
                    var x = Det(p.D, p.NH, p.NY, q.D, q.NH, q.NY, r.D, r.NH, r.NY) / det;
                    var h = Det(p.NX, p.D, p.NY, q.NX, q.D, q.NY, r.NX, r.D, r.NY) / det;
                    var y = Det(p.NX, p.NH, p.D, q.NX, q.NH, q.D, r.NX, r.NH, r.D) / det;
                    if (planes.All(s => s.NX * x + s.NH * h + s.NY * y <= s.D + 0.01))
                        corners.Add((x, h, y));
                }
        return corners;

        static double Det(double a, double b, double c, double d, double e, double f, double g, double h, double i)
            => a * (e * i - f * h) - b * (d * i - f * g) + c * (d * h - e * g);
    }

    // Длина набора точек (две самые далёкие друг от друга), толщина (дальше всего от прямой через них) и доля высоты в направлении
    private static (double Length, double Width, double Up) Shape(List<(double X, double H, double Y)> points)
    {
        (double X, double H, double Y) a = points[0], b = points[0];
        var longest = -1.0;
        foreach (var p in points)
            foreach (var q in points)
                if (Sq(p.X - q.X, p.H - q.H, p.Y - q.Y) is var d && d > longest)
                    (a, b, longest) = (p, q, d);
        var length = Math.Sqrt(longest);
        if (length < 1e-6)
            return (0, 0, 0);
        double ux = (b.X - a.X) / length, uh = (b.H - a.H) / length, uy = (b.Y - a.Y) / length;
        var width = 0.0;
        foreach (var p in points)
        {
            double dx = p.X - a.X, dh = p.H - a.H, dy = p.Y - a.Y;
            var t = dx * ux + dh * uh + dy * uy;
            width = Math.Max(width, Math.Sqrt(Sq(dx - t * ux, dh - t * uh, dy - t * uy)));
        }
        return (length, width, uh);
    }

    private static double Sq(double x, double h, double y) => x * x + h * h + y * y;

    private static float Length(Plane p) => (float)Math.Sqrt(p.NX * p.NX + p.NH * p.NH + p.NY * p.NY);

    public float MinX { get; }
    public float MinHeight { get; }
    public float MinY { get; }
    public float MaxX { get; }
    public float MaxHeight { get; }
    public float MaxY { get; }

    /// <summary>Модель или дерево: для полёта и столкновений всё равно, полом бывает только модель.</summary>
    public BrushKind Kind { get; init; }

    public IReadOnlyList<Plane> Planes => _planes;

    /// <summary>Плоскости без скосов (<see cref="Plane.Bevel"/>) — само тело, без раздувания.</summary>
    public IReadOnlyList<Plane> Hull => _hull;

    /// <summary>
    /// Трос (растяжка шатра, верёвка): тело — линия без толщины. В файле у троса пять граней тонкой призмы (~7 см) и
    /// дополнительные плоскости (байт после плоскости не 0 — скосы для проверки коробкой), среди них пары встречных с одним d:
    /// вместе все плоскости дают линию. Игра не пускает перса к тросу гораздо дальше, чем к линии: 08.12 (Comeback 1.4.6, шатёр
    /// Города оборотней) перс упёрся в 1,15 м от линии по горизонтали, где трос на 1,6 и на 2,0 м выше ног, и скользил вдоль. Тело
    /// троса для столкновений раздуто на <see cref="WirePad"/>; полом трос не бывает.
    /// </summary>
    public bool Wire { get; }

    /// <summary>
    /// Насколько раздуто тело троса во все стороны, м: шар тела перса (0,6 м, верх — на росте 1,8) упирается в 1,15 м от линии,
    /// где она на 2,0 м выше ног (нужно 0,85), и проходит под тросом выше ног на 2,7 м и больше.
    /// </summary>
    public const float WirePad = 0.9f;

    // Плоскости — пара встречных, если нормали противоположны с такой точностью, и без зазора — если между ними меньше этого, м;
    // трос тоньше WireWidth, м (у тросов шатра 0,12 м и линия, у самого тонкого прочего тела рядом — 0,46), длиннее WireLength, м
    // (мелкие вещи без толщины — ящики, утварь — не тросы), и наклон его не круче WireUp (доля высоты в направлении): прутья
    // ограды и столбы стоят отвесно — их шары тела и так держат
    private const float OppositeDot = -0.9999f;
    private const float WireGap = 0.02f;
    private const double WireWidth = 0.25;
    private const double WireLength = 2;
    private const double WireUp = 0.9;

    /// <summary>То же тело, сдвинутое на (dx, dh, dy): формы деревьев в .tbh — относительно ствола. Трос от сдвига не меняется.</summary>
    public ConvexBrush Moved(float dx, float dh, float dy)
        => new(MinX + dx, MinHeight + dh, MinY + dy, MaxX + dx, MaxHeight + dh, MaxY + dy,
            _planes.Select(p => p with { D = p.D + p.NX * dx + p.NH * dh + p.NY * dy }).ToList(), Wire) { Kind = Kind };

    /// <summary>
    /// Плоскость: нормаль (по X, по высоте, по Y) и d — точка внутри, если NX·x + NH·h + NY·y ≤ D. Скос (<paramref name="Bevel"/>, байт
    /// после плоскости в файле не 0) — для проверки раздутым телом: у тонкого тела скосы бывают встречными парами с разным d и вместе
    /// не пускают никуда (перила павильона PWC 0,1 м: без раздувания тела нет вовсе, игра же перса не пускает) — точку и вершины
    /// считаем без скосов.
    /// </summary>
    public readonly record struct Plane(float NX, float NH, float NY, float D, bool Bevel = false);

    /// <summary>
    /// Точка внутри тела, раздутого на <paramref name="grow"/> м во все стороны (каждая плоскость отодвинута наружу) — для
    /// летящего перса: он не точка, а шар.
    /// </summary>
    public bool Contains(float x, float h, float y, float grow = 0)
    {
        if (Wire)
            grow += WirePad;
        if (x < MinX - grow || x > MaxX + grow || y < MinY - grow || y > MaxY + grow || h < MinHeight - grow || h > MaxHeight + grow)
            return false;
        if (grow <= 0)
        {
            foreach (var p in _hull)
                if (p.NX * x + p.NH * h + p.NY * y > p.D)
                    return false;
            return true;
        }
        var f = _flat;
        for (var i = 0; i < f.Length; i += Stride)
            if (f[i] * x + f[i + 1] * h + f[i + 2] * y > f[i + 3] + grow * f[i + 4])
                return false;
        return true;
    }

    /// <summary>
    /// Куб (центр, половина стороны <paramref name="half"/>) и тело, раздутое как в <see cref="Contains"/>: −1 — куб целиком снаружи,
    /// 1 — целиком внутри, 0 — задевает. По каждой плоскости — дальняя и ближняя к ней вершины куба.
    /// </summary>
    public int Overlap(float x, float h, float y, float half, float grow = 0) => Overlap(x, h, y, half, half, grow);

    /// <summary>
    /// То же для коробки: по земле половина стороны <paramref name="half"/>, по высоте — <paramref name="halfHeight"/> (тело перса и
    /// все места его ног в кубе карты).
    /// </summary>
    public int Overlap(float x, float h, float y, float half, float halfHeight, float grow)
    {
        if (Wire)
            grow += WirePad;
        if (x + half < MinX - grow || x - half > MaxX + grow || y + half < MinY - grow || y - half > MaxY + grow
            || h + halfHeight < MinHeight - grow || h - halfHeight > MaxHeight + grow)
            return -1;
        var inside = true;
        var f = _flat;
        for (var i = 0; i < f.Length; i += Stride)
        {
            var v = f[i] * x + f[i + 1] * h + f[i + 2] * y - f[i + 3] - grow * f[i + 4];
            var e = half * f[i + 5] + halfHeight * f[i + 6];
            if (v - e > 0)
                return -1;
            if (v + e > 0)
                inside = false;
        }
        return inside ? 1 : 0;
    }

    /// <summary>
    /// Где тело на вертикали над точкой (x, y): нижняя и верхняя высота; null — вертикаль тело не задевает. Считается точно по
    /// плоскостям: каждая ограничивает высоту сверху или снизу.
    /// </summary>
    public (float Low, float High)? VerticalSpan(float x, float y) => VerticalSpan(x, y, out _);

    /// <summary>
    /// Как <see cref="VerticalSpan(float, float)"/>, и ещё крутизна верха в этой точке, градусы: у плоскости, которая дала верх
    /// (у коробки тела — 0).
    /// </summary>
    public (float Low, float High)? VerticalSpan(float x, float y, out float topSlope)
    {
        topSlope = 0;
        if (x < MinX || x > MaxX || y < MinY || y > MaxY)
            return null;

        float low = MinHeight, high = MaxHeight;
        var top = -1;
        for (var i = 0; i < _hull.Length; i++)
        {
            var p = _hull[i];
            var rest = p.D - p.NX * x - p.NY * y;
            if (Math.Abs(p.NH) < 1e-6f)
            {
                if (rest < -1e-4f)
                    return null;
                continue;
            }

            var bound = rest / p.NH;
            if (p.NH > 0)
            {
                if (bound < high)
                {
                    high = bound;
                    top = i;
                }
            }
            else
            {
                low = Math.Max(low, bound);
            }
        }

        if (low > high)
            return null;
        if (top >= 0)
        {
            var p = _hull[top];
            topSlope = (float)(Math.Atan2(Math.Sqrt(p.NX * p.NX + p.NY * p.NY), p.NH) * 180 / Math.PI);
        }
        return (low, high);
    }
}

/// <summary>
/// Камни, дома, мосты и прочие модели сцены — их формы столкновений из файлов клиента. Модели лежат в element\litmodels.pck
/// (больше 2 ГБ — вместе с .pkx) по квадратам карты: litmodels\&lt;карта&gt;\&lt;номер квадрата&gt;\litmodel_N.bmd, номер = строка с севера
/// × столбцов + столбец с запада + 1 (у мира Comeback 1.4.6 — 8×11, номера 1…88).
/// <para>
/// Файл .bmd (CELBrushBuilding, загрузка в PW Classic client.exe 0x48E320 — модель 0x9BF370, меш 0x9BD4D0, кирпич 0xB8C0F0):
/// «MOXB»; int 0x80000001 и байт (иначе этих 5 байт нет); модель: версия 0x10000002, 4 вектора по 3 float (масштаб, оси,
/// место), int мешей; меш 0x10000005: имя 64 байта, текстура 256, int вершин, int треугольников, вершины по 24 байта,
/// индексы по 6, нормали по 12, два цвета по 4 байта на вершину, 0x30 байт, строка «MATERIAL: …» до 0 или перевода строки,
/// 69 байт материала (у меша 0x10000004 — Comeback 1.3.6 — материала нет, остальное то же; у 0x10000006 после числа треугольников байт, не 0 — ещё два цвета по 4 байта на вершину). Затем int N, N списков (int число и столько int), N кирпичей: 12 float (центр, полуразмер, min, max —
/// по x, высоте, y), int, int плоскостей, плоскость — нормаль 3 float, d, байт (не 0 — скос, <see cref="ConvexBrush.Plane.Bevel"/>).
/// </para>
/// <para>
/// Игра ставит не все файлы папки квадрата, а только модели из списка сцены (блок сцены 0x8A6940 → украшения 0x8A7840 →
/// 0x8A1ED0 → CECOrnament 0x842600): украшения блоков .ecwld (<see cref="SceneTrees.Scene.OrnamentRecords"/>) указывают на
/// записи в element\maps\&lt;карта&gt;\&lt;карта&gt;.ecbsd. Файл .ecbsd: «MOXB», «FDSB», int версия (12); запись — 0x28 байт (место,
/// направление и верх модели — нам не нужны: место тел берётся из самого .bmd), int длина и путь GBK «NN\litmodel_N.bmd» —
/// игра дописывает спереди «LitModels\&lt;карта&gt;\». Файл папки не из списка в игре не стоит: его тела — пустое место.
/// </para>
/// </summary>
public sealed class SceneObstacles
{
    /// <summary>
    /// Сторона квадрата карты, м: файлы мира (рельеф, тела, папки litmodels) поделены на квадраты по 1024 м, центр карты — (0, 0).
    /// </summary>
    public const int TileSize = 1024;

    private const string Archive = "litmodels.pck";
    private const int MoxbMagic = 0x42584F4D;
    private const int ModelListMagic = 0x42534446;
    // Запись модели в .ecbsd: до длины пути — место, направление, верх
    private const int ModelRecordSize = 0x28;
    private const int ModelVersion = 0x10000002;
    private const int MeshVersion = 0x10000005;
    // Comeback 1.3.6: как 0x10000005, но без материала в конце
    private const int MeshVersionOld = 0x10000004;
    // После числа треугольников байт: не 0 — у вершин ещё два цвета по 4 байта
    private const int MeshVersionLit = 0x10000006;
    private const int MeshVertexSize = 24;

    public SceneObstacles(IReadOnlyList<ConvexBrush> brushes) => Brushes = brushes;

    public static SceneObstacles Empty { get; } = new([]);

    public IReadOnlyList<ConvexBrush> Brushes { get; }

    /// <summary>Для деревьев (<see cref="SceneTrees"/>): сколько деревьев найдено и у скольких видов нет формы (кусты).</summary>
    public int TreeCount { get; init; }

    public int TreeKindsWithoutShape { get; init; }

    /// <summary>
    /// Сбой доступа к файлу (занят, нет доступа): при повторе прочитается, тел пока не хватает. Нет файла, неразборчивый формат
    /// (модель, которую не умеем разбирать) — не сбой: файл не изменится, причина — в <c>problem</c> загрузки.
    /// </summary>
    public bool ReadFailed { get; init; }

    /// <summary>Для моделей: сколько файлов .bmd прочитано и взяты ли они по списку игры (иначе — все файлы папок квадратов).</summary>
    public int ModelCount { get; init; }

    public bool FromGameList { get; init; }

    /// <summary>Файлы папок квадратов, которых нет в списке игры (лишние): не читались.</summary>
    public int SkippedModels { get; init; }

    /// <summary>
    /// Есть ли тело на вертикали над (x, y) между высотами <paramref name="from"/> и <paramref name="to"/> — персонаж
    /// такого роста здесь не встанет.
    /// </summary>
    public bool Blocks(float x, float y, float from, float to)
    {
        foreach (var brush in Brushes)
            if (brush.VerticalSpan(x, y) is { } span && span.High > from && span.Low < to)
                return true;
        return false;
    }

    /// <summary>Номер квадрата карты (как папка в litmodels) с точкой (x, y); вне карты — null.</summary>
    public static int? TileNumber(float x, float y, int rows, int columns)
    {
        var column = (int)Math.Floor((x + columns * TileSize / 2f) / TileSize);
        var rowFromSouth = (int)Math.Floor((y + rows * TileSize / 2f) / TileSize);
        if (column < 0 || column >= columns || rowFromSouth < 0 || rowFromSouth >= rows)
            return null;
        return (rows - 1 - rowFromSouth) * columns + column + 1;
    }

    /// <summary>
    /// Формы моделей из квадратов <paramref name="tiles"/> карты <paramref name="map"/> — только тех, что игра ставит (список
    /// сцены). Нет списка — все файлы папок квадратов. Не прочитанные файлы пропускаются; сколько и почему, и почему нет списка —
    /// в <paramref name="problem"/>.
    /// </summary>
    public static SceneObstacles LoadFromGameDirectory(string gameDirectory, string map, IEnumerable<int> tiles, PckFormat format,
        out string? problem)
    {
        var path = Path.Combine(gameDirectory, Archive);
        if (!File.Exists(path))
        {
            problem = $"Нет {path}";
            return Empty;
        }

        var prefixes = tiles.Distinct().Select(t => $"litmodels\\{map}\\{t}\\").ToList();
        var inTiles = PckArchive.List(path, format)
            .Where(e => e.Path.EndsWith(".bmd", StringComparison.OrdinalIgnoreCase)
                        && prefixes.Any(p => e.Path.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
            .Select(e => e.Path)
            .ToArray();
        string? listProblem = null;
        var list = inTiles.Length == 0 ? null : LoadModelList(gameDirectory, map, out listProblem);
        var files = list is null ? inTiles : inTiles.Where(list.Contains).ToArray();

        var brushes = new List<ConvexBrush>();
        var failed = 0;
        string? firstError = null;
        var data = files.Length == 0 ? Array.Empty<byte[]?>() : PckArchive.ReadFiles(path, format, files);
        for (var i = 0; i < data.Length; i++)
        {
            try
            {
                brushes.AddRange(ReadModel(data[i] ?? throw new InvalidDataException("не прочитан из архива")));
            }
            catch (Exception e) when (e is InvalidDataException or EndOfStreamException)
            {
                failed++;
                firstError ??= $"{files[i]}: {e.Message}";
            }
        }

        var problems = new List<string>();
        if (inTiles.Length == 0)
            problems.Add($"В {Archive} нет моделей карты {map} в квадратах {string.Join(", ", prefixes)}");
        else if (list is null)
            problems.Add($"{listProblem} — взяты все файлы папок квадратов");
        if (failed > 0)
            problems.Add($"Не разобрано моделей: {failed} из {files.Length} (первая — {firstError})");
        problem = problems.Count == 0 ? null : string.Join("; ", problems);
        return new SceneObstacles(brushes)
        {
            ModelCount = files.Length, FromGameList = list is not null, SkippedModels = inTiles.Length - files.Length,
        };
    }

    /// <summary>
    /// Модели, которые игра ставит на карту <paramref name="map"/>: пути как в архиве (litmodels\карта\NN\litmodel_N.bmd).
    /// null — нет файлов сцены или они не разобраны, почему — в <paramref name="problem"/>.
    /// </summary>
    public static HashSet<string>? LoadModelList(string gameDirectory, string map, out string? problem)
    {
        var scenePath = Path.Combine(gameDirectory, "maps", map, map + ".ecwld");
        var modelsPath = Path.Combine(gameDirectory, "maps", map, map + ".ecbsd");
        if (!File.Exists(scenePath) || !File.Exists(modelsPath))
        {
            problem = $"Нет списка моделей сцены: нет {(File.Exists(scenePath) ? modelsPath : scenePath)}";
            return null;
        }

        try
        {
            problem = null;
            return ReadModelList(map, ReadShared(scenePath), ReadShared(modelsPath));
        }
        catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            problem = $"Список моделей сцены не разобран: {e.Message}";
            return null;
        }
    }

    /// <summary>Список моделей сцены: украшения из файла сцены .ecwld → пути из файла моделей .ecbsd (как в архиве).</summary>
    internal static HashSet<string> ReadModelList(string map, byte[] scene, byte[] models)
    {
        if (models.Length < 12 || BitConverter.ToInt32(models, 0) != MoxbMagic || BitConverter.ToInt32(models, 4) != ModelListMagic)
            throw new InvalidDataException("не файл моделей сцены .ecbsd (нет «MOXB», «FDSB»)");

        var list = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var at in SceneTrees.ReadScene(scene).OrnamentRecords())
        {
            if (at < 12 || (long)at + ModelRecordSize + 4 > models.Length)
                throw new InvalidDataException("сцена .ecbsd: запись модели за концом файла");
            var length = BitConverter.ToInt32(models, at + ModelRecordSize);
            if (length < 0 || (long)at + ModelRecordSize + 4 + length > models.Length)
                throw new InvalidDataException("сцена .ecbsd: путь модели обрывается");
            var model = PckArchive.Gbk.GetString(models, at + ModelRecordSize + 4, length).TrimEnd('\0').Replace('/', '\\');
            list.Add($"litmodels\\{map}\\{model}");
        }

        return list;
    }

    // Файлы держит клиент — читаем, не мешая ему
    private static byte[] ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var data = new byte[stream.Length];
        var read = 0;
        while (read < data.Length && stream.Read(data, read, data.Length - read) is var n and > 0)
            read += n;
        return data;
    }

    /// <summary>Кирпичи столкновений одного файла .bmd (у моделей без них — пусто).</summary>
    internal static IReadOnlyList<ConvexBrush> ReadModel(byte[] data)
    {
        using var reader = new BinaryReader(new MemoryStream(data), Encoding.ASCII);
        if (reader.ReadInt32() != MoxbMagic)
            throw new InvalidDataException("нет «MOXB» в начале");

        if (reader.ReadInt32() == unchecked((int)0x80000001))
            reader.ReadByte();
        else
            reader.BaseStream.Position -= 4;

        var model = reader.ReadInt32();
        if (model != ModelVersion)
            throw new InvalidDataException($"версия модели 0x{model:X} (знаем 0x{ModelVersion:X})");
        reader.ReadBytes(4 * 12);
        var meshes = reader.ReadInt32();
        for (var m = 0; m < meshes; m++)
            SkipMesh(reader);

        var count = reader.ReadInt32();
        if (count < 0 || count > 100_000)
            throw new InvalidDataException($"кирпичей {count}");
        for (var i = 0; i < count; i++)
            Skip(reader, 4 * Checked(reader.ReadInt32(), "список"));

        var brushes = new List<ConvexBrush>(count);
        for (var i = 0; i < count; i++)
            brushes.Add(ReadBrush(reader));
        return brushes;
    }

    /// <summary>
    /// Один кирпич (CConvexHullData, загрузка 0xB8C0F0): 12 float (центр, полуразмер, min, max — по x, высоте, y), int, int
    /// плоскостей, плоскость — нормаль 3 float, d, байт.
    /// </summary>
    internal static ConvexBrush ReadBrush(BinaryReader reader, BrushKind kind = BrushKind.Model)
    {
        var box = Floats(reader, 12);
        reader.ReadInt32();
        var planes = new ConvexBrush.Plane[Checked(reader.ReadInt32(), "плоскостей")];
        for (var p = 0; p < planes.Length; p++)
        {
            var f = Floats(reader, 4);
            var bevel = reader.ReadByte() != 0;
            // В файле — (x, высота, y)
            planes[p] = new ConvexBrush.Plane(f[0], f[1], f[2], f[3], bevel);
        }

        return new ConvexBrush(box[6], box[7], box[8], box[9], box[10], box[11], planes) { Kind = kind };
    }

    private static void SkipMesh(BinaryReader reader)
    {
        var version = reader.ReadInt32();
        if (version is not (MeshVersionOld or MeshVersion or MeshVersionLit))
            throw new InvalidDataException($"версия меша 0x{version:X} (знаем 0x{MeshVersionOld:X}…0x{MeshVersionLit:X})");

        Skip(reader, 64 + 256);
        var vertices = Checked(reader.ReadInt32(), "вершин");
        var triangles = Checked(reader.ReadInt32(), "треугольников");
        var extraColors = version == MeshVersionLit && reader.ReadByte() != 0;
        Skip(reader, vertices * MeshVertexSize + triangles * 6 + vertices * 12 + vertices * (extraColors ? 16 : 8) + 0x30);
        if (version == MeshVersionOld)
            return;

        // Строка «MATERIAL: имя» до нуля или перевода строки, за ней сам материал
        int b;
        while ((b = reader.ReadByte()) != 0 && b != '\n')
        {
        }

        Skip(reader, 69);
    }

    internal static int Checked(int value, string what)
        => value is >= 0 and <= 10_000_000 ? value : throw new InvalidDataException($"{what}: {value}");

    private static void Skip(BinaryReader reader, int bytes)
    {
        var stream = reader.BaseStream;
        if (stream.Position + bytes > stream.Length)
            throw new EndOfStreamException("файл обрывается");
        stream.Position += bytes;
    }

    private static float[] Floats(BinaryReader reader, int count)
    {
        var values = new float[count];
        for (var i = 0; i < count; i++)
            values[i] = reader.ReadSingle();
        return values;
    }
}
