using System;
using System.Collections.Generic;
using Notes.Core.GameFiles;

namespace Notes.Core.Travel;

/// <summary>
/// Воздушная карта квадрата: где могут быть ноги летящего перса (точка перса в памяти). Дерево кубов: корень — квадрат
/// <see cref="Side"/> м под потолком полёта; куб целиком свободный или целиком занятый — лист, задетый телом или землёй — делится на 8,
/// до кирпича <see cref="Brick"/> м, в нём 64 клетки по 1 м битами (клетка занята, если тело перса с ногами где угодно в ней задевает
/// тело модели или дерева с запасом <see cref="Gap"/>, или если её центр ниже земли + <see cref="GroundGap"/>). Пустое небо — несколько
/// крупных кубов, мелко — только у тел и земли.
/// <para>
/// Тело перса в полёте — та же коробка, что на земле: от ног вверх на рост, по земле — полуширина (игра двигает летящего коробкой
/// AABB; меч, крылья — только картинка). Шар вокруг ног по центру клетки оставлял над ногами 1,0…1,5 м вместо роста 2,1: путь шёл в
/// арку на высоте, где верхняя половина перса упиралась в перекладину (22.12, Comeback 1.4.6).
/// </para>
/// </summary>
public sealed class AirMap
{
    /// <summary>Тело перса: полуширина по земле и рост от ног, м (самый крупный перс — как на земле).</summary>
    public const float BodyHalf = HostBody.Radius, BodyHeight = HostBody.Height;

    /// <summary>
    /// Запас от тела перса до тел во все стороны, м: перс летит не точно по пути. По земле с полушириной тела ноги держатся от тел
    /// на 1 м и больше, как у прежнего шара 1,5 м в центре клетки; над головой — 0,5 м сверх роста.
    /// </summary>
    public const float Gap = 0.5f;

    /// <summary>
    /// Тела квадрата берём с запасом за его границу, м: ноги перса держатся от тел на <see cref="BodyHalf"/> + <see cref="Gap"/>
    /// (с запасом троса — больше), и тело соседнего квадрата ближе этого к границе, не заходя за неё, иначе в список квадрата не
    /// попало бы. Число — то же, что у прежнего шара: по нему же собраны тела в складе.
    /// </summary>
    public const float BodyMargin = 1.5f;

    /// <summary>Тела квадрата для воздушной карты, склада и Местности: задевающие его прямоугольник, расширенный на <see cref="BodyMargin"/>.</summary>
    public static IReadOnlyList<ConvexBrush> BodiesAround(IMapGeometry map, float minX, float minY, float maxX, float maxY)
        => map.BodiesIn(minX - BodyMargin, minY - BodyMargin, maxX + BodyMargin, maxY + BodyMargin);

    /// <summary>Ноги перса не ниже земли + столько, м: ниже — уже земля (в игре перс и так держится в 1,6 м над ней).</summary>
    public const float GroundGap = 0.5f;

    /// <summary>Потолок полёта во всей игре (71 на экране = 710 в памяти; выше 72 игра не пускает).</summary>
    public const float Ceiling = 710f;

    /// <summary>Сторона корня, м (= квадрат карты).</summary>
    public const int Side = 1024;

    /// <summary>Сторона кирпича (лист из 64 клеток по 1 м), м.</summary>
    public const int Brick = 4;

    public enum Cell : byte
    {
        Free,
        Solid,
        // Делится на 8 детей
        Mixed,
        // Кирпич: клетки битами
        Bits,
    }

    private readonly List<int> _child = [];
    private readonly List<Cell> _state = [];
    // Клетки кирпичей (64 бита) — только у узлов Bits: их номер в этом списке лежит в _child узла (у листа детей нет)
    private readonly List<ulong> _bricks = [];

    private AirMap(float minX, float minY) => (MinX, MinY) = (minX, minY);

    public float MinX { get; }
    public float MinY { get; }

    /// <summary>Низ корня: потолок − сторона.</summary>
    public static float Low => Ceiling - Side;

    public int Nodes => _state.Count;

    public long Bytes => _state.Count * (4L + 1) + _bricks.Count * 8L;

