using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Notes.Core.GameFiles;
using Notes.Core.Profiles;
using Notes.Core.World;
using Xunit;

namespace Notes.Tests.GameFiles;

public class GuidePointsTests
{
    // Кусок configs\coord_data.txt Comeback 1.4.6: заголовок, подземелье, мотыль (две точки) и Старейшина Города Оборотней
    private const string CoordData = "ID  worldtag    x   y   z\r\n" +
                                     "a01\ta01\t366.54\t238.66\t-10.75\r\n" +
                                     "1000\tworld\t-1458.20\t247.06\t1325.14\r\n" +
                                     "1000\tworld\t-1537.19\t254.01\t825.00\r\n" +
                                     "1000\ta05\t1.00\t2.00\t3.00\r\n" +
                                     "2206\tworld\t-1537.85\t258.59\t969.71\r\n";

    // Тест на файлах настоящего клиента: папка element — в переменной окружения. Нет переменной — тест пропускается
    private const string ComebackVariable = "NOTES_COMEBACK146_DIR";
    private static readonly string ComebackDirectory = Environment.GetEnvironmentVariable(ComebackVariable) ?? "";
    private const string ClassicVariable = "NOTES_PWCLASSIC136_DIR";
    private static readonly string ClassicDirectory = Environment.GetEnvironmentVariable(ClassicVariable) ?? "";

    // Чёрное железо — ресурс, мотыль — моб: tid у серверов общие
    private const int BlackIron = 3080;
    private const int Moth = 1000;

    private static GuidePoints Points() => GuidePoints.OfMaps(GuidePoints.Parse(CoordData));

    [Fact]
    public void ReadsMainWorldLinesOnly()
    {
        var points = Points();

        Assert.Equal(2, points.Count);
        Assert.Equal(2, points.Of(1000).Count);
        Assert.Equal(new Position(-1537.85f, 258.59f, 969.71f), points.Of(2206)[0]);
    }

    [Fact]
    public void NearestPicksClosestPointOfKind()
    {
        var near = Points().Nearest(1000, new Position(-1530, 250, 900));

        Assert.Equal(new Position(-1537.19f, 254.01f, 825.00f), near);
    }

    [Fact]
    public void UnknownKindHasNoPoints()
    {
        Assert.Empty(Points().Of(3303));
        Assert.Null(Points().Nearest(3303, new Position(0, 0, 0)));
    }

    [Fact]
    public void RealClientKnowsQuestMobsAndNpcs()
    {
        Assert.SkipUnless(Directory.Exists(ComebackDirectory), $"Не задана {ComebackVariable} — папка element клиента Comeback 1.4.6");

        var points = GuidePoints.LoadFromGameDirectory(ComebackDirectory, new ProfileCatalog().Load("comeback146").Data.GameFiles, out var problem, out var fromClient);

        Assert.Null(problem);
        Assert.True(fromClient > 1000);
        // Малая росянка и Малахитовый мотыль — по многу точек; Наставница и Старейшина Города Оборотней — по одной
        Assert.True(points.Of(3303).Count > 5);
        Assert.True(points.Of(1000).Count > 5);
        Assert.Single(points.Of(3518));
        Assert.Single(points.Of(2206));
    }

    [Fact]
    public void WithinFindsAllKindsAroundSortedByDistance()
    {
        var near = Points().Within(new Position(-1530, 250, 960), 150);

        Assert.Equal([2206, 1000], near.Select(e => e.Tid));
        Assert.Equal(new Position(-1537.19f, 254.01f, 825.00f), near[1].Point);
    }

    [Fact]
    public void ClientKindReplacesBuiltInWholeAndOthersStay()
    {
        var builtIn = GuidePoints.Parse(CoordData);
        var client = GuidePoints.Parse("1000\tworld\t5\t6\t7\r\n");

        var points = GuidePoints.Merge(builtIn, client);

        Assert.Equal([new Position(5, 6, 7)], points.Of(1000));
        Assert.Single(points.Of(2206));
    }

