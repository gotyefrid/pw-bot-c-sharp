using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Notes.Core.Travel;
using Notes.Core.World;
using Xunit;

namespace Notes.Tests.Travel;

public class GroundDriveTests
{
    // Место вдали от границ квадратов карты 2×2 (квадрат 2: x 0…1024, y 0…1024)
    private static readonly (float, float, float, float) Here = (480, 480, 560, 560);

    private static float Flat(float _, float __) => 0;

    private static Position At(float x, float y, float h = 0) => new(x, h, y);

    // Сетка из тел места, Местность тела — та же или своя (тела, которых сетка не знает)
    private static (GroundDrive Drive, DriveRun Run, FakeBody Body, SyncMap Map) Start(NavWorld world, Position from, Position goal,
        Land? bodyLand = null, DriveOptions? options = null)
    {
        Assert.True(world.Nav.Prepare(from, goal).Wait(TimeSpan.FromSeconds(30)));
        var map = new SyncMap(world.Nav);
        var drive = new GroundDrive(map, world.Land, goal, options);
        var body = new FakeBody(bodyLand ?? world.Land, from);
        return (drive, new DriveRun(drive, body), body, map);
    }

    private static void EndsStanding(DriveRun run, FakeBody body)
    {
        var last = run.Commands.Last();
        Assert.Equal(DriveMove.Stand, last.Move);
        Assert.True(last.To.DistanceTo(body.At) < 0.6f, $"{last.To} / {body.At}");
    }

    [Fact]
    public void StraightOnFlatArrivesAndStands()
    {
        using var world = new NavWorld(Here, Flat);
        var (_, run, body, _) = Start(world, At(500, 520), At(540, 520));
        var state = run.Go(20);
        Assert.Equal(DriveStatus.Arrived, state.Status);
        Assert.InRange(run.Time, 7, 9);
        // Одна команда «бежать» на весь прямой путь и «стоять» в конце
        Assert.Single(run.Commands, c => c.Move == DriveMove.Run);
        EndsStanding(run, body);
        Assert.Equal(0, state.Stuck);
    }

    [Fact]
    public void WalksAroundStone()
    {
        using var world = new NavWorld(Here, Flat, bodies: [Bricks.Box(518, 518, -1, 522, 522, 3)]);
        var (_, run, body, map) = Start(world, At(500, 520), At(540, 520));
        var state = run.Go(20);
        Assert.Equal(DriveStatus.Arrived, state.Status);
        Assert.True(state.Points.Count > 2);
        Assert.Equal(0, map.StuckPlaces);
        EndsStanding(run, body);
    }

    [Fact]
    public void UnknownObstacleIsForbiddenAndWalkedAround()
    {
        // Стенка поперёк пути, которой нет в сетке (растяжка шатра): упёрся — место запрещено, обход
        using var world = new NavWorld(Here, Flat);
        var wall = Bricks.Flat(0, Bricks.Box(519, 518, -1, 521, 522, 3));
        var (_, run, body, map) = Start(world, At(500, 520), At(540, 520), wall);
        var state = run.Go(40);
        Assert.True(state.Status == DriveStatus.Arrived, run.Text);
        Assert.InRange(map.StuckPlaces, 1, GroundDrive.MaxStuck);
        Assert.Contains("стою", run.Text);
        Assert.Contains("запрещено", run.Text);
        EndsStanding(run, body);
    }

    [Fact]
    public void ServerThrowingBackIsStuckToo()
    {
        // Клиент пускает сквозь Камень грёз, сервер откидывает назад: перс бежит, но не ближе к точке
        using var world = new NavWorld(Here, Flat);
        var (_, run, body, map) = Start(world, At(500, 520), At(540, 520));
        body.ThrowBack(520, 520, 0.4f);
        var state = run.Go(40);
        Assert.True(state.Status == DriveStatus.Arrived, run.Text);
        Assert.InRange(map.StuckPlaces, 1, GroundDrive.MaxStuck);
        Assert.Contains("не ближе", run.Text);
    }

