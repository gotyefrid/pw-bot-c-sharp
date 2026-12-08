using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Navigation;
using Notes.Core.World;
using Notes.Tests.Fakes;
using Xunit;

namespace Notes.Tests.Navigation;

/// <summary>NPC на земле — столбы (<see cref="GroundPillar"/>): путь по земле их обходит, к ним подходит, от них выходит.</summary>
public class NpcPillarTests
{
    // Ровная земля без тел
    private sealed class Flat : IAirSpace
    {
        public float? Ground(float x, float y) => 0;
        public bool Blocked(float x, float h, float y, float radius) => false;
    }

    private static PathPlanner Planner() => new((_, _, _, _) => new Flat());

    private static Position P(float x, float y, float h = 0) => new(x, h, y);

    private static readonly GroundPillar Npc = new(15, 0, 0);

    // Ближе всего ломаная пути подходит к точке (по горизонтали), м
    private static float Closest(PlannedPath path, float x, float y)
    {
        var best = float.MaxValue;
        for (var i = 1; i < path.Points.Count; i++)
        {
            Position a = path.Points[i - 1], b = path.Points[i];
            float dx = b.X - a.X, dy = b.Y - a.Y;
            var len2 = dx * dx + dy * dy;
            var t = len2 == 0 ? 0 : Math.Max(0, Math.Min(1, ((x - a.X) * dx + (y - a.Y) * dy) / len2));
            float cx = a.X + dx * t - x, cy = a.Y + dy * t - y;
            best = Math.Min(best, (float)Math.Sqrt(cx * cx + cy * cy));
        }
        return best;
    }

    [Fact]
    public void GoesAroundNpcOnTheLine()
    {
        var planner = Planner();
        Assert.Equal(2, planner.Plan(P(0, 0), P(30, 0), PathMode.Ground).Points.Count);

        var path = planner.Plan(P(0, 0), P(30, 0), PathMode.Ground, npcs: [Npc]);

        Assert.True(path.Found, path.Problem);
        Assert.True(path.Points.Count > 2);
        // Держится от центра NPC на его радиус и почти весь радиус перса (точки прямой — через метр)
        Assert.True(Closest(path, Npc.X, Npc.Y) >= GroundPillar.NpcRadius + 0.4f, $"прошёл в {Closest(path, Npc.X, Npc.Y):0.00} м от NPC");
        Assert.True(path.Length < 32, $"крюк {path.Length:0.0} м");
    }

    [Fact]
    public void ReachesGoalRightAtNpc()
    {
        var planner = Planner();
        // Цель — у самого NPC со стороны перса (говорить, подойти вплотную)
        var near = planner.Plan(P(0, 0), P(14.5f, 0), PathMode.Ground, npcs: [Npc]);
        Assert.True(near.Found, near.Problem);
        Assert.Equal(14.5f, near.Points[near.Points.Count - 1].X, 2);

        // Цель — за NPC вплотную: путь огибает его и кончается у края, а не идёт насквозь
        var behind = planner.Plan(P(0, 0), P(16.2f, 0), PathMode.Ground, npcs: [Npc]);
        Assert.True(behind.Found, behind.Problem);
        Assert.Equal(16.2f, behind.Points[behind.Points.Count - 1].X, 2);
        Assert.True(Closest(behind, Npc.X, Npc.Y) >= 1.1f, $"прошёл в {Closest(behind, Npc.X, Npc.Y):0.00} м от NPC");

        // Цель — сам NPC (его место): путь есть
        Assert.True(planner.Plan(P(0, 0), P(15, 0), PathMode.Ground, npcs: [Npc]).Found);
    }

