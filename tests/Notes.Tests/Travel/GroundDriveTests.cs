using System;
using System.Collections.Generic;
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

    // Конец — «стоять» у перса; дошёл, а последний бег — в место, где тоже «дошёл»: без «стоять», игра встанет там сама
    private static void EndsStanding(DriveRun run, FakeBody body)
    {
        var last = run.Commands.Last();
        Assert.True(last.Move is DriveMove.Stand or DriveMove.Run, $"{last.Move}");
        Assert.True(last.To.DistanceTo(body.At) < (last.Move == DriveMove.Stand ? 0.6f : 1.1f), $"{last.To} / {body.At}");
    }

    [Fact]
    public void StraightOnFlatArrivesWithoutExtraStand()
    {
        using var world = new NavWorld(Here, Flat);
        var (_, run, body, _) = Start(world, At(500, 520), At(540, 520));
        var state = run.Go(20);
        Assert.Equal(DriveStatus.Arrived, state.Status);
        Assert.InRange(run.Time, 7, 9);
        // Одна команда «бежать» на весь прямой путь — к самой цели: игра встанет там сама. «Стоять» сверх неё — второй стоп
        // подряд, после него игра пропускала следующую команду (копание сразу после похода)
        Assert.Equal([DriveMove.Run], run.Commands.Select(c => c.Move));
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
    public void StuckLineTellsFlightAndFloorUnderFeet()
    {
        // 16.12: перс 25 с «стоял» в 50 м над мобом — из лога не понять, летит ли он и что под ногами. Строка «Застрял» пишет оба
        var map = new ScriptMap { PathTo = (from, to) => ScriptMap.Route(from, NavRouteStatus.Found, 1, (to.X, to.Y)) };
        var drive = new GroundDrive(map, Bricks.Flat(0), At(100, 0));
        var now = new DateTime(2026, 1, 1);
        var lines = new List<string>();
        for (var i = 0; i < 40; i++)
            lines.AddRange(drive.Tick(now.AddSeconds(i * 0.1), new DriveHost(At(0, 0), Flying: true)).Log);

        Assert.Contains(lines, l => l.StartsWith("Застрял (стою) у") && l.Contains(", полёт: да, пол 0,0 — "));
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
    public void StuckCountIsInARowNotForWholeTrip()
    {
        // Девять мест застревания по пути, между ними перс проходит по 40 м: счёт — подряд, а не за поход — дошёл
        var map = new ScriptMap { PathTo = (from, to) => ScriptMap.Route(from, NavRouteStatus.Found, 1, (to.X, to.Y)) };
        var drive = new GroundDrive(map, Bricks.Flat(0), At(380, 0));
        var body = new FakeBody(Bricks.Flat(0), At(0, 0));
        var run = new DriveRun(drive, body);
        var seen = 0;
        body.ThrowBack(30, 0, 0.4f);
        var state = run.Go(300, r =>
        {
            var stuck = r.Log.Count(l => l.StartsWith("Застрял"));
            if (stuck == seen)
                return;
            // Прошёл это место — следующее через 40 м
            seen = stuck;
            body.ThrowBack(30 + 40 * seen, 0, 0.4f);
        });
        Assert.True(state.Status == DriveStatus.Arrived, run.Text);
        Assert.True(seen >= 9, $"застреваний {seen}");
    }

    [Fact]
    public void StuckInOnePlaceNineTimesFails()
    {
        // Сервер откидывает на одном месте и не пускает: счёт не обнуляется (перс не уходит от места), девятое — «не дойти»
        var map = new ScriptMap { PathTo = (from, to) => ScriptMap.Route(from, NavRouteStatus.Found, 1, (to.X, to.Y)) };
        var drive = new GroundDrive(map, Bricks.Flat(0), At(100, 0));
        var body = new FakeBody(Bricks.Flat(0), At(0, 0));
        body.ThrowBack(30, 0, 0.4f);
        var state = new DriveRun(drive, body).Go(300);
        Assert.Equal(DriveStatus.Failed, state.Status);
        Assert.Contains("застреваю", state.Reason);
        Assert.Equal(GroundDrive.MaxStuck + 1, state.Stuck);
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

    // «Камень грез» в 5 м от мастера телепорта, как в городе (модель ещё не загрузилась): к мастеру — мимо камня с запасом (тело до 1,2 м
    // и коробка перса 0,5 м), в проход между ними; к самому камню — на дальность разговора; от самого камня — выйти
    [Theory]
    [InlineData(522.2f, 526.2f, 518.1f, 520.4f, true)]
    [InlineData(520, 540, 520, 525, false)]
    [InlineData(521.4f, 525, 518.1f, 520.4f, false)]
    [InlineData(521.4f, 525, 540, 530, false)]
    public void DreamStoneIsPassedReachedAndLeft(float fromX, float fromY, float toX, float toY, bool past)
    {
        using var world = new NavWorld(Here, Flat);
        Position stone = At(520, 525), master = At(518.1f, 520.4f), goal = At(toX, toY);
        var (_, run, body, map) = Start(world, At(fromX, fromY), goal, options: new DriveOptions { Reach = Reach.NpcApproach, Near = goal });
        NpcInfo Npc(uint wid, int tid, Position at) => new(wid, wid, NpcKind.Npc, NpcState.Standing, 0, at, "", 100) { Tid = tid, Body = new NpcBody(0.4f, 1.7f) };
        map.SetNpcs([NavNpc.Of(Npc(1, NavNpc.DreamStone, stone)), NavNpc.Of(Npc(2, 2, master))]);

        var closest = float.MaxValue;
        var state = run.Go(20, _ => closest = Math.Min(closest, body.At.HorizontalDistanceTo(stone)));

        Assert.Equal(DriveStatus.Arrived, state.Status);
        Assert.True(body.At.HorizontalDistanceTo(goal) <= Reach.NpcApproach + 0.1f, $"{body.At}");
        Assert.Equal(0, map.StuckPlaces);
        if (past)
            Assert.True(closest > 1.2f + 0.5f, $"{closest}");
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

    // Река, как River, но шире (width), с пологими берегами (2 м на спуск) и бродом: на полосе y 516…526 дно на depth под водой, в остальном — 3 м
    private static NavWorld FordRiver(float depth, float width = 12)
        => new(Here, (x, y) => (x <= 514 || x >= 514 + width ? 0 : x < 516 ? (x - 514) / 2 : x > 512 + width ? (514 + width - x) / 2 : 1)
                * -(y > 516 && y < 526 ? depth : 3),
            Notes.Core.GameFiles.SceneWater.Of([new Notes.Core.GameFiles.SceneWater.Area(1, 510, 300, 2, 30, 200, 0, Enumerable.Repeat((byte)1, 6000).ToArray())]));

    [Theory]
    [InlineData(1f)]
    [InlineData(1.15f)]
    public void WadesFordOnFootWithoutSwimming(float depth)
    {
        // Брод 1 и 1,15 м (флаг «плывёт» есть и не стоит): идёт по дну бегом, «плыть» не посылает; конец — на берегу на земле
        using var world = FordRiver(depth);
        var (_, run, body, map) = Start(world, At(500, 520), At(540, 520));
        var state = run.Go(30);
        Assert.True(state.Status == DriveStatus.Arrived, run.Text);
        Assert.DoesNotContain(run.Commands, c => c.Move == DriveMove.Swim);
        Assert.Contains(run.Commands, c => c.Move == DriveMove.Run && c.To.X > 520);
        Assert.DoesNotContain("Не на этаже", run.Text);
        Assert.Equal(0, map.StuckPlaces);
        Assert.InRange(body.At.Height, -0.05f, 0.05f);
    }

    [Fact]
    public void WadesDeepFordWhenWaterFlagIsUnknown()
    {
        // Брод 1,1 м, флага «плывёт» нет: по файлам глубина от метра — «плывёт», но пол сетки в броде — дно, перс не поднимается на поверхность
        // (иначе начало «вне сетки»), путь есть
        using var world = FordRiver(1.1f, 36);
        var (_, run, body, map) = Start(world, At(500, 520), At(555, 520));
        body.WaterUnknown = true;
        var state = run.Go(40);
        Assert.True(state.Status == DriveStatus.Arrived, run.Text);
        // Идёт прямо по броду: начало пути — у перса, а не у ближнего места сетки сбоку
        Assert.All(run.Commands, c => Assert.InRange(c.To.Y, 519.5f, 520.5f));
        Assert.False(run.Text.Contains("вне сетки"), run.Text);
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
    public void DirectOff_NoMeshStandsAndWaitsThenWalksByMesh()
    {
        var map = new ScriptMap { Path = _ => NavRoute.Fail(NavRouteStatus.NoMesh, "нет сетки", 2) };
        var drive = new GroundDrive(map, Bricks.Flat(0), At(20, 0), new DriveOptions { Costs = new NavCosts { DirectWhileBuilding = false } });
        var run = new DriveRun(drive, new FakeBody(Bricks.Flat(0), At(0, 0)));

        Assert.Equal(DriveStatus.Waiting, run.Go(40).Status);
        Assert.All(run.Commands, c => Assert.Equal(DriveMove.Stand, c.Move));
        Assert.Equal(2, run.Log.Count(l => l.StartsWith("Жду: строится карта квадрата 2", StringComparison.Ordinal)));
        Assert.StartsWith("жду: строится карта", drive.State.Reason);

        map.Path = from => ScriptMap.Route(from, NavRouteStatus.Found, 1, (20, 0));
        Assert.Equal(DriveStatus.Arrived, run.Go(10).Status);
        Assert.DoesNotContain("напрямик:", run.Text);
        Assert.DoesNotContain("иду напрямик", run.Text);
    }

    [Fact]
    public void DirectOff_LoadingWaitsPastLoadingWait()
    {
        var map = new ScriptMap();
        var drive = new GroundDrive(map, Bricks.Flat(0), At(20, 0), new DriveOptions { Costs = new NavCosts { DirectWhileBuilding = false } });
        var run = new DriveRun(drive, new FakeBody(Bricks.Flat(0), At(0, 0)));

        Assert.Equal(DriveStatus.Waiting, run.Go(30).Status);
        Assert.All(run.Commands, c => Assert.Equal(DriveMove.Stand, c.Move));
        Assert.DoesNotContain("напрямик", run.Text);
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
    public void GoalBorderHasReserveToGoBackToLegs()
    {
        // Шёл к самой цели со 190 м (путь к ней целиком не нашёлся — поиск не уложился), отошёл на 215 (обход по дуге): участка нет,
        // путь к той же цели; на 240 м — снова участками. Нашёлся бы целиком — держались бы его (GoalPathLeadsAway_…)
        var goal = At(0, 0);
        var map = new ScriptMap
        {
            PathTo = (from, to) => ScriptMap.Route(from, to.HorizontalDistanceTo(goal) < 1 ? NavRouteStatus.TooLong : NavRouteStatus.Found, 1, (to.X, to.Y)),
        };
        var drive = new GroundDrive(map, Bricks.Flat(0), goal);
        var body = new FakeBody(Bricks.Flat(0), At(-190, 0));
        var run = new DriveRun(drive, body);
        run.Go(1);
        Assert.Equal(goal, map.Searched[map.Searched.Count - 1]);

        body.At = At(-215, 0);
        run.Go(0.2f);
        Assert.All(map.Searched, p => Assert.Equal(goal, p));

        body.At = At(-240, 0);
        run.Go(0.2f);
        Assert.NotEqual(goal, map.Searched[map.Searched.Count - 1]);
    }

    [Fact]
    public void TripToFarGoalStartsWithLeg()
    {
        var map = new ScriptMap { PathTo = (from, to) => ScriptMap.Route(from, NavRouteStatus.Found, 1, (to.X, to.Y)) };
        var run = new DriveRun(new GroundDrive(map, Bricks.Flat(0), At(0, 0)), new FakeBody(Bricks.Flat(0), At(-500, 0)));
        run.Go(0.2f);
        Assert.NotEqual(At(0, 0), map.Searched[0]);
    }

    [Fact]
    public void LegPointInRock_MovesCloserInsteadOfDirect()
    {
        // Цель за 400 м; на прямой от 150 до 250 м — скала (вне сетки): точка участка (200 м) отходит к персу до 144 м
        var map = new ScriptMap
        {
            PathTo = (from, to) => to.X is > 150 and < 250
                ? NavRoute.Fail(NavRouteStatus.GoalOff, "цель вне сетки", 1)
                : ScriptMap.Route(from, NavRouteStatus.Found, 1, (to.X, to.Y)),
        };
        var drive = new GroundDrive(map, Bricks.Flat(0), At(400, 0));
        var run = new DriveRun(drive, new FakeBody(Bricks.Flat(0), At(0, 0)));

        run.Go(2);

        Assert.Equal(DriveStatus.Walking, drive.State.Status);
        Assert.Contains("ближе, 144 м", run.Text);
        Assert.DoesNotContain("напрямик", run.Text);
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
        // Плита 1,4 м без пандуса: путь до ближайшего места внизу (не дальше 5 м от цели), там — «дошёл, ближе нельзя» с причиной
        using var world = new NavWorld(Here, Flat, bodies: [Bricks.Box(517, 517, -1, 523, 523, 1.4f)]);
        var (_, run, body, _) = Start(world, At(500, 520), At(520, 520, 1.4f));
        var state = run.Go(20);
        Assert.Equal(DriveStatus.Arrived, state.Status);
        Assert.Contains("ближе нельзя", state.Reason);
        Assert.Contains("недостижима", state.Reason);
        // Конец — внизу у края плиты
        Assert.InRange(Math.Max(Math.Abs(body.At.X - 520), Math.Abs(body.At.Y - 520)), 3, 5);
        Assert.InRange(body.At.Height, -0.05f, 0.05f);
        EndsStanding(run, body);
    }

    [Fact]
    public void UnreachableGoalIsNotSearchedAgainWhileWalkingToNearestPlace()
    {
        // Плита 1,4 м без пандуса в 65 м от перса: путь до ближайшего места внизу — ~13 с бега; полный поиск (перебор всей сетки) нужен
        // один раз, а не каждые 0,5 с
        using var world = new NavWorld(Here, Flat, bodies: [Bricks.Box(551, 517, -1, 557, 523, 1.4f)]);
        var (_, run, _, map) = Start(world, At(482, 520), At(554, 520, 1.4f));
        var state = run.Go(20);
        Assert.True(state.Status == DriveStatus.Arrived, state.Reason + "\n" + run.Text);
        // Было 29 поисков (по одному на 0,5 с); теперь первый и по одному на срок NearestKeep
        Assert.InRange(map.Searches, 1, 4);
    }

    [Fact]
    public void NearestAnswerIsAskedAgainWhenMeshChangesOrGoalMoves()
    {
        // Идём к «ближайшему месту» недостижимой цели: сетка та же — поиска нет; версия сетки сменилась или цель сдвинулась — сразу
        var map = new ScriptMap { Path = from => ScriptMap.Route(from, NavRouteStatus.Nearest, 1, (38, 0)) };
        var drive = new GroundDrive(map, Bricks.Flat(0), At(40, 0));
        var run = new DriveRun(drive, new FakeBody(Bricks.Flat(0), At(0, 0)));
        run.Go(3);
        Assert.Equal(1, map.Searches);
        map.Version++;
        run.Go(1);
        Assert.Equal(2, map.Searches);
        run.Go(3);
        Assert.Equal(2, map.Searches);
        drive.MoveGoal(At(40, 1));
        run.Go(1);
        Assert.Equal(3, map.Searches);
    }

    [Fact]
    public void NearestAnswerIsAskedAgainWhenPushedOffTheRoute()
    {
        // Перса отнесло с пути (сервер откинул) — путь заново без ожидания срока
        var map = new ScriptMap { Path = from => ScriptMap.Route(from, NavRouteStatus.Nearest, 1, (38, 0)) };
        var drive = new GroundDrive(map, Bricks.Flat(0), At(40, 0));
        var body = new FakeBody(Bricks.Flat(0), At(0, 0));
        var run = new DriveRun(drive, body);
        run.Go(2);
        Assert.Equal(1, map.Searches);
        body.At = At(body.At.X, 10);
        run.Go(1);
        Assert.True(map.Searches >= 2, $"{map.Searches}");
    }

    [Theory]
    [InlineData(40, DriveStatus.Arrived)]
    [InlineData(42.5f, DriveStatus.Arrived)]
    [InlineData(90, DriveStatus.Failed)]
    public void NearestPlaceIsArrivalOnlyNearTheGoal(float goalX, DriveStatus expected)
    {
        // Цель недостижима, путь — до места в (38; 0): до цели 2 м — «дошёл, ближе нельзя»; 50 м — «не дойти»
        var map = new ScriptMap { Path = from => ScriptMap.Route(from, NavRouteStatus.Nearest, 1, (38, 0)) };
        var drive = new GroundDrive(map, Bricks.Flat(0), At(goalX, 0));
        var run = new DriveRun(drive, new FakeBody(Bricks.Flat(0), At(0, 0)));
        var state = run.Go(30);
        Assert.Equal(expected, state.Status);
        Assert.Contains(expected == DriveStatus.Arrived ? "ближе нельзя" : "не дойти", state.Reason);
    }

    [Fact]
    public void NearestPlaceFarFromGoalWithoutPathIsFailure()
    {
        // Перс уже на «ближайшем месте» (путь из одной точки), цель в 50 м — «не дойти», а не «дошёл»
        var map = new ScriptMap { Path = from => new NavRoute(NavRouteStatus.Nearest, "недостижима", [new NavPoint(from, NavArea.Ground, 0)]) };
        var drive = new GroundDrive(map, Bricks.Flat(0), At(50, 0));
        var run = new DriveRun(drive, new FakeBody(Bricks.Flat(0), At(0, 0)));
        Assert.Equal(DriveStatus.Failed, run.Go(5).Status);
    }

    [Fact]
    public void StuckPostClosingNarrowPassIsFailureNotArrival()
    {
        // Стена поперёк с проходом 3 м; свой запретный столб закрыл проход — цель за стеной недостижима, «ближе нельзя» — в 20 м от
        // неё: «не дойти», а не «дошёл» (раньше — «дошёл» у стены)
        using var world = new NavWorld(Here, Flat, bodies: [Bricks.Box(519, -1000, -1, 521, 518.5f, 3), Bricks.Box(519, 521.5f, -1, 521, 1000, 3)]);
        Assert.Equal(NavRouteStatus.Found, world.Path(500, 520, 0, 540, 520, 0).Status);
        world.Nav.AddStuck(At(520, 520), 1.5f, TimeSpan.FromMinutes(1)).Wait();
        world.Settle();
        var (_, run, _, _) = Start(world, At(500, 520), At(540, 520));
        var state = run.Go(20);
        Assert.True(state.Status == DriveStatus.Failed, $"{state.Status}: {state.Reason}\n{run.Text}");
        Assert.Contains("не дойти", state.Reason);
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
    public void TooLongSearchAsksDeepAndTakesItsRoute()
    {
        // Обычный поиск упёрся в предел (подъём на плато в обход) — путь «до лучшего места» не берём, сразу глубокий: он находит путь
        ScriptMap map = null!;
        map = new ScriptMap
        {
            Path = from => map.Costs?.MaxIterations > new NavCosts().MaxIterations
                ? ScriptMap.Route(from, NavRouteStatus.Found, 1, (100, 0))
                : ScriptMap.Route(from, NavRouteStatus.TooLong, 1, (from.X + 1, 0)),
        };
        var drive = new GroundDrive(map, Bricks.Flat(0), At(100, 0));
        var run = new DriveRun(drive, new FakeBody(Bricks.Flat(0), At(0, 0)));

        var state = run.Go(40);

        Assert.True(state.Status == DriveStatus.Arrived, $"{state.Status}: {state.Reason}\n{run.Text}");
        Assert.DoesNotContain(run.Log, l => l.Contains("не посчитался"));
    }

    // Обычный поиск — «не уложился»; глубокий — путь до точки поиска за deepIterations шагов (или по cheapFound — и обычный находит)
    private static ScriptMap DeepOnly(int deepIterations, Func<Position, Position, bool>? cheapFound = null)
    {
        ScriptMap map = null!;
        map = new ScriptMap
        {
            PathTo = (from, to) => map.Asked[map.Asked.Count - 1].Deep
                ? ScriptMap.Route(from, NavRouteStatus.Found, 1, (to.X, to.Y)) with { Iterations = deepIterations }
                : cheapFound?.Invoke(from, to) == true
                    ? ScriptMap.Route(from, NavRouteStatus.Found, 1, (to.X, to.Y)) with { Iterations = 100 }
                    : ScriptMap.Route(from, NavRouteStatus.TooLong, 1, (from.X + 1, 0)),
        };
        return map;
    }

    [Fact]
    public void AfterDeepSearch_ReplansEveryFiveSeconds()
    {
        // Глубокий путь нужен всю дорогу — пересчёт им раз в 5 с, а не каждые 0,5
        var map = DeepOnly(100_000);
        var run = new DriveRun(new GroundDrive(map, Bricks.Flat(0), At(150, 0)), new FakeBody(Bricks.Flat(0), At(0, 0)));

        run.Go(20);

        Assert.False(map.Asked[0].Deep);
        Assert.True(map.Asked[1].Deep);
        Assert.Single(map.Asked, a => !a.Deep);
        Assert.InRange(map.Asked.Count(a => a.Deep), 3, 6);
    }

    [Fact]
    public void DeepSearchWithinUsualLimit_BackToUsualReplans()
    {
        // Глубокий нашёл путь за обычный предел шагов (обход кончился) — дальше обычный поиск, раз в 0,5 с
        var map = DeepOnly(1000, (from, _) => from.X > 1);
        var run = new DriveRun(new GroundDrive(map, Bricks.Flat(0), At(150, 0)), new FakeBody(Bricks.Flat(0), At(0, 0)));

        run.Go(10);

        Assert.Single(map.Asked, a => a.Deep);
        Assert.True(map.Asked.Count >= 12, $"поисков {map.Asked.Count}");
    }

    [Fact]
    public void NewLegStartsWithUsualSearch()
    {
        // Первый участок требовал глубокого поиска — следующий начинает с обычного
        var map = DeepOnly(100_000, (_, to) => to.X > 250);
        var run = new DriveRun(new GroundDrive(map, Bricks.Flat(0), At(1000, 0)), new FakeBody(Bricks.Flat(0), At(0, 0)));

        run.Go(60);

        var second = map.Asked.FindIndex(a => a.To.X > 250);
        Assert.True(second > 0, string.Join("; ", map.Asked));
        Assert.False(map.Asked[second].Deep);
        Assert.True(map.Asked.Take(second).Any(a => a.Deep));
    }

    // Случай с живого клиента: цель в 466 м, точка участка на прямой (192 м) — на плато: обычный поиск не укладывается, глубокий — 2471 м
    // в обход ущелья; правее прямой на 45° — 219 м, и от неё к цели напрямик. Сама цель вне сетки, пока до неё дальше 200 м
    private static readonly Position BridgeStart = At(-1146.9f, 356.1f), BridgeGoal = At(-1364.6f, -56.4f), Plateau = At(-1236.5f, 186.3f);

    private static ScriptMap BridgeMap(Func<Position, bool>? onPlateau = null)
    {
        ScriptMap map = null!;
        onPlateau ??= to => to.HorizontalDistanceTo(Plateau) <= 60;
        map = new ScriptMap
        {
            PathTo = (from, to) => onPlateau(to)
                ? map.Asked[map.Asked.Count - 1].Deep
                    ? ScriptMap.Route(from, NavRouteStatus.Found, 1, (-700, 450), (-900, 150), (to.X, to.Y))
                    : ScriptMap.Route(from, NavRouteStatus.TooLong, 1, (from.X + 1, from.Y))
                : to.HorizontalDistanceTo(BridgeGoal) < 1 && from.HorizontalDistanceTo(to) > 210
                    ? NavRoute.Fail(NavRouteStatus.GoalOff, "цель вне сетки: пола сетки ближе 15 м нет")
                    : ScriptMap.Route(from, NavRouteStatus.Found, 1, (to.X, to.Y)),
        };
        return map;
    }

    [Fact]
    public void LegOnPlateau_DetourBesideLineInsteadOfLongWayRound()
    {
        var map = BridgeMap();
        var body = new FakeBody(Bricks.Flat(0), BridgeStart);
        var run = new DriveRun(new GroundDrive(map, Bricks.Flat(0), BridgeGoal), body);
        var farthest = float.MinValue;

        var state = run.Go(200, _ => farthest = Math.Max(farthest, body.At.X));

        Assert.Equal(DriveStatus.Arrived, state.Status);
        // Не ушёл в обход ущелья (там x до −700) и дошёл за время пути ~600 м, а не 2,5 км
        Assert.True(farthest < -1100, $"x до {farthest}\n{run.Text}");
        Assert.True(run.Time < 160, $"{run.Time} с\n{run.Text}");
        Assert.Single(run.Log, l => l.StartsWith("Участок: путь к точке на прямой") && l.Contains("в обход"));
    }

    // Поле с зонами: из зоны в ту же (или в соединённую) — напрямик; в другую обычный поиск не укладывается, глубокий — длинный путь
    // через проход у y = 3000
    private static ScriptMap ZoneMap(Func<Position, int> zone, Func<int, int, bool>? joined = null)
    {
        ScriptMap map = null!;
        map = new ScriptMap
        {
            PathTo = (from, to) =>
            {
                var (a, b) = (zone(from), zone(to));
                // В проходе (y от 2990) зоны соединены
                if (a == b || joined?.Invoke(a, b) == true || from.Y >= 2990)
                    return ScriptMap.Route(from, NavRouteStatus.Found, 1, (to.X, to.Y));
                return map.Asked[map.Asked.Count - 1].Deep
                    ? ScriptMap.Route(from, NavRouteStatus.Found, 1, (50, 3000), (150, 3000), (to.X, to.Y))
                    : ScriptMap.Route(from, NavRouteStatus.TooLong, 1, (from.X + 1, from.Y));
            },
        };
        return map;
    }

    [Theory]
    [InlineData(1500)]
    [InlineData(800)]
    public void WallAcrossLine_DetoursSidewaysDoNotBreakLongWay(float goalX)
    {
        // Стена поперёк прямой на x = 100, проход — в 3 км сбоку: вбок на 90° к цели не приближает, за стену на 45° пути нет —
        // идём длинным путём, а не «не дойти» после пустых участков
        var map = ZoneMap(p => p.X < 100 ? 0 : 1);
        var run = new DriveRun(new GroundDrive(map, Bricks.Flat(0), At(goalX, 0)), new FakeBody(Bricks.Flat(0), At(0, 0)));

        var state = run.Go(2000);

        Assert.True(state.Status == DriveStatus.Arrived, $"{state.Status}: {state.Reason}\n{run.Text}");
        Assert.DoesNotContain(run.Log, l => l.Contains("в обход"));
    }

    [Fact]
    public void DetourIntoPocket_StillArrivesByLongWay()
    {
        // На 45° — уступ (мешок): к нему напрямик, от него к цели — только длинным путём. Обход в мешок можно, но поход доходит
        int Zone(Position p) => p.X < 100 ? 0 : p.X <= 300 && p.Y is >= 100 and <= 500 ? 2 : 1;
        var map = ZoneMap(Zone, (a, b) => a + b == 2 && a != b);
        var run = new DriveRun(new GroundDrive(map, Bricks.Flat(0), At(1000, 0)), new FakeBody(Bricks.Flat(0), At(0, 0)));

        var state = run.Go(2000);

        Assert.Contains(run.Log, l => l.Contains("в обход"));
        Assert.True(state.Status == DriveStatus.Arrived, $"{state.Status}: {state.Reason}\n{run.Text}");
    }

    [Fact]
    public void DetourChoseGoal_GoalOffLater_BackToLegs()
    {
        // Обход выбрал саму цель (нашлась), следующий поиск к ней — «вне сетки», а до неё ещё далеко: снова участками, не «не дойти»
        var goalAsks = 0;
        var map = BridgeMap();
        var plateau = map.PathTo!;
        map.PathTo = (from, to) => to.HorizontalDistanceTo(BridgeGoal) >= 1 ? plateau(from, to)
            : ++goalAsks == 1 || from.HorizontalDistanceTo(to) <= 210 ? ScriptMap.Route(from, NavRouteStatus.Found, 1, (to.X, to.Y))
            : NavRoute.Fail(NavRouteStatus.GoalOff, "цель вне сетки");
        var run = new DriveRun(new GroundDrive(map, Bricks.Flat(0), BridgeGoal), new FakeBody(Bricks.Flat(0), BridgeStart));

        var state = run.Go(200);

        Assert.Contains(run.Log, l => l.Contains("к самой цели"));
        Assert.Contains(run.Log, l => l.StartsWith("К цели напрямую: цель вне сетки — снова участками"));
        Assert.True(state.Status == DriveStatus.Arrived, $"{state.Status}: {state.Reason}\n{run.Text}");
    }

    [Fact]
    public void GoalPathLeadsAway_KeepsItNotBackToLegsUnderBridge()
    {
        // Случай с живого клиента: ящик на мосту в 230 м. Участок по прямой — под мост (туда путь короткий), путь к самой цели — в гору,
        // сначала прочь от неё дальше 230 м. Нашли путь к цели — идём по нему, а не назад к участкам (качались «гора ↔ под мост»)
        var goal = At(0, 0);
        var map = new ScriptMap
        {
            PathTo = (from, to) => to.HorizontalDistanceTo(goal) < 1
                ? ScriptMap.Route(from, NavRouteStatus.Found, 1, (500, from.Y), (500, 300), (0, 300), (0, 0))
                : ScriptMap.Route(from, NavRouteStatus.Found, 1, (to.X, to.Y)),
        };
        var run = new DriveRun(new GroundDrive(map, Bricks.Flat(0), goal), new FakeBody(Bricks.Flat(0), At(230, 0)));

        var state = run.Go(600);

        Assert.True(state.Status == DriveStatus.Arrived, $"{state.Status}: {state.Reason}\n{run.Text}");
        Assert.Single(run.Log, l => l.StartsWith("Участок:"));
    }

    [Fact]
    public void LegLongEverywhere_KeepsLegAndAsksDetoursOncePerLeg()
    {
        // Длинно и к точкам в стороне — остаётся точка на прямой, обходы спрошены один раз (не каждый пересчёт)
        var map = BridgeMap(to => to.HorizontalDistanceTo(BridgeStart) > 150 && to.HorizontalDistanceTo(BridgeGoal) > 1);
        var body = new FakeBody(Bricks.Flat(0), BridgeStart);
        var run = new DriveRun(new GroundDrive(map, Bricks.Flat(0), BridgeGoal), body);

        run.Go(10);

        Assert.Single(run.Log, l => l.Contains("обхода короче нет"));
        Assert.Equal(4, map.Asked.Count(a => !a.Deep && a.To.HorizontalDistanceTo(BridgeStart) is > 150 and < 250 && a.To.HorizontalDistanceTo(Plateau) > 5));
    }

    [Fact]
    public void TooLongSearchWithoutProgressFailsAtOnce()
    {
        // Цель недостижима, поиск не укладывается: лучшее место всегда одно — дошли до него, путь заново оттуда не ближе к цели —
        // «не дойти» сразу, без трёх перезапусков
        var map = new ScriptMap { Path = from => ScriptMap.Route(from, NavRouteStatus.TooLong, 1, (5, 0)) };
        var drive = new GroundDrive(map, Bricks.Flat(0), At(100, 0));
        var body = new FakeBody(Bricks.Flat(0), At(0, 0));
        var run = new DriveRun(drive, body);
        var state = run.Go(30);
        Assert.Equal(DriveStatus.Failed, state.Status);
        Assert.Contains("не посчитался", state.Reason);
        Assert.InRange(body.At.X, 4, 6);
        Assert.DoesNotContain(run.Log, l => l.Contains("путь заново отсюда (2/"));
        // И глубокий не уложился — в лог раз, а не каждые 5 с
        Assert.Single(run.Log, l => l.StartsWith("Глубокий поиск не уложился (не посчитался"));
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

    // ── На дальность ──

    [Fact]
    public void ReachStopsAtDistanceNotAtTarget()
    {
        using var world = new NavWorld(Here, Flat);
        var target = At(540, 520);
        var (_, run, body, _) = Start(world, At(500, 520), target, options: new DriveOptions { Reach = 3 });
        var state = run.Go(20);
        Assert.True(state.Status == DriveStatus.Arrived, run.Text);
        Assert.Equal("", state.Reason);
        Assert.Equal(target, state.Goal);
        Assert.InRange(body.At.DistanceTo(target), 2, 3);
        EndsStanding(run, body);
    }

    [Fact]
    public void ReachOnPlateStandsOnTargetFloor()
    {
        // NPC посреди плиты 1,4 м (пандус с востока): место встать — на плите, а не на земле под ней
        var plate = Bricks.Box(510, 510, -1, 530, 530, 1.4f);
        var ramp = Bricks.Ramp(530, 517, -1, 537, 523, 1.4f, 0);
        using var world = new NavWorld(Here, Flat, bodies: [plate, ramp]);
        var target = At(520, 520, 1.4f);
        var (_, run, body, _) = Start(world, At(545, 520), target, options: new DriveOptions { Reach = Reach.Npc });
        var state = run.Go(30);
        Assert.True(state.Status == DriveStatus.Arrived, run.Text);
        Assert.InRange(body.At.Height, 1.3f, 1.5f);
        Assert.True(body.At.DistanceTo(target) <= Reach.Npc, $"{body.At}");
    }

    [Fact]
    public void ReachUnderFlyingTargetIsOneMeterFlat()
    {
        // Моб висит на 6 м: дальность 2,5 по прямой не достать — подошёл под него (по горизонтали до 1 м), «дошёл»
        using var world = new NavWorld(Here, Flat);
        var target = At(530, 520, 6);
        var (_, run, body, _) = Start(world, At(500, 520), target, options: new DriveOptions { Reach = Reach.Pickup });
        var state = run.Go(20);
        Assert.True(state.Status == DriveStatus.Arrived, run.Text);
        Assert.True(body.At.HorizontalDistanceTo(target) <= Reach.UnderTarget, $"{body.At}");
    }

    [Fact]
    public void ReachAtWallStandsBeside()
    {
        // Ресурс у западной стены камня, перс — с востока за камнем: место — на круге дальности, где можно встать (не в камне)
        var stone = Bricks.Box(520.5f, 510, -1, 530, 530, 3);
        using var world = new NavWorld(Here, Flat, bodies: [stone]);
        var target = At(520, 520);
        var (_, run, body, _) = Start(world, At(540, 521), target, options: new DriveOptions { Reach = Reach.Gather });
        var state = run.Go(40);
        Assert.True(state.Status == DriveStatus.Arrived, run.Text);
        Assert.True(body.At.DistanceTo(target) <= Reach.Gather, $"{body.At}");
        Assert.False(stone.Contains(body.At.X, body.At.Height + 1, body.At.Y));
    }

    [Fact]
    public void OtherFloorUnderBridgeIsNotInReach()
    {
        // Цель на мосту на 4 м, перс под ней на дороге: по горизонтали вплотную, но этаж другой — не в дальности
        var deck = Bricks.Box(510, 518, 3.7f, 540, 522, 4);
        var land = Bricks.Flat(0, deck);
        Assert.True(Reach.OtherFloor(land, At(525, 520), At(525, 520, 4)));
        Assert.False(Reach.InReach(At(525, 520.5f), At(525, 520, 4), 2.5f, onFoot: true, land));
        // На рельефе (гора под целью) — не этаж: под летающим мобом — в дальности
        Assert.True(Reach.InReach(At(525, 500.5f), At(525, 500, 6), 2.5f, onFoot: true, land));
    }

    // ── «Дошёл» на этаже цели ──

    [Fact]
    public void UnderSlabWithGoalOnItIsNotArrivedEvenWithToleranceThree()
    {
        // Плита на 3 м над полом, цель на ней; перс под плитой в 1 м по горизонтали, допуск похода 3: другой этаж — не «дошёл»
        var land = Bricks.Flat(0, Bricks.Box(-10, -10, 2.5f, 10, 10, 3));
        var drive = new GroundDrive(new ScriptMap(), land, At(0, 0, 3), new DriveOptions { Tolerance = 3 });
        drive.Tick(new DateTime(2026, 1, 1), new DriveHost(At(1, 0, 0)));
        Assert.False(drive.Done, drive.State.Reason);
    }

    [Fact]
    public void SameSlopeWithinToleranceIsArrived()
    {
        // Склон 45°: перс в 2,5 м по горизонтали и на 2,5 м ниже цели, тот же склон — «дошёл» (допуск 3)
        var slope = new Land((x, _) => x, []);
        var drive = new GroundDrive(new ScriptMap(), slope, At(10, 0, 10), new DriveOptions { Tolerance = 3 });
        drive.Tick(new DateTime(2026, 1, 1), new DriveHost(At(7.5f, 0, 7.5f)));
        Assert.Equal(DriveStatus.Arrived, drive.State.Status);
    }

    // ── Цель движется ──

    [Fact]
    public void MovedGoalKeepsWalkingOnOldRouteUntilNew()
    {
        // Цель сдвинулась на 10 м: тот же поход, «Иду…» одна, не стоял (нет «стоять» до конца), дошёл к новой
        var map = new ScriptMap { PathTo = (from, to) => ScriptMap.Route(from, NavRouteStatus.Found, 1, (to.X, to.Y)) };
        var drive = new GroundDrive(map, Bricks.Flat(0), At(50, 0));
        var body = new FakeBody(Bricks.Flat(0), At(0, 0));
        var run = new DriveRun(drive, body);
        run.Go(3);
        drive.MoveGoal(At(50, 10));
        var state = run.Go(20);
        Assert.Equal(DriveStatus.Arrived, state.Status);
        Assert.Equal(At(50, 10), state.Goal);
        Assert.Single(run.Log, l => l.StartsWith("Иду"));
        Assert.DoesNotContain("Путь (заново)", run.Text);
        Assert.DoesNotContain(run.Commands, c => c.Move == DriveMove.Stand);
        Assert.True(body.At.HorizontalDistanceTo(At(50, 10)) <= 1);
    }

    // Сетка с отложенными ответами поиска: ответ — когда тест скажет
    private sealed class DeferredMap : IDriveMap
    {
        private readonly ScriptMap _inner = new();

        public List<(Position To, TaskCompletionSource<NavRoute> Answer)> Asked { get; } = new();

        public Task<NavRoute> FindPath(Position from, Position to, NavCosts? costs = null)
        {
            var answer = new TaskCompletionSource<NavRoute>();
            Asked.Add((to, answer));
            return answer.Task;
        }

        public Task<float?> RouteCost(Position from, IReadOnlyList<NavPoint> points, NavCosts? costs = null) => _inner.RouteCost(from, points, costs);

        public Task AddStuck(Position at, float radius, TimeSpan life) => _inner.AddStuck(at, radius, life);

        public Task BanLink(Position from, Position to, TimeSpan life) => _inner.BanLink(from, to, life);

        public void SetNpcs(IEnumerable<NavNpc> npcs) => _inner.SetNpcs(npcs);

        public void SetMobs(IEnumerable<NavMob> mobs, float margin) => _inner.SetMobs(mobs, margin);

        public (int Quad, bool Built)? Stored(float x, float y) => _inner.Stored(x, y);

        public void Want(Position at) => _inner.Want(at);

        public int Version => 0;
    }

    [Fact]
    public void StaleAnswerForOldGoalIsDroppedAndNewGoalAsked()
    {
        // Поиск к старой цели ещё идёт, цель сдвинулась; приходит «цель вне сетки» по старой — поход не провален, поиск — к новой цели
        var map = new DeferredMap();
        var drive = new GroundDrive(map, Bricks.Flat(0), At(50, 0));
        var host = new DriveHost(At(0, 0));
        var now = new DateTime(2026, 1, 1);
        drive.Tick(now, host);
        Assert.Single(map.Asked);
        drive.MoveGoal(At(50, 10));
        drive.Tick(now.AddSeconds(0.1), host);
        map.Asked[0].Answer.SetResult(NavRoute.Fail(NavRouteStatus.GoalOff, "цель вне сетки", 1));
        drive.Tick(now.AddSeconds(0.2), host);
        Assert.False(drive.Done, drive.State.Reason);
        Assert.Equal(2, map.Asked.Count);
        Assert.Equal(At(50, 10), map.Asked[1].To);
    }

    [Fact]
    public void ReachStandsWhenLastRunGoesFurther()
    {
        // Последний бег — дальше места на дальности (путь мимо цели): игра бежала бы дальше — в дальности «стоять»
        var map = new ScriptMap { Path = from => ScriptMap.Route(from, NavRouteStatus.Found, 1, (80, 0)) };
        var drive = new GroundDrive(map, Bricks.Flat(0), At(50, 0), new DriveOptions { Reach = 3 });
        var body = new FakeBody(Bricks.Flat(0), At(0, 0));
        var run = new DriveRun(drive, body);
        var state = run.Go(20);
        Assert.Equal(DriveStatus.Arrived, state.Status);
        Assert.Equal(DriveMove.Stand, run.Commands.Last().Move);
        Assert.True(body.At.DistanceTo(At(50, 0)) <= 3, $"{body.At}");
    }

    [Fact]
    public void MovedGoalWithReachTakesNewPlace()
    {
        using var world = new NavWorld(Here, Flat);
        var (drive, run, body, _) = Start(world, At(500, 520), At(540, 520), options: new DriveOptions { Reach = Reach.Melee });
        run.Go(2);
        drive.MoveGoal(At(540, 530));
        var state = run.Go(20);
        Assert.True(state.Status == DriveStatus.Arrived, run.Text);
        Assert.True(body.At.DistanceTo(At(540, 530)) <= Reach.Melee, $"{body.At}");
    }

    // ── Встать и ждать покоя ──

    [Fact]
    public void SettleStandsThenArrivesWhenStill()
    {
        var map = new ScriptMap { Path = from => ScriptMap.Route(from, NavRouteStatus.Found, 1, (20, 0)) };
        var drive = new GroundDrive(map, Bricks.Flat(0), At(20, 0), new DriveOptions { Settle = true });
        var body = new FakeBody(Bricks.Flat(0), At(0, 0));
        var run = new DriveRun(drive, body);
        float? standAt = null;
        var state = run.Go(10, r => standAt ??= r.Commands.LastOrDefault().Move == DriveMove.Stand ? r.Time : null);
        Assert.Equal(DriveStatus.Arrived, state.Status);
        // «Стоять» — одна (в конце без второй), «дошёл» — через 3 шага покоя после неё
        Assert.Single(run.Commands, c => c.Move == DriveMove.Stand);
        Assert.InRange(run.Time - standAt!.Value, 0.25f, 0.6f);
    }

    [Fact]
    public void SettleGivesUpWaitingAfterTwoSeconds()
    {
        // Перса толкает (качка): покоя нет — «дошёл» через 2 с
        var map = new ScriptMap { Path = from => ScriptMap.Route(from, NavRouteStatus.Found, 1, (20, 0)) };
        var drive = new GroundDrive(map, Bricks.Flat(0), At(20, 0), new DriveOptions { Settle = true, Tolerance = 2 });
        var body = new FakeBody(Bricks.Flat(0), At(0, 0));
        var run = new DriveRun(drive, body);
        float? standAt = null;
        var state = run.Go(15, r =>
        {
            if (standAt is null && r.Commands.LastOrDefault().Move == DriveMove.Stand)
                standAt = r.Time;
            if (standAt is not null)
                body.At = body.At with { X = body.At.X + (r.Time * 10 % 2 < 1 ? 0.1f : -0.1f) };
        });
        Assert.Equal(DriveStatus.Arrived, state.Status);
        Assert.InRange(run.Time - standAt!.Value, 1.9f, 2.3f);
    }

    // ── Конец в воде ──

    [Fact]
    public void DiveSwimsToGoalHeight()
    {
        // Точка «в воде» на глубине 1,9 (ниже уровня плавания): у неё — «плыть в точку» с её высотой, «дошёл» — по прямой ближе 2 м
        using var world = River();
        var goal = At(520, 530, -1.9f);
        var (_, run, body, _) = Start(world, At(500, 520), goal, options: new DriveOptions { Dive = true });
        var state = run.Go(30);
        Assert.True(state.Status == DriveStatus.Arrived, run.Text);
        Assert.Contains(run.Commands, c => c.Move == DriveMove.Swim && c.To == goal);
        Assert.True(body.At.DistanceTo(goal) <= GroundDrive.DiveTolerance);
    }
    // Озеро: поверхность 0, дно пологое (0,5 м на метр) до −6 у середины (x 508…532); rock — под (520; 530) скала до −2
    private static NavWorld Lake(bool rock = false)
        => new(Here, (x, y) => rock && Math.Abs(x - 520) < 2 && Math.Abs(y - 530) < 2 ? -2
                              : x > 508 && x < 532 ? -Math.Min(6, Math.Min(x - 508, 532 - x) / 2) : 0,
            Notes.Core.GameFiles.SceneWater.Of([new Notes.Core.GameFiles.SceneWater.Area(1, 500, 300, 2, 20, 200, 0, Enumerable.Repeat((byte)1, 4000).ToArray())]));

    [Fact]
    public void ReachTargetDeepUnderWater_DivesToIt()
    {
        // NPC на дне на 6 м под водой, дальность 3: путь сетки кончается на поверхности над ним — оттуда нырнуть к нему
        using var world = Lake();
        var npc = At(520, 530, -6);
        var (drive, run, body, _) = Start(world, At(490, 520), npc, options: new DriveOptions { Reach = 3 });
        var state = run.Go(40);
        Assert.True(state.Status == DriveStatus.Arrived, run.Text);
        Assert.True(drive.Options.Dive);
        Assert.Equal("", state.Reason);
        Assert.True(body.At.DistanceTo(npc) <= 3, $"{body.At}");
    }

    [Fact]
    public void ReachTargetInsideRockUnderWater_ArrivesNearestAtDivePoint()
    {
        // NPC в скале под водой: нырнуть до верха скалы над ним, там «ближе не встать» — а не на поверхности и не кружить
        using var world = Lake(rock: true);
        var npc = At(520, 530, -6);
        var (_, run, body, _) = Start(world, At(490, 520), npc, options: new DriveOptions { Reach = 3 });
        var state = run.Go(40);
        Assert.True(state.Status == DriveStatus.Arrived, run.Text);
        Assert.StartsWith("ближе не встать", state.Reason);
        Assert.InRange(body.At.Height, -2.5f, -1);
    }

    [Fact]
    public void DiveBlockedByModel_ArrivesNearestWithReason()
    {
        // Над NPC на дне — модель (рельеф её не знает): нырок упирается на −2,5 — через несколько секунд «ближе не встать» с причиной,
        // а не поход без конца
        using var world = Lake();
        var npc = At(520, 530, -6);
        var (_, run, body, _) = Start(world, At(490, 520), npc, options: new DriveOptions { Reach = 3 });
        body.DiveFloor = -2.5f;
        var state = run.Go(40);
        Assert.True(state.Status == DriveStatus.Arrived, run.Text);
        Assert.StartsWith("ближе не встать", state.Reason);
        Assert.Contains("нырок упёрся", state.Reason);
        Assert.InRange(body.At.Height, -2.6f, -2.4f);
    }

    [Fact]
    public void DiveGoalMoved_StuckCountStartsAgain()
    {
        // В нырке цель сдвинулась на 15 м (тоже на дно): к новому месту по поверхности, там нырок заново — не «упёрся» по старому счёту
        using var world = Lake();
        var (drive, run, body, _) = Start(world, At(490, 520), At(520, 530, -6), options: new DriveOptions { Reach = 3 });
        var moved = false;
        var state = run.Go(60, r =>
        {
            if (!moved && body.At.Height < -3)
                (moved, _) = (true, Moved());
        });
        Assert.True(moved, run.Text);
        Assert.True(state.Status == DriveStatus.Arrived, run.Text);
        Assert.Equal("", state.Reason);
        Assert.True(body.At.DistanceTo(At(520, 545, -6)) <= 3, $"{body.At}");

        bool Moved()
        {
            drive.MoveGoal(At(520, 545, -6));
            return true;
        }
    }

    // ── Переходы: сетка по сценарию, точка-переход задана руками ──

    private static NavPoint P(float x, float y, float h = 0, NavArea area = NavArea.Ground) => new(At(x, y, h), area, h);

    // Уступ: x 10…30, y −10…10, верх high
    private static Land Ledge(float high) => Bricks.Flat(0, Bricks.Box(10, -10, -1, 30, 10, high));

    // Ведение с прыжками; путь — от места перса и цен поиска
    private static (DriveRun Run, FakeBody Body, ScriptMap Map) Scripted(Land land, Position from, Position goal,
        Func<Position, NavCosts, NavRoute> path)
    {
        var map = new ScriptMap();
        map.Path = p => path(p, map.Costs!);
        var drive = new GroundDrive(map, land, goal, new DriveOptions { Costs = new NavCosts { Jumps = true } });
        var body = new FakeBody(land, from);
        return (new DriveRun(drive, body), body, map);
    }

    // Пути без прыжков нет: ближе нельзя
    private static NavRoute Nowhere(Position from) => new(NavRouteStatus.Nearest, "уступ", [new NavPoint(from, NavArea.Ground, from.Height)]);

    private static int IndexOf(DriveRun run, DriveMove move, int from = 0)
        => run.Commands.FindIndex(from, c => c.Move == move);

    [Fact]
    public void SingleJumpOntoLedgeThenRouteFromWhereLanded()
    {
        var froms = new System.Collections.Generic.List<Position>();
        var statuses = new System.Collections.Generic.List<DriveStatus>();
        var (run, body, _) = Scripted(Ledge(3), At(0, 0), At(20, 0, 3), (from, _) =>
        {
            froms.Add(from);
            return from.Height > 2 ? ScriptMap.Route(from, P(20, 0, 3)) : ScriptMap.Route(from, P(7, 0, 0, NavArea.Jump), P(12, 0, 3), P(20, 0, 3));
        });
        var state = run.Go(15, r => statuses.Add(r.State.Status));
        Assert.True(state.Status == DriveStatus.Arrived, run.Text);
        Assert.InRange(body.At.Height, 2.95f, 3.05f);
        Assert.Equal(1, body.Presses);
        // С места прыжка по прямой — без «стоять» перед нажатием; бег к месту — после отрыва; над местом — «стоять»
        var jump = IndexOf(run, DriveMove.Jump);
        Assert.Equal(DriveMove.Run, run.Commands[jump - 1].Move);
        Assert.Equal(new DriveCommand(DriveMove.Run, At(12, 0, 3)), run.Commands[jump + 1]);
        Assert.Equal(DriveMove.Stand, run.Commands[jump + 2].Move);
        Assert.Contains(DriveStatus.Link, statuses);
        Assert.Contains("Прыжок +3", run.Text);
        Assert.Contains("Сел в", run.Text);
        // Сел у места — путь заново оттуда (с уступа), без строки «заново»
        Assert.Contains(froms, f => f.Height > 2.9f);
        Assert.DoesNotContain("заново", run.Text);
        Assert.DoesNotContain("Промах", run.Text);
        Assert.Equal(DriveStatus.Walking, statuses.Last(s => s != DriveStatus.Arrived));
    }

    [Fact]
    public void DescentJumpFlyingAheadWithoutStandThenRouteFromWhereLanded()
    {
        // Плита 3 м (x 10…30): с края вниз прыжком; место (x = 33) ближе, чем дуга долетает сама (11,7 м), — в воздухе бег к нему, над
        // ним «стоять» у прыжка было бы, у спуска прыжком — нет
        var froms = new System.Collections.Generic.List<Position>();
        var (run, body, _) = Scripted(Ledge(3), At(15, 0, 3), At(45, 0), (from, _) =>
        {
            froms.Add(from);
            return from.Height > 2 ? ScriptMap.Route(from, P(24, 0, 3, NavArea.DescentJump), P(33, 0), P(45, 0)) : ScriptMap.Route(from, P(45, 0));
        });
        var state = run.Go(20);
        Assert.True(state.Status == DriveStatus.Arrived, run.Text);
        Assert.InRange(body.At.Height, -0.05f, 0.05f);
        Assert.Equal(1, body.Presses);
        var jump = IndexOf(run, DriveMove.Jump);
        Assert.Equal(new DriveCommand(DriveMove.Run, At(33, 0)), run.Commands[jump + 1]);
        // От нажатия до пути с места посадки «стоять» не посылалось
        var onward = run.Commands.FindIndex(jump + 1, c => c.Move == DriveMove.Run && c.To.X > 40);
        Assert.True(onward > jump + 1, run.Text);
        Assert.DoesNotContain(run.Commands.Skip(jump).Take(onward - jump), c => c.Move == DriveMove.Stand);
        Assert.Contains("Спуск прыжком 3 м на 9 м", run.Text);
        Assert.Contains("Сел в", run.Text);
        Assert.DoesNotContain("Промах", run.Text);
        // Сел у места — путь заново оттуда (внизу), без строки «заново»
        Assert.Contains(froms, f => f.Height < 0.1f && f.X > 30);
        Assert.DoesNotContain("заново", run.Text);
    }

    [Fact]
    public void DescentJumpLandedFarFromPlaceIsMissBannedAndCountedAsJumpMiss()
    {
        // Место в 25 м (упёрся в «пол» дальше дуги): сел в ~12 м от начала — дальше 3 м от места, промах: переход запрещён в сетке, как прыжок
        var (run, _, map) = Scripted(Ledge(3), At(15, 0, 3), At(60, 0), (from, _) =>
            from.Height > 2 ? ScriptMap.Route(from, P(24, 0, 3, NavArea.DescentJump), P(49, 0), P(60, 0)) : ScriptMap.Route(from, P(60, 0)));
        var state = run.Go(20);
        Assert.True(state.Status == DriveStatus.Arrived, run.Text);
        Assert.Contains("Промах: сел в", run.Text);
        Assert.Contains("от места — путь заново (1/2)", run.Text);
        Assert.Equal((At(24, 0, 3), At(49, 0), GroundDrive.StuckLife), map.Banned.Single());
    }

    [Fact]
    public void DoubleJumpSecondPressAtSecondSpeedStandOnlyAfterIt()
    {
        var (run, body, _) = Scripted(Ledge(7), At(0, 0), At(20, 0, 7), (from, _) =>
            from.Height > 6 ? ScriptMap.Route(from, P(20, 0, 7)) : ScriptMap.Route(from, P(7, 0, 0, NavArea.Jump2), P(12, 0, 7), P(20, 0, 7)));
        var state = run.Go(15);
        Assert.True(state.Status == DriveStatus.Arrived, run.Text);
        Assert.InRange(body.At.Height, 6.95f, 7.05f);
        Assert.Equal(2, body.Presses);
        var first = IndexOf(run, DriveMove.Jump);
        var second = IndexOf(run, DriveMove.Jump, first + 1);
        Assert.Equal(DriveMove.Run, run.Commands[first + 1].Move);
        Assert.DoesNotContain(run.Commands.Skip(first).Take(second - first), c => c.Move == DriveMove.Stand);
        Assert.Equal(DriveMove.Stand, run.Commands[second + 1].Move);
        Assert.Contains("Прыжок (двойной) +7", run.Text);
    }

    [Fact]
    public void JumpOntoGoalEndsWithoutSecondStand()
    {
        // Цель — место прыжка: «стоять» над ним уже дано, второй стоп подряд не нужен
        var (run, _, _) = Scripted(Ledge(3), At(0, 0), At(12, 0, 3), (from, _) =>
            ScriptMap.Route(from, P(7, 0, 0, NavArea.Jump), P(12, 0, 3)));
        var state = run.Go(10);
        Assert.True(state.Status == DriveStatus.Arrived, run.Text);
        var jump = IndexOf(run, DriveMove.Jump);
        Assert.Equal([DriveMove.Run, DriveMove.Stand], run.Commands.Skip(jump + 1).Select(c => c.Move));
    }

    [Fact]
    public void TwoTakeoffFailuresAreMissesThenNoJumps()
    {
        var (run, body, map) = Scripted(Ledge(3), At(0, 0), At(20, 0, 3), (from, costs) =>
            costs.Jumps ? ScriptMap.Route(from, P(7, 0, 0, NavArea.Jump), P(12, 0, 3), P(20, 0, 3)) : Nowhere(from));
        body.NoTakeoff = true;
        var state = run.Go(15);
        // Ближайшее место — внизу у уступа, в 20 м от цели: «не дойти»
        Assert.Equal(DriveStatus.Failed, state.Status);
        Assert.Contains("не дойти", state.Reason);
        // По два нажатия на промах, после второго промаха — поиск без прыжков
        Assert.Equal(4, body.Presses);
        Assert.Contains("Промах: не оторвался — путь заново (1/2)", run.Text);
        Assert.Contains("(2/2)", run.Text);
        Assert.Contains("Дальше без прыжков", run.Text);
        Assert.False(map.Costs!.Jumps);
    }

    [Fact]
    public void LandedThreeMetersBelowPlaceIsMiss()
    {
        // Место прыжка — на 0, а там обрыв до −3 (лодка уплыла): сел ниже — промах, путь заново снизу
        var land = new Land((x, _) => x > 11 ? -3 : 0, []);
        var (run, body, _) = Scripted(land, At(0, 0), At(20, 0, -3), (from, _) =>
            from.Height < -2 ? ScriptMap.Route(from, P(20, 0, -3)) : ScriptMap.Route(from, P(7, 0, 0, NavArea.Jump), P(12, 0), P(20, 0, -3)));
        var state = run.Go(15);
        Assert.True(state.Status == DriveStatus.Arrived, run.Text);
        Assert.Equal(1, body.Presses);
        Assert.Contains("Промах: сел на 3", run.Text);
        Assert.Contains("ниже места — путь заново (1/2)", run.Text);
        Assert.DoesNotContain("Дальше без прыжков", run.Text);
    }

    [Fact]
    public void LandedFarFromPlaceIsMiss()
    {
        // Место в 15 м по ровному: за полёт не долетает — сел дальше 3 м, путь заново оттуда
        var (run, _, _) = Scripted(Bricks.Flat(0), At(0, 0), At(30, 0), (from, _) =>
            from.X < 7.5f ? ScriptMap.Route(from, P(7, 0, 0, NavArea.Jump), P(22, 0), P(30, 0)) : ScriptMap.Route(from, P(30, 0)));
        var state = run.Go(15);
        Assert.True(state.Status == DriveStatus.Arrived, run.Text);
        Assert.Contains("Промах: сел в", run.Text);
        Assert.Contains("от места — путь заново (1/2)", run.Text);
    }

    [Fact]
    public void LongDescentRunsStandsLandsWithoutStuckOrOffFloor()
    {
        // Обрыв 40 м: падение 2,8 с — дольше «не ближе к точке» (2,5 с), ноги далеко от пола пути
        var statuses = new System.Collections.Generic.List<DriveStatus>();
        var (run, body, _) = Scripted(Ledge(40), At(15, 0, 40), At(40, 0), (from, _) =>
            from.Height > 2 ? ScriptMap.Route(from, P(29.5f, 0, 40, NavArea.Descent), P(33, 0), P(40, 0)) : ScriptMap.Route(from, P(40, 0)));
        var state = run.Go(20, r => statuses.Add(r.State.Status));
        Assert.True(state.Status == DriveStatus.Arrived, run.Text);
        Assert.InRange(body.At.Height, -0.05f, 0.05f);
        Assert.Equal(0, body.Presses);
        Assert.Contains(DriveStatus.Link, statuses);
        var descent = run.Commands.FindIndex(c => c.Move == DriveMove.Run && c.To.X == 33);
        Assert.Equal(DriveMove.Stand, run.Commands[descent + 1].Move);
        Assert.Contains("Спуск 40 м", run.Text);
        Assert.Contains("Сел в", run.Text);
        Assert.DoesNotContain("Застрял", run.Text);
        Assert.DoesNotContain("Не на этаже", run.Text);
        Assert.DoesNotContain("Промах", run.Text);
    }

    [Fact]
    public void DescentBlockedAtEdgeIsQuickMissBannedInMapAndNotCountedAsJumpMiss()
    {
        // На краю забор, которого нет в сетке (есть только у тела): перс упёрся — конец через секунду, а не через предел (~5 с);
        // переход запрещён в сетке на срок застревания; это не промах прыжка: «Дальше без прыжков» нет, прыжки остаются
        var land = Ledge(3);
        var map = new ScriptMap { Path = from => from.Height > 2 ? ScriptMap.Route(from, P(29.5f, 0, 3, NavArea.Descent), P(33, 0), P(40, 0)) : ScriptMap.Route(from, P(40, 0)) };
        var drive = new GroundDrive(map, land, At(40, 0), new DriveOptions { Costs = new NavCosts { Jumps = true } });
        var body = new FakeBody(Bricks.Flat(0, Bricks.Box(10, -10, -1, 30, 10, 3), Bricks.Box(29.9f, -10, 3, 30.3f, 10, 6)), At(20, 0, 3));
        var run = new DriveRun(drive, body);
        run.Go(4);
        Assert.True(run.Text.Contains("Промах: упёрся до края"), run.Text);
        Assert.Contains("этот спуск запрещён на 60 с", run.Text);
        // Место спуска находится по логу: начало и конец перехода
        Assert.Contains($"Спуск 3 м: {At(29.5f, 0, 3)} → {At(33, 0)}", run.Text);
        Assert.Equal((At(29.5f, 0, 3), At(33, 0), GroundDrive.StuckLife), map.Banned.Single());
        Assert.DoesNotContain("Дальше без прыжков", run.Text);
        Assert.DoesNotContain("/2)", run.Text);
        Assert.True(map.Costs!.Jumps);
    }

    [Fact]
    public void DescentMissBansItSoNewTripDoesNotRepeatIt()
    {
        // Плита 1,4 м с обрывом на восток; у края забор, которого нет в сетке: спуск не удался — путь заново уже без него, а новый
        // поход (другой водитель на той же сетке) его тоже не берёт — не 16 одинаковых спусков подряд
        var plate = Bricks.Box(515, 515, -1, 525, 525, 1.4f);
        using var world = new NavWorld(Here, Flat, links: [new NavLink(NavLinkKind.Descent, 523.5f, 1.4f, 520, 528, 0, 520, 0.5f)], bodies: [plate]);
        var bodyLand = Bricks.Flat(0, plate, Bricks.Box(524, 515, 1.4f, 524.5f, 525, 4));
        var (_, run, body, map) = Start(world, At(520, 520, 1.4f), At(540, 520), bodyLand);
        run.Go(20);
        Assert.True(map.Banned.Count == 1, run.Text);
        Assert.Single(run.Log, l => l.StartsWith("Спуск"));
        Assert.Contains("упёрся до края", run.Text);

        var again = new GroundDrive(map, world.Land, At(540, 520));
        var next = new DriveRun(again, body);
        next.Go(10);
        Assert.DoesNotContain("Спуск", next.Text);
        Assert.Single(map.Banned);
    }

    [Fact]
    public void DescentIntoWaterLandsSwimmingWithoutMiss()
    {
        // С лодки (3 м) в глубокую воду: место спуска — на поверхности, перс плывёт на 1,4 м ниже — это не «сел ниже места»
        var land = new Land((x, _) => x > 10 ? -5 : 3, [], Bricks.Pool(10, -20, 40, 0));
        var (run, body, _) = Scripted(land, At(0, 0, 3), At(30, 0), (from, _) =>
            from.Height > 2 ? ScriptMap.Route(from, P(9.5f, 0, 3, NavArea.Descent), P(13, 0), P(30, 0)) : ScriptMap.Route(from, P(30, 0)));
        var state = run.Go(20);
        Assert.True(state.Status == DriveStatus.Arrived, run.Text);
        Assert.True(body.Swimming, $"{body.At}");
        Assert.Contains("Спуск 3 м", run.Text);
        Assert.Contains("Сел в", run.Text);
        Assert.DoesNotContain("Промах", run.Text);
    }

    [Fact]
    public void NearLinkStartNewRouteIsNotTaken()
    {
        // Ближе 2 м к месту прыжка поиск даёт втрое более дешёвый крюк — не берём: прыгаем
        var (run, body, _) = Scripted(Ledge(3), At(0, 0), At(20, 0, 3), (from, _) =>
            from.Height > 2 ? ScriptMap.Route(from, P(20, 0, 3))
            : from.X < 5.2f ? ScriptMap.Route(from, P(7, 0, 0, NavArea.Jump), P(12, 0, 3), P(20, 0, 3))
            : ScriptMap.Route(from, NavRouteStatus.Found, 0.1f, (5, 8), (20, 0)));
        var state = run.Go(15);
        Assert.True(state.Status == DriveStatus.Arrived, run.Text);
        Assert.Equal(1, body.Presses);
        Assert.DoesNotContain("быстрее", run.Text);
    }

    [Fact]
    public void ApproachAtRightAngleStandsBeforeJump()
    {
        var (run, body, _) = Scripted(Ledge(3), At(7, -5), At(20, 0, 3), (from, _) =>
            from.Height > 2 ? ScriptMap.Route(from, P(20, 0, 3)) : ScriptMap.Route(from, P(7, 0, 0, NavArea.Jump), P(12, 0, 3), P(20, 0, 3)));
        var state = run.Go(15);
        Assert.True(state.Status == DriveStatus.Arrived, run.Text);
        Assert.Equal(1, body.Presses);
        Assert.Equal(DriveMove.Stand, run.Commands[IndexOf(run, DriveMove.Jump) - 1].Move);
    }

    [Fact]
    public void SwimmingAtLinkStartIsMissWithoutPress()
    {
        var land = new Land((_, _) => -3, [], Bricks.Pool(-10, -10, 40, 0));
        var (run, body, _) = Scripted(land, At(0, 0, -1.4f), At(20, 0), (from, costs) =>
            costs.Jumps ? ScriptMap.Route(from, P(7, 0, 0, NavArea.Jump), P(12, 0), P(20, 0)) : Nowhere(from));
        var state = run.Go(15);
        Assert.Equal(DriveStatus.Failed, state.Status);
        Assert.Equal(0, body.Presses);
        Assert.Contains("Промах: плывёт у начала перехода", run.Text);
        Assert.Contains("Дальше без прыжков", run.Text);
    }

    [Fact]
    public void UnknownJumpCounterSearchesWithoutJumps()
    {
        var (run, body, map) = Scripted(Ledge(3), At(0, 0), At(20, 0, 3), (from, _) => Nowhere(from));
        body.JumpsUnknown = true;
        run.Go(1);
        Assert.False(map.Costs!.Jumps);
        Assert.Single(run.Log, l => l.Contains("Прыжки выключены"));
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
        public void Jump() => Last = DriveMove.Jump;
    }

    [Fact]
    public void RunArrivesAndCancelStops()
    {
        var map = new ScriptMap { Path = from => ScriptMap.Route(from, NavRouteStatus.Found, 1, (30, 0)) };
        var control = new Teleport();
        using var driver = new Driver(map, Bricks.Flat(0), control, () => new DriveHost(control.At));

        var state = driver.Run(new Position(30, 0, 0), null, TimeSpan.FromSeconds(5), CancellationToken.None);
        Assert.Equal(DriveStatus.Arrived, state.Status);
        Assert.Equal(DriveMove.Run, control.Last);

        // Перс не двигается — отмена: «стоять», поход окончен
        control.Frozen = true;
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        state = driver.Run(new Position(0, 0, 0), null, TimeSpan.FromSeconds(5), cancel.Token);
        Assert.Equal(DriveStatus.Stopped, state.Status);
        Assert.Equal(DriveMove.Stand, control.Last);
    }

    [Fact]
    public void RunWithNegativeLimitDoesNotThrowAndReturnsResult()
    {
        // Остаток срока после телепорта может стать отрицательным: поход кончается сразу по сроку, Run не бросает
        var control = new Teleport { Frozen = true };
        using var driver = new Driver(new ScriptMap(), Bricks.Flat(0), control, () => new DriveHost(control.At));
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var state = driver.Run(new Position(30, 0, 0), null, TimeSpan.FromSeconds(-10), guard.Token);
        Assert.True(state.Done);
        Assert.Equal(DriveStatus.Failed, state.Status);
    }

    [Fact]
    public void RunWithUnreadableHostReturnsFailureAfterLimitAndGrace()
    {
        // Перс не читается (клиент закрыт, экран загрузки): шаг не идёт, срок похода не проверяется — Run вернётся сам по сроку и «стоять»
        var control = new Teleport();
        using var driver = new Driver(new ScriptMap(), Bricks.Flat(0), control, () => null);
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var state = driver.Run(new Position(30, 0, 0), null, TimeSpan.FromMilliseconds(100), guard.Token, TimeSpan.FromMilliseconds(200));
        Assert.False(guard.IsCancellationRequested);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2), $"{clock.Elapsed}");
        Assert.Equal(DriveStatus.Failed, state.Status);
        Assert.True(state.Done);
        Assert.True(driver.State.Done);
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

    [Fact]
    public void AirTripWithoutAirMapAndNearInState()
    {
        // Водитель без воздушной карты: поход в воздухе не падает (напрямик); «к чему идём» — в снимке для препятствий
        var control = new Teleport { Frozen = true };
        using var driver = new Driver(new ScriptMap(), Bricks.Flat(0), control, () => new DriveHost(control.At, Flying: true));
        var near = new Position(31, 0, 0);
        driver.Go(new Position(30, 5, 0), new DriveOptions { Air = new AirCosts(), Near = near });
        Assert.Equal(near, driver.State.Near);
        WaitFor(() => driver.State.Status == DriveStatus.Direct);
    }

    [Fact]
    public void EstimateGivesSecondsWithoutMoving()
    {
        // Пешком — по сетке (скорость бега перса), лётом — по воздушной карте; перса не двигает
        var map = new ScriptMap { PathTo = (from, to) => ScriptMap.Route(from, NavRouteStatus.Found, 1, (to.X, to.Y)) };
        var control = new Teleport();
        var grid = new NavGrid(2048, 2048, new NavSettings());
        var air = new AirNav(grid, q =>
        {
            var (minX, minY, _, _) = grid.QuadBounds(q);
            return AirMap.Build(minX, minY, (_, _) => 0, []);
        }, (_, _) => 0);
        using var driver = new Driver(map, Bricks.Flat(0), control, () => new DriveHost(control.At), air: air);

        var (ground, flight, road) = driver.Estimate(new Position(0, 0, 0), new Position(51, 0, 0)).Result;
        Assert.Equal(10, ground!.Value, 1);
        Assert.Equal(51, road!.Value, 1);
        Assert.InRange(flight!.Value, 51 / 5.5f - 0.5f, 51 / 5.5f + 3);
        Assert.Null(control.Last);

        // Пути нет — null
        map.PathTo = (_, _) => NavRoute.Fail(NavRouteStatus.NoMesh, "нет сетки", 2);
        var (none, _, noRoad) = driver.Estimate(new Position(0, 0, 0), new Position(51, 0, 0)).Result;
        Assert.Null(none);
        Assert.Null(noRoad);
    }

    [Fact]
    public void EstimateSeesMobsOfNowNotOfLastTrip()
    {
        // Шары агра ставит поход с обходом; моб ушёл после похода — оценка пешком идёт напрямую, а не в обход пустого места
        using var world = new NavWorld((480, 480, 560, 560), (_, _) => 0);
        world.Path(500, 520, 0, 540, 520, 0);
        IReadOnlyList<NavMob> mobs = [new NavMob(3, new Position(520, 0, 520), 6)];
        var control = new Teleport { Frozen = true, At = new Position(500, 0, 520) };
        using var driver = new Driver(world.Nav, world.Land, control, () => new DriveHost(control.At), () => new DriveWorld([], mobs));
        var (from, to) = (new Position(500, 0, 520), new Position(540, 0, 520));

        // Похода с обходом ещё не было — агр не в счёт
        var open = driver.Estimate(from, to).Result.Ground!.Value;
        driver.Go(to, new DriveOptions { AvoidAggro = true, AggroMargin = 1 });
        WaitFor(() => control.Last == DriveMove.Run);
        driver.Stop();
        var around = driver.Estimate(from, to).Result.Ground!.Value;
        mobs = [];
        var gone = driver.Estimate(from, to).Result.Ground!.Value;

        Assert.True(around > open + 0.5f, $"в обход {around:0.00} с, напрямую {open:0.00} с");
        Assert.Equal(open, gone, 0.1);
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
