using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Navigation;
using Notes.Core.World;
using Xunit;

namespace Notes.Tests.Navigation;

public class PathFollowerTests
{
    private sealed class Space(Func<float, float, float?> ground, Func<float, float, float, bool>? blocked = null) : IAirSpace
    {
        public float? Ground(float x, float y) => ground(x, y);
        public bool Blocked(float x, float h, float y, float radius) => blocked?.Invoke(x, h, y) ?? false;
    }

    private static PathPlanner Planner(IAirSpace space) => new((_, _, _, _) => space);

    private static readonly DateTime T0 = new(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc);

    // Перс бежит к последней посланной точке со скоростью speed м/с, ход — 0,1 с; true — дошёл
    private static (bool Arrived, int Steps, PathFollower Follower) Run(PathFollower follower, Position start, float speed = 5f, int limit = 2000)
    {
        var here = start;
        Position? target = null;
        for (var i = 0; i < limit; i++)
        {
            var step = follower.Tick(T0.AddSeconds(i * 0.1), here);
            if (step.State == FollowState.Arrived)
                return (true, i, follower);
            if (step.State == FollowState.Failed)
                return (false, i, follower);
            if (step.State == FollowState.Go)
                target = step.Point;
            if (target is { } t)
            {
                var d = here.HorizontalDistanceTo(t);
                var move = Math.Min(d, speed * 0.1f);
                if (d > 0)
                    here = new Position(here.X + (t.X - here.X) * move / d, t.Height, here.Y + (t.Y - here.Y) * move / d);
            }
        }
        return (false, limit, follower);
    }

    [Fact]
    public void FarGoalIsPlannedByStages()
    {
        // До цели 1 км: путь считается только на 200 м вперёд, перс всё равно доходит
        var follower = new PathFollower(Planner(new Space((_, _) => 0)), new Position(1000, 0, 0), PathMode.Ground);
        follower.Tick(T0, new Position(0, 0, 0));
        Assert.Equal(PathFollower.Horizon, follower.Path!.Length, 0);

        var (arrived, steps, _) = Run(follower, new Position(0, 0, 0), limit: 3000);
        Assert.True(arrived);
        Assert.InRange(steps * 0.1, 195, 215); // 1000 м по 5 м/с — без лишних крюков
    }

    [Fact]
    public void BlockedStageTurnsAside()
    {
        // Прямо по курсу на 200 м — стена (точка этапа в ней): этап берётся чуть в сторону
        var wall = new Space((_, _) => 0, (x, _, y) => x > 190 && x < 210 && Math.Abs(y) < 30);
        var follower = new PathFollower(Planner(wall), new Position(1000, 0, 0), PathMode.Ground);
        var (arrived, _, _) = Run(follower, new Position(0, 0, 0), limit: 4000);
        Assert.True(arrived);
    }

    [Fact]
    public void GoesStraightToGoalOnFlatGround()
    {
        var follower = new PathFollower(Planner(new Space((_, _) => 0)), new Position(40, 0, 0), PathMode.Ground);
        var first = follower.Tick(T0, new Position(0, 0, 0));
        Assert.Equal(FollowState.Go, first.State);
        Assert.Equal(40, first.Point!.Value.X, 1);
        Assert.True(Run(follower, new Position(0, 0, 0)).Arrived);
    }

    [Fact]
    public void LeadsAroundRockPointByPoint()
    {
        var rock = new Space((_, _) => 0, (x, _, y) => (x - 20) * (x - 20) + y * y < 16);
        var (arrived, steps, follower) = Run(new PathFollower(Planner(rock), new Position(40, 0, 0), PathMode.Ground), new Position(0, 0, 0));
        Assert.True(arrived);
        Assert.True(follower.Replans > 1, "путь не пересчитывался");
        Assert.InRange(steps, 80, 140); // ~42 м бегом 5 м/с
    }

    [Fact]
    public void KeepsPathThroughUnavoidableAggro()
    {
        // 05.12: пешком к руде в 56 м путь каждые 0,5 с менялся между двумя почти равными (~60 м) — перс дёргался туда-сюда.
        // Обойти агр нельзя (коридор 12 м, моб посередине): старый путь в агре «не годился», и брался новый. Годность — по цене
        // (вход в агр — та же цена и у нового пути), а не «задел агр — заново»: старый держим, пока новый не заметно быстрее
        var corridor = new Space((_, _) => 0, (x, _, y) => Math.Abs(y) > 6);
        var dangers = new[] { new AirDanger(new Position(30, 1, 0.5f), 8, "Голем", 1) };
        var follower = new PathFollower(Planner(corridor), new Position(60, 0, 0), PathMode.Ground);
        var here = new Position(0, 0, 0);
        Position? target = null;
        for (var i = 0; i < 300 && Distance(here) > 1; i++)
        {
            var step = follower.Tick(T0.AddSeconds(i * 0.1), here, dangers);
            Assert.NotEqual(FollowState.Failed, step.State);
            if (step.State == FollowState.Go)
                target = step.Point;
            if (target is { } t && here.HorizontalDistanceTo(t) is var d and > 0)
            {
                var move = Math.Min(d, 0.5f);
                here = new Position(here.X + (t.X - here.X) * move / d, 0, here.Y + (t.Y - here.Y) * move / d);
            }
        }

        Assert.True(Distance(here) <= 1, "не дошёл");
        Assert.InRange(follower.Replans, 1, 3);

        static float Distance(Position p) => p.HorizontalDistanceTo(new Position(60, 0, 0));
    }

