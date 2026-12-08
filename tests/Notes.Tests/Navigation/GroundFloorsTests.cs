using System;
using System.Linq;
using Notes.Core.GameFiles;
using Notes.Core.Navigation;
using Notes.Core.World;
using Xunit;
using static Notes.Tests.Navigation.Bricks;

namespace Notes.Tests.Navigation;

// Путь по земле по полу: уступы, пандусы, плиты и мосты из кирпичей-тел (замеры 06.12, Comeback 1.3.6, Город Драконов)
public class GroundFloorsTests
{
    private static Position P(float x, float y, float h = 0) => new(x, h, y);

    [Fact]
    public void HalfMeterLedgeIsStepButSeventyCentimetersIsWall()
    {
        // Уступ поперёк прямой при x = 10: 0,5 м перс берёт сам, 0,7 м — упирается (предел шага игры ≈ 0,65)
        var low = new GroundPathFinder(Space(0, Box(10, -5, -1, 20, 5, 0.5f))).Segment(0, 0, 0, 15, 0);
        Assert.Equal(0.5f, low?.Height);

        Assert.Null(new GroundPathFinder(Space(0, Box(10, -5, -1, 20, 5, 0.7f))).Segment(0, 0, 0, 15, 0));
    }

    [Fact]
    public void RampOf28DegreesIsRoadAnd60IsWall()
    {
        // Пандус к плите, как в Городе Драконов (~28°): по нему на плиту бегом; подъём медленнее ровного
        var top = 4 * Slope(28);
        var gentle = new GroundPathFinder(Space(0, Ramp(0, 0, -1, 4, 4, 0, top), Box(4, 0, -1, 10, 4, top)));
        var run = gentle.Segment(-3, 2, 0, 8, 2);
        Assert.NotNull(run);
        Assert.Equal(top, run!.Value.Height, 2);
        Assert.True(run.Value.Cost > 11.5f, $"цена {run.Value.Cost}");

        var steep = 4 * Slope(60);
        Assert.Null(new GroundPathFinder(Space(0, Ramp(0, 0, -1, 4, 4, 0, steep), Box(4, 0, -1, 10, 4, steep))).Segment(-3, 2, 0, 8, 2));
    }

    [Fact]
    public void StepsDownFromPlateEdgeButNotUp()
    {
        // Плита 1,4 м: с неё просто сходим вниз, на неё с земли без пандуса — стена
        var finder = new GroundPathFinder(Space(0, Box(0, 0, -1, 10, 10, 1.4f)));

        Assert.Equal(0f, finder.Segment(5, 5, 1.4f, 15, 5)?.Height);
        Assert.Null(finder.Segment(15, 5, 0, 5, 5));
    }

    [Fact]
    public void StraightLineStaysOnFloorItStartedOn()
    {
        // Мост 3…3,5 м над дорогой: с моста — по мосту и с его конца вниз, с дороги — под мостом
        var finder = new GroundPathFinder(Space(0, Box(0, -2, 3, 10, 2, 3.5f)));

        Assert.Equal(3.5f, finder.Segment(2, 0, 3.5f, 8, 0)?.Height);
        Assert.Equal(0f, finder.Segment(2, 0, 0, 8, 0)?.Height);
        Assert.Equal(0f, finder.Segment(5, -6, 0, 5, 6)?.Height);
        Assert.Equal(0f, finder.Segment(5, 0, 3.5f, 15, 0)?.Height);
    }

    [Fact]
    public void WalksUnderDeckHigherThanBodyButNotLower()
    {
        // Рост 1,8 м (замер под настилом PW Classic): под настилом с просветом 1,9 м проходим, под 1,7 м — упираемся
        Assert.Equal(0f, new GroundPathFinder(Space(0, Box(10, -5, 1.9f, 20, 5, 2.2f))).Segment(0, 0, 0, 30, 0)?.Height);
        Assert.Null(new GroundPathFinder(Space(0, Box(10, -5, 1.7f, 20, 5, 2f))).Segment(0, 0, 0, 30, 0));
    }

