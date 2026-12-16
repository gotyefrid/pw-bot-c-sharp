using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.GameFiles;
using Notes.Core.Travel;
using Notes.Core.World;
using Xunit;

namespace Notes.Tests.Travel;

/// <summary>
/// Переходы целиком, без игры: куски строит настоящий строитель с поиском переходов (<see cref="NavTileBuilder"/> +
/// <see cref="NavLinkFinder"/> на тех же телах), сетка — <see cref="NavMap"/>, ведёт <see cref="GroundDrive"/>, тело —
/// <see cref="FakeBody"/> (прыгает и падает). Оси точек: x — восток, y — север, h — высота.
/// </summary>
public class JumpIntegrationTests
{
    // Место вдали от границ квадратов карты 2×2 (квадрат 2: x 0…1024, y 0…1024); границы — по кускам 32 м
    private static readonly (float MinX, float MinY, float MaxX, float MaxY) Here = (480, 480, 576, 576);

    private static readonly NavCosts WithJumps = new() { Jumps = true };

    // Плита 1,4 м без пандуса x 515…525, y 515…525
    private static readonly ConvexBrush Plate = Bricks.Box(515, 515, -1, 525, 525, 1.4f);

    private static Position At(float x, float y, float h = 0) => new(x, h, y);

    // Ровное место с телами: переходы кусков — от строителя с Местностью, как у строителя склада
    private static NavWorld World(params ConvexBrush[] bodies)
    {
        var map = new FakeMap((_, _) => 0, null, bodies);
        var land = new Land((_, _) => 0, bodies);
        var builder = new NavTileBuilder(map, new NavSettings(), land);
        var links = new List<NavLink>();
        foreach (var (x, y) in builder.Grid.TilesIn(Here.MinX, Here.MinY, Here.MaxX, Here.MaxY))
            Assert.Null(builder.BuildTile(x, y, links).Error);
        return new NavWorld(Here, map, land, links: links);
    }

    private static int IndexOf(NavRoute route, NavLinkKind kind) => route.Points.ToList().FindIndex(p => p.Area == NavLink.AreaOf(kind));

    // Ведение от from к goal по сетке места, тело — на той же Местности
    private static (DriveRun Run, FakeBody Body) Drive(NavWorld world, Position from, Position goal, NavCosts? costs = null)
    {
        Assert.True(world.Nav.Prepare(from, goal).Wait(TimeSpan.FromSeconds(30)));
        var drive = new GroundDrive(new SyncMap(world.Nav), world.Land, goal, new DriveOptions { Costs = costs });
        var body = new FakeBody(world.Land, from);
        return (new DriveRun(drive, body), body);
    }

    [Fact]
    public void PlateIsJumpedOntoAndDescendedFrom()
    {
        using var world = World(Plate);

        // Путь на плиту — через прыжок, найденный строителем; место приземления — на плите
        var path = world.Path(500, 520, 0, 520, 520, 1.4f, WithJumps);
        Assert.Equal(NavRouteStatus.Found, path.Status);
        var j = IndexOf(path, NavLinkKind.Jump);
        Assert.True(j >= 0, string.Join("; ", path.Points));
        Assert.InRange(path.Points[j + 1].At.Height, 1.35f, 1.45f);

        // Водитель прыгает и доходит до цели на плите
        var (up, body) = Drive(world, At(500, 520), At(520, 520, 1.4f), WithJumps);
        Assert.True(up.Go(20).Status == DriveStatus.Arrived, up.Text);
        Assert.InRange(body.At.Height, 1.35f, 1.45f);
        Assert.Contains("Прыжок +1", up.Text);
        Assert.Contains("Сел в", up.Text);
        Assert.DoesNotContain("Промах", up.Text);
        Assert.Equal(0, up.State.Stuck);

        // Вниз — спуском (прыжки не нужны), без нажатий
        var (down, below) = Drive(world, At(520, 520, 1.4f), At(540, 520));
        Assert.True(down.Go(20).Status == DriveStatus.Arrived, down.Text);
        Assert.InRange(below.At.Height, -0.05f, 0.05f);
        Assert.Contains("Спуск 1", down.Text);
        Assert.Equal(0, below.Presses);
        Assert.DoesNotContain("Промах", down.Text);
        Assert.Equal(0, down.State.Stuck);
    }

