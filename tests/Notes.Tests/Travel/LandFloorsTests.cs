using System;
using System.Linq;
using System.Threading.Tasks;
using Notes.Core.GameFiles;
using Notes.Core.Profiles;
using Notes.Core.Travel;
using Xunit;
using static Notes.Tests.Travel.Bricks;

namespace Notes.Tests.Travel;

// Полы, опора, этаж и где встать — на своих телах (замеры 06.12, Comeback 1.3.6, Город Драконов) и на файлах клиента
public class LandFloorsTests
{
    private static readonly float Up = float.PositiveInfinity;

    [Fact]
    public void PlateOnGroundIsOneFloorOnTop()
    {
        var land = Flat(0, Box(0, 0, -0.5f, 10, 10, 1.6f));

        var floor = Assert.Single(land.Floors(5, 5));
        Assert.Equal(new Floor(1.6f, FloorKind.Model, 0, Up), floor);
        Assert.True(floor.Standable);
        Assert.Equal(new Floor(0, FloorKind.Ground, 0, Up), Assert.Single(land.Floors(20, 5)));
    }

    [Fact]
    public void RampFloorHasSlopeOfItsTop()
    {
        // 28°, как пандус к площадке 1,4 м в Городе Драконов
        var land = Flat(0, Ramp(0, 0, -1, 4, 2, 0, 4 * Slope(28)));

        var floor = Assert.Single(land.Floors(2, 1));
        Assert.Equal(FloorKind.Model, floor.Kind);
        Assert.Equal(2 * Slope(28), floor.Height, 3);
        Assert.Equal(28, floor.Slope, 1);
        Assert.True(floor.Standable);
    }

    [Fact]
    public void SteepTopIsNoPlaceToStand()
    {
        // Скос 70° (ребро тела): пол в списке есть, но стоять на нём нельзя
        var floor = Assert.Single(Flat(0, Ramp(0, 0, -1, 2, 2, 0, 2 * Slope(70))).Floors(1, 1));
        Assert.Equal(70, floor.Slope, 1);
        Assert.False(floor.Standable);
    }

    [Fact]
    public void BridgeOverRoadGivesTwoFloors()
    {
        var land = Flat(0, Box(0, 0, 3, 10, 4, 3.5f));

        var floors = land.Floors(5, 2);
        Assert.Equal(new[] { 0f, 3.5f }, floors.Select(f => f.Height));
        Assert.Equal(3, floors[0].Clearance, 3);
        Assert.All(floors, f => Assert.True(f.Standable));
    }

    [Fact]
    public void BodyBelowGroundIsNoFloor()
    {
        Assert.Equal(new Floor(1, FloorKind.Ground, 0, Up), Assert.Single(Flat(1, Box(0, 0, -2, 10, 10, 0.5f)).Floors(5, 5)));
    }

    [Fact]
    public void RampStartingBelowGroundIsGroundUntilItRises()
    {
        // Начало пандуса в земле (как 219,05 при рельефе 219,61): ниже рельефа — пол рельеф, выше — верх пандуса
        var land = Flat(1, Ramp(0, 0, 0, 4, 2, 0, 2));

        Assert.Equal(new[] { (1f, FloorKind.Ground) }, land.Floors(1, 1).Select(f => (f.Height, f.Kind)));
        Assert.Equal(new[] { (1.5f, FloorKind.Model) }, land.Floors(3, 1).Select(f => (f.Height, f.Kind)));
    }

    [Fact]
    public void StackOfBodiesIsOneSolid()
    {
        // Стена на плите (между ними щель 5 мм — всё равно одно целое): под стеной пола нет, только её верх
        var land = Flat(0, Box(0, 0, 0, 10, 10, 1), Box(4, 0, 1.005f, 6, 10, 5));

        Assert.Equal(new[] { 5f }, land.Floors(5, 5).Select(f => f.Height));
        Assert.Equal(new[] { 1f }, land.Floors(2, 5).Select(f => f.Height));
        // Стопка с зазором 0,5 м — два тела: пол на нижнем есть, но над ним 0,5 м — не встать
        var gap = Flat(0, Box(0, 0, 0, 10, 10, 1), Box(0, 0, 1.5f, 10, 10, 3)).Floors(5, 5);
        Assert.Equal(new[] { 1f, 3f }, gap.Select(f => f.Height));
        Assert.False(gap[0].Standable);
    }

