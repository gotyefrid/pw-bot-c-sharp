using System;
using Notes.Core.Travel;
using Notes.Core.World;
using Notes.Tests.Fakes;
using Xunit;

namespace Notes.Tests.Travel;

/// <summary>Подход на дальность (<see cref="Reach"/>): где встать пешком и когда уже в дальности.</summary>
public class ReachTests
{
    [Theory]
    [InlineData(40, 0, 24, 16)]    // ровно: в 24 м от цели
    [InlineData(30, 8, 24, 7.37)]  // цель на 8 м выше: по карте 22,6 м — по прямой как раз 24
    [InlineData(10, 0, 24, 0)]     // уже ближе — стоим
    [InlineData(30, 30, 24, 30)]   // цель выше дальности — под неё
    public void StandIsAtRangeOnLineToTarget(float x, float height, float distance, float standX)
    {
        var stand = Reach.Stand(new Position(0, 0, 0), new Position(x, height, 0), distance);

        Assert.Equal(standX, stand.X, 1);
        Assert.Equal(0, stand.Y, 1);
        Assert.Equal(0, stand.Height, 1);
    }

    [Fact]
    public void StandSkipsPlaceWhereCannotStand()
    {
        // Место на прямой (16; 0) — в камне (или вода, дерево): берём ближайшее на той же дальности, 15° в сторону
        var stand = Reach.Stand(new Position(0, 0, 0), new Position(40, 0, 0), 24,
            (x, y) => (x - 16) * (x - 16) + y * y < 9 ? null : 0);

        Assert.Equal(24, stand.HorizontalDistanceTo(new Position(40, 0, 0)), 1);
        Assert.Equal(16.8, stand.X, 1);
        Assert.Equal(6.2, Math.Abs(stand.Y), 1);
    }

    [Fact]
    public void StandCountsGroundHeightOfThePlace()
    {
        // Перс на 0, цель на 8; земля у места — на 4: до цели по прямой 24 — по карте √(24² − 4²) = 23,7, а не 22,6
        var stand = Reach.Stand(new Position(0, 0, 0), new Position(40, 8, 0), 24, (_, _) => 4);

        Assert.Equal(40 - 23.66, stand.X, 1);
        Assert.Equal(4, stand.Height, 1);
    }

    [Fact]
    public void StandOnLineWhenNowhereToStand()
    {
        var stand = Reach.Stand(new Position(0, 0, 0), new Position(40, 0, 0), 24, (_, _) => null);

        Assert.Equal(16, stand.X, 1);
        Assert.Equal(0, stand.Y, 1);
    }

    // Плита 1,4 м 20 × 20 (x и y 0…20) на ровной земле
    private static readonly Land Plate = FakeLand.Flat(0, null, Bricks.Box(0, 0, -1, 20, 20, 1.4f));

    // Мост 5 м (настил 4,5…5) вдоль x 20…60, y −3…3 над ровной землёй: под ним свободно
    private static readonly Land Bridge = FakeLand.Flat(0, null, Bricks.Box(20, -3, 4.5f, 60, 3, 5));

    [Fact]
    public void StandOnPlateWhenTargetIsOnIt()
    {
        // Цель на плите — встаём на плите в 2,5 м от неё (круг — от плиты), а не на земле в 2,1 м: там внутри плиты
        Position me = new(30, 0, 10), target = new(10, 1.4f, 10);

        var stand = Reach.Stand(me, target, 2.5f, (x, y) => Plate.FootingNear(x, y, target.Height));

        Assert.Equal(12.5, stand.X, 1);
        Assert.Equal(10, stand.Y, 1);
        Assert.Equal(1.4, stand.Height, 2);
    }

    [Fact]
    public void StandUnderBridgeWhenMobIsUnderIt()
    {
        // Перс на мосту, моб под ним: встаём внизу рядом с мобом, а не на мосту над ним
        Position me = new(30, 5, 0), target = new(40, 0, 0);

        var stand = Reach.Stand(me, target, 2.5f, (x, y) => Bridge.FootingNear(x, y, target.Height));

        Assert.Equal(37.5, stand.X, 1);
        Assert.Equal(0, stand.Height, 2);
    }

    [Fact]
    public void NotInReachRightAboveMobOnOtherFloor()
    {
        // Перс на мосту прямо над мобом (5 м ниже): пешком «под ним» — это когда высоту не набрать; с моста вниз сойти можно
        var me = new Position(40, 5, 0);
        var mob = new Position(40.5f, 0, 0);

        Assert.False(Reach.InReach(me, mob, 3, onFoot: true, Bridge));
        Assert.True(Reach.InReach(me, mob, 3, onFoot: true)); // без Местности — по горизонтали
        // Моб в воздухе над мостом — пола у него нет: под ним — подошли
        Assert.True(Reach.InReach(me, new Position(40.5f, 15, 0), 3, onFoot: true, Bridge));
        // На земле под летящим мобом — тоже
        Assert.True(Reach.InReach(new Position(10, 0, 0), new Position(10.5f, 10, 0), 3, onFoot: true, Bridge));
    }
}
