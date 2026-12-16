using System;
using Notes.Core.Travel;
using Notes.Core.World;
using Xunit;

namespace Notes.Tests.Travel;

public class MobMotionTests
{
    private static readonly DateTime T0 = new(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc);

    private static NpcInfo Wolf(float x, float y)
        => new(0x80000001, 0x80000001, NpcKind.Mob, NpcState.Standing, 0, new Position(x, 0, y), "Волк", 100)
            { Aggressive = true, AggroRadius = 10 };

    // Моб шёл по y со скоростью 2 м/с последнюю секунду
    private static MobMotion Walking(float x, float y, float vy)
    {
        var motion = new MobMotion();
        for (var i = 0; i <= 4; i++)
            motion.Observe(T0.AddSeconds(i * 0.25), [Wolf(x, y - vy * (1 - i * 0.25f))]);
        return motion;
    }

    [Fact]
    public void SpeedFromSnapshots()
    {
        var v = Walking(50, 0, 2).Velocity(0x80000001);
        Assert.Equal(0, v.X, 2);
        Assert.Equal(2, v.Y, 2);
    }

    [Fact]
    public void StandingMobHasNoSpeed()
    {
        var motion = new MobMotion();
        for (var i = 0; i <= 4; i++)
            motion.Observe(T0.AddSeconds(i * 0.25), [Wolf(50, i % 2 * 0.1f)]);
        Assert.Equal(default, motion.Velocity(0x80000001));
    }

    // Моб стоит в (x; y) ещё seconds секунд после последнего снимка Walking, снимки каждые 0,25 с
    private static void Stand(MobMotion motion, float x, float y, double fromSeconds, double seconds)
    {
        for (var t = 0.25; t <= seconds + 1e-6; t += 0.25)
            motion.Observe(T0.AddSeconds(fromSeconds + t), [Wolf(x, y)]);
    }

    [Fact]
    public void StoppedMobKeepsHeadingForThreeSeconds()
    {
        // Шёл по y 2 м/с до t = 1 с (y = 50), встал: через секунду скорость прежняя, через 4 — ноль
        var motion = Walking(50, 50, 2);
        Stand(motion, 50, 50, 1, 1);
        var held = motion.Velocity(0x80000001);
        Assert.Equal(0, held.X, 2);
        Assert.InRange(held.Y, 1.4f, 2.1f);
        Stand(motion, 50, 50, 2, 3);
        Assert.Equal(default, motion.Velocity(0x80000001));
    }

    [Fact]
    public void MobWalkingBackAfterStandGetsNewSpeedAtOnce()
    {
        var motion = Walking(50, 50, 2);
        Stand(motion, 50, 50, 1, 1);
        // Пошёл обратно по y — через полсекунды скорость уже новая
        motion.Observe(T0.AddSeconds(2.25), [Wolf(50, 49.5f)]);
        motion.Observe(T0.AddSeconds(2.5), [Wolf(50, 49)]);
        Assert.True(motion.Velocity(0x80000001).Y < -0.5f);
    }
}
