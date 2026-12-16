using System;
using System.Linq;
using Notes.Core.Travel;
using Notes.Core.World;
using Xunit;
using static Notes.Tests.Travel.Bricks;

namespace Notes.Tests.Travel;

// Вода и суша: глубина от пола под ногами, вода рядом, ближайшая суша
public class LandWaterTests
{
    // Настил над водой, как лодка у (1794,5; 1090) на 1.3.6: дно 204, вода 216, настил 218,24…218,74 (x 0…10, y 0…4); в игре просвет лодки 2,04 м, под рост 2,1 поднят до 2,24
    private static Land BridgeOverWater(float low = 218.24f, float high = 218.74f)
        => new((_, _) => 204, [Box(0, 0, low, 10, 4, high)], Pool(-50, -50, 100, 216));

    [Fact]
    public void WaterSurfaceIsFloorAndBridgeAboveIt()
    {
        var land = BridgeOverWater();

        Assert.Equal(new Floor(216, FloorKind.Water, 0, float.PositiveInfinity), Assert.Single(land.Floors(20, 2)));
        var under = land.Floors(5, 2);
        Assert.Equal(new[] { (216f, FloorKind.Water), (218.74f, FloorKind.Model) }, under.Select(f => (f.Height, f.Kind)));
        Assert.Equal(2.24f, under[0].Clearance, 3);

        // С моста — мост; из-под воды рядом с мостом и под ним (просвет 2,24 м — выше роста) — поверхность: всплывает
        Assert.Equal(218.74f, land.Support(5, 2, 218.74f)?.Height);
        Assert.Equal(FloorKind.Water, land.Support(20, 2, 210)?.Kind);
        Assert.Equal(FloorKind.Water, land.Support(5, 2, 210)?.Kind);

        // Под мостом ниже роста (просвет 1,5 м) — не всплыть
        var low = BridgeOverWater(217.5f, 218);
        Assert.False(low.Floors(5, 2)[0].Standable);
        Assert.Null(low.Support(5, 2, 210));
    }

    [Fact]
    public void DepthIsFromFloorUnderFeet()
    {
        var land = BridgeOverWater();

        Assert.Equal(216f, land.WaterSurface(5, 2));
        Assert.Equal(0f, land.WaterDepth(5, 2, 218.74f));  // на мосту — суша
        Assert.Equal(12f, land.WaterDepth(5, 2, 210));     // под мостом — вода
        Assert.Equal(12f, land.WaterDepth(5, 2));          // без высоты — от рельефа
        Assert.Equal(12f, land.WaterDepth(20, 2, 218.74f)); // мимо моста с его высоты — сядем в воду
        Assert.False(land.InWater(5, 2, 218.74f));
        Assert.True(land.InWater(5, 2, 210));
        Assert.True(land.InWater(20, 2, 216));
    }

    [Fact]
    public void ShallowWaterIsDryLand()
    {
        // Мельче 0,1 м — суша: у кромки рельеф и вода расходятся на сантиметры
        var shallow = new Land((_, _) => 0, [], Pool(-5, -5, 10, 0.05f));
        Assert.Equal(0f, shallow.WaterDepth(0, 0));
        Assert.Equal(FloorKind.Ground, Assert.Single(shallow.Floors(0, 0)).Kind);
        Assert.Equal(0f, shallow.Footing(0, 0, 0));

        var knee = new Land((_, _) => 0, [], Pool(-5, -5, 10, 0.5f));
        Assert.Equal(0.5f, knee.WaterDepth(0, 0));
        Assert.Equal(FloorKind.Water, Assert.Single(knee.Floors(0, 0)).Kind);
        Assert.Null(knee.Footing(0, 0, 0));
        Assert.Equal(0f, knee.WaterDepth(20, 0));
    }

    [Fact]
    public void WaterWithinRadius()
    {
        var land = BridgeOverWater();

        // Посреди моста: в 1,5 м — настил, в 3 м — вода с боков
        Assert.False(land.WaterWithin(5, 2, 1.5f, 218.74f));
        Assert.True(land.WaterWithin(5, 2, 3, 218.74f));
        // Без высоты — вода под самой точкой
        Assert.True(land.WaterWithin(5, 2, 1.5f));

        // Берег пруда при x = 10: в 4 м от него воды нет, в 6 м — есть; рельефа не знаем — не знаем
        var pond = new Land((x, _) => x > 10 ? -2 : 0, [], Pool(10, -50, 100, 0));
        Assert.False(pond.WaterWithin(5, 0, 4));
        Assert.True(pond.WaterWithin(5, 0, 6));
        Assert.Null(new Land((_, _) => null, []).WaterWithin(5, 0, 6));
    }

    [Fact]
    public void NearestDryLand()
    {
        // Озеро 56 × 56 м вокруг (0; 0), берег — на высоте поверхности
        var lake = new Land((x, y) => Math.Abs(x) < 28 && Math.Abs(y) < 28 ? -5 : 0, [], Pool(-28, -28, 56, 0));
        var from = new Position(0, 3, 0);

        // Суша — и воды ближе 5 м нет: кольцо 35 м, первое направление (восток); высота — как у начала
        Assert.Equal(new Position(35, 3, 0), lake.NearestDry(from));
        // Без запаса — первое кольцо за берегом
        Assert.Equal(new Position(30, 3, 0), lake.NearestDry(from, clear: 0));
        // С оценкой — лучшее место на кольце (здесь — севернее)
        var north = lake.NearestDry(from, score: (_, y) => y);
        Assert.Equal(0, north!.Value.X, 3);
        Assert.Equal(35, north.Value.Y, 3);
        // Ближе 20 м суши нет
        Assert.Null(lake.NearestDry(from, 20));
    }
}
