using Notes.Core.Travel;
using Notes.Core.World;
using Xunit;

namespace Notes.Tests.Travel;

/// <summary>Оценка времени пути до цели (<see cref="NavRoute.SecondsTo"/>): путь к NPC или ресурсу кончается у края, где до него ещё дотянуться.</summary>
public class NavRouteTests
{
    private static readonly Position Npc = new(100, 0, 0);

    private static NavRoute Route(NavRouteStatus status, float endX)
        => new(status, "", [new NavPoint(new Position(0, 0, 0), NavArea.Ground, 0), new NavPoint(new Position(endX, 0, 0), NavArea.Ground, 0)])
        {
            Seconds = 20,
        };

    [Theory]
    [InlineData(NavRouteStatus.Found, 100, Reach.Npc, 20f)]
    [InlineData(NavRouteStatus.Nearest, 96, Reach.Npc, 20f)]    // NPC стоит в коробке — путь до ближайшего места у неё
    [InlineData(NavRouteStatus.Nearest, 96, Reach.Gather, null)] // ресурс: в 4 м уже не копнуть
    [InlineData(NavRouteStatus.Nearest, 97, Reach.Gather, 20f)]
    [InlineData(NavRouteStatus.Nearest, 99, 0f, null)]           // без дальности — только найденный
    [InlineData(NavRouteStatus.Nearest, 80, Reach.Npc, null)]    // кончился в 20 м — до NPC не дошёл
    [InlineData(NavRouteStatus.TooLong, 100, Reach.Npc, null)]
    public void SecondsOnlyWhenPathEndsWithinReach(NavRouteStatus status, float endX, float reach, float? seconds)
        => Assert.Equal(seconds, Route(status, endX).SecondsTo(Npc, reach));
}