    /// <summary>Сколько узлов каждого вида (для замеров).</summary>
    public (int Free, int Solid, int Mixed, int Bits) Count()
    {
        int free = 0, solid = 0, mixed = 0, bits = 0;
        foreach (var s in _state)
            _ = s switch { Cell.Free => free++, Cell.Solid => solid++, Cell.Mixed => mixed++, _ => bits++ };
        return (free, solid, mixed, bits);
    }

    /// <summary>
    /// Построить по земле и телам. <paramref name="bodies"/> — тела, задевающие квадрат (и соседние у края): деревья целиком, с кроной.
    /// </summary>
    public static AirMap Build(float minX, float minY, Func<float, float, float?> ground, IReadOnlyList<ConvexBrush> bodies)
    {
        var map = new AirMap(minX, minY);
        var heights = new GroundPyramid(minX, minY, ground);
        map.Add(Cell.Free);
        var around = new List<ConvexBrush>();
        foreach (var b in bodies)
            if (Touch(b, minX + Side / 2f, Low + Side / 2f, minY + Side / 2f, Side / 2f) >= 0)
                around.Add(b);
        map.Fill(0, 0, 0, 0, Side, around.ToArray(), heights);
        // Списки росли удвоением и урезались хвостами: карта потом только читается — запас ёмкости (до двух раз) не держать
        map._child.TrimExcess();
        map._state.TrimExcess();
        map._bricks.TrimExcess();
        return map;
    }

    /// <summary>Ноги перса могут быть здесь. За краем квадрата — не знаем: свободно; выше потолка и ниже корня — нет.</summary>
    public bool Free(float x, float h, float y)
    {
        float dx = x - MinX, dz = h - Low, dy = y - MinY;
        if (dz < 0 || dz >= Side)
            return false;
        if (dx < 0 || dy < 0 || dx >= Side || dy >= Side)
            return true;
        int ix = (int)dx, iz = (int)dz, iy = (int)dy, node = 0, size = Side;
        while (true)
        {
            switch (_state[node])
            {
                case Cell.Free:
                    return true;
                case Cell.Solid:
                    return false;
                case Cell.Bits:
                    return (_bricks[_child[node]] & (1UL << Voxel(ix % Brick, iz % Brick, iy % Brick))) == 0;
            }
            size /= 2;
            node = _child[node] + ((ix & size) != 0 ? 1 : 0) + ((iz & size) != 0 ? 2 : 0) + ((iy & size) != 0 ? 4 : 0);
        }
    }

    private static int Voxel(int x, int z, int y) => x | (z << 2) | (y << 4);

    /// <summary>Куб карты: угол (от угла корня, м: X, высота Z, Y) и сторона.</summary>
    public readonly record struct Box(int X, int Z, int Y, int Size);

    /// <summary>
    /// Лист, где точка (целые м от угла корня), но не мельче <paramref name="size"/>: свободный, занятый (кирпич мельче size — его
    /// клетка 1 м) или ровно size и делится (<see cref="Cell.Mixed"/>, <see cref="Cell.Bits"/>) — тогда его дети у грани берёт
    /// <see cref="Collect"/>.
    /// </summary>
    public (Cell State, int Node, Box Box) Find(int ix, int iz, int iy, int size)
    {
        int node = 0, s = Side, x0 = 0, z0 = 0, y0 = 0;
        while (true)
        {
            var state = _state[node];
            if (state is Cell.Free or Cell.Solid || s == size)
                return (state, node, new Box(x0, z0, y0, s));
            if (state == Cell.Bits)
            {
                var solid = (_bricks[_child[node]] & (1UL << Voxel(ix - x0, iz - z0, iy - y0))) != 0;
                return (solid ? Cell.Solid : Cell.Free, node, new Box(ix, iz, iy, 1));
            }
            s /= 2;
            int bx = (ix - x0) & s, bz = (iz - z0) & s, by = (iy - y0) & s;
            node = _child[node] + (bx != 0 ? 1 : 0) + (bz != 0 ? 2 : 0) + (by != 0 ? 4 : 0);
            (x0, z0, y0) = (x0 + bx, z0 + bz, y0 + by);
        }
    }

