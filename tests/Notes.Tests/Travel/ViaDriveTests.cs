using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Travel;
using Notes.Core.World;
using Xunit;

namespace Notes.Tests.Travel;

/// <summary>Поход через точки подхода (<see cref="ViaDrive"/>): порядок, пройденные и недостижимые ведёт автопуть.</summary>
public sealed class ViaDriveTests
{
    private static readonly Position Goal = new(150, 36, 0), A = new(60, 36, 40), B = new(100, 36, 40);
    private static readonly DateTime Now = new(2026, 12, 19, 12, 0, 0, DateTimeKind.Utc);

    // Отрезок без хода: итог задаёт тест
    private sealed class Leg(Position goal, DriveOptions options) : IDrive
    {
        public Position Goal = goal;
        public DriveStatus Status = DriveStatus.Walking;
        public string Reason = "";
        public DriveOptions Options { get; } = options;
        public bool Done => Status is DriveStatus.Arrived or DriveStatus.Failed or DriveStatus.Stopped;
        public DriveState State => new(Status, Reason, Goal, Options.What, [], 0, 0);
        public DriveStep Tick(DateTime now, DriveHost host) => DriveStep.None;

        public DriveStep Stop(DriveHost host)
        {
            Status = DriveStatus.Stopped;
            return DriveStep.None;
        }

        public void MoveGoal(Position goal) => Goal = goal;
    }

    private readonly List<Leg> _legs = [];

    private ViaDrive Drive(params Position[] via)
        => new(Goal, new DriveOptions { What = "ящику", Reach = 3.5f, Via = via }, (goal, options) =>
        {
            var leg = new Leg(goal, options);
            _legs.Add(leg);
            return leg;
        });

    private static DriveHost At(Position p) => new(p);

    [Fact]
    public void ThroughPointsInOrder_ThenGoalAsAsked()
    {
        var drive = Drive(A, B);
        drive.Tick(Now, At(new Position(0, 0, 0)));
        Assert.Equal(A, _legs.Last().Goal);
        Assert.Null(_legs.Last().Options.Reach);
        Assert.Equal("точке подхода 1 к ящику", _legs.Last().Options.What);

        _legs.Last().Status = DriveStatus.Arrived;
        drive.Tick(Now, At(A));
        Assert.Equal(B, _legs.Last().Goal);
        Assert.False(drive.Done);
        Assert.Equal(DriveStatus.Walking, drive.State.Status);
        Assert.Equal(Goal, drive.State.Goal);

        _legs.Last().Status = DriveStatus.Arrived;
        drive.Tick(Now, At(B));
        Assert.Equal(Goal, _legs.Last().Goal);
        Assert.Equal(3.5f, _legs.Last().Options.Reach);
        Assert.Null(_legs.Last().Options.Via);

        _legs.Last().Status = DriveStatus.Arrived;
        drive.Tick(Now, At(Goal));
        Assert.True(drive.Done);
        Assert.Equal(DriveStatus.Arrived, drive.State.Status);
    }

    [Fact]
    public void UnreachablePoint_SkippedWithLogLine()
    {
        var drive = Drive(A, B);
        drive.Tick(Now, At(new Position(0, 0, 0)));
        _legs.Last().Status = DriveStatus.Failed;
        _legs.Last().Reason = "не дойти: цель вне сетки";

        var step = drive.Tick(Now, At(new Position(0, 0, 0)));

        Assert.Contains("Точка подхода 1 к ящику: не дойти: цель вне сетки — мимо", step.Log);
        Assert.Equal(B, _legs.Last().Goal);
        Assert.False(drive.Done);
    }