    [Fact]
    public void StartUnderLowCeilingWalksOut()
    {
        // Перс стоит под настилом с просветом 1,7 м (ниже роста) в 0,8 м от края — игра его туда пустила: выйти можно. Дальше —
        // обычные правила: под такой же второй настил путь не идёт
        var slab = Box(0, -5, 1.7f, 10, 5, 2f);
        var path = new GroundPathFinder(Space(0, slab)).Find(P(9.2f, 0), P(20, 0));
        Assert.True(path.Found, path.Problem);
        Assert.All(path.Points, p => Assert.Equal(0f, p.Height));

        Assert.Null(new GroundPathFinder(Space(0, slab, Box(14, -5, 1.7f, 16, 5, 2f))).Segment(9.2f, 0, 0, 20, 0));
    }

    [Fact]
    public void StartOnPlateUnderLowRoofWalksOut()
    {
        // Перс на плите 1,4 м под навесом с просветом 1,7 м, в 1 м от края навеса: стоит на плите (а не под ней) и выходит по плите
        var space = Space(0, Box(0, -10, -1, 20, 10, 1.4f), Box(0, -3, 3.1f, 10, 3, 3.4f));

        var path = new GroundPathFinder(space).Find(P(9, 0, 1.4f), P(16, 0, 1.4f));
        Assert.True(path.Found, path.Problem);
        Assert.All(path.Points, p => Assert.Equal(1.4f, p.Height));
    }

    [Fact]
    public void ClimbsStepsWithGaps()
    {
        // Ступени по 0,5 м с зазорами 0,5 м, каждая на 0,3 выше, наверху — площадка: центр над зазором, а опора — ступень
        var finder = new GroundPathFinder(Space(0,
            Box(1, 0, -1, 1.5f, 4, 0.3f), Box(2, 0, -1, 2.5f, 4, 0.6f), Box(3, 0, -1, 3.5f, 4, 0.9f), Box(4, 0, -1, 4.5f, 4, 1.2f),
            Box(5, 0, -1, 10, 4, 1.5f)));

        Assert.Equal(1.5f, finder.Segment(-1, 2, 0, 8, 2)?.Height);
    }

    [Fact]
    public void JumpLandsOnPlate()
    {
        // Одинарный прыжок с разбега на плиту 1,4 м — сел на верх (замер 06.12); по земле (так прыгает сетка) на плиту не сесть
        var finder = new GroundPathFinder(Space(0, Box(8, 0, -1, 18, 10, 1.4f)));

        var land = finder.Jump(3, 5, 0, 1, 0, JumpKind.Single);
        Assert.NotNull(land);
        Assert.Equal(1.4f, land!.Value.Height);
        Assert.InRange(land.Value.X, 7.5f, 18);
        Assert.Null(finder.Jump(3, 5, 1, 0, JumpKind.Single));
    }

    [Fact]
    public void NoJumpUnderLowCeiling()
    {
        // Над плитой навес с 3 м (просвет 1,6 м): дуга упирается в него
        var finder = new GroundPathFinder(Space(0, Box(8, 0, -1, 18, 10, 1.4f), Box(6, 0, 3, 18, 10, 10)));

        Assert.Null(finder.Jump(3, 5, 0, 1, 0, JumpKind.Single));
        Assert.Null(finder.Jump(3, 5, 0, 1, 0, JumpKind.Double));
    }

    [Fact]
    public void JumpFromPlateStartsOnPlate()
    {
        // С края плиты 1,4 м — вниз на землю: в воздухе дольше, чем с земли (2 с)
        var finder = new GroundPathFinder(Space(0, Box(0, 0, -1, 10, 10, 1.4f)));

        var land = finder.Jump(9, 5, 1.4f, 1, 0, JumpKind.Single);
        Assert.NotNull(land);
        Assert.Equal(0f, land!.Value.Height);
        Assert.True(land.Value.Seconds > 2.05f, $"в воздухе {land.Value.Seconds} с");
    }