    [Fact]
    public void FailsAfterEightStuckPlaces()
    {
        // Перс в коробке, которой сетка не знает: застревает везде
        using var world = new NavWorld(Here, Flat);
        var box = Bricks.Flat(0, Bricks.Box(495, 514, -1, 496, 526, 3), Bricks.Box(504, 514, -1, 505, 526, 3),
            Bricks.Box(495, 514, -1, 505, 515, 3), Bricks.Box(495, 525, -1, 505, 526, 3));
        var (_, run, body, _) = Start(world, At(500, 520), At(540, 520), box);
        var state = run.Go(60);
        Assert.Equal(DriveStatus.Failed, state.Status);
        Assert.Contains("застреваю", state.Reason);
        Assert.Equal(GroundDrive.MaxStuck + 1, state.Stuck);
        EndsStanding(run, body);
    }

    [Fact]
    public void SlightlyFasterRouteIsIgnoredBlockedOldIsReplaced()
    {
        var map = new ScriptMap();
        var goal = At(50, 0);
        var drive = new GroundDrive(map, Bricks.Flat(0), goal);
        var body = new FakeBody(Bricks.Flat(0), At(0, 0));
        var run = new DriveRun(drive, body);

        // Прямой путь
        map.Path = from => ScriptMap.Route(from, NavRouteStatus.Found, 1, (50, 0));
        Assert.Equal(2, run.Go(1).Points.Count);

        // Крюк чуть дешевле остатка (на 2 «ровных метра» — меньше секунды бега) — старый держим
        map.Path = from => ScriptMap.Route(from, NavRouteStatus.Found, 1, (from.X + 5, 3), (50, 0)) with
        {
            Cost = from.HorizontalDistanceTo(goal) - 2,
        };
        Assert.Equal(2, run.Go(2).Points.Count);

        // Заметно дешевле (вдвое) — берём
        map.Path = from => ScriptMap.Route(from, NavRouteStatus.Found, 0.5f, (from.X + 5, 3), (50, 0));
        Assert.Equal(3, run.Go(1).Points.Count);
        Assert.Contains("быстрее", run.Text);

        // Остаток перекрыт (NPC встал на путь) — новый, хоть и дороже
        map.Cost = (_, _) => null;
        map.Path = from => ScriptMap.Route(from, NavRouteStatus.Found, 2, (from.X + 2, -3), (50, 0));
        var state = run.Go(1);
        Assert.Equal(-3, state.Points[1].At.Y);
        Assert.Contains("перекрыт", run.Text);
    }

    [Fact]
    public void NpcSteppingOnRouteMakesDetour()
    {
        using var world = new NavWorld(Here, Flat);
        var (_, run, body, map) = Start(world, At(500, 520), At(540, 520));
        Assert.Equal(DriveStatus.Walking, run.Go(1.5f).Status);
        map.SetNpcs([new NavNpc(1, At(525, 520), 0.4f, 1.8f)]);
        var closest = float.MaxValue;
        var state = run.Go(20, _ => closest = Math.Min(closest, body.At.HorizontalDistanceTo(At(525, 520))));
        Assert.Equal(DriveStatus.Arrived, state.Status);
        Assert.Contains("перекрыт", run.Text);
        Assert.Equal(0, map.StuckPlaces);
        Assert.True(closest > 0.85f, $"{closest}");
    }

    [Fact]
    public void FallingOffBridgeReplansFromBelow()
    {
        // Мост на 4 м вдоль x 510…540 с пандусами; перс идёт по мосту к цели на нём и падает вниз, под мост
        var deck = Bricks.Box(510, 518, 3.7f, 540, 522, 4);
        var west = Bricks.Ramp(498, 518, -1, 510, 522, 0, 4);
        var east = Bricks.Ramp(540, 518, -1, 552, 522, 4, 0);
        using var world = new NavWorld(Here, Flat, bodies: [deck, west, east]);
        var (_, run, body, _) = Start(world, At(512, 520, 4), At(535, 520, 4));
        var fell = false;
        var state = run.Go(60, _ =>
        {
            if (!fell && body.At.X > 518)
                (fell, body.At) = (true, At(body.At.X, 520));
        });
        Assert.True(fell);
        Assert.True(state.Status == DriveStatus.Arrived, run.Text);
        Assert.InRange(body.At.Height, 3.9f, 4.1f);
        Assert.Contains("Не на этаже", run.Text);
    }

