using System;
using System.Linq;
using Notes.Core.Travel;
using Notes.Core.World;
using Notes.Tests.Fakes;
using Xunit;

namespace Notes.Tests.Travel;

/// <summary>Обход идущего агро-моба на настоящей сетке: сзади по ходу моба и без перекидывания стороны, когда моб встал.</summary>
public class MobBypassTests
{
    private const uint Wid = 0x80000001;
    private const int Aggro = 6;
    private const float Margin = Driver.AggroExtra;

    // Площадка 480…560 по обеим осям; перс идёт с юга на север по x = 520, моб — поперёк пути на y = 520
    private static readonly (float, float, float, float) Here = (480, 480, 560, 560);
    private static readonly Position Goal = new(520, 0, 545);

    private readonly FakeWorld _world = new() { Position = new Position(520, 0, 495) };
    private readonly DriveWorldOf _of = new();
    private readonly NpcInfo _wolf;

    public MobBypassTests()
    {
        _wolf = new NpcInfo(Wid, Wid, NpcKind.Mob, NpcState.Standing, 0, new Position(530, 0, 520), "Волк", 100)
            { Aggressive = true, AggroRadius = Aggro };
        _world.Npcs.Add(_wolf);
    }

    // Моб шагает seconds секунд со скоростью vx м/с (снимок каждые 0,25 с); после каждого снимка — мир в сетку
    private void Walk(NavWorld nav, float vx, double seconds)
    {
        for (var t = 0.0; t < seconds - 1e-6; t += 0.25)
        {
            _world.Wait(0.25);
            _world.Replace(_wolf, w => w with { Position = new Position(w.Position.X + vx * 0.25f, 0, w.Position.Y) });
            Feed(nav);
        }
    }

    private void Feed(NavWorld nav)
    {
        nav.Nav.SetMobs(_of.Read(_world.Snapshot(), Goal, Margin).Mobs, Margin);
        nav.Settle();
    }

    // Где путь проходит мимо моба: x всех точек пути (кроме начала) в полосе агра по y и x там, где ломаная пересекает линию y моба
    private (float MinX, float MaxX) PathNearMob(NavWorld nav)
    {
        var route = nav.Path(_world.Position.X, _world.Position.Y, 0, Goal.X, Goal.Y, 0);
        Assert.Equal(NavRouteStatus.Found, route.Status);
        var y = _wolf.Position.Y;
        var xs = route.Points.Skip(1).Where(p => Math.Abs(p.At.Y - y) <= Aggro + Margin).Select(p => p.At.X).ToList();
        for (var i = 1; i < route.Points.Count; i++)
        {
            var (a, b) = (route.Points[i - 1].At, route.Points[i].At);
            if ((a.Y - y) * (b.Y - y) <= 0 && a.Y != b.Y)
                xs.Add(a.X + (b.X - a.X) * (y - a.Y) / (b.Y - a.Y));
        }
        Assert.NotEmpty(xs);
        return (xs.Min(), xs.Max());
    }

    [Fact]
    public void WalkingMobIsPassedBehindAndSideIsKeptWhenItStops()
    {
        using var nav = new NavWorld(Here, (_, _) => 0);

        // Идёт на запад (с востока): обходим сзади — все точки пути у него восточнее
        Walk(nav, -2, 2);
        var behind = PathNearMob(nav);
        var mobX = _world.Snapshot().Npcs.Single().Position.X;
        Assert.True(behind.MinX > mobX, $"путь у моба от x = {behind.MinX} при мобе в {mobX}");

        // Встал (меньше 3 с), перс подходит ближе — на 15, 10 и 8 м до линии моба по y (последний — у самого края шара) путь по-прежнему с востока
        foreach (var y in new float[] { 505, 510, 512 })
        {
            _world.Position = new Position(520, 0, y);
            Walk(nav, 0, 0.75);
            behind = PathNearMob(nav);
            mobX = _world.Snapshot().Npcs.Single().Position.X;
            Assert.True(behind.MinX > mobX, $"после остановки, перс на y = {y}: путь у моба от x = {behind.MinX} при мобе в {mobX}");
        }

        // Развернулся и идёт на восток дольше окна снимков — обходим с запада
        Walk(nav, 2, 2);
        var west = PathNearMob(nav);
        mobX = _world.Snapshot().Npcs.Single().Position.X;
        Assert.True(west.MaxX < mobX, $"после разворота: путь у моба до x = {west.MaxX} при мобе в {mobX}");
    }
}
