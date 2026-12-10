using Notes.Core.Travel;
using Xunit;

namespace Notes.Tests.Travel;

/// <summary>Дуга прыжка и цена перехода (<see cref="JumpArc"/>) — по замеру в игре: +5 м через 1 с, земля через 2 с.</summary>
public class JumpArcTests
{
    private const float Run = NavCosts.RunSpeed;

    [Fact]
    public void SingleIsFiveMetresAfterOneSecondAndLandsAtTwo()
    {
        Assert.Equal(5, JumpArc.Height(1, NavLinkKind.Jump), 3);
        Assert.Equal(0, JumpArc.Height(2, NavLinkKind.Jump), 3);
        Assert.Equal(5, JumpArc.Peak(NavLinkKind.Jump), 3);
        Assert.Equal(4.5f, JumpArc.MaxRise(NavLinkKind.Jump), 3);
        // На рельеф (замер на склоне: вершина +5, сел на +4,6) — до вершины
        Assert.Equal(5, JumpArc.MaxRise(NavLinkKind.Jump, ground: true), 3);
        Assert.Equal(8.7f, JumpArc.MaxRise(NavLinkKind.Jump2), 3);
        Assert.Equal(9.2f, JumpArc.MaxRise(NavLinkKind.Jump2, ground: true), 3);
        Assert.Equal(0, JumpArc.RiseSpeed(1, NavLinkKind.Jump), 3);
    }

    [Fact]
    public void DoubleSecondPressAtFourMetresPerSecond()
    {
        // Второе нажатие через 0,6 с (на 4,2 м): ещё +5 над ним — вершина 9,2 через 1,6 с
        Assert.Equal(0.6f, JumpArc.SecondTime, 3);
        Assert.Equal(4.2f, JumpArc.Height(0.6f, NavLinkKind.Jump2), 3);
        Assert.Equal(9.2f, JumpArc.Height(1.6f, NavLinkKind.Jump2), 3);
        Assert.Equal(9.2f, JumpArc.Peak(NavLinkKind.Jump2), 3);
        Assert.Equal(10, JumpArc.RiseSpeed(0.61f, NavLinkKind.Jump2), 0);
        // Одинарный на этих временах — свой
        Assert.Equal(4.2f, JumpArc.Height(0.6f, NavLinkKind.Jump), 3);
        Assert.Equal(4.8f, JumpArc.Height(1.2f, NavLinkKind.Jump), 3);
    }

    [Theory]
    [InlineData(4.5f, 1.316f)]
    [InlineData(0f, 2f)]
    [InlineData(-5f, 2.414f)]
    public void LandTimeOnTheWayDown(float dh, float seconds)
    {
        Assert.Equal(seconds, JumpArc.LandTime(dh, NavLinkKind.Jump)!.Value, 3);
        Assert.Equal(dh, JumpArc.Height(seconds, NavLinkKind.Jump), 2);
    }

    [Fact]
    public void LandTimeAbovePeakIsNone()
    {
        Assert.Null(JumpArc.LandTime(5.1f, NavLinkKind.Jump));
        Assert.Equal(2.6f, JumpArc.LandTime(4.2f, NavLinkKind.Jump2)!.Value, 3);
        Assert.Null(JumpArc.LandTime(9.3f, NavLinkKind.Jump2));
        Assert.Equal(float.PositiveInfinity, JumpArc.Cost(NavLinkKind.Jump, NavLinkFlags.None, 3, 6, 0, Run));
        // Место на склоне в гору чуть выше вершины (ноги встретили склон у вершины) — время вершины
        Assert.Equal(1.6f, JumpArc.Time(NavLinkKind.Jump2, 8, 9.4f, Run), 3);
    }

    [Fact]
    public void FallTime()
    {
        Assert.Equal(2, JumpArc.FallTime(20), 3);
        Assert.Equal(0, JumpArc.FallTime(-1));
    }

    [Fact]
    public void CostIsNotBelowLength()
    {
        // Спуск 30 м почти отвесно — 3 с с надбавкой (15,5 «ровных» м), но не дешевле своей длины
        var descent = JumpArc.Cost(NavLinkKind.Descent, NavLinkFlags.None, 1.5f, -30, 0, Run);
        Assert.InRange(descent, 30, 30.1f);

        // Спуск с плиты 1,4 м на 2 м вперёд: до обрыва и посадка 0,6 + падение 0,53 + 0,3
        Assert.Equal((0.6f + 0.529f + 0.3f) * Run, JumpArc.Cost(NavLinkKind.Descent, NavLinkFlags.None, 2, -1.4f, 0, Run), 2);
    }

    [Theory]
    [InlineData(7f, -1.4f, 1.5f)]
    [InlineData(6.4f, -8.5f, 2.3f)]
    [InlineData(10.1f, -5.1f, 2.7f)]
    [InlineData(9.9f, -13.3f, 2.6f)]
    public void DescentPriceNearGame(float flat, float dh, float game)
    {
        // Замер (от команды до «сел»): плита 1,4 м — 1,5 с; 1.3.6 у точки прыжков −8,5 м — 2,3 с, −5 м на склон 45° — 2,7 с; крыша PWC
        // −13 м на 10 м — 2,6 с (сход с наклонной крыши до обрыва — 0,8 с из них)
        var seconds = JumpArc.Time(NavLinkKind.Descent, flat, dh, Run) + JumpArc.Extra(NavLinkKind.Descent, NavLinkFlags.None, dh);
        Assert.InRange(seconds, game - 0.45f, game + 0.2f);
    }

    [Fact]
    public void ExtrasByKind()
    {
        float Seconds(NavLinkKind kind, NavLinkFlags flags, float dh) => JumpArc.Cost(kind, flags, 2, dh, 0, Run) / Run;

        var single = Seconds(NavLinkKind.Jump, NavLinkFlags.None, 3);
        Assert.Equal(JumpArc.LandTime(3, NavLinkKind.Jump)!.Value + 0.3f, single, 3);
        // Двойной — дороже на 0,5 с и дольше висит
        Assert.Equal(JumpArc.LandTime(3, NavLinkKind.Jump2)!.Value + 0.8f, Seconds(NavLinkKind.Jump2, NavLinkFlags.None, 3), 3);
        // На модель +3 м — +0,5 с; на уступ рельефа — без надбавки; на модель до 2 м — без
        Assert.Equal(single + 0.5f, Seconds(NavLinkKind.Jump, NavLinkFlags.OntoModel, 3), 3);
        Assert.Equal(Seconds(NavLinkKind.Jump, NavLinkFlags.None, 1.5f), Seconds(NavLinkKind.Jump, NavLinkFlags.OntoModel, 1.5f), 3);
        // По склону — как одинарный, вверх и вниз
        Assert.Equal(single, Seconds(NavLinkKind.SlopeJump, NavLinkFlags.None, 3), 3);
        Assert.Equal(Seconds(NavLinkKind.Jump, NavLinkFlags.None, -3), Seconds(NavLinkKind.SlopeJump, NavLinkFlags.None, -3), 3);
    }

    [Fact]
    public void AreaAndKindMatch()
    {
        Assert.Equal(NavArea.Descent, NavLink.AreaOf(NavLinkKind.Descent));
        Assert.Equal(NavArea.SlopeJump, NavLink.AreaOf(NavLinkKind.SlopeJump));
        Assert.Equal(NavLinkKind.Jump2, NavLink.KindOf(NavArea.Jump2));
        Assert.Null(NavLink.KindOf(NavArea.Aggro));
        Assert.Null(NavLink.KindOf(NavArea.Ground));
    }
}
