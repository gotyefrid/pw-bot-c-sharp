using Notes.Core.Navigation;
using Notes.Core.World;
using Xunit;

namespace Notes.Tests.Navigation;

/// <summary>Время пути — по скоростям перса (бег и полёт из памяти), а не по замеру одного перса.</summary>
public class PathPlannerSpeedTests
{
    private sealed class Flat : IAirSpace
    {
        public float? Ground(float x, float y) => 0;
        public bool Blocked(float x, float h, float y, float radius) => false;
    }

    private static PathPlanner Planner() => new((_, _, _, _) => new Flat());

    [Fact]
    public void WithoutOwnSpeedsOldOnesAreUsed()
    {
        var planner = Planner();

        Assert.Equal(55f / PathPlanner.FlySpeed, planner.Plan(new Position(0, 10, 0), new Position(55, 10, 0), PathMode.Air).Seconds, 1);
        Assert.Equal(51f / planner.Ground.RunSpeed, planner.Plan(new Position(0, 0, 0), new Position(51, 0, 0), PathMode.Ground).Seconds, 1);
    }

    [Fact]
    public void OwnSpeedsChangePathTime()
    {
        // Полётник +3,3 (полёт 8,3), бег 5,2 — как у перса 103 уровня в окне
        var planner = Planner();
        planner.UseSpeeds(run: 5.2f, fly: 8.3f);

        Assert.Equal(83f / 8.3f, planner.Plan(new Position(0, 10, 0), new Position(83, 10, 0), PathMode.Air).Seconds, 1);
        Assert.Equal(52f / 5.2f, planner.Plan(new Position(0, 0, 0), new Position(52, 0, 0), PathMode.Ground).Seconds, 1);
        Assert.Equal(8.3f, planner.Fly);
        Assert.Equal(5.2f, planner.Run);

        // Скорость пропала (не прочитали) — снова прежние
        planner.UseSpeeds(null, null);
        Assert.Equal(PathPlanner.FlySpeed, planner.Fly);
        Assert.Equal(planner.Ground.RunSpeed, planner.Run);
    }
}