    [Fact]
    public void FootingAtHeight()
    {
        var finder = new GroundPathFinder(Space(0, Box(0, 0, -1, 10, 10, 1.4f)));

        Assert.Equal(1.4f, finder.Footing(5, 5, 1.4f)); // на плите
        Assert.Null(finder.Footing(5, 5, 0));            // под плитой — внутри тела
        Assert.Equal(0f, finder.Footing(15, 5, 0));      // рядом на земле
        Assert.Equal(0f, finder.Footing(15, 5, 1.4f));   // с высоты плиты — сходим вниз
        Assert.Null(finder.Footing(10.3f, 5, 0));        // вплотную к плите — тело мешает
        Assert.Null(finder.Footing(5, 5));               // без высоты — по рельефу, как раньше

        var water = SceneWater.Of([new SceneWater.Area(1, -50, -50, 100, 1, 1, 2, [1])]);
        Assert.Null(new GroundPathFinder(new AirSpace((_, _) => 0, [], water)).Footing(20, 20, 2));
    }

    [Fact]
    public void FindsStraightPathOverRampOntoPlateAndDown()
    {
        // С земли через пандус на плиту — прямая; с плиты вниз — тоже
        var top = 4 * Slope(28);
        var finder = new GroundPathFinder(Space(0, Ramp(0, 0, -1, 4, 4, 0, top), Box(4, 0, -1, 14, 4, top)));

        var up = finder.Find(P(-5, 2), P(10, 2, top));
        Assert.True(up.Found, up.Problem);
        Assert.Equal(2, up.Points.Count);

        var down = finder.Find(P(10, 2, top), P(20, 2));
        Assert.True(down.Found, down.Problem);
        Assert.Equal(2, down.Points.Count);
    }

    [Fact]
    public void SearchStartsFromPlateEdge()
    {
        // Перс на краю плиты 1,4 м, цель за стеной 3 м (проход — сбоку): сетка начинает с земли у плиты, точки пути — на земле
        var finder = new GroundPathFinder(Space(0, Box(0, 0, -1, 10, 10, 1.4f), Box(20, -10, -1, 21, 12, 3)));

        var path = finder.Find(P(9, 5, 1.4f), P(30, 5));
        Assert.True(path.Found, path.Problem);
        Assert.True(path.Points.Count > 2);
        for (var i = 1; i < path.Points.Count - 1; i++)
            Assert.Equal(0f, path.Points[i].Height);
    }

    [Fact]
    public void PlannerKeepsPathFromPlateButNotOntoIt()
    {
        // Остаток пути: с плиты вниз — годится, с земли на плиту без пандуса — нет
        var planner = new PathPlanner((_, _, _, _) => Space(0, Box(0, 0, -1, 10, 10, 1.4f)));

        Assert.NotNull(planner.StillGood(P(5, 5, 1.4f), [P(20, 5)], PathMode.Ground));
        Assert.Null(planner.StillGood(P(20, 5), [P(5, 5, 1.4f)], PathMode.Ground));
    }

    [Fact]
    public void PlannerDropsPathWhoseLineRunsUnderBridgePoint()
    {
        // Остаток пути: точка на мосту, перс на дороге — прямая к ней проходит под мостом и приходит на дорогу, а не на мост: не
        // годится. С моста по мосту — годится
        var planner = new PathPlanner((_, _, _, _) => Bridge());

        Assert.Null(planner.StillGood(P(0, -15), [P(0, 0, 3.5f), P(5, 0, 3.5f)], PathMode.Ground));
        Assert.NotNull(planner.StillGood(P(-5, 0, 3.5f), [P(0, 0, 3.5f), P(5, 0, 3.5f)], PathMode.Ground));
    }

    [Fact]
    public void SceneLineGoesOverPlateNotUnderIt()
    {
        // 3D-картинка: путь по пандусу на плиту рисуется по полу (над плитой), а не по рельефу под ней
        var space = PlateWithRamp(20, 8);
        var path = new PathPlanner((_, _, _, _) => space).Plan(P(-10, 10), P(15, 10, 1.4f), PathMode.Ground);
        Assert.True(path.Found, path.Problem);

        var line = AirScene.Line(path, space);
        Assert.All(line.Where(p => p.X > 0.5f), p => Assert.Equal(1.4f + AirScene.LineLift, p.Height, 2));
        Assert.Contains(line, p => p.X is > -4 and < 0 && p.Height > AirScene.LineLift + 0.2f && p.Height < 1.4f + AirScene.LineLift - 0.2f);
    }

