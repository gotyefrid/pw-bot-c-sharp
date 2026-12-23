using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using Notes.Core.GameFiles;
using Notes.Core.Travel;
using Notes.Core.World;
using Xunit;

namespace Notes.Tests.Travel;

public class AirDriveTests
{
    private const float Dt = 0.1f;

    // Перс в воздухе: «Полёт» на земле — через секунду в воздухе на метр выше; летит к точке команды 5,5 м/с; «Полёт» в воздухе —
    // слез, 0,5 с висит (как в игре — 0,3 с) и падает 10 м/с до земли. Вода (Surface над всей землёй): в полёте ниже поверхности не
    // опуститься (как в игре), падает до глубины плавания (1,4 м под поверхностью), «плыть в точку» — 3 м/с не выше неё и не ниже
    // дна; из-под воды (глубже 0,5 м) «Полёт» не взлетает. Hover — в полёте ниже стольких метров над землёй не опуститься: упёрся —
    // стоит целиком, вбок не скользит (как в игре над крышей). Hangs — столько раз слез и завис (не падает); «бежать в точку» (шаг в
    // сторону) — 5 м/с по горизонтали, после него зависаний на одно меньше
    private sealed class AirBody(Position at, float ground)
    {
        public float Hover;
        public int Hangs;
        public float FallSpeed = 10;
        public float SwimBelow = 1.4f;
        public Position At = at;
        public bool Flying;
        public bool HasFlyer = true;
        public bool Frozen;
        // Тело, которого нет в карте: полёт в него — стоит на месте
        public Func<Position, bool>? Unseen;
        public float? Surface;
        private float? _takeOff;
        private float _hang;
        private Position? _target;

        private float Floating => Surface is { } s && s > ground ? s - SwimBelow : ground;

        public bool InWater => !Flying && Surface is { } s && At.Height < s - 0.5f;

        public DriveHost Host => new(At, InWater: Surface is null ? null : InWater, Flying: Flying, HasFlyer: HasFlyer, Fly: 5.5f);

        public void Command(DriveCommand c)
        {
            switch (c.Move)
            {
                case DriveMove.TakeOff when !Flying && At.Height >= Floating - 0.1f:
                    _takeOff = 1;
                    break;
                case DriveMove.Land when Flying:
                    (Flying, _target, _hang) = (false, null, 0.5f);
                    break;
                case DriveMove.Run when !Flying && !InWater:
                    (_target, Hangs) = (c.To with { Height = At.Height }, Hangs - 1);
                    break;
                case DriveMove.Fly when Flying:
                case DriveMove.Swim when InWater:
                    _target = c.To;
                    break;
            }
        }