    // Волк водится только в «норе» (106): в мире у него одна точка — вход; кабан — и в мире, и у входа
    private const string DungeonData = "6360\tworld\t-303.40\t310.85\t708.19\r\n" +
                                       "6360\ta06\t-200.00\t330.00\t250.00\r\n" +
                                       "6360\ta06\t-210.00\t330.00\t260.00\r\n" +
                                       "7000\tworld\t-300.00\t310.00\t700.00\r\n" +
                                       "7000\tworld\t500.00\t220.00\t500.00\r\n" +
                                       "7000\ta06\t-100.00\t330.00\t100.00\r\n" +
                                       "8000\ta06\t-1.00\t330.00\t1.00\r\n";


    [Fact]
    public void KeepsPointsOfEveryMap()
    {
        var points = GuidePoints.OfMaps(GuidePoints.Parse(CoordData));

        Assert.Equal([new Position(1, 2, 3)], points.Of(1000, "a05"));
        Assert.Equal(2, points.Of(1000).Count);
        Assert.Empty(points.Of(2206, "a05"));
    }

    [Fact]
    public void DungeonMobIsFoundInsideNotAtEntrance()
    {
        var points = GuidePoints.OfMaps(GuidePoints.Parse(DungeonData), GameMapsTests.Sample());

        // Из мира: точка в мире — вход, место волка — в «норе»
        var (map, spots) = points.Find(6360, "world");
        Assert.Equal("a06", map);
        Assert.Equal(2, spots.Count);
        // Внутри — точки этой карты
        Assert.Equal(("a06", 2), (points.Find(6360, "a06").Map, points.Find(6360, "a06").Points.Count));
        // Кабан есть и в мире не у входа — из мира идём к нему в мире, точка у входа не в счёт
        Assert.Equal(("world", new Position(500, 220, 500)), (points.Find(7000, "world").Map, points.Find(7000, "world").Points.Single()));
        // Только в подземелье, в мире точек нет
        Assert.Equal("a06", points.Find(8000, "world").Map);
        // Не знаем вида — мир, пусто
        Assert.Equal(("world", 0), (points.Find(9999, "a06").Map, points.Find(9999, "a06").Points.Count));
    }

    [Fact]
    public void WorldPlaces_WithoutEntrancesToOtherMaps()
    {
        // Места в мире для мастеров и торговцев: точка у двери на карту, где вид водится (мастер Морая у входа в Морай), — не место
        var points = GuidePoints.OfMaps(GuidePoints.Parse(DungeonData), GameMapsTests.Sample());

        Assert.Empty(points.WorldPlaces(6360));
        Assert.Equal([new Position(500, 220, 500)], points.WorldPlaces(7000));
        Assert.Empty(points.WorldPlaces(8000));
    }

    [Fact]
    public void DungeonBehindDungeonIsFoundByItsOwnPoints()
    {
        // Чистилище (123) — только через Земли (121): у вида точка в мире — вход в Земли, точка в Землях — вход в Чистилище,
        // места — в Чистилище; ещё одна случайная точка в другом подземелье (105) — меньше мест, не берём
        var maps = new GameMaps(new Dictionary<int, (string, string)> { [1] = ("world", "Мир"), [121] = ("a21", "Земли"), [123] = ("a23", "Чистилище"), [105] = ("a05", "Пещера") },
        [
            new MapTransfer(121, 1, 0, new Position(-2780, 381, 3074), new Position(2.5f, 2.5f, 2.5f), new Position(760, 183, -482)),
            new MapTransfer(123, 121, 0, new Position(235, 220, 260), new Position(5, 5, 5), new Position(-50, 100, -50)),
            new MapTransfer(105, 1, 0, new Position(30, 220, 4530), new Position(7, 7, 15), default),
        ]);
        var points = GuidePoints.OfMaps(GuidePoints.Parse(
            "9150\tworld\t-2779.8\t381\t3074.5\r\n" +
            "9150\ta21\t235.2\t220\t259.8\r\n" +
            "9150\ta23\t10\t100\t10\r\n" +
            "9150\ta23\t20\t100\t20\r\n" +
            "9150\ta05\t1\t300\t1\r\n"), maps);

        Assert.Equal(("a23", 2), (points.Find(9150, "world").Map, points.Find(9150, "world").Points.Count));
        // Уже в Землях: точка у двери в Чистилище — не место
        Assert.Equal("a23", points.Find(9150, "a21").Map);
        Assert.Equal("a23", points.Find(9150, "a23").Map);
        // Путь — мир → Земли → Чистилище
        Assert.Equal(121, maps.Door(1, 123, new Position(0, 0, 0))?.To);
    }

