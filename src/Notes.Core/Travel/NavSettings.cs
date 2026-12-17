using System;
using Newtonsoft.Json;

namespace Notes.Core.Travel;

/// <summary>
/// Параметры постройки навсетки. Пишутся в каждую часть склада: часть, построенная с другими, считается непостроенной.
/// Перс — замеры в игре (код-старого-пути.md, раздел 2); что ещё решит опыт — помечено.
/// </summary>
public sealed record NavSettings
{
    /// <summary>Клетка по земле, м. Кусок и квадрат делятся на неё нацело.</summary>
    public float Cell { get; init; } = 0.25f;

    /// <summary>Шаг по высоте, м: слой TileCache держит высоту байтом — 255 шагов (25,5 м при 0,1).</summary>
    public float CellHeight { get; init; } = 0.1f;

    /// <summary>Кусок (тайл), м: делит квадрат 1024 м нацело — куски соседних квадратов совпадают и сшиваются.</summary>
    public float TileSize { get; init; } = 32;

    /// <summary>Часть квадрата, м: квадрат строится частями, ближние к персу — первыми; готовность — по частям.</summary>
    public float PartSize { get; init; } = 256;

    /// <summary>
    /// Рост перса, м: рост самого высокого (оборотень-мужчина) — берём для всех, как полуширину (<see cref="HostBody.Height"/>).
    /// Замер «под настилом 1,8 проходит, 1,7 упирается» — обычный перс.
    /// </summary>
    public float AgentHeight { get; init; } = HostBody.Height;

    /// <summary>Ступенька, м: отвесный уступ 0,59 берёт, 0,68 — нет.</summary>
    public float AgentClimb { get; init; } = 0.6f;

    /// <summary>
    /// Полуширина коробки перса, м. Сервер принимает шаг, если коробка перса в точке шага (стороны — по осям мира, от ног вверх)
    /// не задевает ни одного тела, иначе откидывает назад. Коробка — по классу и полу: у мужчины-оборотня самая большая, 0,5 × 1,24 м
    /// (1,24 — высота этой коробки проверки шага, она ниже перса; рост перса — <see cref="AgentHeight"/>);
    /// берём её для всех — пройдут все. Запас от стен — квадратом этой полуширины, NPC — коробками.
    /// </summary>
    public float AgentHalfWidth { get; init; } = 0.5f;

    /// <summary>
    /// Запас за коробкой перса, м: край сетки — не ближе полуширины + запаса от тел, коробки NPC — шире на него. Без запаса перс,
    /// чуть сошедший с линии пути, задевает тело (застревание у бревна 09.12).
    /// </summary>
    public float Clearance { get; init; } = 0.25f;

    /// <summary>Предел склона рельефа, градусы: 59° проходит, 64–67° — встаёт; 55 — запас.</summary>
    public float TerrainSlope { get; init; } = 55;

    /// <summary>Предел склона верха модели, градусы: грань 47° забежал, 60° упёрся — между ними не мерили, опыт решит 47 или 55.</summary>
    public float ModelSlope { get; init; } = 55;

    /// <summary>Полоса «запас от стен» за коробкой перса, м (<see cref="NavArea.WallBand"/>) — ширину решит опыт у деревьев.</summary>
    public float WallBand { get; init; } = 0.4f;

    /// <summary>Вода мельче этого — суша, м: у кромки файлы рельефа и воды расходятся на сантиметры.</summary>
    public float ShallowWater { get; init; } = 0.1f;

    /// <summary>
    /// Брод: вода мельче этого, но не мельче <see cref="ShallowWater"/>, м. Перс идёт по дну до глубины плавания
    /// (<see cref="GroundDrive.SwimBelow"/> 1,4 м) — порог ниже неё с запасом: у кромки файлы рельефа и воды расходятся, а у самой
    /// глубины плавания перс то идёт, то всплывает. Пол брода — дно (и верх тел на нём), вид пола — суша; глубже — пол на
    /// поверхности воды (<see cref="NavArea.Water"/>).
    /// </summary>
    public float FordDepth { get; init; } = Ford;

    /// <summary>Значение <see cref="FordDepth"/> по умолчанию (оно нужно и водителю, и поиску переходов), м.</summary>
    public const float Ford = 1.2f;

    // Перевод в клетки: 0,6 / 0,1 во float — 5,9999, без запаса ступенька стала бы 0,5
    private const float Eps = 1e-3f;

    [JsonIgnore] public int TileCells => (int)Math.Round(TileSize / Cell);
    [JsonIgnore] public int WalkableHeightCells => (int)Math.Ceiling(AgentHeight / CellHeight - Eps);
    [JsonIgnore] public int WalkableClimbCells => (int)Math.Floor(AgentClimb / CellHeight + Eps);
    /// <summary>
    /// Запас от стен, клеток: полуширина коробки с запасом и ещё клетка — сама клетка тела (край сетки — по границам клеток, тело
    /// может занимать клетку не целиком).
    /// </summary>
    [JsonIgnore] public int RadiusCells => (int)Math.Ceiling((AgentHalfWidth + Clearance) / Cell - Eps) + 1;

    /// <summary>
    /// Эрозия вместе с полосой у стен, клеток. Полоса — не уже двух клеток: в одну клетку на косых краях она рвётся на клетки,
    /// касающиеся углами, и TileCache заводит по области на каждую строку — в городе 1.4.6 больше 255 областей на слой, кусок
    /// не строится (замер 09.12: полоса в 1 клетку — до 226 областей и 4 слоя сверх предела, в 2 — до 45).
    /// </summary>
    [JsonIgnore]
    public int BandCells => WallBand <= 0 ? RadiusCells : Math.Max(RadiusCells + 2, (int)Math.Ceiling((AgentHalfWidth + WallBand) / Cell - Eps));

    /// <summary>
    /// Полоса геометрии вокруг куска, клеток: эрозия с полосой у края куска должна видеть тела соседнего — иначе на стыке
    /// разметка разойдётся.
    /// </summary>
    [JsonIgnore] public int BorderCells => 3 + BandCells;

    /// <summary>Проверка: кусок, часть и квадрат 1024 м делятся нацело. Ошибка — текст, иначе null.</summary>
    public string? Problem()
    {
        static bool Divides(float part, float whole) => part > 0 && Math.Abs(whole / part - Math.Round(whole / part)) < 1e-4;
        if (!Divides(Cell, TileSize))
            return $"кусок {TileSize} м не делится на клетку {Cell} м";
        if (!Divides(TileSize, PartSize) || !Divides(PartSize, NavGrid.QuadSize))
            return $"часть {PartSize} м должна делиться на кусок {TileSize} м и делить квадрат {NavGrid.QuadSize} м";
        if (CellHeight <= 0 || AgentHeight <= 0 || AgentClimb < 0 || AgentHalfWidth < 0 || Clearance < 0 || WallBand < 0)
            return "размеры перса и шаг по высоте должны быть положительными";
        return null;
    }

    /// <summary>Строка для файла части и сравнения: совпала — части годятся.</summary>
    public string ToJson() => JsonConvert.SerializeObject(this);
}