    [Fact]
    public void LowCeilingIsNoPlaceToStand()
    {
        // Стол: под ним 1 м — не встать, на нём — можно; навес в 1,5 м над плитой — на плите под ним не встать
        var land = Flat(0, Box(0, 0, 1, 2, 2, 1.1f), Box(10, 0, 0, 14, 4, 0.5f), Box(10, 0, 2, 14, 4, 2.2f));

        var table = land.Floors(1, 1);
        Assert.Equal(new[] { 0f, 1.1f }, table.Select(f => f.Height));
        Assert.False(table[0].Standable);
        Assert.True(table[1].Standable);
        Assert.Equal(1.1f, land.Support(1, 1, 1.1f)?.Height);
        Assert.Null(land.Support(1, 1, 0));

        var plate = land.Floors(12, 2);
        Assert.Equal(1.5f, plate[0].Clearance, 3);
        Assert.False(plate[0].Standable);
        Assert.True(plate[1].Standable);
    }

    [Fact]
    public void TreeIsNeverFloorNorCeilingButBlocks()
    {
        // Ствол и крона над землёй: полов — только рельеф, потолка над ним нет; тело перса в ствол упирается
        var land = Flat(0, Box(0, 0, 0, 2, 2, 5, BrushKind.Tree), Box(0, 0, 1, 2, 2, 1.5f, BrushKind.Tree));

        Assert.Equal(new Floor(0, FloorKind.Ground, 0, Up), Assert.Single(land.Floors(1, 1)));
        Assert.True(land.Blocked(1, 1, 0));
        Assert.Null(land.Footing(1, 1, 0));
        Assert.Equal(0f, land.Footing(5, 1, 0));
    }

    [Fact]
    public void WireIsNoFloorButBlocksBelowIt()
    {
        Assert.True(Rope(2).Wire);
        // Трос у земли — не пол: в столбе над ним только рельеф
        Assert.All(Flat(0, Rope(0.3f)).Floors(5, 0), f => Assert.Equal(FloorKind.Ground, f.Kind));
        // Трос на 2,2 м — выше роста, но игра к нему не пускает; высоко натянутый — не мешает
        Assert.Null(Flat(0, Rope(2.2f)).Footing(5, 0, 0));
        Assert.Equal(0f, Flat(0, Rope(3.5f)).Footing(5, 0, 0));
    }

    [Fact]
    public void GroundSlopeFromNeighbourHeights()
    {
        var land = new Land((x, _) => x * Slope(30), []);
        var floor = Assert.Single(land.Floors(5, 5));
        Assert.Equal(30, floor.Slope, 1);
        Assert.True(floor.Standable);
        Assert.Equal(30, land.Support(5, 5, 5 * Slope(30))!.Value.Slope, 1);
    }

    [Fact]
    public void UnknownGroundHasNoFloors()
    {
        var land = new Land((_, _) => null, [Box(0, 0, 0, 10, 10, 1)]);
        Assert.Null(land.GroundAt(5, 5));
        // Тело есть, а рельефа нет — его верх всё равно пол
        Assert.Equal(new[] { 1f }, land.Floors(5, 5).Select(f => f.Height));
        Assert.Empty(land.Floors(20, 5));
        Assert.Null(land.WaterDepth(20, 5));
    }

    [Fact]
    public void SupportHoldsOnStepsWithGaps()
    {
        // Ступени шириной 0,5 м с зазорами 0,5 м: центр над зазором — перс всё равно на ступени, а не на земле
        var land = Flat(0, Box(0, 0, 0, 0.5f, 4, 1), Box(1, 0, 0, 1.5f, 4, 1), Box(2, 0, 0, 2.5f, 4, 1.3f));

        Assert.Equal(new[] { 0f }, land.Floors(0.75f, 2).Select(f => f.Height));
        Assert.Equal(1f, land.Support(0.75f, 2, 1)?.Height);
        // Над следующим зазором — уже выше на 0,3 (в пределах шага)
        Assert.Equal(1.3f, land.Support(1.75f, 2, 1)?.Height);
        // С земли в зазоре — ступень выше шага не достать: на земле
        Assert.Equal(0f, land.Support(0.75f, 2, 0)?.Height);
    }

    [Fact]
    public void SupportHoldsAtPlateEdge()
    {
        var land = Flat(0, Box(0, 0, 0, 10, 10, 1.4f));

        Assert.Equal(1.4f, land.Support(10.3f, 5, 1.4f)?.Height);
        Assert.Equal(new Floor(0, FloorKind.Ground, 0, Up), land.Support(10.6f, 5, 1.4f));
    }

