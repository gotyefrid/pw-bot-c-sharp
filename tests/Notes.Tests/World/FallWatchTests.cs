using Notes.Core.World;
using Notes.Tests.Fakes;
using Xunit;

namespace Notes.Tests.World;

/// <summary>Падает ли персонаж: по скорости, а где ей верить нельзя — по высоте.</summary>
public class FallWatchTests
{
    private readonly FakeWorld _world = new() { Flying = true, Position = new Position(0, 20, 0) };
    private readonly FallWatch _fall = new();

    public FallWatchTests() => _fall.See(_world.Snapshot());

    private bool See(float height, float? speed)
    {
        (_world.Flying, _world.Position, _world.JumpSpeed) = (false, new Position(0, height, 0), speed);
        return _fall.See(_world.Wait(0.25).Snapshot());
    }

    [Theory]
    [InlineData(1)]  // в гору
    [InlineData(-1)] // под гору
    public void RunningOnSlopeRightAfterLandingIsNotFalling(int slope)
    {
        Assert.True(See(20, 0)); // первый снимок: скорость ещё 0
        Assert.True(See(18, -5));
        Assert.True(See(12, -12));
        for (var i = 1; i < 10; i++)
            Assert.False(See(10 + slope * i, 0));
    }

    [Theory]
    [InlineData(0f)]   // поле есть, но в падении молчит (клиент, где его не мерили)
    [InlineData(null)] // поля нет
    public void WithoutWorkingSpeedHeightDecides(float? speed)
    {
        foreach (var height in new[] { 20f, 19, 15, 8 })
            Assert.True(See(height, speed));
        See(8, speed);
        Assert.False(See(8, speed));
    }

    [Fact]
    public void WithoutWorkingSpeedRunningUphillIsNotFalling()
    {
        See(20, null);
        See(10, null);
        See(11, null);
        Assert.False(See(12, null));
    }
}