    [Fact]
    public void DungeonWithItsOwnWorldDoorIsNotTakenForItsNeighbour()
    {
        // Как на 1.4.6: в Чистилище есть и своя дверь из мира, у вида по одной точке в Землях (в двери в Чистилище) и в Чистилище —
        // Земли не место: иначе бот идёт в Земли и заходит в дверь Чистилища незаказанно
        var maps = new GameMaps(new Dictionary<int, (string, string)> { [1] = ("world", "Мир"), [121] = ("a21", "Земли"), [123] = ("a23", "Чистилище") },
        [
            new MapTransfer(121, 1, 0, new Position(-2780, 381, 3074), new Position(2.5f, 2.5f, 2.5f), new Position(760, 183, -482)),
            new MapTransfer(123, 121, 0, new Position(235, 220, 260), new Position(4, 4, 4), new Position(-50, 100, -50)),
            new MapTransfer(123, 1, 0, new Position(-2742, 381, 3135), new Position(2.5f, 2.5f, 2.5f), new Position(-50, 100, -50)),
            new MapTransfer(1, 123, 0, new Position(329, 100, -276), new Position(5, 5, 5), new Position(-2700, 381, 3100)),
        ]);
        var points = GuidePoints.OfMaps(GuidePoints.Parse(
            "9314\tworld\t-2779.8\t381\t3074.5\r\n" +
            "9314\ta21\t235.2\t220\t259.8\r\n" +
            "9314\ta23\t339.5\t100\t-114.9\r\n"), maps);

        Assert.Equal("a23", points.Find(9314, "world").Map);
        Assert.Equal("a23", points.Find(9314, "a21").Map);
        Assert.Equal(("a23", 1), (points.Find(9314, "a23").Map, points.Find(9314, "a23").Points.Count));
    }

    [Fact]
    public void MobStandingOutsideNearEntranceIsInWorld()
    {
        // Как «Заколдованный скелет»: общая точка входа — в двери, своя — в 28 м от края ящика (±10 м), остальные — в подземелье
        var points = GuidePoints.OfMaps(GuidePoints.Parse(DungeonData + "1636\tworld\t-303.40\t310.85\t708.19\r\n" +
            "1636\tworld\t-265.40\t300.00\t708.19\r\n1636\ta06\t-200.00\t330.00\t250.00\r\n1636\ta06\t-210.00\t330.00\t250.00\r\n"), GameMapsTests.Sample());

        Assert.Equal([new Position(-265.40f, 300, 708.19f)], points.WorldPlaces(1636));
        Assert.Equal("a06", points.Find(1636, "a06").Map);
    }

    // Обитатели кургана (108): в мире у всех одна точка — вход, прямой двери в курган из мира нет
    private static string Barrow(int kinds) => string.Concat(Enumerable.Range(8240, kinds).Select(tid =>
        $"{tid}\tworld\t1673.29\t244.04\t1932.46\r\n{tid}\ta08\t-{tid - 8000}.00\t355.61\t89.29\r\n"));

    private static readonly Dictionary<int, (string, string)> BarrowMaps = new() { [1] = ("world", "Мир"), [102] = ("a02", "Могильник"), [108] = ("a08", "Курган") };

    [Fact]
    public void PointSharedByDungeonDwellersIsEntrance_DoorLeadsToMapOnTheWay()
    {
        // Как на 1.4.6: точка — у двери в Могильник, а живут в кургане за ним. 9000 — свой моб мира, случайно на той же точке
        var points = GuidePoints.OfMaps(GuidePoints.Parse(Barrow(12) + "9000\tworld\t1673.29\t244.04\t1932.46\r\n"), new GameMaps(BarrowMaps,
        [
            new MapTransfer(102, 1, 0, new Position(1669, 242, 1935), new Position(3.5f, 7.5f, 3.5f), new Position(44, 219, -284)),
            new MapTransfer(108, 102, 0, new Position(75, 223, -21), new Position(5, 5, 5), new Position(-25, 333, -71)),
        ]));

        Assert.Equal(("a08", 1), (points.Find(8245, "world").Map, points.Find(8245, "world").Points.Count));
        Assert.Empty(points.WorldPlaces(8245));
        Assert.Equal("world", points.Find(9000, "world").Map);
    }