    [Fact]
    public void MobOnOldPathMakesNewPathAround()
    {
        // Моб встал на прямую, обойти можно — старый путь через его агр дороже обхода намного: берём обход
        var follower = new PathFollower(Planner(new Space((_, _) => 0)), new Position(60, 0, 0), PathMode.Ground);
        Assert.Equal(60, follower.Tick(T0, new Position(0, 0, 0)).Point!.Value.X, 1);

        var dangers = new[] { new AirDanger(new Position(30, 1, 0), 6, "Волк", 1) };
        var step = follower.Tick(T0.AddSeconds(1), new Position(5, 0, 0), dangers);

        Assert.Equal(FollowState.Go, step.State);
        Assert.True(Math.Abs(step.Point!.Value.Y) > 5, $"не в обход: {step.Point}");
        Assert.StartsWith("новый путь", step.Note);
        Assert.False(step.Minor); // путь сменился заметно — в лог
    }

    [Fact]
    public void SamePathShorterByProgressIsMinorNote()
    {
        // 05.12: в полёте «новый путь: по воздуху 75 м… 72 м… 70 м…» каждые 0,5 с — тот же путь, длина убывает по ходу. Такой — рядовой
        var follower = new PathFollower(Planner(new Space((_, _) => 0)), new Position(60, 20, 0), PathMode.Air);
        var dangers = new[] { new AirDanger(new Position(62, 20, 0), 6, "Волк", 1) }; // цель в агре: старый путь «не годится» каждый раз
        var here = new Position(0, 20, 0);
        var notes = new List<FollowStep>();
        for (var i = 0; i < 40; i++)
        {
            var step = follower.Tick(T0.AddSeconds(i * 0.1), here, dangers);
            if (step.Note is not null)
                notes.Add(step);
            here = new Position(here.X + 0.55f, 20, 0);
        }

        Assert.False(notes[0].Minor); // первый путь
        Assert.True(notes.Count > 3);
        Assert.All(notes.Skip(1), s => Assert.True(s.Minor, s.Note));
    }

    [Fact]
    public void FailsWhenStandingStill()
    {
        var follower = new PathFollower(Planner(new Space((_, _) => 0)), new Position(40, 0, 0), PathMode.Ground);
        var here = new Position(0, 0, 0);
        FollowStep step = default;
        for (var i = 0; i < 200 && step.State != FollowState.Failed; i++)
            step = follower.Tick(T0.AddSeconds(i * 0.1), here);
        Assert.Equal(FollowState.Failed, step.State);
        Assert.Contains("застрял", step.Note);
    }

    [Fact]
    public void ResendsCommandWhenStuck()
    {
        var follower = new PathFollower(Planner(new Space((_, _) => 0)), new Position(40, 0, 0), PathMode.Ground);
        var here = new Position(0, 0, 0);
        var sends = 0;
        for (var i = 0; i < 25; i++)
            if (follower.Tick(T0.AddSeconds(i * 0.1), here).State == FollowState.Go)
                sends++;
        Assert.Equal(2, sends);
    }

    [Fact]
    public void FailsWhenNoPath()
    {
        // Цель на плато за стенами со всех сторон
        var follower = new PathFollower(Planner(new Space((x, y) => Math.Abs(x - 40) < 10 && Math.Abs(y) < 10 ? 50 : 0)), new Position(40, 50, 0),
            PathMode.Ground);
        var step = follower.Tick(T0, new Position(0, 0, 0));
        Assert.Equal(FollowState.Failed, step.State);
    }

    [Fact]
    public void FliesIn3D()
    {
        var follower = new PathFollower(Planner(new Space((_, _) => 0)), new Position(40, 30, 0), PathMode.Air);
        var step = follower.Tick(T0, new Position(0, 20, 0));
        Assert.Equal(FollowState.Go, step.State);
        Assert.Equal(30, step.Point!.Value.Height, 1);
    }
}
