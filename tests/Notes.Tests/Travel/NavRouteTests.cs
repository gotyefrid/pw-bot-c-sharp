using Notes.Core.Travel;
using Notes.Core.World;
using Xunit;

namespace Notes.Tests.Travel;

/// <summary>Оценка времени пути до цели (<see cref="NavRoute.SecondsTo"/>): путь к NPC кончается у его коробки.</summary>
public class NavRouteTests
{
    private static readonly Position Npc = new(100, 0, 0);

    private static NavRoute Route(NavRouteStatus status, float endX)
        => new(status, "", [new NavPoint(new Position(0, 0, 0), NavArea.Ground, 0), new NavPoint(new Position(endX, 0, 0), NavArea.Ground, 0)])
        {
            Seconds = 20,
        };

    [Theory]
    [InlineData(NavRouteStatus.Found, 100, 20f)]
    [InlineData(NavRouteStatus.Nearest, 97, 20f)]   // NPC стоит в коробке — путь до ближайшего места у неё
    [InlineData(NavRouteStatus.Nearest, 80, null)]  // кончился в 20 м — до NPC не дошёл
    [InlineData(NavRouteStatus.TooLong, 100, null)]
    public void SecondsOnlyWhenPathEndsAtTarget(NavRouteStatus status, float endX, float? seconds)
        => Assert.Equal(seconds, Route(status, endX).SecondsTo(Npc));
}