    /// <summary>
    /// Свободные листья узла у его грани: ось 0 — X, 1 — высота, 2 — Y; <paramref name="high"/> — грань с большей координатой.
    /// </summary>
    public void Collect(int node, Box box, int axis, bool high, List<Box> into)
    {
        switch (_state[node])
        {
            case Cell.Free:
                into.Add(box);
                return;
            case Cell.Solid:
                return;
            case Cell.Bits:
                var bits = _bricks[_child[node]];
                var at = high ? Brick - 1 : 0;
                for (var a = 0; a < Brick; a++)
                    for (var b = 0; b < Brick; b++)
                    {
                        var (x, z, y) = axis switch { 0 => (at, a, b), 1 => (a, at, b), _ => (a, b, at) };
                        if ((bits & (1UL << Voxel(x, z, y))) == 0)
                            into.Add(new Box(box.X + x, box.Z + z, box.Y + y, 1));
                    }
                return;
        }
        var half = box.Size / 2;
        for (var c = 0; c < 8; c++)
        {
            if (((c >> axis) & 1) != (high ? 1 : 0))
                continue;
            Collect(_child[node] + c, new Box(box.X + ((c & 1) != 0 ? half : 0), box.Z + ((c & 2) != 0 ? half : 0),
                box.Y + ((c & 4) != 0 ? half : 0), half), axis, high, into);
        }
    }

    private int Add(Cell state)
    {
        _child.Add(-1);
        _state.Add(state);
        return _state.Count - 1;
    }

    // Узел node — куб от (ix, iz, iy) м (от угла корня) со стороной size; candidates — тела, которые задевают родителя
    private void Fill(int node, int ix, int iz, int iy, int size, ConvexBrush[] candidates, GroundPyramid heights)
    {
        var half = size / 2f;
        float cx = MinX + ix + half, ch = Low + iz + half, cy = MinY + iy + half;
        var (gmin, gmax) = heights.Range(ix, iy, size);
        // Самая высокая клетка куба ниже земли + зазор — весь куб земля; самая низкая выше — земля куб не задевает
        if (ch + half - 0.5f < gmin + GroundGap)
        {
            _state[node] = Cell.Solid;
            return;
        }
        var aboveGround = ch - half + 0.5f >= gmax + GroundGap;
        var touching = new List<ConvexBrush>();
        foreach (var b in candidates)
        {
            var overlap = Touch(b, cx, ch, cy, half);
            if (overlap > 0)
            {
                _state[node] = Cell.Solid;
                return;
            }
            if (overlap == 0)
                touching.Add(b);
        }
        if (aboveGround && touching.Count == 0)
        {
            _state[node] = Cell.Free;
            return;
        }
        if (size == Brick)
        {
            var bits = 0UL;
            for (var y = 0; y < Brick; y++)
                for (var x = 0; x < Brick; x++)
                {
                    var floor = heights.Max(ix + x, iy + y) + GroundGap;
                    for (var z = 0; z < Brick; z++)
                        if (Low + iz + z + 0.5f < floor)
                            bits |= 1UL << Voxel(x, z, y);
                }
            // Тела — по восьмушкам кирпича 2×2×2: восьмушка не задета (или задета вся) — её клетки решены разом, иначе — по клетке.
            // Ответ тот же, что по клетке сразу (клетка внутри восьмушки), а клеток с телом в кирпиче обычно мало
            foreach (var b in touching)
                for (var o = 0; o < 8; o++)
                {
                    int ox = (o & 1) * 2, oz = (o >> 1 & 1) * 2, oy = (o >> 2 & 1) * 2;
                    var mask = 0UL;
                    for (var c = 0; c < 8; c++)
                        mask |= 1UL << Voxel(ox + (c & 1), oz + (c >> 1 & 1), oy + (c >> 2 & 1));
                    if ((bits & mask) == mask)
                        continue;
                    var all = Touch(b, MinX + ix + ox + 1, Low + iz + oz + 1, MinY + iy + oy + 1, 1);
                    if (all < 0)
                        continue;
                    if (all > 0)
                    {
                        bits |= mask;
                        continue;
                    }
                    for (var c = 0; c < 8; c++)
                    {
                        int x = ox + (c & 1), z = oz + (c >> 1 & 1), y = oy + (c >> 2 & 1);
                        var bit = 1UL << Voxel(x, z, y);
                        if ((bits & bit) == 0 && Touch(b, MinX + ix + x + 0.5f, Low + iz + z + 0.5f, MinY + iy + y + 0.5f, 0.5f) >= 0)
                            bits |= bit;
                    }
                }
            _state[node] = bits == 0 ? Cell.Free : bits == ulong.MaxValue ? Cell.Solid : Cell.Bits;
            if (_state[node] == Cell.Bits)
            {
                _child[node] = _bricks.Count;
                _bricks.Add(bits);
            }
            return;
        }

        // Восемь детей подряд; всё, что добавлено после них, — их поддерево: одинаковые листья схлопнуть, хвост списков отрезать
        var first = _state.Count;
        for (var c = 0; c < 8; c++)
            Add(Cell.Free);
        _child[node] = first;
        _state[node] = Cell.Mixed;
        var arr = touching.ToArray();
        var h2 = size / 2;
        for (var c = 0; c < 8; c++)
            Fill(first + c, ix + ((c & 1) != 0 ? h2 : 0), iz + ((c & 2) != 0 ? h2 : 0), iy + ((c & 4) != 0 ? h2 : 0), h2, arr, heights);
        var same = _state[first];
        for (var c = 1; c < 8 && same is Cell.Free or Cell.Solid; c++)
            if (_state[first + c] != same)
                same = Cell.Mixed;
        if (same is Cell.Free or Cell.Solid)
        {
            _state[node] = same;
            _child[node] = -1;
            var tail = _state.Count - first;
            _child.RemoveRange(first, tail);
            _state.RemoveRange(first, tail);
        }
    }