        public void Advance(float dt)
        {
            if (_takeOff is { } t && (_takeOff = t - dt) <= 0)
                (_takeOff, Flying, At, _target) = (null, true, new Position(At.X, At.Height + 1, At.Y), null);
            if (_target is { } run && !Flying && !InWater)
            {
                var d = At.HorizontalDistanceTo(run);
                var k = d <= 5 * dt ? 1 : 5 * dt / d;
                At = new Position(At.X + (run.X - At.X) * k, At.Height, At.Y + (run.Y - At.Y) * k);
            }
            else if (_target is { } to && !Frozen && (Flying || InWater))
            {
                var speed = Flying ? 5.5f : 3f;
                var d = At.DistanceTo(to);
                var k = d <= speed * dt ? 1 : speed * dt / d;
                var h = At.Height + (to.Height - At.Height) * k;
                if (Flying && h < ground + Hover)
                {
                    // До упора и стоп
                    k = At.Height > ground + Hover ? k * (At.Height - ground - Hover) / (At.Height - h) : 0;
                    h = At.Height + (to.Height - At.Height) * k;
                }
                var next = new Position(At.X + (to.X - At.X) * k, Flying ? Math.Max(h, Surface ?? h) : Math.Max(ground, Math.Min(Floating, h)),
                    At.Y + (to.Y - At.Y) * k);
                if (Unseen?.Invoke(next) != true)
                    At = next;
            }
            if (!Flying && (_hang -= dt) <= 0 && Hangs <= 0 && At.Height > Floating)
                At = new Position(At.X, Math.Max(Floating, At.Height - FallSpeed * dt), At.Y);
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

    // Шаги по 0,1 с от времени from до seconds; each — перед шагом (время с начала, с): опыт меняет мобов
    private static void Fly(AirDrive drive, AirBody body, float seconds, Action<float>? each = null, float from = 0)
    {
        var start = new DateTime(2026, 1, 1);
        for (var t = from; t < seconds && !drive.Done; t += Dt)
        {
            each?.Invoke(t);
            if (drive.Tick(start.AddSeconds(t), body.Host).Command is { } c)
                body.Command(c);
            body.Advance(Dt);
        }
    }

    // Полёт в 300 м вокруг стенки, цель за ней
    private static (AirNav Nav, AirBody Body, AirDrive Drive) Around(AirCosts? costs = null)
    {
        var nav = Nav(Bricks.Box(-1, -30, 195, 1, 30, 400));
        var body = new AirBody(new Position(-150, 200, 0), 200) { Flying = true };
        return (nav, body, new AirDrive(nav, Bricks.Flat(200), new Position(150, 210, 0), new DriveOptions { Air = costs ?? new AirCosts() }, background: false));
    }

    [Fact]
    public void SamePlanIsNotRepeatedEverySecond()
    {
        // Мобов нет, карта и цель те же: путь ищется раз (и ещё раз по сроку SameKeep), а не каждую секунду — было 20 поисков за 20 с
        var (nav, body, drive) = Around();
        Fly(drive, body, 20);
        Assert.False(drive.Done);
        Assert.Equal(DriveStatus.Walking, drive.State.Status);
        Assert.InRange(nav.Searches, 1, 3);
    }

    [Fact]
    public void TooLongSearchIsNotRepeatedEverySecond()
    {
        // Цель за стеной, которую не обойти в предел кубов: путь до лучшего места ищется раз, а не каждую секунду — было 20 поисков за 20 с
        var nav = Nav(Bricks.Box(-1, -1500, 100, 1, 1500, 700));
        var body = new AirBody(new Position(-150, 200, 0), 200) { Flying = true };
        var drive = new AirDrive(nav, Bricks.Flat(200), new Position(150, 210, 0), new DriveOptions { Air = new AirCosts { MaxCells = 300 } }, background: false);
        Fly(drive, body, 20);
        Assert.Equal(DriveStatus.Walking, drive.State.Status);
        Assert.Contains("не уложился", drive.State.Reason);
        Assert.InRange(nav.Searches, 1, 3);
    }

    [Fact]
    public void MovingMobMakesPlanBeSearchedAgain()
    {
        // Моб идёт — каждый новый снимок другой: путь заново раз в секунду, как раньше (шар агра у пути сдвигается)
        var (nav, body, drive) = Around();
        Fly(drive, body, 8, t => drive.SetMobs([new NavMob(7, new Position(-100 + t, 200, 80), 8)]));
        Assert.InRange(nav.Searches, 7, 9);
    }

    [Fact]
    public void MovingMobOnLongFlightIsSearchedNearbyNotToTheGoal()
    {
        // Цель далеко, рядом ходит моб: каждую секунду путь ищется, но весь — раз в SameKeep, остальное — участок у моба
        var nav = Nav(Bricks.Box(399, -60, 195, 401, 60, 300));
        var body = new AirBody(new Position(-900, 210, 0), 200) { Flying = true };
        var drive = new AirDrive(nav, Bricks.Flat(200), new Position(900, 210, 0), new DriveOptions { Air = new AirCosts() }, background: false);
        Fly(drive, body, 25, t => drive.SetMobs([new NavMob(7, new Position(body.At.X + 40, 200, 20 + t), 8)]));
        Assert.Equal(DriveStatus.Walking, drive.State.Status);
        Assert.InRange(nav.Searches, 20, 27);
        Assert.InRange(nav.Searches - nav.NearSearches, 1, 3);
        Assert.Equal(900, drive.State.Points[drive.State.Points.Count - 1].At.X, 1f);
    }

    [Fact]
    public void StandingMobDoesNotMakePlanBeSearchedAgain()
    {
        // Моб стоит (снимки одинаковые) — как без мобов: поиск раз, а не каждую секунду
        var (nav, body, drive) = Around();
        Fly(drive, body, 8, _ => drive.SetMobs([new NavMob(7, new Position(-100, 200, 80), 8)]));
        Assert.InRange(nav.Searches, 1, 2);
    }

    [Fact]
    public void NewMobAppearingMidFlightIsSeenAtNextSecond()
    {
        var (nav, body, drive) = Around();
        Fly(drive, body, 4);
        var before = nav.Searches;
        Fly(drive, body, 8, _ => drive.SetMobs([new NavMob(7, new Position(-100, 200, 80), 8)]), from: 4);
        Assert.Equal(before + 1, nav.Searches);
    }

    [Fact]
    public void FliesStraightWhileMapBuildsThenByMap()
    {
        // Карта квадрата строится, пока не открыт затвор: перс не висит — через секунду напрямик; карта готова — путь по ней (над стеной)
        var gate = new ManualResetEventSlim();
        var wall = Bricks.Box(-1, -30, 195, 1, 30, 230);
        var grid = new NavGrid(2048, 2048, new NavSettings());
        var nav = new AirNav(grid, q =>
        {
            gate.Wait(TimeSpan.FromSeconds(30));
            var (minX, minY, _, _) = grid.QuadBounds(q);
            return AirMap.Build(minX, minY, (_, _) => 200, [wall]);
        }, (_, _) => 200);
        var body = new AirBody(new Position(-30, 200, 0), 200);
        var drive = new AirDrive(nav, Bricks.Flat(200), new Position(30, 210, 0), new DriveOptions { Air = new AirCosts() });
        var clock = new DateTime(2026, 1, 1);
        var log = new List<string>();
        void Step(bool move)
        {
            var step = drive.Tick(clock, body.Host);
            if (step.Command is { } c)
                body.Command(c);
            log.AddRange(step.Log);
            if (!move)
                return;
            body.Advance(Dt);
            clock = clock.AddSeconds(Dt);
        }

        // Взлёт ~1 с, висит не дольше MapWait, дальше — к цели
        for (var i = 0; i < 50; i++)
            Step(true);
        Assert.True(drive.State.Status == DriveStatus.Direct, $"{drive.State.Status}: {drive.State.Reason}\n{string.Join("\n", log)}");
        Assert.True(body.At.X > -20, $"висел: {body.At}");

        gate.Set();
        for (var i = 0; i < 500 && drive.State.Status != DriveStatus.Walking; i++)
        {
            Step(false);
            Thread.Sleep(10);
        }
        Assert.True(drive.State.Status == DriveStatus.Walking, $"{drive.State.Status}: {drive.State.Reason}\n{string.Join("\n", log)}");
        Assert.True(drive.State.Points.Max(p => p.At.Height) > 230, "путь по карте — над стеной");

        for (var i = 0; i < 600 && !drive.Done; i++)
            Step(true);
        Assert.True(drive.State.Status == DriveStatus.Arrived, $"{drive.State.Status}: {drive.State.Reason}\n{string.Join("\n", log)}");
    }

    // Воздушная карта, которая «строится», пока не открыт затвор (поиск пути ждёт её)
    private static AirNav GatedNav(ManualResetEventSlim gate)
    {
        var grid = new NavGrid(2048, 2048, new NavSettings());
        return new AirNav(grid, q =>
        {
            gate.Wait(TimeSpan.FromSeconds(30));
            var (minX, minY, _, _) = grid.QuadBounds(q);
            return AirMap.Build(minX, minY, (_, _) => 200, []);
        }, (_, _) => 200);
    }

    [Fact]
    public void StraightWhileMapBuildsClimbsToCruiseFirst()
    {
        // Карта строится, высота перелёта 260 задана, перс на 205: «напрямик» — не в цель на своей высоте (там холм), а вверх, над цель, к цели
        var gate = new ManualResetEventSlim();
        try
        {
            var body = new AirBody(new Position(-30, 205, 0), 200) { Flying = true };
            var drive = new AirDrive(GatedNav(gate), Bricks.Flat(200), new Position(300, 210, 0),
                new DriveOptions { Air = new AirCosts { Cruise = 260 } });
            var commands = new List<DriveCommand>();
            var start = new DateTime(2026, 1, 1);
            for (var t = 0f; t < 6; t += Dt)
            {
                if (drive.Tick(start.AddSeconds(t), body.Host).Command is { } c)
                {
                    commands.Add(c);
                    body.Command(c);
                }
                body.Advance(Dt);
                Thread.Sleep(2);
            }
            Assert.Equal(DriveStatus.Direct, drive.State.Status);
            Assert.Contains(commands, c => c.Move == DriveMove.Fly && c.To == new Position(-30, 260, 0));
            Assert.DoesNotContain(commands, c => c.Move == DriveMove.Fly && c.To.X > -20 && c.To.Height < 250);
        }
        finally
        {
            gate.Set();
        }
    }

    [Fact]
    public void StraightThatHitsHillWaitsForMapInsteadOfCountingStuck()
    {
        // Карта строится, напрямик упёрся (перс не двигается) — не «застрял 6 раз»: висит, в лог одна строка, счёт 0; карта готова — летит по пути
        var gate = new ManualResetEventSlim();
        try
        {
            var body = new AirBody(new Position(-30, 210, 0), 200) { Flying = true, Frozen = true };
            var drive = new AirDrive(GatedNav(gate), Bricks.Flat(200), new Position(30, 210, 0), new DriveOptions { Air = new AirCosts() });
            var clock = new DateTime(2026, 1, 1);
            var log = new List<string>();
            DriveCommand? last = null;
            void Step(bool move = true)
            {
                var step = drive.Tick(clock, body.Host);
                if (step.Command is { } c)
                {
                    last = c;
                    body.Command(c);
                }
                log.AddRange(step.Log);
                if (!move)
                    return;
                body.Advance(Dt);
                clock = clock.AddSeconds(Dt);
            }

            for (var i = 0; i < 200; i++)
                Step();
            Assert.True(drive.State.Status == DriveStatus.Direct, $"{drive.State.Status}: {drive.State.Reason}\n{string.Join("\n", log)}");
            Assert.Equal(0, drive.State.Stuck);
            Assert.Single(log, l => l == "Напрямик упёрся — жду карту места");
            Assert.Equal(DriveMove.Fly, last!.Value.Move);
            Assert.True(last.Value.To.DistanceTo(body.At) < 0.5f, $"{last} / {body.At}");

            gate.Set();
            for (var i = 0; i < 500 && drive.State.Status != DriveStatus.Walking; i++)
            {
                Step(false);
                Thread.Sleep(10);
            }
            Assert.True(drive.State.Status == DriveStatus.Walking, $"{drive.State.Status}: {drive.State.Reason}\n{string.Join("\n", log)}");
            body.Frozen = false;
            for (var i = 0; i < 600 && !drive.Done; i++)
                Step();
            Assert.True(drive.State.Status == DriveStatus.Arrived, $"{drive.State.Status}: {drive.State.Reason}\n{string.Join("\n", log)}");
        }
        finally
        {
            gate.Set();
        }
    }

    [Fact]
    public void SearchErrorsThreeInARowAreFailureNotEndlessLog()
    {
        // Карта квадрата не читается (исключение в фоне): три ошибки подряд — «не долететь», а не строка в лог раз в секунду до срока
        var grid = new NavGrid(2048, 2048, new NavSettings());
        var nav = new AirNav(grid, _ => throw new System.IO.IOException("файл занят"), (_, _) => 200);
        var body = new AirBody(new Position(-30, 200, 0) , 200) { Flying = true };
        var drive = new AirDrive(nav, Bricks.Flat(200), new Position(30, 210, 0), new DriveOptions { Air = new AirCosts() });
        var clock = new DateTime(2026, 1, 1);
        var log = new List<string>();
        for (var i = 0; i < 600 && !drive.Done; i++)
        {
            var step = drive.Tick(clock, body.Host);
            log.AddRange(step.Log);
            clock = clock.AddSeconds(Dt);
            Thread.Sleep(5);
        }
        Assert.Equal(DriveStatus.Failed, drive.State.Status);
        Assert.Contains("не долететь", drive.State.Reason);
        Assert.Equal(3, log.Count(l => l.StartsWith("Путь в воздухе: ошибка")));
    }

    [Fact]
    public void SuccessfulSearchResetsErrorCount()
    {
        // Две ошибки, удача, потом ещё три: провал — на пятой ошибке (третьей после удачи), а не на третьей (счётчик «подряд»)
        var grid = new NavGrid(2048, 2048, new NavSettings());
        var fail = true;
        var nav = new AirNav(grid, q =>
        {
            var (minX, minY, _, _) = grid.QuadBounds(q);
            return AirMap.Build(minX, minY, (_, _) => 200, []);
        }, (_, _) => Volatile.Read(ref fail) ? throw new System.IO.IOException("файл занят") : 200);
        var body = new AirBody(new Position(-30, 200, 0), 200) { Flying = true, Frozen = true };
        var drive = new AirDrive(nav, Bricks.Flat(200), new Position(30, 210, 0), new DriveOptions { Air = new AirCosts() });
        var clock = new DateTime(2026, 1, 1);
        var errors = 0;
        for (var i = 0; i < 1500 && !drive.Done; i++)
        {
            errors += drive.Tick(clock, body.Host).Log.Count(l => l.StartsWith("Путь в воздухе: ошибка"));
            if (errors == 2 && drive.State.Status != DriveStatus.Walking)
                Volatile.Write(ref fail, false);
            else if (drive.State.Status == DriveStatus.Walking)
                Volatile.Write(ref fail, true);
            clock = clock.AddSeconds(Dt);
            Thread.Sleep(5);
        }
        Assert.Equal(DriveStatus.Failed, drive.State.Status);
        Assert.Equal(5, errors);
    }

    [Fact]
    public void SearchFailureInFlightHoversInsteadOfFlyingOnToOldGoal()
    {
        // Летим к дальней цели; цель сдвинули в сплошное тело — пути нет: «не долететь» и команда «зависнуть» здесь, а не полёт дальше
        // по последней команде (к старой цели)
        var block = Bricks.Box(450, -50, 100, 550, 50, 400);
        var body = new AirBody(new Position(-30, 200, 0), 200) { Flying = true };
        var drive = new AirDrive(Nav(block), Bricks.Flat(200), new Position(300, 200, 0), new DriveOptions { Air = new AirCosts() }, background: false);
        var start = new DateTime(2026, 1, 1);
        DriveCommand? last = null;
        for (var t = 0f; t < 30 && !drive.Done; t += Dt)
        {
            if (Math.Abs(t - 3) < 1e-3f)
                drive.MoveGoal(new Position(500, 210, 0));
            var step = drive.Tick(start.AddSeconds(t), body.Host);
            if (step.Command is { } c)
            {
                last = c;
                body.Command(c);
            }
            body.Advance(Dt);
        }
        Assert.Equal(DriveStatus.Failed, drive.State.Status);
        Assert.True(body.At.X > -20, $"перс не летел: {body.At}");
        Assert.Equal(DriveMove.Fly, last!.Value.Move);
        Assert.True(last.Value.To.DistanceTo(body.At) < 1, $"{last} / {body.At}");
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
    public void LandsOutOfAggroNearby()
    {
        // Цель в 10 м от моба с агром 8 и запасом 5: долетел, висит — садится не там, а рядом вне агра (с запасом 2 м)
        var body = new AirBody(new Position(-30, 210, 0), 200);
        var drive = new AirDrive(Nav(), Bricks.Flat(200), new Position(30, 210, 0),
            new DriveOptions { Air = new AirCosts(), Land = true, AggroMargin = 5 }, background: false);
        var mob = new Position(40, 200, 0);
        drive.SetMobs([new NavMob(7, mob, 8)]);
        var (state, commands, track, log) = Go(drive, body, 60);
        Assert.True(state.Status == DriveStatus.Arrived, $"{state.Status}: {state.Reason}\n{log}");
        Assert.Contains("рядом агр моба", log);
        Assert.Single(commands, c => c.Move == DriveMove.Land);
        Assert.False(body.Flying);
        // Место — с запасом 2 м сверх агра; долетел к нему — ближе метра
        Assert.InRange(body.At.HorizontalDistanceTo(mob), 8 + 5 + 2 - 1, 30);
        // Сел, где висел: после «Полёт» по горизонтали не сдвинулся
        Assert.True(body.At.HorizontalDistanceTo(track[track.Count - 1]) < 0.01f);
        Assert.Equal(new Position(30, 210, 0), state.Goal);
    }

    [Fact]
    public void LandsOutOfGuardAggroOfGoal()
    {
        // Цель в агре сторожа (его в препятствиях пути нет — к нему и летим): долетел, висит над целью — садится не там, а вне агра
        // с запасом 2 м; путь к цели — тот же, что без сторожа
        var goal = new Position(30, 210, 0);
        var guard = new NavMob(7, new Position(40, 200, 0), 8);
        var options = new DriveOptions { Air = new AirCosts(), Land = true, AggroMargin = 5 };
        var plain = new AirDrive(Nav(), Bricks.Flat(200), goal, options, background: false);
        var plainRun = Go(plain, new AirBody(new Position(-30, 210, 0), 200), 30);

        var body = new AirBody(new Position(-30, 210, 0), 200);
        var drive = new AirDrive(Nav(), Bricks.Flat(200), goal, options, background: false);
        drive.SetMobs([], [guard]);
        var (state, commands, track, log) = Go(drive, body, 60);

        Assert.True(state.Status == DriveStatus.Arrived, $"{state.Status}: {state.Reason}\n{log}");
        Assert.Contains("рядом агр моба", log);
        Assert.Single(commands, c => c.Move == DriveMove.Land);
        Assert.False(body.Flying);
        Assert.InRange(body.At.HorizontalDistanceTo(guard.At), 8 + 5 + 2 - 1, 30);
        // К цели летел так же, как без сторожа: до первой остановки над ней дорога та же
        Assert.Equal(plainRun.Track.TakeWhile(p => p.X < 29).Count(), track.TakeWhile(p => p.X < 29).Count());
        Assert.All(track.TakeWhile(p => p.X < 29), p => Assert.True(Math.Abs(p.Y) < 0.01f, $"{p}"));
    }

    [Fact]
    public void LandsOutOfFlyingGuardAggroOfGoal()
    {
        // Летающий сторож (OnGround = false) — то же правило: шар не зависит от среды моба
        var body = new AirBody(new Position(-30, 210, 0), 200);
        var drive = new AirDrive(Nav(), Bricks.Flat(200), new Position(30, 210, 0),
            new DriveOptions { Air = new AirCosts(), Land = true, AggroMargin = 5 }, background: false);
        var guard = new NavMob(7, new Position(40, 215, 0), 8, OnGround: false);
        drive.SetMobs([], [guard]);
        var (state, _, _, log) = Go(drive, body, 60);

        Assert.True(state.Status == DriveStatus.Arrived, $"{state.Status}: {state.Reason}\n{log}");
        Assert.Contains("рядом агр моба", log);
        Assert.InRange(body.At.HorizontalDistanceTo(guard.At), 8 + 5 + 2 - 1, 30);
    }

    [Fact]
    public void LandsAwayFromSteepSlopeBelow()
    {
        // Под целью полоса кручи (60°) шириной 8 м, вокруг ровно: сесть на неё нельзя — к ближнему годному месту, там сесть
        var land = new Land((x, _) => x < 26 ? 200 : x > 34 ? 200 + 8 * Bricks.Slope(60) : 200 + (x - 26) * Bricks.Slope(60), []);
        var body = new AirBody(new Position(-30, 230, 0), 200);
        var drive = new AirDrive(Nav(), land, new Position(30, 230, 0), new DriveOptions { Air = new AirCosts(), Land = true }, background: false);
        var (state, commands, _, log) = Go(drive, body, 60);
        Assert.True(state.Status == DriveStatus.Arrived, $"{state.Status}: {state.Reason}\n{log}");
        Assert.Contains("внизу не встать — сяду в", log);
        Assert.Single(commands, c => c.Move == DriveMove.Land);
        Assert.False(body.Flying);
        Assert.True(body.At.X is < 26 or > 34, $"{body.At}");
        Assert.NotNull(land.Footing(body.At.X, body.At.Y, 230));
    }

    [Fact]
    public void NoFootingAnywhereNearFailsWithoutMovingToBadSpot()
    {
        // Рельеф ступеньками по 2 м через метр — круча везде: место посадки не берётся (не летим на другое такое же), «садиться негде»
        var land = new Land((x, _) => 200 + 2 * (float)(Math.Floor(x) % 2), []);
        var body = new AirBody(new Position(-30, 210, 0), 200);
        var drive = new AirDrive(Nav(), land, new Position(30, 210, 0), new DriveOptions { Air = new AirCosts(), Land = true }, background: false);
        var (state, commands, _, log) = Go(drive, body, 60);
        Assert.Equal(DriveStatus.Failed, state.Status);
        Assert.Contains("внизу не встать — садиться негде", state.Reason);
        Assert.DoesNotContain("сяду в", log);
        Assert.DoesNotContain(commands, c => c.Move == DriveMove.Land);
    }

    [Fact]
    public void UnknownGroundDoesNotBlockLanding()
    {
        // Рельефа не знаем (за краем карты): как раньше — садимся, пол неизвестен
        var land = new Land((_, _) => null, []);
        var body = new AirBody(new Position(-30, 210, 0), 200);
        var drive = new AirDrive(Nav(), land, new Position(30, 210, 0), new DriveOptions { Air = new AirCosts(), Land = true }, background: false);
        var (state, commands, _, log) = Go(drive, body, 60);
        Assert.True(state.Status == DriveStatus.Arrived, $"{state.Status}: {state.Reason}\n{log}");
        Assert.DoesNotContain("внизу не встать", log);
        Assert.Single(commands, c => c.Move == DriveMove.Land);
    }

    [Fact]
    public void LandsOnDryGroundNotIntoWater()
    {
        // Под целью пруд 20×20 (вода на 1 м): сесть — на ближайшей суше, где воды ближе 5 м нет
        var land = new Land((_, _) => 200, [], Bricks.Pool(20, -10, 20, 201));
        var body = new AirBody(new Position(-30, 210, 0), 200);
        var drive = new AirDrive(Nav(), land, new Position(30, 210, 0), new DriveOptions { Air = new AirCosts(), Land = true }, background: false);
        var (state, _, _, log) = Go(drive, body, 60);
        Assert.True(state.Status == DriveStatus.Arrived, $"{state.Status}: {state.Reason}\n{log}");
        Assert.Contains("под персом вода", log);
        Assert.False(body.Flying);
        Assert.Equal(false, land.WaterWithin(body.At.X, body.At.Y, 4.5f));
    }

    [Fact]
    public void LandingSpotOnHighBankIsAboveIt()
    {
        // Пруд в низине, берег на 214,5 — выше перса над водой (210): к месту посадки — над берегом, а не в склон
        var land = new Land((x, y) => x is >= 20 and <= 40 && y is >= -10 and <= 10 ? 200 : 214.5f, [], Bricks.Pool(20, -10, 20, 201));
        var body = new AirBody(new Position(30, 210, 0), 200) { Flying = true };
        var drive = new AirDrive(Nav(), land, new Position(30, 210, 0), new DriveOptions { Air = new AirCosts(), Land = true }, background: false);
        var (_, commands, _, log) = Go(drive, body, 5);
        Assert.Contains("под персом вода — сяду", log);
        Assert.Contains(commands, c => c.Move == DriveMove.Fly && c.To.Height >= 216.5f - 0.01f);
    }

    [Fact]
    public void NoDryLandNearFails()
    {
        // Вода на 100 м вокруг: садиться негде — «не дойти» в воздухе, «Полёт» не жал
        var land = new Land((_, _) => 200, [], Bricks.Pool(-50, -50, 100, 201));
        var body = new AirBody(new Position(-10, 210, 0), 200);
        var drive = new AirDrive(Nav(), land, new Position(0, 210, 0), new DriveOptions { Air = new AirCosts(), Land = true }, background: false);
        var (state, commands, _, _) = Go(drive, body, 30);
        Assert.Equal(DriveStatus.Failed, state.Status);
        Assert.Contains("садиться негде", state.Reason);
        Assert.DoesNotContain(commands, c => c.Move == DriveMove.Land);
        Assert.True(body.Flying);
    }

    [Fact]
    public void TakesOffFromUnderWater()
    {
        // Перс в озере на 3 м под поверхностью: «плыть вверх» до поверхности, там «Полёт», дальше — к цели
        var land = new Land((_, _) => 195, [], Bricks.Pool(-100, -100, 200, 205));
        var body = new AirBody(new Position(0, 200, 0), 195) { Surface = 205 };
        var drive = new AirDrive(Nav(), land, new Position(20, 215, 0), new DriveOptions { Air = new AirCosts() }, background: false);
        var (state, commands, _, log) = Go(drive, body, 60);
        Assert.True(state.Status == DriveStatus.Arrived, $"{state.Status}: {state.Reason}\n{log}");
        Assert.Contains("всплываю", log);
        var takeOff = commands.FindIndex(c => c.Move == DriveMove.TakeOff);
        Assert.True(takeOff > 0, log);
        Assert.All(commands.Take(takeOff), c => Assert.Equal(DriveMove.Swim, c.Move));
        Assert.Single(commands, c => c.Move == DriveMove.TakeOff);
    }

    [Theory]
    [InlineData(1.4f)]
    [InlineData(1.75f)]
    public void TakesOffFromWaterAtOwnSwimDepth(float swimBelow)
    {
        // Перс держится на плаву на своей глубине (1,4 — обычный, 1,75 — самый рослый) и выше не поднимается: взлетает
        var land = new Land((_, _) => 195, [], Bricks.Pool(-100, -100, 200, 205));
        var body = new AirBody(new Position(0, 205 - swimBelow, 0), 195) { Surface = 205, SwimBelow = swimBelow };
        var drive = new AirDrive(Nav(), land, new Position(20, 215, 0), new DriveOptions { Air = new AirCosts() }, background: false);
        var (state, commands, _, log) = Go(drive, body, 60);
        Assert.True(state.Status == DriveStatus.Arrived, $"{state.Status}: {state.Reason}\n{log}");
        Assert.Single(commands, c => c.Move == DriveMove.TakeOff);
    }

    [Fact]
    public void StuckUnderWaterIsNotSurfaced()
    {
        // 3 м под водой и выше не поднимается (упёрся в тело): не «всплыл» — «Полёт» не жмём, в итоге «не всплыл»
        var land = new Land((_, _) => 195, [], Bricks.Pool(-100, -100, 200, 205));
        var body = new AirBody(new Position(0, 202, 0), 195) { Surface = 205, Frozen = true };
        var drive = new AirDrive(Nav(), land, new Position(20, 215, 0), new DriveOptions { Air = new AirCosts() }, background: false);
        var (state, commands, _, _) = Go(drive, body, 60);
        Assert.Equal(DriveStatus.Failed, state.Status);
        Assert.Contains("не всплыл", state.Reason);
        Assert.DoesNotContain(commands, c => c.Move == DriveMove.TakeOff);
    }

    [Fact]
    public void TakeOffFromWaterFailsAfterThreeTries()
    {
        // На поверхности «Полёт» не взлетает (нет места): 3 раза — «не взлетел из воды»
        var land = new Land((_, _) => 195, [], Bricks.Pool(-100, -100, 200, 205));
        var body = new AirBody(new Position(0, 203.6f, 0), 195) { Surface = 205, Frozen = true };
        var drive = new AirDrive(Nav(), land, new Position(20, 215, 0), new DriveOptions { Air = new AirCosts() }, background: false);
        body.Command(new DriveCommand(DriveMove.Swim, body.At));
        var commands = new List<DriveCommand>();
        var start = new DateTime(2026, 1, 1);
        for (var t = 0f; t < 30 && !drive.Done; t += Dt)
            if (drive.Tick(start.AddSeconds(t), body.Host with { Flying = false }).Command is { } c)
                commands.Add(c);
        Assert.Equal(DriveStatus.Failed, drive.State.Status);
        Assert.Contains("не взлетел из воды за 3", drive.State.Reason);
        Assert.Equal(3, commands.Count(c => c.Move == DriveMove.TakeOff));
    }

    [Fact]
    public void WithoutAirMapFliesStraight()
    {
        // Карты места нет (подземелье, нет файлов): прямо к цели, одна строка в лог
        var body = new AirBody(new Position(-30, 200, 0), 200);
        var drive = new AirDrive(null, Bricks.Flat(200), new Position(30, 210, 0), new DriveOptions { Air = new AirCosts() }, background: false);
        var (state, commands, _, log) = Go(drive, body, 30);
        Assert.True(state.Status == DriveStatus.Arrived, $"{state.Status}: {state.Reason}\n{log}");
        Assert.Single(log.Split('\n'), l => l.StartsWith("Лечу напрямик (карты места нет)"));
        // После взлёта — одна команда «лететь» прямо в цель
        Assert.Single(commands, c => c.Move == DriveMove.Fly && c.To == new Position(30, 210, 0));
    }

    // Ни один отрезок пути не входит в шар (радиус агра + запас)
    private static void AssertOutside(IReadOnlyList<NavPoint> points, NavMob mob, float margin)
    {
        for (var i = 1; i < points.Count; i++)
            Assert.True(AirNav.SegmentDistance(points[i - 1].At, points[i].At, mob.At) > mob.AggroRadius + margin,
                $"отрезок {i} входит в шар: {string.Join(" ", points.Select(p => p.At))}");
    }

    [Fact]
    public void WithoutAirMapFliesOverAggroBallOnStraight()
    {
        // Карты нет, на прямой шар наземного моба (агр 8 + запас 2, верх 210): вверх, над шаром (не ниже 212), к цели; шар не задет
        var body = new AirBody(new Position(-40, 205, 0), 200) { Flying = true };
        var mob = new NavMob(7, new Position(0, 200, 0), 8);
        var drive = new AirDrive(null, Bricks.Flat(200), new Position(40, 205, 0),
            new DriveOptions { Air = new AirCosts(), AggroMargin = 2 }, background: false);
        drive.SetMobs([mob]);
        var (state, _, track, log) = Go(drive, body, 60);
        Assert.True(state.Status == DriveStatus.Arrived, $"{state.Status}: {state.Reason}\n{log}");
        Assert.Equal(4, state.Points.Count);
        Assert.True(state.Points[1].At.Height >= 212 - 0.01f, $"{state.Points[1].At}");
        AssertOutside(state.Points, mob, 2);
        Assert.All(track, p => Assert.True(p.DistanceTo(mob.At) > 8 + 2 - 0.5f, $"перс в шаре: {p}"));
    }

    [Fact]
    public void WithoutAirMapStraightIsKeptWhenMobIsOffTheLine()
    {
        // Шар в стороне от прямой — маршрут прежний: две точки, высота не меняется
        var body = new AirBody(new Position(-40, 205, 0), 200) { Flying = true };
        var drive = new AirDrive(null, Bricks.Flat(200), new Position(40, 205, 0),
            new DriveOptions { Air = new AirCosts(), AggroMargin = 2 }, background: false);
        drive.SetMobs([new NavMob(7, new Position(0, 200, 30), 8)]);
        var (state, commands, _, log) = Go(drive, body, 60);
        Assert.True(state.Status == DriveStatus.Arrived, $"{state.Status}: {state.Reason}\n{log}");
        Assert.Equal(2, state.Points.Count);
        Assert.DoesNotContain(commands, c => c.Move == DriveMove.Fly && c.To.Height > 206);
    }

    [Fact]
    public void StraightWhileMapBuildsFliesOverAggroBall()
    {
        // Карта строится (затвор закрыт), на прямой шар: напрямик — над шаром, а не сквозь него
        var gate = new ManualResetEventSlim();
        try
        {
            var body = new AirBody(new Position(-40, 205, 0), 200) { Flying = true };
            var mob = new NavMob(7, new Position(0, 200, 0), 8);
            var drive = new AirDrive(GatedNav(gate), Bricks.Flat(200), new Position(40, 205, 0),
                new DriveOptions { Air = new AirCosts(), AggroMargin = 2 });
            drive.SetMobs([mob]);
            var start = new DateTime(2026, 1, 1);
            var track = new List<Position>();
            for (var t = 0f; t < 12; t += Dt)
            {
                if (drive.Tick(start.AddSeconds(t), body.Host).Command is { } c)
                    body.Command(c);
                body.Advance(Dt);
                track.Add(body.At);
                Thread.Sleep(2);
            }
            Assert.Equal(DriveStatus.Direct, drive.State.Status);
            AssertOutside(drive.State.Points, mob, 2);
            Assert.True(drive.State.Points.Max(p => p.At.Height) >= 212 - 0.01f);
            Assert.All(track, p => Assert.True(p.DistanceTo(mob.At) > 8 + 2 - 0.5f, $"перс в шаре: {p}"));
        }
        finally
        {
            gate.Set();
        }
    }

    [Fact]
    public void StraightKeepsLineAndLogsOnceWhenBallReachesCeiling()
    {
        // Шар до самого потолка полёта: над ним не пролететь — прямая как есть, строка в лог одна
        var body = new AirBody(new Position(-40, 700, 0), 200) { Flying = true };
        var drive = new AirDrive(null, Bricks.Flat(200), new Position(40, 700, 0),
            new DriveOptions { Air = new AirCosts(), AggroMargin = 2 }, background: false);
        drive.SetMobs([new NavMob(7, new Position(0, 700, 0), 8, OnGround: false)]);
        var (state, _, _, log) = Go(drive, body, 60);
        Assert.Equal(2, state.Points.Count);
        Assert.Single(log.Split('\n'), l => l.Contains("агр моба не обойти сверху"));
    }

    [Fact]
    public void TakeOffHereHovers()
    {
        // Взлететь и висеть: цель — где стоит
        var body = new AirBody(new Position(0, 200, 0), 200);
        var drive = new AirDrive(Nav(), Bricks.Flat(200), new Position(0, 200, 0), new DriveOptions { Air = new AirCosts() }, background: false);
        var (state, commands, _, log) = Go(drive, body, 10);
        Assert.True(state.Status == DriveStatus.Arrived, $"{state.Status}: {state.Reason}\n{log}");
        Assert.Equal(DriveMove.TakeOff, commands[0].Move);
        Assert.True(body.Flying);
    }

    [Fact]
    public void FarGoalBelowIsFlownStraightNotOverThenDown()
    {
        // С высоты 100 м над целью и 100 м по горизонтали — наискось в точку на 5 м над целью (~138 м), потом отвесно: ~143 м, а не
        // над цель и отвесно (200 м); к самой цели наискось — нет (у земли ниже ~1,6 м над полом не опуститься)
        var body = new AirBody(new Position(-100, 300, 0), 200) { Flying = true };
        var drive = new AirDrive(Nav(), Bricks.Flat(200), new Position(0, 200, 0), new DriveOptions { Air = new AirCosts() }, background: false);
        var (state, commands, track, log) = Go(drive, body, 60);
        Assert.True(state.Status == DriveStatus.Arrived, $"{state.Status}: {state.Reason}\n{log}");
        var length = 0f;
        for (var i = 1; i < track.Count; i++)
            length += track[i].DistanceTo(track[i - 1]);
        Assert.InRange(length, 130, 155);
        Assert.Contains(commands, c => c.Move == DriveMove.Fly && c.To == new Position(0, 205, 0));
    }

    [Fact]
    public void GentleApproachFliesOverGoalAtOwnHeightNotIntoIt()
    {
        // Пологий подлёт: 100 м по горизонтали, перс выше цели на 3 м — прямая к цели ушла бы ниже 1,6 м над полом за десятки метров
        // до неё. Команды — на высоте перса над цель, потом отвесно; в саму цель — только над ней
        var body = new AirBody(new Position(-100, 203, 0), 200) { Flying = true };
        var drive = new AirDrive(Nav(), Bricks.Flat(200), new Position(0, 200, 0), new DriveOptions { Air = new AirCosts() }, background: false);
        var (state, commands, track, log) = Go(drive, body, 60);
        Assert.True(state.Status == DriveStatus.Arrived, $"{state.Status}: {state.Reason}\n{log}");
        var over = commands.FindIndex(c => c.Move == DriveMove.Fly && c.To == new Position(0, 203, 0));
        var into = commands.FindIndex(c => c.Move == DriveMove.Fly && c.To == new Position(0, 200, 0));
        Assert.True(over >= 0 && (into < 0 || over < into), $"над цель: {over}, в цель: {into}");
        Assert.InRange(track.Take(track.Count / 2).Min(p => p.Height), 202.9f, 203.1f);
    }

    [Fact]
    public void FarGoalBelowWithBodyOnStraightLineStillGoesOverThenDown()
    {
        // Прямой отрезок к цели задевает тело (стена между перелётом и землёй у цели) — как раньше: над цель на своей высоте, потом вниз
        var wall = Bricks.Box(-60, -30, 195, -40, 30, 260);
        var body = new AirBody(new Position(-100, 300, 0), 200) { Flying = true };
        var drive = new AirDrive(Nav(wall), Bricks.Flat(200), new Position(0, 200, 0), new DriveOptions { Air = new AirCosts() }, background: false);
        var (state, _, track, log) = Go(drive, body, 60);
        Assert.True(state.Status == DriveStatus.Arrived, $"{state.Status}: {state.Reason}\n{log}");
        Assert.DoesNotContain(track, p => wall.Contains(p.X, p.Height, p.Y, 0.5f));
    }

    [Fact]
    public void UnderBridgeGoalOnBridgeIsNotAlreadyThere()
    {
        // Перс на земле под мостом (настил на 210), цель — на мосту (тот же x, y): не «уже на земле», а взлёт
        var body = new AirBody(new Position(0, 200, 0), 200);
        var options = new DriveOptions { Air = new AirCosts(), Land = true };
        var land = Bricks.Flat(200, Bricks.Box(-10, -10, 208, 10, 10, 210));
        var (_, commands, _, _) = Go(new AirDrive(Nav(), land, new Position(0, 210, 0), options, background: false), body, 5);
        Assert.Equal(DriveMove.TakeOff, commands[0].Move);
    }

    [Fact]
    public void UnderLowBridgeWithToleranceThreeIsNotAlreadyThere()
    {
        // Настил в 3 м над землёй, цель на нём, допуск похода 3: перс под ним — другой этаж, взлёт (а не «уже на земле»)
        var body = new AirBody(new Position(0, 200, 0), 200);
        var options = new DriveOptions { Air = new AirCosts(), Land = true, Tolerance = 3 };
        var land = Bricks.Flat(200, Bricks.Box(-10, -10, 202.5f, 10, 10, 203));
        var (_, commands, _, _) = Go(new AirDrive(Nav(), land, new Position(0, 203, 0), options, background: false), body, 5);
        Assert.Equal(DriveMove.TakeOff, commands[0].Move);
    }

    [Fact]
    public void GoalHeightOffTheFloorDoesNotMakeStandingPersonTakeOff()
    {
        // Один пол, а высота цели (место задания из данных игры) записана на 3 м выше него: перс стоит у цели — «уже на земле»
        var body = new AirBody(new Position(0, 200, 0), 200);
        var options = new DriveOptions { Air = new AirCosts(), Land = true };
        var (state, commands, _, _) = Go(new AirDrive(Nav(), Bricks.Flat(200), new Position(0, 203, 0), options, background: false), body, 5);
        Assert.Equal(DriveStatus.Arrived, state.Status);
        Assert.Equal("уже на земле", state.Reason);
        Assert.DoesNotContain(commands, c => c.Move == DriveMove.TakeOff);
    }

    [Fact]
    public void LandHereFromAirAndOnGround()
    {
        // Сесть здесь: в воздухе — зависнуть, остановиться, «Полёт»; на земле — сразу «дошёл», «Полёт» не жать
        var body = new AirBody(new Position(0, 210, 0), 200) { Flying = true };
        var options = new DriveOptions { Air = new AirCosts(), Land = true };
        var (state, commands, _, log) = Go(new AirDrive(Nav(), Bricks.Flat(200), body.At, options, background: false), body, 30);
        Assert.True(state.Status == DriveStatus.Arrived, $"{state.Status}: {state.Reason}\n{log}");
        Assert.Single(commands, c => c.Move == DriveMove.Land);
        Assert.False(body.Flying);
        Assert.Equal(200, body.At.Height, 0.01f);

        (state, commands, _, _) = Go(new AirDrive(Nav(), Bricks.Flat(200), body.At, options, background: false), body, 10);
        Assert.Equal(DriveStatus.Arrived, state.Status);
        Assert.Equal("уже на земле", state.Reason);
        Assert.DoesNotContain(commands, c => c.Move is DriveMove.TakeOff or DriveMove.Land);
    }

    [Fact]
    public void ReachInAirFliesToTargetItself()
    {
        // Ресурс на земле, дальность 2,5: летит к самому ресурсу, «долетел» — по прямой с высотой в дальности
        var body = new AirBody(new Position(-30, 210, 0), 200) { Flying = true };
        var target = new Position(30, 200, 0);
        var drive = new AirDrive(Nav(), Bricks.Flat(200), target, new DriveOptions { Air = new AirCosts(), Reach = 2.5f }, background: false);
        var (state, _, _, log) = Go(drive, body, 60);
        Assert.True(state.Status == DriveStatus.Arrived, $"{state.Status}: {state.Reason}\n{log}");
        Assert.InRange(body.At.DistanceTo(target), 1.5f, 2.5f);
    }

    [Fact]
    public void SettleHoversUntilStill()
    {
        var body = new AirBody(new Position(-30, 210, 0), 200) { Flying = true };
        var drive = new AirDrive(Nav(), Bricks.Flat(200), new Position(30, 210, 0), new DriveOptions { Air = new AirCosts(), Settle = true }, background: false);
        var (state, commands, track, log) = Go(drive, body, 60);
        Assert.True(state.Status == DriveStatus.Arrived, $"{state.Status}: {state.Reason}\n{log}");
        Assert.Equal(DriveMove.Fly, commands[commands.Count - 1].Move);
        // Последние шаги — на месте
        Assert.True(track[track.Count - 1].DistanceTo(track[track.Count - 3]) < 0.05f);
    }

    [Fact]
    public void MovedGoalKeepsTripAndRoute()
    {
        // Цель сдвинулась на 10 м посреди полёта: тот же поход, без «Лечу» и без зависания — долетает к новой
        var body = new AirBody(new Position(-30, 210, 0), 200) { Flying = true };
        var drive = new AirDrive(Nav(), Bricks.Flat(200), new Position(30, 210, 0), new DriveOptions { Air = new AirCosts() }, background: false);
        var start = new DateTime(2026, 1, 1);
        var log = new List<string>();
        var hovered = false;
        for (var t = 0f; t < 60 && !drive.Done; t += Dt)
        {
            if (Math.Abs(t - 4) < Dt / 2)
                drive.MoveGoal(new Position(30, 210, 10));
            var step = drive.Tick(start.AddSeconds(t), body.Host);
            if (step.Command is { } c)
            {
                hovered |= t > 4 && !drive.Done && c.Move == DriveMove.Fly && c.To.DistanceTo(body.At) < 0.01f;
                body.Command(c);
            }
            log.AddRange(step.Log);
            body.Advance(Dt);
        }
        Assert.Equal(DriveStatus.Arrived, drive.State.Status);
        Assert.Single(log, l => l.StartsWith("Лечу"));
        Assert.False(hovered);
        Assert.True(body.At.HorizontalDistanceTo(new Position(30, 210, 10)) <= 1);
    }

    [Fact]
    public void DiveFromAirEndsUnderWaterAtGoalHeight()
    {
        // Точка «в воде» на 2 м глубже уровня плавания: долетел, слез над ней, упал в воду, плывёт к её высоте
        var land = new Land((_, _) => 195, [], Bricks.Pool(-100, -100, 200, 205));
        var body = new AirBody(new Position(-30, 215, 0), 195) { Flying = true, Surface = 205 };
        var goal = new Position(20, 201, 0);
        var drive = new AirDrive(Nav(), land, goal, new DriveOptions { Air = new AirCosts(), Dive = true }, background: false);
        var (state, commands, _, log) = Go(drive, body, 60);
        Assert.True(state.Status == DriveStatus.Arrived, $"{state.Status}: {state.Reason}\n{log}");
        Assert.Contains(commands, c => c.Move == DriveMove.Swim && Math.Abs(c.To.Height - 201) < 0.01f);
        Assert.True(body.At.DistanceTo(goal) <= GroundDrive.DiveTolerance);
        Assert.True(body.InWater);
    }

    [Fact]
    public void ReachUnderWaterDeeperThanReachDives()
    {
        // Лут на дне в 10 м под поверхностью, дальность подбора 2,5: с поверхности не достать — слез над ним и доплыл
        var land = new Land((_, _) => 195, [], Bricks.Pool(-100, -100, 200, 205));
        var body = new AirBody(new Position(-30, 215, 0), 195) { Flying = true, Surface = 205 };
        var goal = new Position(20, 195, 0);
        var drive = new AirDrive(Nav(), land, goal, new DriveOptions { Air = new AirCosts(), Reach = 2.5f }, background: false);
        var (state, _, _, log) = Go(drive, body, 60);
        Assert.True(state.Status == DriveStatus.Arrived, $"{state.Status}: {state.Reason}\n{log}");
        Assert.True(body.At.DistanceTo(goal) <= 2.5f, $"{body.At}");
    }

    [Fact]
    public void ReachUnderWaterWithinReachFromSurfaceStaysInAir()
    {
        // Моб в 4 м под поверхностью, бить с 16 м: достаём и сверху — в воду не лезть
        var land = new Land((_, _) => 195, [], Bricks.Pool(-100, -100, 200, 205));
        var body = new AirBody(new Position(-30, 215, 0), 195) { Flying = true, Surface = 205 };
        var drive = new AirDrive(Nav(), land, new Position(20, 201, 0), new DriveOptions { Air = new AirCosts(), Reach = 16f }, background: false);
        var (state, commands, _, log) = Go(drive, body, 60);
        Assert.True(state.Status == DriveStatus.Arrived, $"{state.Status}: {state.Reason}\n{log}");
        Assert.True(body.Flying);
        Assert.DoesNotContain(commands, c => c.Move == DriveMove.Land);
    }

    [Fact]
    public void ReachUnderWaterOnBotAirMapFliesAboveSurface()
    {
        // Карта как у бота: поверхность воды — пол. Моб в 13 м под водой, бить с 15 м: цель «в теле» — лететь над ним к поверхности
        // и бить сверху, а не отказ «свободного места ближе 8 м нет» (отказ раз в 0,3 с)
        var land = new Land((_, _) => 190, [], Bricks.Pool(-100, -100, 200, 205));
        var body = new AirBody(new Position(-30, 215, 0), 190) { Flying = true, Surface = 205 };
        var goal = new Position(20, 192, 0);
        var drive = new AirDrive(WaterNav(land), land, goal, new DriveOptions { Air = new AirCosts(), Reach = 15f }, background: false);
        var (state, commands, _, log) = Go(drive, body, 60);
        Assert.True(state.Status == DriveStatus.Arrived, $"{state.Status}: {state.Reason}\n{log}");
        Assert.True(body.Flying);
        Assert.True(body.At.DistanceTo(goal) <= 15f, $"{body.At}");
        Assert.DoesNotContain(commands, c => c.Move == DriveMove.Land);
    }

    [Fact]
    public void GatherShallowUnderWater_FromAirWithoutDive()
    {
        // Ресурс в 1 м под водой, копать с 3,5 м: с высоты над водой достаём — в воду не садиться
        var land = new Land((_, _) => 190, [], Bricks.Pool(-100, -100, 200, 205));
        var body = new AirBody(new Position(-30, 215, 0), 190) { Flying = true, Surface = 205 };
        var goal = new Position(20, 204, 0);
        var drive = new AirDrive(WaterNav(land), land, goal, new DriveOptions { Air = new AirCosts(), Reach = 3.5f }, background: false);
        var (state, commands, _, log) = Go(drive, body, 60);
        Assert.True(state.Status == DriveStatus.Arrived, $"{state.Status}: {state.Reason}\n{log}");
        Assert.True(body.Flying);
        Assert.True(body.At.DistanceTo(goal) <= 3.5f, $"{body.At}");
        Assert.DoesNotContain(commands, c => c.Move == DriveMove.Land);
    }

    // Воздушная карта как у бота: поверхность воды — пол (под водой не летают)
    private static AirNav WaterNav(Land land)
    {
        var grid = new NavGrid(2048, 2048, new NavSettings());
        return new AirNav(grid, q =>
        {
            var (minX, minY, _, _) = grid.QuadBounds(q);
            return AirMap.Build(minX, minY, land.AirGroundAt, []);
        }, land.AirGroundAt, (x, h, y) => land.Blocked(x, y, h), land.FootingNear);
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
    public void DescendsToGoalFromRightAboveIt()
    {
        // Цель на полу, в полёте ниже 1,6 м над ним не опуститься: к цели — сверху, а не наискось (упёрся бы в 1,2 м от неё и висел)
        var body = new AirBody(new Position(-30, 210, 0), 200) { Flying = true, Hover = 1.6f };
        var drive = new AirDrive(Nav(), Bricks.Flat(200), new Position(30, 200, 0), new DriveOptions { Air = new AirCosts() }, background: false);
        var (state, _, _, log) = Go(drive, body, 60);
        Assert.True(state.Status == DriveStatus.Arrived, $"{state.Status}: {state.Reason}\n{log}");
        Assert.DoesNotContain("Застрял", log);
        Assert.True(body.At.HorizontalDistanceTo(new Position(30, 200, 0)) <= 1, $"{body.At}");
    }

    [Fact]
    public void GoalUnderCanopyLandsAtNearestPlace()
    {
        // Цель под навесом (лодка): путь до ближайшего места у края — там «ближе нельзя», сесть, а не застревать
        var canopy = Bricks.Box(-3, -3, 201.9f, 3, 3, 202.3f);
        var body = new AirBody(new Position(-30, 210, 0), 200) { Flying = true, Hover = 1.6f };
        var drive = new AirDrive(Nav(canopy), Bricks.Flat(200, canopy), new Position(0, 200, 0), new DriveOptions { Air = new AirCosts(), Land = true },
            background: false);
        var (state, _, _, log) = Go(drive, body, 60);
        Assert.True(state.Status == DriveStatus.Arrived, $"{state.Status}: {state.Reason}\n{log}");
        Assert.Contains("Ближе нельзя", log);
        Assert.StartsWith("ближе нельзя", state.Reason);
        Assert.DoesNotContain("Застрял", log);
        Assert.False(body.Flying);
        Assert.InRange(body.At.HorizontalDistanceTo(new Position(0, 200, 0)), 3, 9);
    }

    [Fact]
    public void GoalUnderCanopy_NoLand_ArrivedSaysCloserImpossible()
    {
        // Без посадки у ближайшего места — тоже «дошёл, ближе нельзя: …»: по причине поход ставит паузу, а не шлёт тот же каждые 0,3 с
        var canopy = Bricks.Box(-3, -3, 201.9f, 3, 3, 202.3f);
        var body = new AirBody(new Position(-30, 210, 0), 200) { Flying = true, Hover = 1.6f };
        var drive = new AirDrive(Nav(canopy), Bricks.Flat(200, canopy), new Position(0, 200, 0), new DriveOptions { Air = new AirCosts() },
            background: false);
        var (state, _, _, log) = Go(drive, body, 60);
        Assert.True(state.Status == DriveStatus.Arrived, $"{state.Status}: {state.Reason}\n{log}");
        Assert.StartsWith("ближе нельзя", state.Reason);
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

    [Fact]
    public void StuckInAirCountsInARowNotForWholeFlight()
    {
        // Шесть мест застревания по перелёту (предел 5), между ними перс пролетает по 40 м: счёт — подряд, а не за поход — долетел
        var body = new AirBody(new Position(-30, 210, 0), 200) { Flying = true };
        var drive = new AirDrive(Nav(), Bricks.Flat(200), new Position(300, 210, 0), new DriveOptions { Air = new AirCosts() }, background: false);
        var start = new DateTime(2026, 1, 1);
        var (stuck, last, log) = (0, body.At, new List<string>());
        for (var t = 0f; t < 200 && !drive.Done; t += Dt)
        {
            var step = drive.Tick(start.AddSeconds(t), body.Host);
            if (step.Command is { } c)
                body.Command(c);
            log.AddRange(step.Log);
            var now = log.Count(l => l.StartsWith("Застрял"));
            if (now > stuck)
                (stuck, last, body.Frozen) = (now, body.At, false);
            else if (stuck < 6 && body.At.DistanceTo(last) >= 40)
                body.Frozen = true;
            body.Advance(Dt);
        }
        Assert.True(drive.State.Status == DriveStatus.Arrived, $"{drive.State.Status}: {drive.State.Reason}\n{string.Join("\n", log)}");
        Assert.Equal(6, stuck);
    }

    [Fact]
    public void UnseenPillarIsFlownAroundAfterStuck()
    {
        // Столб высотой 11,5 м, которого нет в карте, на прямой: застрял у него — ниже (столб до земли — снова упёрся), выше — пролетел
        var body = new AirBody(new Position(-30, 210, 0), 200) { Flying = true, Unseen = p => Math.Abs(p.X) < 0.5f && Math.Abs(p.Y) < 0.5f && p.Height < 211.5f };
        var drive = new AirDrive(Nav(), Bricks.Flat(200), new Position(30, 210, 0), new DriveOptions { Air = new AirCosts() }, background: false);
        var (state, _, _, log) = Go(drive, body, 60);
        Assert.True(state.Status == DriveStatus.Arrived, $"{state.Status}: {state.Reason}\n{log}");
        Assert.Equal(["ниже", "выше"], log.Split('\n').Where(l => l.StartsWith("Застрял") && l.Contains("обхожу")).Select(l => l.Contains("ниже") ? "ниже" : "выше"));
    }

    [Theory]
    [InlineData(211, 400)]
    [InlineData(211, 214)]
    [InlineData(150, 211)]
    public void UnseenObstacleIsPassedLowerOrHigher(float low, float high)
    {
        // Тело, которого нет в карте, поперёк всей карты (x −2,5…2,5) на пути с ногами на 210: перекладина на высоте головы (низ 211,
        // рост 2,1) со стеной над ней до неба — проём только ниже; перекладина 211…214 в небе; забор от земли до 211 — только выше.
        // Перс упёрся — сам ниже или выше и пролетел
        var body = new AirBody(new Position(-30, 210, 0), 200)
        {
            Flying = true,
            Unseen = p => Math.Abs(p.X) < 2.5f && p.Height + 2.1f > low && p.Height < high,
        };
        var drive = new AirDrive(Nav(), Bricks.Flat(200), new Position(30, 210, 0), new DriveOptions { Air = new AirCosts() }, background: false);
        var (state, _, _, log) = Go(drive, body, 90);
        Assert.True(state.Status == DriveStatus.Arrived, $"{state.Status}: {state.Reason}\n{log}");
    }

    [Fact]
    public void EscapeDoesNotGoBelowWhereGameHoldsFlyer()
    {
        // Летит в 3 м над землёй, впереди стенка до 204, которой нет в карте. «Ниже» — на 0,5 м над землёй: игра ниже 1,6 м над опорой
        // не опустит, перс упрётся снова. Сразу «выше» — одно застревание
        var body = new AirBody(new Position(-30, 203, 0), 200) { Flying = true, Hover = 1.6f, Unseen = p => Math.Abs(p.X) < 2.5f && p.Height < 204 };
        var drive = new AirDrive(Nav(), Bricks.Flat(200), new Position(30, 203, 0), new DriveOptions { Air = new AirCosts() }, background: false);
        var (state, _, _, log) = Go(drive, body, 60);
        Assert.True(state.Status == DriveStatus.Arrived, $"{state.Status}: {state.Reason}\n{log}");
        var stuck = Assert.Single(log.Split('\n'), l => l.StartsWith("Застрял"));
        Assert.Contains("выше", stuck);
    }

    [Fact]
    public void EndOfTooLongRouteFailsAtOnceInsteadOfHanging()
    {
        // Поиск не уложился (предел кубов мал для обхода стены): путь до лучшего места. Долетел до него, а поиск отсюда снова не
        // укладывается — «не долететь» сразу (поведение сядет и пойдёт пешком), а не висеть до шести застреваний
        var body = new AirBody(new Position(-40, 210, 0), 200) { Flying = true };
        var drive = new AirDrive(Nav(Bricks.Box(-1, -30, 195, 1, 30, 240)), Bricks.Flat(200), new Position(40, 210, 0),
            new DriveOptions { Air = new AirCosts { MaxCells = 300 } }, background: false);
        var (state, _, _, log) = Go(drive, body, 60);
        Assert.True(state.Status == DriveStatus.Failed, $"{state.Status}: {state.Reason}\n{log}");
        Assert.Contains("не уложился", state.Reason);
        Assert.DoesNotContain("Застрял", log);
    }

    [Fact]
    public void EndOfTooLongRouteAsksSearchFromThereBeforeGivingUp()
    {
        // Со старта поиск не уложился — путь до стены (x −4); отсюда уже укладывается. Долетел до конца раньше, чем поиск повторился
        // бы сам, — спросить отсюда и дождаться ответа, а не «не долететь»
        var body = new AirBody(new Position(-30, 210, 0), 200) { Flying = true };
        var drive = new AirDrive(Nav(Bricks.Box(-1, -30, 195, 1, 30, 240)), Bricks.Flat(200), new Position(15, 210, 0),
            new DriveOptions { Air = new AirCosts { MaxCells = 6000 } }, background: false);
        var (state, _, _, log) = Go(drive, body, 60);
        Assert.True(state.Status == DriveStatus.Arrived, $"{state.Status}: {state.Reason}\n{log}");
        Assert.Contains("не уложился", log);
    }

    [Fact]
    public void EndOfTooLongRouteGivesUpWhenSearchDoesNotAnswer()
    {
        // Поиски после первого висят: ждать ответа в конце пути «не уложился» не вечно — через EndWait «не долететь»
        var (drive, log, arrivedAt) = SlowSearchAtEnd(release: null);
        Assert.True(drive.State.Status == DriveStatus.Failed, $"{drive.State.Status}: {drive.State.Reason}\n{log}");
        Assert.Contains("не ответил", drive.State.Reason);
        Assert.NotNull(arrivedAt);
    }

    [Fact]
    public void EndOfTooLongRouteWaitsForSlowSearch()
    {
        // Карты остыли (вытеснены другими вкладками) — поиск в конце пути «не уложился» идёт 15 с: дождаться и долететь
        var (drive, log, _) = SlowSearchAtEnd(release: 15);
        Assert.True(drive.State.Status == DriveStatus.Arrived, $"{drive.State.Status}: {drive.State.Reason}\n{log}");
    }

    // Поиск со старта (100 м до стены) не уложился — путь до стены (x −4); поиски после первого висят (рельеф для цены ждёт) до
    // release с после прилёта в конец пути (null — не отпускать). Итог: водитель, лог, когда прилетел (с)
    private static (AirDrive Drive, string Log, float? ArrivedAt) SlowSearchAtEnd(float? release)
    {
        using var gate = new ManualResetEventSlim(false);
        var blocked = false;
        var wall = Bricks.Box(-1, -30, 195, 1, 30, 240);
        var grid = new NavGrid(2048, 2048, new NavSettings());
        var nav = new AirNav(grid, q =>
        {
            var (minX, minY, _, _) = grid.QuadBounds(q);
            return AirMap.Build(minX, minY, (_, _) => 200, [wall]);
        }, (_, _) =>
        {
            if (Volatile.Read(ref blocked))
                gate.Wait();
            return 200;
        });
        var body = new AirBody(new Position(-100, 210, 0), 200) { Flying = true, Unseen = p => wall.Contains(p.X, p.Height, p.Y, 0.5f) };
        var drive = new AirDrive(nav, Bricks.Flat(200), new Position(40, 210, 0), new DriveOptions { Air = new AirCosts { MaxCells = 8000 } });
        var start = new DateTime(2026, 1, 1);
        var log = new List<string>();
        float? arrived = null;
        // Поиск идёт по-настоящему (в фоне), а время хода стоит: шаги в то же мгновение, пока он не ответит, — сколько бы компьютер его ни
        // считал. Предел — только от зависшего
        void Freeze(DateTime now, Func<bool> answered)
        {
            var clock = Stopwatch.StartNew();
            while (!answered() && !drive.Done)
            {
                Assert.True(clock.Elapsed < TimeSpan.FromMinutes(2), $"поиск завис\n{string.Join("\n", log)}");
                Thread.Sleep(20);
                var wait = drive.Tick(now, body.Host);
                if (wait.Command is { } w)
                    body.Command(w);
                log.AddRange(wait.Log);
            }
        }
        try
        {
            for (var t = 0f; t < 200 && !drive.Done; t += Dt)
            {
                var step = drive.Tick(start.AddSeconds(t), body.Host);
                if (step.Command is { } c)
                    body.Command(c);
                log.AddRange(step.Log);
                // Первый путь пришёл — дальше все поиски висят
                if (t == 0)
                {
                    Freeze(start, () => drive.State.Points.Count > 0);
                    Volatile.Write(ref blocked, true);
                }
                if (arrived is null && body.At.DistanceTo(new Position(-4, 210, 0)) <= 1.5f)
                    arrived = t;
                // Отпустить поиски и дождаться пути до самой цели (висевший — с дороги, за ним — поиск отсюда)
                if (release is { } r && arrived is { } a && t >= a + r && !gate.IsSet)
                {
                    Volatile.Write(ref blocked, false);
                    gate.Set();
                    Freeze(start.AddSeconds(t), () => drive.State.Points is { Count: > 0 } p && p[p.Count - 1].At.DistanceTo(new Position(40, 210, 0)) <= 1.5f);
                }
                body.Advance(Dt);
            }
        }
        finally
        {
            gate.Set();
        }
        return (drive, string.Join("\n", log), arrived);
    }

    [Fact]
    public void FullRouteIsNotReplacedByTooLongOne()
    {
        // Путь до цели найден; по дороге появился моб над стеной — поиск отсюда не укладывается, путь до лучшего места короче и
        // «дешевле». Полный путь не менять на него: долетел
        var body = new AirBody(new Position(-20, 210, 0), 200) { Flying = true };
        var drive = new AirDrive(Nav(Bricks.Box(-1, -30, 195, 1, 30, 240)), Bricks.Flat(200), new Position(15, 210, 0),
            new DriveOptions { Air = new AirCosts { MaxCells = 6000 } }, background: false);
        var mob = new NavMob(1, new Position(0, 245, 0), 10, OnGround: false);
        var start = new DateTime(2026, 1, 1);
        var log = new List<string>();
        for (var t = 0f; t < 60 && !drive.Done; t += Dt)
        {
            if (t >= 0.5f)
                drive.SetMobs([mob]);
            var step = drive.Tick(start.AddSeconds(t), body.Host);
            if (step.Command is { } c)
                body.Command(c);
            log.AddRange(step.Log);
            body.Advance(Dt);
        }
        Assert.True(drive.State.Status == DriveStatus.Arrived, $"{drive.State.Status}: {drive.State.Reason}\n{string.Join("\n", log)}");
        Assert.DoesNotContain("не уложился", string.Join("\n", log));
    }

    [Fact]
    public void FullRouteFoundOnTheWayReplacesTooLongOne()
    {
        // От начала (100 м до стены) поиск не уложился — путь до лучшего места у стены; с 40 м уже укладывается: полный путь берётся,
        // хоть и дороже короткого остатка до того места, — долетел, а не «не долететь» у стены
        var body = new AirBody(new Position(-100, 210, 0), 200) { Flying = true };
        var drive = new AirDrive(Nav(Bricks.Box(-1, -30, 195, 1, 30, 240)), Bricks.Flat(200), new Position(40, 210, 0),
            new DriveOptions { Air = new AirCosts { MaxCells = 8000 } }, background: false);
        var (state, _, _, log) = Go(drive, body, 90);
        Assert.True(state.Status == DriveStatus.Arrived, $"{state.Status}: {state.Reason}\n{log}");
        Assert.Contains("не уложился", log);
    }

    [Fact]
    public void TakesOffUnderLowCanopyAndFliesOutFromUnderIt()
    {
        // Стоит под навесом в 2 м над землёй: взлетел (на метр — выше навес не пускает), вышел из-под навеса вбок и долетел (а не
        // «начало в теле»)
        var canopy = Bricks.Box(-3, -3, 202, 3, 3, 202.4f);
        var body = new AirBody(new Position(0, 200, 0), 200) { Unseen = p => Math.Abs(p.X) < 3.5f && Math.Abs(p.Y) < 3.5f && p.Height > 201.05f };
        var drive = new AirDrive(Nav(canopy), Bricks.Flat(200, canopy), new Position(60, 210, 0), new DriveOptions { Air = new AirCosts() },
            background: false);
        var (state, _, _, log) = Go(drive, body, 60);
        Assert.True(state.Status == DriveStatus.Arrived, $"{state.Status}: {state.Reason}\n{log}");
        Assert.DoesNotContain("Застрял", log);
    }

    [Fact]
    public void EscapeAsideIsKeptWhenFloorThereIsSlightlyHigher()
    {
        // Летит ровно в 1,6 м над землёй (низко не дороже), впереди столб до неба, которого нет в карте: ниже и выше не помогут. Сбоку
        // плита в 0,1 м над землёй — пол там чуть выше, но сдвиг вбок на той же высоте игра даст (поднимет на 0,1 м): после «выше» —
        // «левее», а не «путь заново»
        var slab = Bricks.Box(-10, -6, 199, 20, 6, 200.1f);
        var body = new AirBody(new Position(-30, 201.6f, 0), 200) { Flying = true, Unseen = p => Math.Abs(p.X) < 1 && Math.Abs(p.Y) < 1 };
        var drive = new AirDrive(Nav(slab), Bricks.Flat(200, slab), new Position(30, 201.6f, 0),
            new DriveOptions { Air = new AirCosts { LowCost = 1 } }, background: false);
        var (state, _, _, log) = Go(drive, body, 60);
        Assert.True(state.Status == DriveStatus.Arrived, $"{state.Status}: {state.Reason}\n{log}");
        Assert.Contains(log.Split('\n'), l => l.StartsWith("Застрял") && (l.Contains("левее") || l.Contains("правее")));
        Assert.DoesNotContain("путь заново", log);
    }

    [Fact]
    public void StuckPlaceIsAvoidedByNextFlightToo()
    {
        // Поход кончился «застрял», поведение начинает новый с той же картой — он сразу обходит место
        var nav = Nav();
        var unseen = (Func<Position, bool>)(p => Math.Abs(p.X) < 0.5f && Math.Abs(p.Y) < 0.5f && p.Height < 211.5f);
        var body = new AirBody(new Position(-30, 210, 0), 200) { Flying = true, Unseen = unseen };
        Go(new AirDrive(nav, Bricks.Flat(200), new Position(30, 210, 0), new DriveOptions { Air = new AirCosts() }, background: false), body, 15);
        var again = new AirBody(new Position(-30, 210, 0), 200) { Flying = true, Unseen = unseen };
        var (state, _, _, log) = Go(new AirDrive(nav, Bricks.Flat(200), new Position(30, 210, 0), new DriveOptions { Air = new AirCosts() }, background: false), again, 60);
        Assert.True(state.Status == DriveStatus.Arrived, $"{state.Status}: {state.Reason}\n{log}");
        Assert.DoesNotContain("Застрял", log);
    }

    [Fact]
    public void PathOutOfBodyIsNotCutAtCorner()
    {
        // Перс в метре от тела (в раздутом теле карты): путь отводит от него и огибает угол; точки ближе 1,5 м не срезать — иначе
        // прямая к следующей задевает тело (19.12: упирался в него раз за разом)
        // (у перса в игре тоже тело — упирается в 0,5 м от тела)
        var box = Bricks.Box(0.1f, 0.8f, 195, 10, 10, 230);
        var body = new AirBody(new Position(0, 210, 0), 200) { Flying = true, Unseen = p => box.Contains(p.X, p.Height, p.Y, 0.5f) };
        var drive = new AirDrive(Nav(box), Bricks.Flat(200), new Position(-3, 210, 10), new DriveOptions { Air = new AirCosts() }, background: false);
        var (state, _, _, log) = Go(drive, body, 60);
        Assert.True(state.Status == DriveStatus.Arrived, $"{state.Status}: {state.Reason}\n{log}");
        Assert.DoesNotContain("Застрял", log);
    }

    [Fact]
    public void LongFallWaitsWithoutStep()
    {
        // Слез на 130 м над землёй, падает 2 м/с — 65 с, дольше прежнего предела: ждать до земли, без шага в сторону
        var body = new AirBody(new Position(0, 330, 0), 200) { Flying = true, FallSpeed = 2 };
        var drive = new AirDrive(Nav(), Bricks.Flat(200), body.At, new DriveOptions { Air = new AirCosts(), Land = true }, background: false);
        var (state, commands, _, log) = Go(drive, body, 120);
        Assert.True(state.Status == DriveStatus.Arrived, $"{state.Status}: {state.Reason}\n{log}");
        Assert.Contains("Сел", log);
        Assert.DoesNotContain("Завис", log);
        Assert.DoesNotContain(commands, c => c.Move == DriveMove.Run);
        Assert.Equal(200, body.At.Height, 0.01f);
    }

    [Fact]
    public void HungInAirStepsAsideAndLands()
    {
        // Слез на 10 м и висит: шаг в сторону (не в пруд справа), после шага падает — сел
        var land = new Land((_, _) => 200, [], Bricks.Pool(0.5f, -10, 20, 201));
        var body = new AirBody(new Position(0, 210, 0), 200) { Flying = true, Hangs = 1 };
        var drive = new AirDrive(Nav(), land, body.At, new DriveOptions { Air = new AirCosts(), Land = true }, background: false);
        var (state, commands, _, log) = Go(drive, body, 30);
        Assert.True(state.Status == DriveStatus.Arrived, $"{state.Status}: {state.Reason}\n{log}");
        Assert.Contains("Завис в воздухе на 10", log);
        Assert.Contains("шаг в сторону", log);
        var step = Assert.Single(commands, c => c.Move == DriveMove.Run);
        Assert.InRange(step.To.HorizontalDistanceTo(new Position(0, 0, 0)), 1, 2);
        Assert.Equal(0f, land.WaterDepth(step.To.X, step.To.Y));
        Assert.Equal(200, body.At.Height, 0.01f);
    }

    [Fact]
    public void HungTwiceFails()
    {
        // Висит и после двух шагов — «завис в воздухе»
        var body = new AirBody(new Position(0, 210, 0), 200) { Flying = true, Hangs = 5 };
        var drive = new AirDrive(Nav(), Bricks.Flat(200), body.At, new DriveOptions { Air = new AirCosts(), Land = true }, background: false);
        var (state, commands, _, log) = Go(drive, body, 30);
        Assert.Equal(DriveStatus.Failed, state.Status);
        Assert.Equal("завис в воздухе", state.Reason);
        Assert.Equal(2, commands.Count(c => c.Move == DriveMove.Run));
        Assert.DoesNotContain("Сел", log);
    }

    [Fact]
    public void LandedAtFloorNoStep()
    {
        // Обычная посадка: упал до пола — сел, без шага
        var body = new AirBody(new Position(0, 202, 0), 200) { Flying = true };
        var drive = new AirDrive(Nav(), Bricks.Flat(200), body.At, new DriveOptions { Air = new AirCosts(), Land = true }, background: false);
        var (state, commands, _, log) = Go(drive, body, 30);
        Assert.True(state.Status == DriveStatus.Arrived, $"{state.Status}: {state.Reason}\n{log}");
        Assert.DoesNotContain("Завис", log);
        Assert.DoesNotContain(commands, c => c.Move == DriveMove.Run);
    }

    [Fact]
    public void UnknownFloorHungLandsWithoutStep()
    {
        // Пола не знаем (рельефа нет): висит — как раньше, постоял — сел; шагать наугад нельзя
        var body = new AirBody(new Position(0, 210, 0), 200) { Flying = true, Hangs = 1 };
        var drive = new AirDrive(Nav(), new Land((_, _) => null, []), body.At, new DriveOptions { Air = new AirCosts(), Land = true }, background: false);
        var (state, commands, _, log) = Go(drive, body, 30);
        Assert.True(state.Status == DriveStatus.Arrived, $"{state.Status}: {state.Reason}\n{log}");
        Assert.DoesNotContain(commands, c => c.Move == DriveMove.Run);
    }

    // «Камень грез» у мастера телепорта (в 8 м, как у Ю Мин, и в 5 м): в теле камня (1,2 м и полуширина перса) — ни с места, а в карте его нет.
    // Свой полёт обходит камень настоящим поиском с любой стороны, ни разу не упёршись, и с выключенным обходом агра
    [Theory]
    [InlineData(8, 1.2f, true)]
    [InlineData(8, 1.2f, false)]
    [InlineData(1.9f, 4.6f, true)]
    public void DreamStoneOnTheWayIsFlownAround(float stoneX, float stoneY, bool avoid)
    {
        Position master = new(0, 200, 0), stone = new(stoneX, 200, stoneY);
        var (world, nav) = (StoneAt(stone), Nav());
        var options = new DriveOptions { Air = new AirCosts(), Reach = Reach.NpcApproach, Near = master, AvoidAggro = avoid, AggroMargin = 5 };
        var bad = new List<string>();
        foreach (var range in new[] { 14f, 28f, 60f })
            foreach (var height in new[] { 201.6f, 203, 206, 215 })
                for (var step = -3; step <= 3; step++)
                {
                    // Стороны — вокруг направления на камень: камень между персом и мастером или сбоку от прямой
                    var angle = Math.Atan2(stoneY, stoneX) + step * Math.PI / 24;
                    var from = new Position(range * (float)Math.Cos(angle), height, range * (float)Math.Sin(angle));
                    var body = new AirBody(from, 200) { Flying = true, Unseen = p => InStone(p, stone) };
                    var drive = new AirDrive(nav, Bricks.Flat(200), master, options, background: false);
                    var stuck = 0;
                    Fly(drive, body, 40, _ =>
                    {
                        stuck = Math.Max(stuck, drive.State.Stuck);
                        drive.SetMobs(Driver.AirBalls(world, options, body.At));
                    });
                    if (drive.State.Status != DriveStatus.Arrived || stuck > 0)
                        bad.Add($"от {from}: {drive.State.Status} {drive.State.Reason}, застрял {stuck}");
                }
        Assert.True(bad.Count == 0, $"{bad.Count}: {string.Join("; ", bad)}");
    }

    // Стоящий камень не заставляет искать заново: появился рядом — один поиск, и тот участком, а не весь путь; прочие NPC — ни одного
    [Fact]
    public void DreamStoneCostsOneNearSearch()
    {
        var nav = Nav();
        var stone = new Position(-60, 200, 0);
        var world = StoneAt(stone);
        var body = new AirBody(new Position(-120, 202, 0), 200) { Flying = true, Unseen = p => InStone(p, stone) };
        var options = new DriveOptions { Air = new AirCosts() };
        var drive = new AirDrive(nav, Bricks.Flat(200), new Position(900, 202, 0), options, background: false);
        Fly(drive, body, 9, _ => drive.SetMobs(Driver.AirBalls(world, options, body.At)));

        Assert.Equal(2, nav.Searches);
        Assert.Equal(1, nav.NearSearches);
        Assert.Equal(0, drive.State.Stuck);
    }

    private static DriveWorld StoneAt(Position at)
    {
        NavNpc Npc(uint wid, int tid, Position p)
            => NavNpc.Of(new NpcInfo(wid, wid, NpcKind.Npc, NpcState.Standing, 0, p, "", 100) { Tid = tid, Body = new NpcBody(0.4f, 1.7f) });
        return new DriveWorld([Npc(1, NavNpc.DreamStone, at), Npc(2, 2, at with { Y = at.Y + 6 })], []);
    }

    private static bool InStone(Position p, Position stone)
        => p.HorizontalDistanceTo(stone) < 1.7f && p.Height < stone.Height + 3.9f && p.Height + 2.1f > stone.Height;
}