    [Fact]
    public void PointSharedByDungeonDwellersIsEntrance_WithoutAnyDoor()
    {
        // Пускает NPC: дверей туда нет
        Assert.Equal("a08", GuidePoints.OfMaps(GuidePoints.Parse(Barrow(12)), new GameMaps(BarrowMaps, [])).Find(8245, "world").Map);
        // Карты в этом клиенте нет — точка остаётся местом
        Assert.Equal("world", GuidePoints.OfMaps(GuidePoints.Parse(Barrow(12))).Find(8245, "world").Map);
    }

    [Fact]
    public void PointSharedByFewKindsStaysPlace()
    {
        // Ресурсы и звери рядом на одном месте мира, которые есть и в подземелье, — обычное место
        Assert.Equal("world", GuidePoints.OfMaps(GuidePoints.Parse(Barrow(6)), new GameMaps(BarrowMaps, [])).Find(8245, "world").Map);
    }

    [Fact]
    public void RealClientDwellersOfFarDungeonsAreNotInWorld()
    {
        Assert.SkipUnless(Directory.Exists(ComebackDirectory), $"Не задана {ComebackVariable} — папка element клиента Comeback 1.4.6");

        var points = GuidePoints.LoadFromGameDirectory(ComebackDirectory, new ProfileCatalog().Load("comeback146").Data.GameFiles, out _, out _);

        // Призрак в синем — «Зеленый курган» за «Могильником героя»; Воин Эола — «Лабиринт времени», дверь в 150 м от точки
        Assert.Equal("a08", points.Find(8245, "world").Map);
        Assert.Equal("a33", points.Find(20500, "world").Map);
        // «Заколдованный скелет» стоит снаружи, у входа в «Могильник героя»
        Assert.Equal("world", points.Find(1636, "world").Map);
        // Бабочки и ресурсы, которые есть и в мире, и в Землях, — в мире
        Assert.Equal("world", points.Find(3094, "world").Map);
        Assert.Equal("world", points.Find(BlackIron, "world").Map);
    }

    [Fact]
    public void WithoutMapsEntrancePointStaysWorldPlace()
    {
        // Ящиков не знаем — точка мира остаётся местом (как было)
        var points = GuidePoints.OfMaps(GuidePoints.Parse(DungeonData));

        Assert.Equal("world", points.Find(6360, "world").Map);
    }

    [Fact]
    public void NoClientFileGivesBuiltInOnly()
    {
        var points = GuidePoints.LoadFromGameDirectory(Path.GetTempPath(), new ProfileCatalog().Load("pwclassic136").Data.GameFiles,
            out var problem, out var fromClient);

        Assert.NotNull(problem);
        Assert.Equal(0, fromClient);
        Assert.Equal(GuidePoints.BuiltIn.Count, points.Count);
    }

    [Fact]
    public void BuiltInKnowsResourcesMobsAndNpcs()
    {
        var points = GuidePoints.BuiltIn;

        Assert.Equal(90, points.Of(BlackIron).Count);
        Assert.Equal(22, points.Of(Moth).Count);
        Assert.Single(points.Of(2206));
    }

    [Fact]
    public void PwClassicTakesOwnPointsFromConfigs2()
    {
        Assert.SkipUnless(Directory.Exists(ClassicDirectory), $"Не задана {ClassicVariable} — папка element клиента PW Classic");

        var points = GuidePoints.LoadFromGameDirectory(ClassicDirectory, new ProfileCatalog().Load("pwclassic136").Data.GameFiles,
            out var problem, out var fromClient);

        Assert.Null(problem);
        Assert.True(fromClient > 1000);
        // В configs2.pck PW Classic у ресурса по несколько точек на место (во вшитом — одна): берётся клиент
        Assert.True(points.Of(BlackIron).Count > GuidePoints.BuiltIn.Of(BlackIron).Count);
        Assert.True(points.Of(Moth).Count > GuidePoints.BuiltIn.Of(Moth).Count);
    }
}