    private static readonly GroundPathOptions WithJumps = new() { Jumps = true };

    // Плита 1,4 м x 0…20, y 0…length; пандус 19° к ней с запада у y rampY…rampY + 4
    private static AirSpace PlateWithRamp(float length, float rampY)
        => Space(0, Box(0, 0, -1, 20, length, 1.4f), Ramp(-4, rampY, -1, 0, rampY + 4, 0, 1.4f));

    [Fact]
    public void ClimbsRampOntoPlateWhenItIsNear()
    {
        // Прямая к цели упирается в край плиты, пандус — в шаге в сторону: по нему, без прыжка
        var path = new GroundPathFinder(PlateWithRamp(20, 8), WithJumps).Find(P(-10, 2), P(5, 10, 1.4f));

        Assert.True(path.Found, path.Problem);
        Assert.Empty(path.Jumps);
        Assert.Equal(1.4f, path.Points[path.Points.Count - 1].Height);
        Assert.Contains(path.Points, p => p.X is > -5 and < 1 && p.Y is > 7 and < 13);
    }

    [Fact]
    public void TargetSlightlyBelowPlateTopIsOnPlate()
    {
        // Высота цели на 0,6 м ниже верха плиты (задана с запасом): цель — на плите, путь — через пандус, а не к её краю по земле
        var path = new GroundPathFinder(PlateWithRamp(20, 8)).Find(P(-10, 2), P(5, 10, 0.8f));

        Assert.True(path.Found, path.Problem);
        Assert.Contains(path.Points, p => p.X is > -5 and < 1 && p.Y is > 7 and < 13 && p.Height > 0.3f);
    }

    [Fact]
    public void JumpsOntoPlateWhenRampIsFar()
    {
        // Пандус в 50 м: прыжок на край плиты быстрее; без прыжков — к пандусу и обратно поверху
        var space = PlateWithRamp(60, 52);

        var jump = new GroundPathFinder(space, WithJumps).Find(P(-10, 5), P(5, 5, 1.4f));
        Assert.True(jump.Found, jump.Problem);
        Assert.NotEmpty(jump.Jumps);
        Assert.True(jump.Length < 30, $"длина {jump.Length}");
        Assert.Equal(1.4f, jump.Points[jump.Points.Count - 1].Height);

        var walk = new GroundPathFinder(space).Find(P(-10, 5), P(5, 5, 1.4f));
        Assert.True(walk.Found, walk.Problem);
        Assert.Empty(walk.Jumps);
        Assert.True(walk.Length > 90, $"длина {walk.Length}");
        Assert.Contains(walk.Points, p => p.Y > 50);
    }

    [Fact]
    public void NoRampAndNoJumpsMeansNoPathOntoPlate()
    {
        // Цель на плите без пандуса, прыгать нельзя: путь не приводит под плиту, а говорит «пути нет»
        var path = new GroundPathFinder(Space(0, Box(0, 0, -1, 20, 20, 1.4f))).Find(P(-10, 2), P(5, 10, 1.4f));

        Assert.False(path.Found);
    }

    [Fact]
    public void WalksDownFromPlatformAroundWall()
    {
        // С плиты на восток мешает стена на ней: сходим с края плиты и обходим стену по земле (поворот — уже внизу)
        var finder = new GroundPathFinder(Space(0, Box(0, 0, -1, 10, 10, 1.4f), Box(8, -1, 1.4f, 9, 11, 4)));

        var path = finder.Find(P(5, 5, 1.4f), P(20, 5));
        Assert.True(path.Found, path.Problem);
        Assert.True(path.Points.Count > 2);
        for (var i = 1; i < path.Points.Count; i++)
            Assert.Equal(0f, path.Points[i].Height);
        Assert.Contains(path.Points, p => p.Y is < 0 or > 10);
    }

    // Мост 3…3,5 м над дорогой вдоль x (−10…10, y −2…2), пандусы 16° к нему с запада и востока; под мостом просвет 3 м
    private static AirSpace Bridge()
        => Space(0, Box(-10, -2, 3, 10, 2, 3.5f), Ramp(-22, -2, -1, -10, 2, 0, 3.5f), Ramp(10, -2, -1, 22, 2, 3.5f, 0));