    // Тело перса с ногами где угодно в кубе (центр, половина стороны) и тело модели с запасом Gap: −1 — не задевает ни при каких ногах
    // в кубе, 1 — задевает при любых, 0 — бывает по-разному (как ConvexBrush.Overlap)
    private static int Touch(ConvexBrush b, float x, float h, float y, float half)
        => b.Overlap(x, h + BodyHeight / 2, y, half + BodyHalf, half + BodyHeight / 2, Gap);

    // Наименьшая и наибольшая высота земли над квадратами 2^k м: по узлам каждого метра (рельеф — сетка 2 м, между узлами — ровно)
    private sealed class GroundPyramid
    {
        private readonly float[][] _min, _max;

        public GroundPyramid(float minX, float minY, Func<float, float, float?> ground)
        {
            var levels = 0;
            while (1 << levels < Side)
                levels++;
            _min = new float[levels + 1][];
            _max = new float[levels + 1][];
            const int n = Side + 1;
            var samples = new float[n * n];
            for (var i = 0; i < n; i++)
                for (var j = 0; j < n; j++)
                    samples[i * n + j] = ground(minX + i, minY + j) ?? float.NegativeInfinity;
            _min[0] = new float[Side * Side];
            _max[0] = new float[Side * Side];
            for (var i = 0; i < Side; i++)
                for (var j = 0; j < Side; j++)
                {
                    float a = samples[i * n + j], b = samples[(i + 1) * n + j], c = samples[i * n + j + 1], d = samples[(i + 1) * n + j + 1];
                    _min[0][i * Side + j] = Math.Min(Math.Min(a, b), Math.Min(c, d));
                    _max[0][i * Side + j] = Math.Max(Math.Max(a, b), Math.Max(c, d));
                }
            for (var k = 1; k <= levels; k++)
            {
                int side = Side >> k, below = side * 2;
                _min[k] = new float[side * side];
                _max[k] = new float[side * side];
                for (var i = 0; i < side; i++)
                    for (var j = 0; j < side; j++)
                    {
                        int a = 2 * i * below + 2 * j, b = a + 1, c = a + below, d = c + 1;
                        _min[k][i * side + j] = Math.Min(Math.Min(_min[k - 1][a], _min[k - 1][b]), Math.Min(_min[k - 1][c], _min[k - 1][d]));
                        _max[k][i * side + j] = Math.Max(Math.Max(_max[k - 1][a], _max[k - 1][b]), Math.Max(_max[k - 1][c], _max[k - 1][d]));
                    }
            }
        }

        public (float Min, float Max) Range(int ix, int iy, int size)
        {
            var k = 0;
            while (1 << k < size)
                k++;
            var side = Side >> k;
            var at = (ix >> k) * side + (iy >> k);
            return (_min[k][at], _max[k][at]);
        }

        public float Max(int ix, int iy) => _max[0][ix * Side + iy];
    }
}
