using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.GameFiles;
using Notes.Core.Travel;
using Notes.Core.World;
using Xunit;

namespace Notes.Tests.Travel;

public class AirDriveTests
{
    private const float Dt = 0.1f;

    // Перс в воздухе: «Полёт» на земле — через секунду в воздухе на метр выше; летит к точке команды 5,5 м/с; «Полёт» в воздухе —
    // слез, 0,5 с висит (как в игре — 0,3 с) и падает 10 м/с до земли
    private sealed class AirBody(Position at, float ground)
    {
        public Position At = at;
        public bool Flying;
        public bool HasFlyer = true;
        public bool Frozen;
        private float? _takeOff;
        private float _hang;
        private Position? _target;

        public DriveHost Host => new(At, Flying: Flying, HasFlyer: HasFlyer, Fly: 5.5f);

        public void Command(DriveCommand c)
        {
            switch (c.Move)
            {
                case DriveMove.TakeOff when !Flying:
                    _takeOff = 1;
                    break;
                case DriveMove.Land when Flying:
                    (Flying, _target, _hang) = (false, null, 0.5f);
                    break;
                case DriveMove.Fly when Flying:
                    _target = c.To;
                    break;
            }
        }

        public void Advance(float dt)
        {
            if (_takeOff is { } t && (_takeOff = t - dt) <= 0)
                (_takeOff, Flying, At, _target) = (null, true, new Position(At.X, At.Height + 1, At.Y), null);
            if (Flying && _target is { } to && !Frozen)
            {
                var d = At.DistanceTo(to);
                var k = d <= 5.5f * dt ? 1 : 5.5f * dt / d;
                At = new Position(At.X + (to.X - At.X) * k, At.Height + (to.Height - At.Height) * k, At.Y + (to.Y - At.Y) * k);
            }
            if (!Flying && (_hang -= dt) <= 0 && At.Height > ground)
                At = new Position(At.X, Math.Max(ground, At.Height - 10 * dt), At.Y);
        }
    }

    private static AirNav Nav(params ConvexBrush[] bodies)
    {
        var grid = new NavGrid(2048, 2048, new NavSettings());
        return new AirNav(grid, q =>
        {
            var (minX, minY, _, _) = grid.QuadBounds(q);
            return AirMap.Build(minX, minY, (_, _) => 200, bodies);
        }, (_, _) => 200, (x, h, y) => bodies.Any(b => b.Contains(x, h, y)));
    }

    // Шаги до итога: команды, строки, места перса
    private static (DriveState State, List<DriveCommand> Commands, List<Position> Track, string Log) Go(AirDrive drive, AirBody body, float seconds)
    {
        var commands = new List<DriveCommand>();
        var track = new List<Position>();
        var log = new List<string>();
        var start = new DateTime(2026, 1, 1);
        for (var t = 0f; t < seconds && !drive.Done; t += Dt)
        {
            var step = drive.Tick(start.AddSeconds(t), body.Host);
            if (step.Command is { } c)
            {
                commands.Add(c);
                body.Command(c);
            }
            log.AddRange(step.Log);
            body.Advance(Dt);
            track.Add(body.At);
        }
        return (drive.State, commands, track, string.Join("\n", log));
    }

    [Fact]
    public void TakesOffFliesOverWallAndHovers()
    {
        var wall = Bricks.Box(-1, -30, 195, 1, 30, 230);
        var body = new AirBody(new Position(-30, 200, 0), 200);
        var drive = new AirDrive(Nav(wall), Bricks.Flat(200), new Position(30, 210, 0), new DriveOptions { Air = new AirCosts() }, background: false);
        var (state, commands, track, log) = Go(drive, body, 60);
        Assert.True(state.Status == DriveStatus.Arrived, $"{state.Status}: {state.Reason}\n{log}");
        Assert.Equal(DriveMove.TakeOff, commands[0].Move);
        Assert.DoesNotContain(commands, c => c.Move == DriveMove.Land);
        Assert.Equal(DriveMove.Fly, commands[commands.Count - 1].Move);
        Assert.DoesNotContain(track, p => wall.Contains(p.X, p.Height, p.Y, 0.5f));
        Assert.True(body.Flying);
    }

