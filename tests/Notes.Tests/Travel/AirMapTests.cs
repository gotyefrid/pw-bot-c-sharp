using System;
using System.Collections;
using System.Linq;
using System.Reflection;
using Notes.Core.GameFiles;
using Notes.Core.Travel;
using Xunit;

namespace Notes.Tests.Travel;

public class AirMapTests
{
    // Квадрат от (0; 0), земля ровная на 200, дом 10×10×20 в (100…110; 100…110)
    private static readonly AirMap Map = AirMap.Build(0, 0, (_, _) => 200, [Bricks.Box(100, 100, 200, 110, 110, 220)]);

    [Theory]
    [InlineData(300)]
    [InlineData(700)]
    [InlineData(1500)]
    [InlineData(3000)]
    public void BuiltMapHoldsNoSpareCapacity(int trees)
    {
        // Списки узлов росли удвоением: запас ёмкости (до двух раз) после постройки не держится (было до 2× узлов, стало < 1,12×)
        var rnd = new Random(trees);
        var bodies = Enumerable.Range(0, trees).Select(_ =>
        {
            float x = (float)rnd.NextDouble() * 1000, y = (float)rnd.NextDouble() * 1000;
            return Bricks.Box(x, y, 195, x + 2, y + 2, 200 + (float)rnd.NextDouble() * 10);
        }).ToArray();
        var map = AirMap.Build(0, 0, (_, _) => 200, bodies);
        foreach (var name in new[] { "_child", "_state", "_bricks" })
        {
            var list = (IList)typeof(AirMap).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(map)!;
            var capacity = (int)list.GetType().GetProperty("Capacity")!.GetValue(list)!;
            Assert.InRange(capacity, list.Count, list.Count * 1.12);
        }
    }

    [Fact]
    public void SkyIsFreeAndGroundIsNot()
    {
        Assert.True(Map.Free(500, 400, 500));
        Assert.True(Map.Free(500, 202, 500));
        Assert.False(Map.Free(500, 199.8f, 500));
        Assert.False(Map.Free(500, 150, 500));
        Assert.False(Map.Free(500, AirMap.Ceiling + 1, 500));
    }

    [Fact]
    public void BodyIsHostBoxWithGap()
    {
        // Ноги — где угодно в клетке 1 м, тело перса — коробка от ног на рост 2,1, полуширина 0,5, и запас 0,5: у стены в метре —
        // занято, в 2,5 м — свободно; над крышей — от 0,5 м; под навесом голова с запасом ниже его — ноги на 2,6 м ниже
        Assert.False(Map.Free(105, 210, 105));
        Assert.False(Map.Free(98.9f, 210, 105));
        Assert.True(Map.Free(97.4f, 210, 105));
        Assert.False(Map.Free(105, 220.6f, 105));
        Assert.True(Map.Free(105, 221.2f, 105));
        var canopy = AirMap.Build(0, 0, (_, _) => 200, [Bricks.Box(200, 200, 210, 210, 210, 212)]);
        Assert.False(canopy.Free(205, 207.2f, 205));
        Assert.True(canopy.Free(205, 206.5f, 205));
    }

    [Fact]
    public void CellIsSolidExactlyWhenBodyAtAnyFeetInItTouchesBody()
    {
        // Кирпичи решаются по восьмушкам 2×2×2: ответ тот же, что по каждой клетке — коробка всех мест тела с ногами в клетке
        // (полуширина 0,5 + 0,5, от ног до роста 2,1) задевает тело с запасом 0,5. Наклонные, тонкие и мелкие тела, земля ровная
        var rnd = new Random(3);
        float R(float a, float b) => a + (float)rnd.NextDouble() * (b - a);
        var bodies = Enumerable.Range(0, 60).Select(i =>
        {
            float x = R(100, 140), y = R(100, 140), h = R(200, 215);
            return i % 3 == 0 ? Bricks.Ramp(x, y, h, x + R(1, 8), y + R(1, 8), h + R(0, 3), h + R(0, 6))
                : Bricks.Box(x, y, h, x + R(0.05f, 4), y + R(0.05f, 4), h + R(0.05f, 3), i % 3 == 1 ? BrushKind.Tree : BrushKind.Model);
        }).ToArray();
        var map = AirMap.Build(0, 0, (_, _) => 200, bodies);
        var free = 0;
        for (var x = 96; x < 146; x++)
            for (var y = 96; y < 146; y++)
                for (var z = 198; z < 225; z++)
                {
                    float px = x + 0.5f, ph = z + 0.5f, py = y + 0.5f;
                    var solid = ph < 200 + AirMap.GroundGap
                                || bodies.Any(b => b.Overlap(px, ph + 1.05f, py, 1, 1.55f, AirMap.Gap) >= 0);
                    Assert.True(map.Free(px, ph, py) == !solid, $"клетка ({x} {y} h {z})");
                    free += solid ? 0 : 1;
                }
        Assert.InRange(free, 10_000, 60_000);
    }

    [Fact]
    public void BodyOfNeighbourQuadNearBorderIsInList()
    {
        // Стена в соседнем квадрате в 1 м за границей (x −3…−1): сам квадрат (x 0…1024) она не задевает, но центр перса держится от неё на 1,5 м
        var wall = Bricks.Box(-3, 480, 200, -1, 520, 230);
        var map = new FakeMap((_, _) => 200, null, wall);
        Assert.Empty(map.BodiesIn(0, 0, 1024, 1024));

        var bodies = AirMap.BodiesAround(map, 0, 0, 1024, 1024);
        Assert.Same(wall, Assert.Single(bodies));
        var air = AirMap.Build(0, 0, (_, _) => 200, bodies);
        Assert.False(air.Free(0.2f, 215, 500));
        Assert.True(air.Free(1.8f, 215, 500));
        // Дальше запаса — в список не попадает
        Assert.Empty(AirMap.BodiesAround(new FakeMap((_, _) => 200, null, Bricks.Box(-6, 480, 200, -4, 520, 230)), 0, 0, 1024, 1024));
    }

    [Fact]
    public void EmptySkyIsFewBigCubes()
    {
        // Ровная земля — слой кирпичей по ней (65 тыс.) и их родители; дом — сотни узлов, а не весь квадрат метрами
        var empty = AirMap.Build(0, 0, (_, _) => 200, []);
        Assert.True(empty.Nodes < 200_000, $"узлов {empty.Nodes}");
        Assert.True(Map.Nodes - empty.Nodes < 5_000, $"дом добавил {Map.Nodes - empty.Nodes}");
    }
}