    [Fact]
    public void SupportStepsOnlyOnLowLedge()
    {
        // С земли у края уступа: 0,5 м — уже на нём, 0,7 м — нет (стена)
        Assert.Equal(0.5f, Flat(0, Box(10, 0, 0, 20, 10, 0.5f)).Support(9.8f, 5, 0)?.Height);
        Assert.Equal(0f, Flat(0, Box(10, 0, 0, 20, 10, 0.7f)).Support(9.8f, 5, 0)?.Height);
        // Ниже ног — любой: со спины уступа — вниз
        Assert.Equal(0.7f, Flat(0, Box(10, 0, 0, 20, 10, 0.7f)).Support(15, 5, 3)?.Height);
    }

    [Fact]
    public void SupportNoneInsideWall()
    {
        Assert.Null(Flat(0, Box(0, 0, -1, 10, 10, 5)).Support(5, 5, 0));
    }

    [Fact]
    public void FloorNearAndGoalFloorPickTheStorey()
    {
        // Мост над дорогой: настил 3,5, под ним 3 м
        var bridge = Flat(0, Box(0, 0, 3, 10, 4, 3.5f));
        Assert.Equal(3.5f, bridge.FloorNear(5, 2, 2.5f)?.Height);
        Assert.Equal(0f, bridge.FloorNear(5, 2, 1)?.Height);
        Assert.Equal(0f, bridge.GoalFloor(5, 2, 0)?.Height);
        Assert.Equal(0f, bridge.GoalFloor(5, 2, 2)?.Height);     // на 1,5 м под настилом — дорога
        Assert.Equal(3.5f, bridge.GoalFloor(5, 2, 3)?.Height);   // на 0,5 м под настилом — настил (цель с запасом вниз)

        // Плита 1,4 м: цель на 0,6 м ниже верха — на плите; высота по рельефу внутри плиты — ближайший пол, её верх
        var plate = Flat(0, Box(0, 0, -1, 10, 10, 1.4f));
        Assert.Equal(1.4f, plate.GoalFloor(5, 5, 0.8f)?.Height);
        Assert.Equal(1.4f, plate.GoalFloor(5, 5, 0)?.Height);
        Assert.Equal(0f, plate.GoalFloor(15, 5, 0.8f)?.Height);
    }

    [Fact]
    public void FootingAtHeight()
    {
        var land = Flat(0, Box(0, 0, -1, 10, 10, 1.4f));

        Assert.Equal(1.4f, land.Footing(5, 5, 1.4f)); // на плите
        Assert.Null(land.Footing(5, 5, 0));            // под плитой — внутри тела
        Assert.Equal(0f, land.Footing(15, 5, 0));      // рядом на земле
        Assert.Equal(0f, land.Footing(15, 5, 1.4f));   // с высоты плиты — сходим вниз
        Assert.Null(land.Footing(10.3f, 5, 0));        // вплотную к плите — тело мешает
        Assert.Equal(1.4f, land.FootingNear(5, 5, 0)); // на этаже, ближайшем к высоте, — плита

        // Под мостом и на нём — свой этаж
        var bridge = Flat(0, Box(0, 0, 3, 10, 4, 3.5f));
        Assert.Equal(0f, bridge.FootingNear(5, 2, 0.2f));
        Assert.Equal(3.5f, bridge.FootingNear(5, 2, 3.4f));
    }

    [Fact]
    public void FootingOnlyOnDryGentleFreeGround()
    {
        // Ровно на высоте 3; камень у (0; 10); склон 70° при y < −10; вода при x > 10
        var land = new Land((_, y) => y < -10 ? 3 + (-10 - y) * Slope(70) : 3, [Box(-2, 8, 0, 2, 12, 6)], Pool(10, -50, 100, 5));
        Assert.Equal(3f, land.Footing(0, 0, 3));
        Assert.Null(land.Footing(0, 10, 3));   // в камне
        Assert.Null(land.Footing(0, -20, 30.5f)); // круче предела — не устоять
        Assert.Null(land.Footing(20, 0, 3));   // в воде
    }