    [Fact]
    public void PassedPoint_NotRevisitedWhenPathLeadsAwayFromGoal()
    {
        // Прошли A, путь к цели повёл назад (лестница с разворотом): к A не возвращаемся
        var drive = Drive(A);
        drive.Tick(Now, At(new Position(0, 0, 0)));
        _legs.Last().Status = DriveStatus.Arrived;
        drive.Tick(Now, At(A));
        for (var i = 0; i < 5; i++)
            drive.Tick(Now, At(new Position(45, 36, 60)));

        Assert.Equal(2, _legs.Count);
        Assert.Equal(Goal, _legs.Last().Goal);
    }

    [Fact]
    public void StartAtLaterPoint_EarlierCountPassed()
    {
        // Поход начат заново у второй точки (бой прервал) — сразу к цели
        var drive = Drive(A, B);
        drive.Tick(Now, At(B));
        Assert.Equal(Goal, _legs.Last().Goal);
    }

    [Fact]
    public void RestartedAfterFight_ContinuesFromPassedPoints()
    {
        // Прошли A, бой прервал поход между A и B (перс далеко от обеих) — новый поход к той же цели через те же точки идёт к B, не к A
        var first = Drive(A, B);
        first.Tick(Now, At(new Position(0, 0, 0)));
        _legs.Last().Status = DriveStatus.Arrived;
        first.Tick(Now, At(A));
        first.Stop(At(new Position(80, 36, 60)));
        Assert.True(first.Done);

        var stop = new Position(80, 36, 60);
        var passed = ViaDrive.Resume(first, Now, stop, new Position(84, 36, 60), Goal, [A, B], Now.AddSeconds(30));
        var again = new ViaDrive(Goal, new DriveOptions { What = "ящику", Via = [A, B] }, (goal, options) =>
        {
            var leg = new Leg(goal, options);
            _legs.Add(leg);
            return leg;
        }, passed);
        again.Tick(Now, At(new Position(80, 36, 60)));

        Assert.Equal(1, passed);
        Assert.Equal(B, _legs.Last().Goal);
        Assert.Equal(0, ViaDrive.Resume(first, Now, stop, stop, Goal, [A, B], Now + ViaDrive.Memory + TimeSpan.FromSeconds(1)));
        Assert.Equal(0, ViaDrive.Resume(first, Now, stop, stop, Goal, [B], Now));
        Assert.Equal(0, ViaDrive.Resume(first, Now, stop, stop, new Position(0, 0, 0), [A, B], Now));
        Assert.Equal(0, ViaDrive.Resume(first, Now, stop, null, Goal, [A, B], Now));
    }

    [Fact]
    public void RestartedFarFromStop_PassedCountedAgain()
    {
        // Прошли A, поход остановлен между A и B, а перс оказался у начала (перенесли, упал) — пройденные прежним не годятся: снова к A
        var first = Drive(A, B);
        first.Tick(Now, At(new Position(0, 0, 0)));
        _legs.Last().Status = DriveStatus.Arrived;
        first.Tick(Now, At(A));
        var stop = new Position(80, 36, 60);
        first.Stop(At(stop));

        var start = new Position(0, 0, 0);
        var passed = ViaDrive.Resume(first, Now, stop, start, Goal, [A, B], Now.AddSeconds(30));
        var again = new ViaDrive(Goal, new DriveOptions { What = "ящику", Via = [A, B] }, (goal, options) =>
        {
            var leg = new Leg(goal, options);
            _legs.Add(leg);
            return leg;
        }, passed);
        again.Tick(Now, At(start));

        Assert.Equal(0, passed);
        Assert.Equal(A, _legs.Last().Goal);
    }

    [Fact]
    public void GoalMoves_DuringApproach_TakenAtLastLeg()
    {
        var drive = Drive(A);
        drive.Tick(Now, At(new Position(0, 0, 0)));
        var moved = new Position(152, 36, 3);
        drive.MoveGoal(moved);
        Assert.Equal(A, _legs.Last().Goal);

        _legs.Last().Status = DriveStatus.Arrived;
        drive.Tick(Now, At(A));
        Assert.Equal(moved, _legs.Last().Goal);
    }
}