    // Вода: прямоугольник клетками по 2 м, поверхность 0; яма глубиной 2 м под ней
    private static NavWorld River()
        => new(Here, (x, y) => x > 514 && x < 526 ? -2 : 0,
            Notes.Core.GameFiles.SceneWater.Of([new Notes.Core.GameFiles.SceneWater.Area(1, 510, 300, 2, 10, 200, 0, Enumerable.Repeat((byte)1, 2000).ToArray())]));

    [Fact]
    public void SwimsAcrossRiver()
    {
        using var world = River();
        var (_, run, body, map) = Start(world, At(500, 520), At(540, 520));
        var state = run.Go(30);
        Assert.True(state.Status == DriveStatus.Arrived, run.Text);
        // В воде — «плыть» (к берегу — с высотой берега); высоту в воде не сверяем — без «не на этаже»
        Assert.Contains(run.Commands, c => c.Move == DriveMove.Swim);
        // К дальнему берегу — на своей глубине (к точке выше себя игра плывёт медленнее), у берега — с его высотой
        Assert.Contains(run.Commands, c => c.Move == DriveMove.Swim && c.To.X > 525 && c.To.Height < -1.3f);
        Assert.DoesNotContain("Не на этаже", run.Text);
        Assert.Equal(0, map.StuckPlaces);
        Assert.InRange(body.At.Height, -0.05f, 0.05f);
    }

    [Fact]
    public void GoalInWaterIsSwumToAtSwimDepth()
    {
        // Цель посреди реки (высота 0 — поверхность): плыть к ней на 1,4 м ниже поверхности, дошли — по горизонтали
        using var world = River();
        var (_, run, body, _) = Start(world, At(500, 520), At(520, 530));
        var state = run.Go(30);
        Assert.True(state.Status == DriveStatus.Arrived, run.Text);
        Assert.Contains(run.Commands, c => c.Move == DriveMove.Swim && Math.Abs(c.To.Height + 1.4f) < 0.05f);
        Assert.InRange(body.At.Height, -1.45f, -1.35f);
        // Конец в воде — «стоять» = плыть в своё место
        Assert.Equal(DriveMove.Swim, run.Commands.Last().Move);
    }

    [Fact]
    public void StartAndGoalOffMesh()
    {
        // Перс прижат к длинному камню, цель — у другой его стороны (ресурс у стены): обе точки вне сетки
        using var world = new NavWorld(Here, Flat, bodies: [Bricks.Box(518, 510, -1, 522, 530, 3)]);
        var (_, run, body, map) = Start(world, At(517.3f, 520), At(522.3f, 520));
        var state = run.Go(30);
        Assert.True(state.Status == DriveStatus.Arrived, run.Text);
        Assert.Equal(0, map.StuckPlaces);
        Assert.True(body.At.X > 522, $"{body.At}");
    }

    [Fact]
    public void NoMeshGoesDirectAndLogsEvery30Seconds()
    {
        // Сетка построена только у Here: в остальном квадрате 2 частей нет
        using var world = new NavWorld(Here, Flat);
        var (_, run, body, _) = Start(world, At(100, 100), At(100, 420));
        Assert.Equal(DriveStatus.Direct, run.Go(5).Status);
        var state = run.Go(70);
        Assert.Equal(DriveStatus.Arrived, state.Status);
        Assert.InRange(run.Time, 62, 65);
        Assert.Equal(3, run.Log.Count(l => l.StartsWith("Автопуть не работает: строится карта квадрата 2")));
        // Просьба построить — при «нет сетки» и заранее (раз в 10 с); строитель занят — повтор отклоняет
        Assert.All(run.Builds, q => Assert.Equal(2, q));
        Assert.InRange(run.Builds.Count, 3, 8);
        // Напрямик — по прямой к цели (точки участков на ней), последняя — сама цель
        Assert.All(run.Commands.Where(c => c.Move == DriveMove.Run), c => Assert.Equal(100, c.To.X, 1));
        Assert.Contains(run.Commands, c => c.Move == DriveMove.Run && c.To == At(100, 420));
        EndsStanding(run, body);
    }