    [Fact]
    public void LandsAfterStopAtGoal()
    {
        var body = new AirBody(new Position(-30, 200, 0), 200);
        var drive = new AirDrive(Nav(), Bricks.Flat(200), new Position(30, 200, 0), new DriveOptions { Air = new AirCosts(), Land = true }, background: false);
        var (state, commands, _, log) = Go(drive, body, 60);
        Assert.True(state.Status == DriveStatus.Arrived, $"{state.Status}: {state.Reason}\n{log}");
        Assert.Equal(DriveMove.Land, commands[commands.Count - 1].Move);
        Assert.False(body.Flying);
        Assert.Equal(200, body.At.Height, 0.01f);
        Assert.InRange(body.At.X, 28, 32);
    }

    [Fact]
    public void DoesNotLandInAggro()
    {
        // Цель в 10 м от моба с агром 8 и запасом 5: долетел, висит, «не сажусь»
        var body = new AirBody(new Position(-30, 200, 0), 200);
        var drive = new AirDrive(Nav(), Bricks.Flat(200), new Position(30, 200, 0),
            new DriveOptions { Air = new AirCosts(), Land = true, AggroMargin = 5 }, background: false);
        drive.SetMobs([new NavMob(7, new Position(40, 200, 0), 8)]);
        var (state, commands, _, _) = Go(drive, body, 60);
        Assert.Equal(DriveStatus.Failed, state.Status);
        Assert.Contains("не сажусь", state.Reason);
        Assert.DoesNotContain(commands, c => c.Move == DriveMove.Land);
        Assert.True(body.Flying);
    }

    [Fact]
    public void NoFlyerDoesNotPressFly()
    {
        var body = new AirBody(new Position(-30, 200, 0), 200) { HasFlyer = false };
        var drive = new AirDrive(Nav(), Bricks.Flat(200), new Position(30, 210, 0), new DriveOptions { Air = new AirCosts() }, background: false);
        var (state, commands, _, _) = Go(drive, body, 10);
        Assert.Equal(DriveStatus.Failed, state.Status);
        Assert.Contains("полётника нет", state.Reason);
        Assert.DoesNotContain(commands, c => c.Move == DriveMove.TakeOff);
    }

    [Fact]
    public void UnknownFlyingAnswersWithoutCommands()
    {
        // Сервер без поля «где перс»: понятный отказ, ни «Полёт», ни «лететь»
        var drive = new AirDrive(Nav(), Bricks.Flat(200), new Position(30, 210, 0), new DriveOptions { Air = new AirCosts() }, background: false);
        var step = drive.Tick(new DateTime(2026, 1, 1), new DriveHost(new Position(-30, 200, 0), HasFlyer: true));
        Assert.True(drive.Done);
        Assert.Equal(DriveStatus.Failed, drive.State.Status);
        Assert.Contains("не знаем, летит ли", drive.State.Reason);
        Assert.True(step.Command is null or { Move: DriveMove.Stand });
    }

    [Fact]
    public void StuckInAirFailsAfterRetries()
    {
        var body = new AirBody(new Position(-30, 210, 0), 200) { Flying = true, Frozen = true };
        var drive = new AirDrive(Nav(), Bricks.Flat(200), new Position(30, 210, 0), new DriveOptions { Air = new AirCosts() }, background: false);
        var (state, _, _, log) = Go(drive, body, 60);
        Assert.Equal(DriveStatus.Failed, state.Status);
        Assert.Contains("застрял", state.Reason);
        Assert.Equal(AirDrive.MaxStuck, log.Split('\n').Count(l => l.StartsWith("Застрял")));
    }
}