    [Fact]
    public void LeavesNpcWhenPressedAgainstIt()
    {
        // Перс упёрся в NPC на прямой к цели (в 1,1 м от его центра): путь есть, выходит от NPC и огибает его, а не идёт вглубь
        var path = Planner().Plan(P(13.9f, 0), P(30, 0), PathMode.Ground, npcs: [Npc]);

        Assert.True(path.Found, path.Problem);
        Assert.True(path.Points.Count > 2);
        Assert.True(Closest(path, Npc.X, Npc.Y) >= 1.05f, $"прошёл в {Closest(path, Npc.X, Npc.Y):0.00} м от NPC");

        // Остаток пути вбок от NPC — годится (сразу за персом ещё круг NPC, но не глубже, чем стоим); насквозь — нет
        var planner = Planner();
        Assert.NotNull(planner.StillGood(P(13.9f, 0), [P(13.9f, 3), P(30, 3)], PathMode.Ground, npcs: [Npc]));
        Assert.Null(planner.StillGood(P(13.9f, 0), [P(30, 0)], PathMode.Ground, npcs: [Npc]));
    }

    [Fact]
    public void NpcOnOtherFloorOrInAirDoesNotBlock()
    {
        var planner = Planner();
        // NPC на мосту над дорогой (10 м выше) — по дороге под ним прямо
        Assert.Equal(2, planner.Plan(P(0, 0), P(30, 0), PathMode.Ground, npcs: [new GroundPillar(15, 0, 10)]).Points.Count);
        // В полёте NPC не мешает
        var air = planner.Plan(P(0, 0, 20), P(30, 0, 20), PathMode.Air, npcs: [new GroundPillar(15, 0, 19)]);
        Assert.True(air.Found, air.Problem);
        Assert.Equal(2, air.Points.Count);
    }

    [Fact]
    public void OldPathThroughNpcIsNoLongerGood()
    {
        var planner = Planner();
        Assert.NotNull(planner.StillGood(P(0, 0), [P(30, 0)], PathMode.Ground));
        Assert.Null(planner.StillGood(P(0, 0), [P(30, 0)], PathMode.Ground, npcs: [Npc]));
    }

    [Fact]
    public void FollowerWalksAroundNpc()
    {
        // Перс бежит к посланной точке 5 м/с, ход 0,1 с; NPC посреди прямой — не задевает его
        var follower = new PathFollower(Planner(), P(30, 0), PathMode.Ground);
        var t0 = new DateTime(2026, 12, 8, 12, 0, 0, DateTimeKind.Utc);
        var here = P(0, 0);
        Position? target = null;
        var closest = float.MaxValue;
        IReadOnlyList<GroundPillar> npcs = [Npc];
        for (var i = 0; i < 400; i++)
        {
            var step = follower.Tick(t0.AddSeconds(i * 0.1), here, npcs: npcs);
            if (step.State == FollowState.Arrived)
                break;
            Assert.NotEqual(FollowState.Failed, step.State);
            if (step.State == FollowState.Go)
                target = step.Point;
            if (target is { } to && here.HorizontalDistanceTo(to) > 0)
            {
                var k = Math.Min(1, 0.5f / here.HorizontalDistanceTo(to));
                here = new Position(here.X + (to.X - here.X) * k, 0, here.Y + (to.Y - here.Y) * k);
            }
            closest = Math.Min(closest, here.HorizontalDistanceTo(P(Npc.X, Npc.Y)));
        }

        Assert.True(here.HorizontalDistanceTo(P(30, 0)) <= follower.Tolerance, $"не дошёл: {here}");
        Assert.True(closest >= GroundPillar.NpcRadius + 0.4f, $"прошёл в {closest:0.00} м от NPC");
    }

    [Fact]
    public void OnlyNpcsArePillars()
    {
        static NpcInfo Who(uint wid, NpcKind kind, NpcState state = NpcState.Standing)
            => new(0, wid, kind, state, 0, P(wid, 0), "кто-то", 100);

        var pillars = GroundPillar.FromNpcs([Who(1, NpcKind.Npc), Who(2, NpcKind.Mob), Who(3, NpcKind.Pet), Who(4, NpcKind.Npc, NpcState.Dead)]);

        Assert.Equal([1f], pillars.Select(p => p.X));
        Assert.Equal(GroundPillar.NpcRadius, pillars[0].Radius);
    }