    [Fact]
    public void LoadingWaitsThenGoesDirect()
    {
        var map = new ScriptMap();
        var drive = new GroundDrive(map, Bricks.Flat(0), At(20, 0));
        var body = new FakeBody(Bricks.Flat(0), At(0, 0));
        var run = new DriveRun(drive, body);
        Assert.Equal(DriveStatus.Waiting, run.Go(9.5f).Status);
        // Стоит и ждёт — одна команда «стоять», не напрямик
        Assert.Equal([DriveMove.Stand], run.Commands.Select(c => c.Move));
        var state = run.Go(10);
        Assert.Equal(DriveStatus.Arrived, state.Status);
        Assert.Contains("не загрузилась", run.Text);
        Assert.InRange(run.Time, 13.5f, 15);
    }

    [Fact]
    public void LoadingThenReadyWalks()
    {
        var map = new ScriptMap();
        var drive = new GroundDrive(map, Bricks.Flat(0), At(20, 0));
        var run = new DriveRun(drive, new FakeBody(Bricks.Flat(0), At(0, 0)));
        Assert.Equal(DriveStatus.Waiting, run.Go(3).Status);
        map.Path = from => ScriptMap.Route(from, NavRouteStatus.Found, 1, (20, 0));
        Assert.Equal(DriveStatus.Walking, run.Go(1).Status);
        Assert.Equal(DriveStatus.Arrived, run.Go(10).Status);
        Assert.DoesNotContain("напрямик", run.Text);
    }

    [Fact]
    public void FarGoalIsWalkedByLegsWithoutStoppingAtTheirEnds()
    {
        // Цель за 700 м: путь ищется к точкам участков не дальше 200 м, в конце участка — не «дошёл», а следующий
        var map = new ScriptMap { PathTo = (from, to) => ScriptMap.Route(from, NavRouteStatus.Found, 1, (to.X, to.Y)) };
        var drive = new GroundDrive(map, Bricks.Flat(0), At(700, 0));
        var run = new DriveRun(drive, new FakeBody(Bricks.Flat(0), At(0, 0)));

        var state = run.Go(200);
        Assert.Equal(DriveStatus.Arrived, state.Status);
        Assert.InRange(run.Time, 700 / 5.1f, 700 / 5.1f + 5);
        Assert.Contains("Участок", run.Text);
        Assert.DoesNotContain("ближе нельзя", run.Text);
        Assert.All(map.Searched, p => Assert.True(p.X <= 700.01f));
        Assert.Contains(map.Searched, p => Math.Abs(p.X - 192) < 1);
        Assert.NotEmpty(map.Wanted);
    }

    [Fact]
    public void LegEndsAtEdgeOfBuiltThenDirectAndQuadAheadIsBuilt()
    {
        // Построено до x 100 (квадрат 1), дальше — квадрат 2 без сетки: участок — до края готового, дальше напрямик и стройка заранее
        var map = new ScriptMap
        {
            Place = (x, _) => x < 100 ? (1, true) : (2, false),
            PathTo = (from, to) => to.X < 100
                ? ScriptMap.Route(from, NavRouteStatus.Found, 1, (to.X, to.Y))
                : NavRoute.Fail(NavRouteStatus.NoMesh, "нет сетки", 2),
        };
        var drive = new GroundDrive(map, Bricks.Flat(0), At(700, 0));
        var run = new DriveRun(drive, new FakeBody(Bricks.Flat(0), At(0, 0)));

        run.Go(1);
        Assert.Equal(DriveStatus.Walking, drive.State.Status);
        Assert.InRange(map.Searched[0].X, 95, 97);
        Assert.Contains(2, run.Builds);

        var state = run.Go(30);
        Assert.Equal(DriveStatus.Direct, state.Status);
        Assert.Contains("строится карта квадрата 2", run.Text);
        Assert.True(run.Commands[run.Commands.Count - 1].To.X > 150);
    }

