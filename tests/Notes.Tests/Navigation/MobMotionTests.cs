using System;
using System.Linq;
using Notes.Core.Navigation;
using Notes.Core.World;
using Xunit;

namespace Notes.Tests.Navigation;

public class MobMotionTests
{
    private static readonly DateTime T0 = new(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc);

    private sealed class Flat : IAirSpace
    {
        public float? Ground(float x, float y) => 0;
        public bool Blocked(float x, float h, float y, float radius) => false;
    }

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

    [Fact]
    public void WalkingMobZoneStretchesAhead()
    {
        var dangers = AirDanger.FromMobs([Wolf(50, 0)], 0, Walking(50, 0, 2), new Position(0, 0, 0), 5);
        Assert.True(dangers.Count > 1);
        Assert.Contains(dangers, d => d.Center.Y >= 9); // 5 с вперёд × 2 м/с
        Assert.DoesNotContain(dangers, d => d.Center.Y < 0);
    }

    [Fact]
    public void PathGoesBehindWalkingMob()
    {
        // Моб на прямой идёт влево по карте (+y): обходим с той стороны, откуда он уходит (−y)
        var dangers = AirDanger.FromMobs([Wolf(50, 0)], 0, Walking(50, 0, 2), new Position(0, 0, 0), 5);
        var path = new GroundPathFinder(new Flat(), new GroundPathOptions { Dangers = dangers }).Find(new Position(0, 0, 0), new Position(100, 0, 0));
        Assert.True(path.Found, path.Problem);
        var side = path.Points.OrderByDescending(p => Math.Abs(p.Y)).First();
        Assert.True(side.Y < 0, $"обход с {side.Y:0.0}");
    }
}
