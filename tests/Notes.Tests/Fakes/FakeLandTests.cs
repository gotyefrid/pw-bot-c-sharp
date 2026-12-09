using Notes.Core.Travel;
using Notes.Core.World;
using Notes.Tests.Travel;
using Xunit;

namespace Notes.Tests.Fakes;

/// <summary>Местность тестов мозга отвечает, как ждут тесты: суша, вода, пол на кирпиче.</summary>
public class FakeLandTests
{
    [Fact]
    public void Default_IsDryFlatGround()
    {
        var land = FakeLand.Flat();

        Assert.Equal(0f, land.WaterDepth(30, -40));
        Assert.Equal(0f, land.Footing(30, -40, 0));
        Assert.Equal(FloorKind.Ground, land.Support(30, -40, 0)?.Kind);
    }

    [Fact]
    public void Pool_IsWaterAroundIsDry()
    {
        // Пруд 10×10 м, поверхность на 2 м над землёй
        var land = FakeLand.Flat(0, Bricks.Pool(0, 0, 10, 2));

        Assert.Equal(2f, land.WaterDepth(5, 5));
        Assert.True(land.InWater(5, 5, 0));
        Assert.Null(land.Footing(5, 5, 0));                         // в пруду не встать
        Assert.Equal(0f, land.WaterDepth(20, 5));
        Assert.True(land.WaterWithin(13, 5, 5));                    // берег
        var dry = land.NearestDry(new Position(5, 10, 5))!.Value;
        Assert.Equal(0f, land.WaterDepth(dry.X, dry.Y));
    }

    [Fact]
    public void Box_IsFloorAboveGround()
    {
        // Плита 10×10 высотой 1,4 м над землёй на 0
        var land = FakeLand.Flat(0, bodies: Bricks.Box(0, 0, -1, 10, 10, 1.4f));

        Assert.Equal(1.4f, land.Support(5, 5, 2)!.Value.Height, 2);
        Assert.Equal(FloorKind.Model, land.Support(5, 5, 2)!.Value.Kind);
        Assert.Equal(0f, land.Footing(20, 5, 0));                  // рядом с плитой — земля
        Assert.Null(land.Footing(0.2f, 5, 0));                      // у самого края снизу — упираемся в плиту
    }
}