    [Fact]
    public void LegsThatDoNotGetCloserFail()
    {
        // К точкам участков пути нет (перс уже на ближайшем месте) — участки не приближают: «не дойти», а не вечный перебор
        var map = new ScriptMap { PathTo = (from, _) => new NavRoute(NavRouteStatus.Nearest, "недостижима", [new NavPoint(from, NavArea.Ground, 0)]) };
        var drive = new GroundDrive(map, Bricks.Flat(0), At(700, 0));
        var run = new DriveRun(drive, new FakeBody(Bricks.Flat(0), At(0, 0)));

        var state = run.Go(10);
        Assert.Equal(DriveStatus.Failed, state.Status);
        Assert.Contains("участки не приближают", state.Reason);
    }

    [Fact]
    public void SearchUsesHostSpeedsNow()
    {
        // Скорости — из памяти перса на каждом шаге (баф на плавание меняет цену воды по ходу); не прочитаны — по умолчанию
        var map = new ScriptMap();
        var drive = new GroundDrive(map, Bricks.Flat(0), At(50, 0));
        var now = new DateTime(2026, 1, 1);
        drive.Tick(now, new DriveHost(At(0, 0)));
        Assert.Equal(NavCosts.RunSpeed / NavCosts.SwimSpeed, map.Costs!.Water, 3);

        drive.Tick(now.AddSeconds(1), new DriveHost(At(0, 0), null, 5, 2.5f));
        Assert.Equal(2, map.Costs!.Water, 3);
    }

    [Fact]
    public void UnreachableGoalArrivesAtNearestPlaceWithReason()
    {
        // Плита 1,4 м без пандуса: путь до ближайшего места внизу, там — «дошёл, ближе нельзя» с причиной
        using var world = new NavWorld(Here, Flat, bodies: [Bricks.Box(515, 515, -1, 525, 525, 1.4f)]);
        var (_, run, body, _) = Start(world, At(500, 520), At(520, 520, 1.4f));
        var state = run.Go(20);
        Assert.Equal(DriveStatus.Arrived, state.Status);
        Assert.Contains("ближе нельзя", state.Reason);
        Assert.Contains("недостижима", state.Reason);
        // Конец — внизу у края плиты
        Assert.InRange(Math.Max(Math.Abs(body.At.X - 520), Math.Abs(body.At.Y - 520)), 5, 7.5f);
        Assert.InRange(body.At.Height, -0.05f, 0.05f);
        EndsStanding(run, body);
    }

    [Fact]
    public void TooLongSearchRestartsThenFails()
    {
        // Поиск каждый раз не укладывается: путь на 5 м к лучшему месту — идём и считаем оттуда, не больше 3 раз
        var map = new ScriptMap { Path = from => ScriptMap.Route(from, NavRouteStatus.TooLong, 1, (from.X + 5, 0)) };
        var drive = new GroundDrive(map, Bricks.Flat(0), At(100, 0));
        var body = new FakeBody(Bricks.Flat(0), At(0, 0));
        var run = new DriveRun(drive, body);
        var state = run.Go(30);
        Assert.Equal(DriveStatus.Failed, state.Status);
        Assert.Contains("не посчитался", state.Reason);
        Assert.InRange(body.At.X, 19, 21);
    }

    [Fact]
    public void LimitStopsWithStand()
    {
        var map = new ScriptMap { Path = from => ScriptMap.Route(from, NavRouteStatus.Found, 1, (100, 0)) };
        var drive = new GroundDrive(map, Bricks.Flat(0), At(100, 0), new DriveOptions { Limit = TimeSpan.FromSeconds(2) });
        var body = new FakeBody(Bricks.Flat(0), At(0, 0));
        var run = new DriveRun(drive, body);
        var state = run.Go(10);
        Assert.Equal(DriveStatus.Failed, state.Status);
        Assert.InRange(run.Time, 1.9f, 2.2f);
        EndsStanding(run, body);
    }
}