    [Fact]
    public void ReachesBridgeDeckOverRoadByRamp()
    {
        // Цель — на мосту прямо над дорогой: прямая с дороги приводит под мост, путь — через пандус. С прыжками — ещё и двойным
        // прямо на мост (прыжок к самой цели выше не ограничен); в любом случае конец — на мосту, а не под ним
        var path = new GroundPathFinder(Bridge()).Find(P(0, -15), P(0, 0, 3.5f));
        Assert.True(path.Found, path.Problem);
        Assert.Equal(3.5f, path.Points[path.Points.Count - 1].Height);
        Assert.Contains(path.Points, p => Math.Abs(p.X) > 9);

        var jump = new GroundPathFinder(Bridge(), WithJumps).Find(P(0, -15), P(0, 0, 3.5f));
        Assert.True(jump.Found, jump.Problem);
        Assert.Equal(3.5f, jump.Points[jump.Points.Count - 1].Height);
        Assert.True(jump.Seconds <= path.Seconds);
    }

    [Fact]
    public void ReachesRoadUnderBridgeFromDeck()
    {
        // С моста к точке под ним (те же x, y, этаж ниже): сходим с края моста вниз, а не стоим над целью
        var path = new GroundPathFinder(Bridge()).Find(P(5, 0, 3.5f), P(0, 0));

        Assert.True(path.Found, path.Problem);
        Assert.True(path.Points.Count > 2);
        Assert.Equal(0f, path.Points[path.Points.Count - 1].Height);
        Assert.True(path.Length < 15, $"длина {path.Length}");
    }

    [Fact]
    public void StaysOnPlatformAroundObstacleOnIt()
    {
        // Старт и цель на большой плите 1,4 м, между ними столб на плите: обход по плите, все точки — на её высоте
        var finder = new GroundPathFinder(Space(0, Box(0, 0, -1, 40, 40, 1.4f), Box(18, 10, 1.4f, 22, 30, 5)));

        var path = finder.Find(P(10, 20, 1.4f), P(30, 20, 1.4f));
        Assert.True(path.Found, path.Problem);
        Assert.True(path.Points.Count > 2);
        Assert.All(path.Points, p => Assert.Equal(1.4f, p.Height));
    }

    // Настил 1,6…1,9 м над землёй x 0…30, y 0…30; на нём будка x 12…18, y 12…18: стены 0,3 м до 4,4 м, крыша 4,4…4,7. door —
    // проём в западной стене (y 14…16,4), roof — крыша над будкой. Как павильон на настиле у PW Classic (1888; 138)
    private static AirSpace DeckWithBooth(bool door, bool roof)
    {
        var bricks = new System.Collections.Generic.List<ConvexBrush>
        {
            Box(0, 0, 1.6f, 30, 30, 1.9f),
            Box(12, 17.7f, 1.9f, 18, 18, 4.4f), Box(12, 12, 1.9f, 18, 12.3f, 4.4f), Box(17.7f, 12, 1.9f, 18, 18, 4.4f),
        };
        if (door)
            bricks.AddRange([Box(12, 12, 1.9f, 12.3f, 14, 4.4f), Box(12, 16.4f, 1.9f, 12.3f, 18, 4.4f)]);
        else
            bricks.Add(Box(12, 12, 1.9f, 12.3f, 18, 4.4f));
        if (roof)
            bricks.Add(Box(11.5f, 11.5f, 4.4f, 18.5f, 18.5f, 4.7f));
        return Space(0, bricks.ToArray());
    }

    [Fact]
    public void ClosedBoothOnDeckIsNoPathWithoutFullSearch()
    {
        // Цель в будке без проёма под крышей: не дойти и не допрыгнуть. Ответ «пути нет» — по закрытому двору цели, а не перебором
        // всей сетки с прыжками у каждого края настила (у PW Classic это шло до предела времени)
        var path = new GroundPathFinder(DeckWithBooth(door: false, roof: true), WithJumps).Find(P(-10, 15), P(15, 15, 1.9f));

        Assert.False(path.Found);
        Assert.Contains("закрытом месте", path.Problem + $" ({path.Explored})");
        Assert.True(path.Explored < 1000, $"перебрано {path.Explored}");
    }