    [Fact]
    public void GoalNearOnPlateIsJumpedToDirectly()
    {
        // Цель на плите в 8 м: путь — прыжок прямо к ней (две точки); водитель прыгает с места и садится у цели
        using var world = World(Plate);
        var (run, body) = Drive(world, At(510, 520), At(518, 520, 1.4f), WithJumps);
        Assert.True(run.Go(10).Status == DriveStatus.Arrived, run.Text);
        Assert.Equal(2, run.State.Points.Count);
        Assert.Equal(NavArea.Jump, run.State.Points[0].Area);
        Assert.InRange(body.At.Height, 1.35f, 1.45f);
        Assert.InRange(body.At.X, 517.5f, 518.5f);
        Assert.Equal(1, body.Presses);
        Assert.DoesNotContain("Промах", run.Text);
        Assert.InRange(run.Time, 1.5f, 3);
    }

    [Fact]
    public void WithoutJumpsPlateIsNearestButDescentStays()
    {
        using var world = World(Plate);

        // Прыжки выключены: на плиту пути нет — до ближайшего места у неё (в 6 м от цели — дальше 5 м, «не дойти»), без нажатий
        Assert.Equal(NavRouteStatus.Nearest, world.Path(500, 520, 0, 520, 520, 1.4f).Status);
        var (up, body) = Drive(world, At(500, 520), At(520, 520, 1.4f));
        var state = up.Go(20);
        Assert.True(state.Status == DriveStatus.Failed, up.Text);
        Assert.Contains("не дойти", state.Reason);
        Assert.InRange(body.At.Height, -0.05f, 0.05f);
        Assert.Equal(0, body.Presses);

        // Спуск с плиты — есть и без прыжков
        var down = world.Path(520, 520, 1.4f, 540, 520, 0);
        Assert.Equal(NavRouteStatus.Found, down.Status);
        Assert.True(IndexOf(down, NavLinkKind.Descent) >= 0, string.Join("; ", down.Points));
    }

    [Fact]
    public void RockAcrossTheWayIsJumpedOver()
    {
        // Камень 1,5 м шириной 1,5 м поперёк всего места: обойти негде — прыжок через; без прыжков — до ближайшего места
        using var world = World(Bricks.Box(515, 470, -1, 516.5f, 590, 1.5f));

        Assert.Equal(NavRouteStatus.Nearest, world.Path(500, 520, 0, 530, 520, 0).Status);
        var path = world.Path(500, 520, 0, 530, 520, 0, WithJumps);
        Assert.Equal(NavRouteStatus.Found, path.Status);
        Assert.True(IndexOf(path, NavLinkKind.Jump) >= 0, string.Join("; ", path.Points));

        var (run, body) = Drive(world, At(500, 520), At(530, 520), WithJumps);
        Assert.True(run.Go(20).Status == DriveStatus.Arrived, run.Text);
        Assert.True(body.At.X > 525, $"{body.At}");
        Assert.Contains("Прыжок", run.Text);
        Assert.DoesNotContain("Промах", run.Text);
        Assert.Equal(0, run.State.Stuck);
    }

    [Fact]
    public void ShortRockIsWalkedAroundWhenDetourIsCheaperThanJump()
    {
        // Камень 1,5 м длиной 4 м: строитель кладёт прыжок через его середину (в 2 м сбоку пешком не пройти), но обход — на ~1 м
        // длиннее прямой, а прыжок дороже бега на надбавку 0,3 с (~1,5 м): путь идёт в обход
        using var world = World(Bricks.Box(515, 518, -1, 516.5f, 522, 1.5f));
        var path = world.Path(500, 520, 0, 530, 520, 0, WithJumps);
        Assert.Contains(world.Nav.Links(505, 515, 515, 525).Result, s => s.Link.Kind == NavLinkKind.Jump && s.Start && s.End);
        Assert.Equal(NavRouteStatus.Found, path.Status);
        Assert.True(IndexOf(path, NavLinkKind.Jump) < 0, string.Join("; ", path.Points));
        Assert.Contains(path.Points, p => Math.Abs(p.At.Y - 520) > 2);
    }
}