    [Fact]
    public void SameAnswersFromManyThreads()
    {
        // Пандус 0 → 10 на 40 м: верх при x — x / 4; над ним крыша 12…12,5
        var land = Flat(0, Ramp(0, 0, -1, 40, 40, 0, 10), Box(0, 0, 12, 40, 40, 12.5f));

        Parallel.For(0, 8, _ =>
        {
            for (var round = 0; round < 3; round++)
                for (var i = 0; i < 160; i++)
                {
                    var got = land.Floors(i * 0.25f, 20);
                    Assert.Equal(2, got.Count);
                    Assert.InRange(got[0].Height, i / 16f - 1e-3f, i / 16f + 1e-3f);
                    Assert.Equal(12.5f, got[1].Height);
                }
        });
    }

    // Город Драконов (1.3.6): площадка 1,4 м, на неё с востока пандус
    [Fact]
    public void RealClient136PlateAndRamp()
    {
        var land = RealLand("comeback136", "NOTES_COMEBACK136_DIR");

        Assert.Equal((221f, FloorKind.Model), Top(land, 1724, 1103));
        Assert.Equal(219.61f, land.GroundAt(1724, 1103)!.Value, 2);
        var ramp = Assert.Single(land.Floors(1729, 1103), f => f.Standable);
        Assert.Equal(FloorKind.Model, ramp.Kind);
        Assert.InRange(ramp.Slope, 26, 31);
        Assert.InRange(ramp.Height, 219.61f, 221f);
    }

    // Плита 1.4.6: верх 221,20 над рельефом 219,61
    [Fact]
    public void RealClient146Plate()
    {
        Assert.Equal((221.2f, FloorKind.Model), Top(RealLand("comeback146", "NOTES_COMEBACK146_DIR"), 1698, 997));
    }

    // Лодка у причала 1.3.6 (настил над водой, с берегом не связан): 218,04…218,54, вода 216,00 — на ней суша, по рельефу «в воде» на 12 м
    [Fact]
    public void RealClient136BoatOverWater()
    {
        var land = RealLand("comeback136", "NOTES_COMEBACK136_DIR");

        Assert.Equal(216f, land.WaterSurface(1794.5f, 1090)!.Value, 1);
        Assert.Equal(0f, land.WaterDepth(1794.5f, 1090, 218.54f));
        Assert.True(land.WaterDepth(1794.5f, 1090) > 5);
        Assert.InRange(land.GoalFloor(1794.5f, 1090, 218)!.Value.Height, 218.04f, 218.6f);
    }

    // Столб — микросекунды: город 200 × 200 м (Город Драконов 1.3.6), квадрат уже прочитан
    [Fact]
    public void RealClient136ColumnIsFast()
    {
        var land = RealLand("comeback136", "NOTES_COMEBACK136_DIR");
        foreach (var (x, y) in new[] { (1624f, 1003f), (1824f, 1003f), (1624f, 1203f), (1824f, 1203f) })
            land.Floors(x, y);

        var clock = System.Diagnostics.Stopwatch.StartNew();
        var columns = 0;
        for (var x = 1624f; x < 1824; x += 1)
            for (var y = 1003f; y < 1203; y += 1, columns++)
                land.Floors(x, y);
        var column = clock.Elapsed.TotalMilliseconds * 1000 / columns;

        clock.Restart();
        for (var x = 1624f; x < 1824; x += 2)
            for (var y = 1003f; y < 1203; y += 2)
                land.Support(x, y, land.GroundAt(x, y)!.Value);
        var support = clock.Elapsed.TotalMilliseconds * 1000 / (columns / 4);
        // Замер 09.12: столб 0,7–1,0 мкс, опора ~4 мкс; предел — в 10 раз выше (тесты идут параллельно)
        Assert.True(column < 10 && support < 50, $"столб {column:0.00} мкс, опора {support:0.00} мкс");
    }

    private static (float, FloorKind) Top(Land land, float x, float y)
    {
        var floor = Assert.Single(land.Floors(x, y), f => f.Standable);
        return ((float)Math.Round(floor.Height, 2), floor.Kind);
    }

    internal static Land RealLand(string server, string variable) => RealLand(server, variable, out _);

    internal static Land RealLand(string server, string variable, out MapFiles files)
    {
        var directory = Environment.GetEnvironmentVariable(variable);
        Assert.SkipUnless(System.IO.Directory.Exists(directory), $"Не задана {variable} — папка element клиента {server}");
        var format = new ProfileCatalog().Load(server).Data.GameFiles.Pck;
        var map = MapFiles.Open(directory!, GuidePoints.MainWorld, format, out var problem);
        Assert.True(map is not null, problem);
        files = map!;
        return new Land(files);
    }
}