    [Fact]
    public void SceneShowsNpcPillarsWithNames()
    {
        // На живой картинке NPC — тот же столб, что обходит путь: место ног, радиус и рост; мобы и питомцы — не столбы
        var world = new FakeWorld();
        world.Npcs.Add(new NpcInfo(0, 0x80000001, NpcKind.Npc, NpcState.Standing, 0, P(12, 5, 3), "Торговец", 100));
        world.Npcs.Add(new NpcInfo(0, 0x80000002, NpcKind.Mob, NpcState.Standing, 0, P(20, 0), "Волк", 100));
        world.Npcs.Add(new NpcInfo(0, 0x80000003, NpcKind.Pet, NpcState.Standing, 0, P(22, 0), "Пет", 100));

        var npc = Assert.Single(AirScene.FromWorld(world.Snapshot()).Npcs);

        Assert.Equal("Торговец", npc.Name);
        Assert.Equal([12f, 3f, 5f], npc.P);
        Assert.Equal(GroundPillar.NpcRadius, npc.Radius);
        Assert.Equal(GroundPillar.NpcTall, npc.Tall);
    }

    [Fact]
    public void SceneShowsBigNpcByItsBody()
    {
        var world = new FakeWorld();
        world.Npcs.Add(new NpcInfo(0, 0x80000001, NpcKind.Npc, NpcState.Standing, 0, P(12, 5, 3), "Великан", 100) { Body = new NpcBody(3.5f, 6f) });

        var npc = Assert.Single(AirScene.FromWorld(world.Snapshot()).Npcs);

        Assert.Equal((3.5f, 6f), (npc.Radius, npc.Tall));
    }

    [Fact]
    public void PillarTakesNpcBodyButNotLessThanAPerson()
    {
        static NpcInfo Npc(float x, NpcBody? body) => new(0, (uint)x, NpcKind.Npc, NpcState.Standing, 0, P(x, 0), "NPC", 100) { Body = body };

        var pillars = GroundPillar.FromNpcs([Npc(1, new NpcBody(4f, 7f)), Npc(2, new NpcBody(0.4f, 1.7f)), Npc(3, null)]);

        // Огромный — по модели; человек и NPC без размера — не меньше прежнего круга
        Assert.Equal((4f, 7f), (pillars[0].Radius, pillars[0].Tall));
        Assert.Equal((GroundPillar.NpcRadius, GroundPillar.NpcTall), (pillars[1].Radius, pillars[1].Tall));
        Assert.Equal((GroundPillar.NpcRadius, GroundPillar.NpcTall), (pillars[2].Radius, pillars[2].Tall));
    }

    [Fact]
    public void GoesAroundBigNpcByItsRadius()
    {
        var big = new GroundPillar(15, 0, 0, Radius: 4f, Tall: 7f);

        var path = Planner().Plan(P(0, 0), P(30, 0), PathMode.Ground, npcs: [big]);

        Assert.True(path.Found, path.Problem);
        Assert.True(Closest(path, big.X, big.Y) >= big.Radius + 0.4f, $"прошёл в {Closest(path, big.X, big.Y):0.00} м от NPC");
        // К огромному NPC подойти можно — путь кончается у его края
        Assert.True(Planner().Plan(P(0, 0), P(15, 0), PathMode.Ground, npcs: [big]).Found);
    }

    [Fact]
    public void TallNpcBlocksHigherThanAPerson()
    {
        // Ноги NPC на 4 м ниже дороги (стоит в низине у её края): человек (рост 2 м) дороге не мешает, великан (рост 7 м) — мешает
        var planner = Planner();
        Assert.Equal(2, planner.Plan(P(0, 0), P(30, 0), PathMode.Ground, npcs: [new GroundPillar(15, 0, -4)]).Points.Count);

        var path = planner.Plan(P(0, 0), P(30, 0), PathMode.Ground, npcs: [new GroundPillar(15, 0, -4, Tall: 7f)]);

        Assert.True(path.Found, path.Problem);
        Assert.True(Closest(path, 15, 0) >= GroundPillar.NpcRadius + 0.4f, $"прошёл в {Closest(path, 15, 0):0.00} м от NPC");
    }
}