public class DriverTests
{
    // Перс прыгает сразу в точку команды
    private sealed class Teleport : IDriveControl
    {
        public volatile bool Frozen;
        public Position At = new(0, 0, 0);
        public DriveMove? Last;
        public Position Sent;

        public void RunTo(Position point) => (At, Last, Sent) = (Frozen ? At : point, DriveMove.Run, point);
        public void SwimTo(Position point) => (At, Last) = (Frozen ? At : point, DriveMove.Swim);
        public void Stand(Position at) => Last = DriveMove.Stand;
        public void FlyTo(Position point) => (At, Last) = (Frozen ? At : point, DriveMove.Fly);
        public void ToggleFly() => Last = DriveMove.TakeOff;
    }

    [Fact]
    public void RunArrivesAndCancelStops()
    {
        var map = new ScriptMap { Path = from => ScriptMap.Route(from, NavRouteStatus.Found, 1, (30, 0)) };
        var control = new Teleport();
        using var driver = new Driver(map, Bricks.Flat(0), control, () => new DriveHost(control.At));

        var state = driver.Run(new Position(30, 0, 0), null, TimeSpan.FromSeconds(5), CancellationToken.None);
        Assert.Equal(DriveStatus.Arrived, state.Status);
        Assert.Equal(DriveMove.Stand, control.Last);

        // Перс не двигается — отмена: «стоять», поход окончен
        control.Frozen = true;
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        state = driver.Run(new Position(0, 0, 0), null, TimeSpan.FromSeconds(5), cancel.Token);
        Assert.Equal(DriveStatus.Stopped, state.Status);
        Assert.Equal(DriveMove.Stand, control.Last);
    }

    [Fact]
    public void ReleaseEndsOnlyCurrentTripAndSendsNothing()
    {
        var map = new ScriptMap { Path = from => ScriptMap.Route(from, NavRouteStatus.Found, 1, (30, 0)) };
        var control = new Teleport { Frozen = true };
        using var driver = new Driver(map, Bricks.Flat(0), control, () => new DriveHost(control.At));

        var first = driver.Go(new Position(30, 0, 0));
        var second = driver.Go(new Position(30, 0, 0));
        Assert.Equal(first + 1, second);
        Assert.Equal(second, driver.State.Trip);
        WaitFor(() => control.Last == DriveMove.Run);

        // Прежний поход уже не текущий — не трогает
        driver.Release(first);
        Assert.False(driver.State.Done);

        // Текущий — кончен без «стоять», игре больше ничего
        driver.Release(second);
        Assert.Equal(DriveStatus.Stopped, driver.State.Status);
        Assert.Equal(second, driver.State.Trip);
        control.Last = null;
        Thread.Sleep(300);
        Assert.Null(control.Last);
    }

    [Fact]
    public void MoveGoalReplansOnlyAfterThreeMetersAndOneSecond()
    {
        var map = new ScriptMap { PathTo = (from, to) => ScriptMap.Route(from, NavRouteStatus.Found, 1, (to.X, to.Y)) };
        var control = new Teleport { Frozen = true };
        using var driver = new Driver(map, Bricks.Flat(0), control, () => new DriveHost(control.At));

        var trip = driver.Go(new Position(100, 0, 0));
        driver.MoveGoal(new Position(102, 0, 0));    // ближе 3 м — тот же путь
        driver.MoveGoal(new Position(110, 0, 0));    // не прошла секунда — тот же путь
        Assert.Equal(100, driver.State.Goal.X);

        Thread.Sleep(1050);
        driver.MoveGoal(new Position(110, 0, 0));
        Assert.Equal(110, driver.State.Goal.X);
        Assert.Equal(trip, driver.State.Trip);
        WaitFor(() => control.Sent.X == 110);
        Assert.False(driver.State.Done);
    }

    private static void WaitFor(Func<bool> condition)
    {
        var until = DateTime.UtcNow.AddSeconds(3);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < until, "не дождались");
            Thread.Sleep(10);
        }
    }
}
