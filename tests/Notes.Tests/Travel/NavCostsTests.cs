using DotRecast.Core.Numerics;
using DotRecast.Detour;
using Notes.Core.Travel;
using Xunit;

namespace Notes.Tests.Travel;

/// <summary>Фильтр поиска (<see cref="NavFilter"/>): какие переходы пропускать и сколько они стоят.</summary>
public class NavCostsTests
{
    private static DtPoly Poly(NavArea area, bool link, NavLinkFlags flags = NavLinkFlags.None)
    {
        var poly = new DtPoly(0, 6) { flags = link ? (int)flags : 1 };
        poly.SetArea((int)area);
        poly.SetPolyType(link ? DtPolyTypes.DT_POLYTYPE_OFFMESH_CONNECTION : DtPolyTypes.DT_POLYTYPE_GROUND);
        return poly;
    }

    private static bool Pass(NavCosts costs, DtPoly poly) => new NavFilter(costs).PassFilter(0, null!, poly);

    [Fact]
    public void JumpsOffDescentsOnByDefault()
    {
        var costs = new NavCosts();
        Assert.False(Pass(costs, Poly(NavArea.Jump, link: true)));
        Assert.False(Pass(costs, Poly(NavArea.Jump2, link: true)));
        Assert.False(Pass(costs, Poly(NavArea.SlopeJump, link: true)));
        Assert.True(Pass(costs, Poly(NavArea.Descent, link: true)));
        Assert.True(Pass(costs, Poly(NavArea.Ground, link: false)));
        Assert.False(Pass(costs, Poly(NavArea.Null, link: false)));
    }

    [Fact]
    public void FilterFollowsSwitches()
    {
        var jumps = new NavCosts { Jumps = true, Descents = false };
        Assert.True(Pass(jumps, Poly(NavArea.Jump, link: true)));
        Assert.True(Pass(jumps, Poly(NavArea.SlopeJump, link: true)));
        Assert.False(Pass(jumps, Poly(NavArea.Descent, link: true)));
        // Переход с видом пола не перехода — не пропускаем
        Assert.False(Pass(jumps, Poly(NavArea.Ground, link: true)));
    }

    [Fact]
    public void LinkCostByArcAndFlags()
    {
        var filter = new NavFilter(new NavCosts { Jumps = true });
        float Cost(DtPoly poly, float dh) => filter.GetCost(new RcVec3f(0, 10, 0), new RcVec3f(2, 10 + dh, 0), 0, null!, null!, 0, null!, poly, 0, null!, null!);

        // Recast: y — высота. Прыжок +3 м на 2 м — по дуге, а не склоном; на модель — ещё +0,5 с
        var jump = Cost(Poly(NavArea.Jump, link: true), 3);
        Assert.Equal(JumpArc.Normal.Cost(NavLinkKind.Jump, NavLinkFlags.None, 2, 3, 0, NavCosts.RunSpeed), jump, 3);
        Assert.Equal(jump + 0.5f * NavCosts.RunSpeed, Cost(Poly(NavArea.Jump, link: true, NavLinkFlags.OntoModel), 3), 3);
        // Спуск 30 м — не дешевле своей длины
        Assert.True(Cost(Poly(NavArea.Descent, link: true), -30) >= 30);
        // Пол — как раньше: склон
        Assert.Equal(new NavCosts().Slope(2, 3, 0), Cost(Poly(NavArea.Ground, link: false), 3), 3);
    }
}