    [Fact]
    public void BoothWithDoorIsReachedByJumpOntoDeck()
    {
        // Проём есть: прыжок на настил, по нему — в будку
        var path = new GroundPathFinder(DeckWithBooth(door: true, roof: true), WithJumps).Find(P(-10, 15), P(15, 15, 1.9f));

        Assert.True(path.Found, path.Problem);
        Assert.NotEmpty(path.Jumps);
        Assert.Equal(1.9f, path.Points[path.Points.Count - 1].Height);
    }

    [Fact]
    public void BoothWithoutRoofIsReachedOverWall()
    {
        // Будка без проёма, но и без крыши: во двор цели садится прыжок через стену — «закрытое место» его не прячет
        var path = new GroundPathFinder(DeckWithBooth(door: false, roof: false), WithJumps).Find(P(-10, 15), P(15, 15, 1.9f));

        Assert.True(path.Found, path.Problem);
        Assert.True(path.Jumps.Count >= 2, $"прыжков {path.Jumps.Count}");
        Assert.Equal(1.9f, path.Points[path.Points.Count - 1].Height);
    }

    [Fact]
    public void ClosedBoothWithoutJumpsIsNoPath()
    {
        var path = new GroundPathFinder(DeckWithBooth(door: true, roof: true)).Find(P(-10, 15), P(15, 15, 1.9f));

        Assert.False(path.Found);
    }

    [Fact]
    public void JumpsOntoDeckHigherThanTwoMeters()
    {
        // Настил 2,5…2,8 м на сваях (под ним проходят), подъёма нет: прыжок сетки на +2,8 м — как у PW Classic на настил +2,2…2,4 м
        var space = Space(0, Box(0, 0, 2.5f, 30, 30, 2.8f));

        var path = new GroundPathFinder(space, WithJumps).Find(P(-10, 15), P(15, 15, 2.8f));

        Assert.True(path.Found, path.Problem);
        Assert.NotEmpty(path.Jumps);
        Assert.Equal(2.8f, path.Points[path.Points.Count - 1].Height);
    }

    // Дом 6 м x 10…30, y −8…8 между началом (0; 0) и целью (40; 0): по земле — обход 47 м, по крыше — двойной на +6 м
    private static AirSpace HouseBetween() => Space(0, Box(10, -8, 0, 30, 8, 6));

    [Fact]
    public void WalksAroundHouseRatherThanOverRoofWhenNearlyAsFast()
    {
        // Крыша быстрее обхода на секунду: надбавка за подъём выше 2 м (4 м × 0,5 с) её перевешивает — путь по земле
        var path = new GroundPathFinder(HouseBetween(), WithJumps).Find(P(0, 0), P(40, 0));
        Assert.True(path.Found, path.Problem);
        Assert.All(path.Points, p => Assert.Equal(0f, p.Height));

        // Без надбавок за подъём и за метры по крыше — по крыше
        var roof = new GroundPathFinder(HouseBetween(), WithJumps with { ModelClimbPenalty = 0, RoofCost = 0 }).Find(P(0, 0), P(40, 0));
        Assert.True(roof.Found, roof.Problem);
        Assert.Contains(roof.Points, p => p.Height > 5);
    }

    [Fact]
    public void RoofMetersCostMoreThanGround()
    {
        // Подъём без надбавки, но 20 м по крыше 6 м дороже на 10 «ровных» метров — обход по земле (47 м против ~40) дешевле
        var path = new GroundPathFinder(HouseBetween(), WithJumps with { ModelClimbPenalty = 0 }).Find(P(0, 0), P(40, 0));

        Assert.True(path.Found, path.Problem);
        Assert.All(path.Points, p => Assert.Equal(0f, p.Height));
    }

    [Fact]
    public void LowPlateIsNotRoof()
    {
        // Плита 1,4 м — не крыша: метр по ней стоит как по земле
        var plate = Space(0, Box(0, -5, 0, 20, 5, 1.4f));
        var finder = new GroundPathFinder(plate, WithJumps);

        Assert.Equal(10f, finder.Segment(5, 0, 1.4f, 15, 0)!.Value.Cost, 2);
    }
}
