using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.GameFiles;
using Notes.Core.Travel;
using Xunit;

namespace Notes.Tests.Travel;

// Кусок (32; 32) — x 0…32, y 0…32 мира; оси точек: x — восток, y — север, h — высота. Рельеф — ломаной по узлам 2 м: сетка и
// Местность видят один и тот же склон
public class NavLinkFinderTests
{
    private static readonly NavSettings Settings = new();

    private static (NavTileBuilder Builder, List<NavLink> Links) Build(Func<float, float, float> ground, SceneWater? water, params ConvexBrush[] bodies)
        => Build(JumpArc.Normal, ground, water, bodies);

    private static (NavTileBuilder Builder, List<NavLink> Links) Build(JumpArc arc, Func<float, float, float> ground, SceneWater? water,
        params ConvexBrush[] bodies)
    {
        var map = new FakeMap(ground, water is null ? null : water.SurfaceAt, bodies);
        var builder = new NavTileBuilder(map, Settings, new Land((x, y) => ground(x, y), bodies, water) { Jumps = arc });
        var links = new List<NavLink>();
        Assert.Null(builder.BuildTile(32, 32, links).Error);
        // Начало — всегда в своём куске
        Assert.All(links, l => Assert.True(l.FromX >= 0 && l.FromX < 32 && l.FromY >= 0 && l.FromY < 32, $"{l}"));
        return (builder, links);
    }

    private static List<NavLink> Links(Func<float, float, float> ground, params ConvexBrush[] bodies) => Build(ground, null, bodies).Links;

    private static bool Jump(NavLink l) => l.Kind is NavLinkKind.Jump or NavLinkKind.Jump2;

    // Уступ рельефа высотой h вдоль x = 14…16 (выше — восточнее)
    private static Func<float, float, float> Ledge(float h) => (x, _) => Math.Max(0, Math.Min(1, (x - 14) / 2)) * h;

    [Fact]
    public void PlateHasDescentsOnAllSidesAndSingleJumpOntoIt()
    {
        var links = Links((_, _) => 0, Bricks.Box(8, 8, -1, 18, 18, 1.4f));

        var down = links.Where(l => l.Kind == NavLinkKind.Descent).ToList();
        Assert.All(down, l => Assert.InRange(l.FromH, 1.3f, 1.5f));
        Assert.All(down, l => Assert.InRange(l.ToH, -0.1f, 0.1f));
        Assert.Contains(down, l => l.ToX < 8);
        Assert.Contains(down, l => l.ToX > 18);
        Assert.Contains(down, l => l.ToY < 8);
        Assert.Contains(down, l => l.ToY > 18);

        var up = links.Where(l => l.Kind == NavLinkKind.Jump && l.ToH > 1.3f).ToList();
        Assert.NotEmpty(up);
        Assert.DoesNotContain(links, l => l.Kind == NavLinkKind.Jump2 && l.ToH > 1.3f);
        Assert.All(up, l => Assert.Equal(NavLinkFlags.OntoModel, l.Flags));
        // Старт — на 0,5…6 м перед краем сетки (он в 1 м от плиты), сел — на плите не ближе 1,25 м от края
        foreach (var l in up)
        {
            var gap = Math.Max(Math.Max(8 - l.FromX, l.FromX - 18), Math.Max(8 - l.FromY, l.FromY - 18));
            Assert.InRange(gap, 1.2f, 7.6f);
            Assert.InRange(l.ToX, 9.2f, 16.8f);
            Assert.InRange(l.ToY, 9.2f, 16.8f);
        }
    }

    // Плита 0,25 м над площадью, южный бок (y = 12) с наклоном lean (минус — нависает), остальные отвесные
    private static ConvexBrush Curb(float lean, bool bevel = false)
    {
        List<ConvexBrush.Plane> planes =
        [
            new(0, 1, 0, 0.25f), new(0, -1, 0, 1), new(1, 0, 0, 40), new(-1, 0, 0, 8), new(0, 0, 1, 24), new(0, lean, -1, -12 + lean * 0.25f),
        ];
        if (bevel)
            planes.Add(new ConvexBrush.Plane(0, 0, -1, -12, true));
        return new ConvexBrush(-8, -1, 12, 40, 0.25f, 24, planes);
    }

    // Пешком с площади (16; 6) на плиту (16; 18): прыжков в пути нет
    private static bool WalksOnto(ConvexBrush curb)
    {
        var (builder, _) = Build((_, _) => 0, null, curb);
        return new NavProbe(builder.Grid, [builder.BuildTile(32, 32)]).PathExists(16, 6, 0, 16, 18, 0.25f);
    }

    [Fact]
    public void LowStepWithOverhangingSideIsJumpedNotWalked()
    {
        // Бок нависает на волос (наклон — как у плиты в Городе Драконов): игра шагом не пускает, хотя уступ — 0,25 м
        var curb = Curb(-0.000126f);
        Assert.False(WalksOnto(curb));

        // Через кромку — прыжок вверх и спуск обратно, по ним путь есть
        var (builder, links) = Build((_, _) => 0, null, curb);
        Assert.Contains(links, l => l.Kind == NavLinkKind.Jump && l.FromY < 12 && l.ToY > 12 && l.ToH > 0.2f);
        Assert.Contains(links, l => l.Kind == NavLinkKind.Descent && l.FromY > 12 && l.ToY < 12);
        var tile = builder.BuildTile(32, 32);
        var mesh = new NavProbe(builder.Grid, [tile], links);
        Assert.True(mesh.PathExists(16, 6, 0, 16, 18, 0.25f));
        Assert.True(mesh.PathExists(16, 18, 0.25f, 16, 6, 0));
    }

    [Theory]
    [InlineData(0f, false)]
    [InlineData(0.000126f, false)]
    // Заметный наклон: в файле есть отвесный скос, перс упирается в него — подъём свободен
    [InlineData(-0.05f, true)]
    public void OrdinaryLowStepIsWalked(float lean, bool bevel)
    {
        Assert.True(WalksOnto(Curb(lean, bevel)));
        Assert.DoesNotContain(Links((_, _) => 0, Curb(lean, bevel)), l => Jump(l) && l.ToY > 12 && l.FromY < 12);
    }

    [Theory]
    [InlineData(1.4f)]
    [InlineData(3f)]
    public void LimitedMapHasNoHighJumps(float height)
    {
        // Подземелье с ограничением прыжка: на плиту, куда на обычной карте прыгают, — нет (вершина двойного 2,3 м, в воздухе до 0,75 с:
        // от старта за краем сетки до места в 1,25 м от края плиты не долететь); спуски с неё — как везде
        Assert.Contains(Links((_, _) => 0, Bricks.Box(8, 8, -1, 18, 18, height)), l => Jump(l) && l.ToH > height - 0.1f);

        var links = Build(JumpArc.Limited, (_, _) => 0, null, Bricks.Box(8, 8, -1, 18, 18, height)).Links;

        Assert.All(links.Where(Jump), l => Assert.True(l.ToH - l.FromH <= 2.4f, $"{l}"));
        Assert.DoesNotContain(links, l => Jump(l) && l.ToH > height - 0.1f);
        Assert.Contains(links, l => l.Kind == NavLinkKind.Descent && l.FromH > height - 0.1f);
    }

    [Fact]
    public void LimitedMapArcIsShort()
    {
        // Ровная земля, с разбега: на обычной карте одинарный садится в ~10 м (2 с), на ограниченной — в ~2,5 м (0,5 с); двойной — ~3,8 м
        var normal = new NavLinkFinder(new Land((_, _) => 0, [])).Arc(0, 0, 0, 1, 0, NavLinkKind.Jump, 0, out _);
        var finder = new NavLinkFinder(new Land((_, _) => 0, []) { Jumps = JumpArc.Limited });
        var single = finder.Arc(0, 0, 0, 1, 0, NavLinkKind.Jump, 0, out var singleEnd);
        var twice = finder.Arc(0, 0, 0, 1, 0, NavLinkKind.Jump2, 0, out var twiceEnd);

        Assert.InRange(normal!.Value.X, 9.5f, 10.5f);
        Assert.InRange(single!.Value.X, 2.3f, 2.8f);
        Assert.InRange(singleEnd, 0.45f, 0.55f);
        Assert.InRange(twice!.Value.X, 3.5f, 4.1f);
        Assert.InRange(twiceEnd, 0.7f, 0.8f);
    }

    [Fact]
    public void CanopyOverPlateStopsJumpOntoIt()
    {
        var links = Links((_, _) => 0, Bricks.Box(8, 8, -1, 18, 18, 1.4f), Bricks.Box(7, 7, 3, 19, 19, 3.2f));

        Assert.DoesNotContain(links, l => Jump(l) && l.ToH is > 1 and < 2);
    }

    [Theory]
    [InlineData(3, NavLinkKind.Jump)]
    [InlineData(8, NavLinkKind.Jump2)]
    public void LedgeTakesSingleOrDoubleJump(float height, NavLinkKind kind)
    {
        var links = Links(Ledge(height));

        var up = links.Where(l => Jump(l) && l.ToH > height - 0.5f).ToList();
        Assert.NotEmpty(up);
        Assert.All(up, l => Assert.Equal(kind, l.Kind));
        Assert.All(up, l => Assert.Equal(NavLinkFlags.None, l.Flags));
        Assert.All(up, l => Assert.True(l.ToX > 16.5f, $"{l}"));
        // Сверху — спуск
        Assert.Contains(links, l => l.Kind == NavLinkKind.Descent && l.FromH > height - 0.5f && l.ToH < 0.5f);
    }

    [Theory]
    [InlineData(9.5f)] // выше вершины двойного 9,2 (на рельеф запаса до вершины нет)
    [InlineData(12)]
    public void LedgeAboveDoubleHasNoJump(float height)
    {
        var links = Links(Ledge(height));

        Assert.DoesNotContain(links, Jump);
        Assert.Contains(links, l => l.Kind == NavLinkKind.Descent && l.FromH > height - 0.5f);
    }

    [Fact]
    public void JumpsOverRockAcrossTheWay()
    {
        // Камень 1,5 м шириной 1,5 м поперёк всего куска: обойти негде, встать на него — узко
        var links = Links((_, _) => 0, Bricks.Box(15, -40, -1, 16.5f, 72, 1.5f));

        Assert.Contains(links, l => Jump(l) && l.FromX < 15 && l.ToX > 16.5f && Math.Abs(l.ToH) < 0.1f);
        Assert.Contains(links, l => Jump(l) && l.FromX > 16.5f && l.ToX < 15 && Math.Abs(l.ToH) < 0.1f);
        Assert.DoesNotContain(links, l => l.ToH > 1);
    }

    [Fact]
    public void NoJumpAcrossOpenGround()
    {
        // Прыжки — только у стен; на ровном без тел переходов нет вовсе
        Assert.Empty(Links((_, _) => 0));
    }

    [Fact]
    public void CliffThirtyMetresHasDescent()
    {
        // Обрыв 30 м: x 16…18
        var links = Links((x, _) => 30 - Math.Max(0, Math.Min(1, (x - 16) / 2)) * 30);

        var down = links.Where(l => l.Kind == NavLinkKind.Descent && l.FromH > 29.5f && l.ToH < 0.5f).ToList();
        Assert.NotEmpty(down);
        Assert.All(down, l => Assert.True(l.ToX >= 18 + NavLinkFinder.Margin - 0.01f, $"{l}"));
        Assert.DoesNotContain(links, Jump);
    }

    [Fact]
    public void DescentDoesNotRunThroughBlockBelow()
    {
        // Площадка 2,2 м (y до 18), под ней коридор 2 м меж стенок 1,5 м (сесть в нём негде) до y = 26, поперёк коридора — брус 1 м
        // (бок пандуса у плиты Города Драконов): понизу перс в него упрётся — спуска через коридор нет
        ConvexBrush[] Scene(bool block) =>
        [
            Bricks.Box(8, 8, -1, 18, 18, 2.2f),
            Bricks.Box(9, 18, -1, 11.4f, 26, 1.5f),
            Bricks.Box(13.4f, 18, -1, 16, 26, 1.5f),
            .. block ? [Bricks.Box(11.4f, 21, -1, 13.4f, 22, 1f)] : Array.Empty<ConvexBrush>(),
        ];
        NavLink? Down(bool block) => new NavLinkFinder(new Land((_, _) => 0, Scene(block), null)).Descent(12.4f, 17, 2.2f, 0, 1);

        Assert.True(Down(block: false) is { ToY: > 26 }, "без бруса — спуск за коридор");
        Assert.Null(Down(block: true));
    }

    [Fact]
    public void SteepWallSeventyDegreesDownByDescentUpOnlyByJump()
    {
        // Стенка рельефа ~72°: 6 м на 2 м — шагом не пройти ни вверх, ни вниз
        var links = Links(Ledge(6));

        Assert.Contains(links, l => l.Kind == NavLinkKind.Descent && l.FromH > 5.5f && l.ToH < 0.5f);
        Assert.Contains(links, l => l.Kind == NavLinkKind.Jump2 && l.FromH < 0.5f && l.ToH > 5.5f);
        Assert.DoesNotContain(links, l => l.Kind == NavLinkKind.Descent && l.ToH > l.FromH);
    }

    [Theory]
    [InlineData(3f)]
    [InlineData(8f)]
    [InlineData(15f)]
    public void LedgeHasDescentJumpBesideVerticalDescentAndItLandsFarther(float height)
    {
        var links = Links(Ledge(height));

        // Вниз по уступу — на запад (и по диагоналям); часть переходов на кусок отсеивается пределом (MaxPerTile)
        var vertical = links.Where(l => l.Kind == NavLinkKind.Descent && l.FromH > height - 0.1f && l.ToX < l.FromX).ToList();
        var leaps = links.Where(l => l.Kind == NavLinkKind.DescentJump && l.ToX < l.FromX).ToList();
        Assert.NotEmpty(vertical);
        Assert.NotEmpty(leaps);
        Assert.All(leaps, l =>
        {
            Assert.InRange(l.FromH, height - 0.1f, height + 0.1f);
            Assert.InRange(l.ToH, -0.1f, 0.1f);
            // Бег (от первого шага дуги) за время падения с высоты по дуге; дуга считается шагом Dt
            var time = JumpArc.Normal.LandTime(l.ToH - l.FromH, NavLinkKind.Jump)!.Value;
            var flat = (float)Math.Sqrt((l.ToX - l.FromX) * (l.ToX - l.FromX) + (l.ToY - l.FromY) * (l.ToY - l.FromY));
            Assert.InRange(flat, NavCosts.RunSpeed * time - 0.1f, NavCosts.RunSpeed * (time + NavLinkFinder.Dt) + 0.1f);
            // Дальше отвесного: тот садится сразу за подножием
            Assert.True(l.ToX < vertical.Min(v => v.ToX) - 3, $"{l} / {vertical.Min(v => v.ToX)}");
        });
    }

    [Fact]
    public void DescentJumpOnLimitedMapUsesItsOwnArc()
    {
        // Подземелье с ограниченным прыжком (падение ×4): дуга почти отвесная — садится у подножия, где и отвесный спуск (ближе Same), так
        // что перехода нет; на обычной карте тот же уступ его даёт
        Assert.Contains(Build(JumpArc.Normal, Ledge(8), null).Links, l => l.Kind == NavLinkKind.DescentJump);

        var (_, limited) = Build(JumpArc.Limited, Ledge(8), null);
        Assert.Contains(limited, l => l.Kind == NavLinkKind.Descent);
        Assert.DoesNotContain(limited, l => l.Kind == NavLinkKind.DescentJump);
    }

    [Fact]
    public void DescentJumpIsNotBuiltWhereArcHitsBodyButVerticalDescentRemains()
    {
        // Уступ 3 м; поперёк дуги (x 7…11) тело выше самой дуги: прыжка нет, отвесный — есть (садится у подножия, до тела 1,5 м)
        var wall = Bricks.Box(7, -40, -1, 11, 72, 12);
        var links = Links(Ledge(3), wall);

        // (у самого тела — свои края: с уступа считаем переходы с высотой старта 3 м)
        Assert.Contains(links, l => l.Kind == NavLinkKind.Descent && l.FromH < 4 && l.ToX < l.FromX);
        Assert.DoesNotContain(links, l => l.Kind == NavLinkKind.DescentJump && l.FromH < 4);
        Assert.Contains(Links(Ledge(3)), l => l.Kind == NavLinkKind.DescentJump);
    }

    [Fact]
    public void DescentJumpIsNotBuiltFromHighCliffWhereArcFliesPastReach()
    {
        // Обрыв 40 м: дуга падает 4 с и улетает за 16 м — переход не строим (предел дальности и времени не поднимаем), остаётся отвесный
        var links = Links(Ledge(40));

        Assert.Contains(links, l => l.Kind == NavLinkKind.Descent);
        Assert.DoesNotContain(links, l => l.Kind == NavLinkKind.DescentJump);
    }

    [Fact]
    public void DescentJumpIntoWaterLandsOnSurface()
    {
        // Плита-островок 3 м в воде глубиной 3 м: с неё в воду — и спуск, и спуск прыжком (вода — можно сесть)
        var water = Bricks.Pool(-1024, -1024, 2048, 0);
        var (_, links) = Build((_, _) => -3, water, Bricks.Box(8, 8, -3, 20, 20, 3));

        Assert.Contains(links, l => l.Kind == NavLinkKind.Descent && Math.Abs(l.ToH) < 0.1f);
        Assert.Contains(links, l => l.Kind == NavLinkKind.DescentJump && Math.Abs(l.ToH) < 0.1f);
    }

    [Fact]
    public void FromIslandIntoWaterOnlyDescents()
    {
        // Вода на 0 над дном −3, плита-островок 1,4 м: с плиты в воду — спуск; из воды на плиту — нет
        var water = Bricks.Pool(-1024, -1024, 2048, 0);
        var (_, links) = Build((_, _) => -3, water, Bricks.Box(8, 8, -3, 18, 18, 1.4f));

        Assert.Contains(links, l => l.Kind == NavLinkKind.Descent && Math.Abs(l.ToH) < 0.1f);
        Assert.All(links, l => Assert.InRange(l.FromH, 1.3f, 1.5f));
    }

    [Fact]
    public void FromIslandIntoFordDescentLandsOnBottom()
    {
        // Вода на 0 над дном −1 (брод), плита-островок 1,4 м: спуск в брод садится на дно — пол сетки там, а не на поверхности воды
        var water = Bricks.Pool(-1024, -1024, 2048, 0);
        var (_, links) = Build((_, _) => -1, water, Bricks.Box(8, 8, -1, 18, 18, 1.4f));

        Assert.Contains(links, l => l.Kind == NavLinkKind.Descent);
        Assert.All(links.Where(l => l.Kind == NavLinkKind.Descent), l => Assert.InRange(l.ToH, -1.05f, -0.95f));
    }

    [Fact]
    public void NoJumpAcrossFordButAcrossDeepWater()
    {
        // Причал 3,8 м до x = 14 и лодка 2,7 м (x 18…26) через 4 м воды: над бродом (дно −1) воду не перепрыгивают — по нему идут, над
        // глубокой (дно −3) — прыгают
        var water = Bricks.Pool(-1024, -1024, 2048, 0);
        ConvexBrush[] scene = [Bricks.Box(-40, -40, -3, 14, 72, 3.8f), Bricks.Box(18, 8, -3, 26, 24, 2.7f)];

        Assert.Contains(Build((_, _) => -3, water, scene).Links, l => Jump(l) && l.FromX > 18 && l.ToX < 14);
        Assert.DoesNotContain(Build((_, _) => -1, water, scene).Links, l => Jump(l) && l.FromX > 18 && l.ToX < 14);
    }

    [Fact]
    public void NoJumpIntoWater()
    {
        // За камнем (x 15…16,5) с x = 17,5 — глубокая вода: сесть за камнем на сушу негде
        var water = SceneWater.Of([new SceneWater.Area(1, 17.5f, -1024, 2048, 1, 1, 0, [1])]);
        var (_, links) = Build((x, _) => x < 17.5f ? 0 : -3, water, Bricks.Box(15, -40, -1, 16.5f, 72, 1.5f));

        Assert.DoesNotContain(links, l => Jump(l) && l.FromX < 15);
    }

    [Fact]
    public void TreeTrunkOnArcStopsJump()
    {
        // Ствол на уступе 3 м прямо за краем: дуги через него нет, мимо — есть
        bool Through(NavLink l)
        {
            // Расстояние от оси ствола (17,3; 16) до отрезка перехода по земле
            float ax = l.FromX, ay = l.FromY, bx = l.ToX - ax, by = l.ToY - ay;
            var k = Math.Max(0, Math.Min(1, ((17.3f - ax) * bx + (16 - ay) * by) / (bx * bx + by * by)));
            float dx = ax + bx * k - 17.3f, dy = ay + by * k - 16;
            return dx * dx + dy * dy < 0.8f * 0.8f;
        }

        Assert.Contains(Links(Ledge(3)), l => Jump(l) && Through(l));
        var links = Links(Ledge(3), Bricks.Box(17, 15.7f, 2, 17.6f, 16.3f, 14, BrushKind.Tree));
        Assert.Contains(links, l => Jump(l) && l.ToH > 2.5f);
        Assert.DoesNotContain(links, l => Jump(l) && Through(l));
    }

    [Fact]
    public void WireOverLandingStopsJump()
    {
        // Тросы над всей плитой на 1,5 м над ней: сесть на плиту нельзя
        var wires = Enumerable.Range(0, 11).Select(i => Bricks.Wire(6, 20, 8 + i, 2.9f)).ToArray();
        var links = Links((_, _) => 0, [Bricks.Box(8, 8, -1, 18, 18, 1.4f), .. wires]);

        Assert.DoesNotContain(links, l => l.ToH > 1);
    }

    [Fact]
    public void EndInNeighbourTileAndQuad()
    {
        // Плато 6 м на x 2…30 (склоны 72° — x 0…2 и 30…32): спуски на восток — в соседний кусок, на запад — в соседний квадрат
        var links = Links((x, _) => Math.Max(0, Math.Min(1, Math.Min(x / 2, (32 - x) / 2))) * 6);

        Assert.Contains(links, l => l.Kind == NavLinkKind.Descent && l.FromX < 32 && l.ToX > 32);
        Assert.Contains(links, l => l.Kind == NavLinkKind.Descent && l.FromX >= 0 && l.ToX < 0);
    }

    [Fact]
    public void SameLinksWithAnyThreads()
    {
        Func<float, float, float> ground = (x, y) => Math.Max(0, Math.Min(1, Math.Min(x / 2, (32 - x) / 2))) * 6;
        var bodies = new[] { Bricks.Box(40, 8, -1, 50, 18, 1.4f), Bricks.Box(70, -40, -1, 71.5f, 72, 1.5f) };
        var map = new FakeMap(ground, null, bodies);
        NavPart Part(int threads) => new NavTileBuilder(map, Settings, new Land((x, y) => ground(x, y), bodies)).BuildPart(2, 12, threads);

        var one = Part(1);
        Assert.NotEmpty(one.Links);
        Assert.Equal(one.Links, Part(4).Links);
    }

    // --- Прыжки по склону (NavSlopeLinks) ---

    private static bool Slope(NavLink l) => l.Kind == NavLinkKind.SlopeJump;

    // Склон в degrees градусов вверх на восток по всему куску и вокруг
    private static Func<float, float, float> Incline(float degrees)
    {
        var tan = (float)Math.Tan(degrees * Math.PI / 180);
        return (x, _) => x * tan;
    }

    [Fact]
    public void SlopeThirtyFiveDegreesHasJumpsDown()
    {
        var links = Links(Incline(35));

        var down = links.Where(l => Slope(l) && l.ToH < l.FromH - 1).ToList();
        Assert.NotEmpty(down);
        Assert.All(down, l => Assert.Equal(NavLinkFlags.None, l.Flags));
        // Вниз — на запад, по уклону или под 45°; сел дальше, чем пробежал бы за то же время по склону
        Assert.All(down, l => Assert.True(l.ToX < l.FromX - 5, $"{l}"));
        // Вверх по ровному склону 35° бег быстрее: в воздухе ~1,4 с против ~1,8 с бегом, а надбавки прыжка вверх — 0,7 с
        Assert.DoesNotContain(links, l => Slope(l) && l.ToH > l.FromH);
    }

    [Fact]
    public void SlopeTwentyDegreesHasNoJumps()
    {
        Assert.DoesNotContain(Links(Incline(20)), Slope);
    }

    [Fact]
    public void SteepBankUpByJumpWhenFasterThanRun()
    {
        // Откос 50° на 4,4 м (x 13,9…17,6), выше — ровное плато: с низа откоса прыжок на плато быстрее бега вверх (надбавки за склон нет)
        var links = Links((x, _) => Math.Max(0, Math.Min(4.4f, (x - 13.9f) * 1.19f)));

        var up = links.Where(l => Slope(l) && l.ToH > l.FromH + 3).ToList();
        Assert.NotEmpty(up);
        // На плато: с подножия дуга поднимается вдоль откоса и садится сразу за его верхом
        Assert.All(up, l => Assert.True(l.ToX > 17.6f, $"{l}"));
    }

    [Fact]
    public void ArcClimbsAlongSteepWallFromItsFoot()
    {
        // Стена рельефа 62° высотой 8 м от x = 14, выше — склон 18° (уступ владельца): от подножия дуга упирается в стену, перс
        // поднимается вдоль неё и садится на склон над стеной — двойным, одинарный не достаёт
        var tan = (float)Math.Tan(62 * Math.PI / 180);
        var wall = 8 / tan;
        var land = new Land((x, _) => x < 14 ? 0 : x < 14 + wall ? (x - 14) * tan : 8 + (x - 14 - wall) * 0.32f, []);
        var finder = new NavLinkFinder(land);

        foreach (var delay in new[] { NavLinkFinder.Liftoff, 0 })
        {
            var top = finder.Arc(13.9f, 16, 0, 1, 0, NavLinkKind.Jump2, delay, out _);
            Assert.NotNull(top);
            Assert.InRange(top!.Value.H, 8.3f, JumpArc.Normal.Peak(NavLinkKind.Jump2));
            Assert.Null(finder.Arc(13.9f, 16, 0, 1, 0, NavLinkKind.Jump, delay, out _));
        }
    }

    [Fact]
    public void JumpsBetweenBoatAndPierOverWater()
    {
        // Вода на 0 над дном −3: причал 3,8 м до x = 14, через 4 м воды лодка 2,7 м (x 18…26) — с лодки на причал и обратно прыжком
        var water = Bricks.Pool(-1024, -1024, 2048, 0);
        var (_, links) = Build((_, _) => -3, water, Bricks.Box(-40, -40, -3, 14, 72, 3.8f), Bricks.Box(18, 8, -3, 26, 24, 2.7f));

        Assert.Contains(links, l => Jump(l) && l.FromX > 18 && l.ToX < 14 && Math.Abs(l.ToH - 3.8f) < 0.1f);
        Assert.Contains(links, l => Jump(l) && l.FromX < 14 && l.ToX > 18 && Math.Abs(l.ToH - 2.7f) < 0.1f);
    }

    [Fact]
    public void NoLinkEndsOnSteepSlopeWithoutMesh()
    {
        // Плато 5,3 м до x = 16, откос 53° до x = 20, ниже ровно. На откосе встать можно (не круче 55°), но сетки там нет: соседи
        // клетки через клетку расходятся по высоте больше ступеньки — Recast считает её уступом. Detour такой конец не свяжет
        var tan = (float)Math.Tan(53 * Math.PI / 180);
        var links = Links((x, _) => Math.Max(0, Math.Min(4, 20 - x)) * tan);

        static bool OnBank(float x) => x > 16.2f && x < 19.8f;
        Assert.DoesNotContain(links, l => OnBank(l.FromX) || OnBank(l.ToX));
        // С низа — прыжок не на откос, а дальше, на плато
        Assert.Contains(links, l => Jump(l) && l.FromX > 20 && l.ToX < 16 && l.ToH > 5);
    }

    [Fact]
    public void SlopeTilesWithFullLinkLimitLoadIntoMesh()
    {
        // Склон 35° до x = 10, выше — плато: у куска (32; 32) почти все переходы — вниз в соседний кусок (в Detour на их концы
        // места в связях куска не было — кусок не загружался)
        Func<float, float, float> ground = (x, y) => Incline(35)(Math.Min(x, 10), y);
        var map = new FakeMap(ground);
        var builder = new NavTileBuilder(map, Settings, new Land((x, y) => ground(x, y), []));
        var links = new List<NavLink>();
        var tiles = Enumerable.Range(31, 3).Select(tx => builder.BuildTile(tx, 32, links)).ToList();
        Assert.Contains(links, l => Slope(l) && l.ToX < 0 && l.FromX >= 0);

        var mesh = new NavProbe(builder.Grid, tiles, links);

        Assert.True(mesh.PathExists(28, 16, ground(28, 16), -28, 16, ground(-28, 16)));
    }

    [Fact]
    public void ThinKeepsCheapestAndDropsSame()
    {
        // В одной клетке 4 м: 16 мест × спуски 1…10 м на 2 м вбок; дешевле относительно прямой — выше (падение быстрее бега на ту
        // же длину); у каждого копия ближе 1 м
        var found = new List<NavLink>();
        for (var drop = 1; drop <= 10; drop++)
            for (var i = 0; i < 16; i++)
            {
                float x = i % 4 * 1.1f, y = i / 4 * 1.1f;
                found.Add(new NavLink(NavLinkKind.Descent, x, drop, y, x + 2, 0, y, NavLinkFinder.Radius));
                found.Add(new NavLink(NavLinkKind.Descent, x + 0.05f, drop, y, x + 2.05f, 0, y, NavLinkFinder.Radius));
            }

        var kept = NavLinkFinder.Thin(found);

        Assert.Equal(NavLinkFinder.MaxPerTile, kept.Count);
        Assert.All(kept, k => Assert.Single(kept, o => Math.Abs(o.FromX - k.FromX) < 1 && o.FromY == k.FromY && o.FromH == k.FromH));
        // Отброшены самые дорогие — спуски 1 и 2 м
        Assert.All(kept, k => Assert.True(k.FromH >= 3, $"{k}"));
        Assert.Equal(kept, NavLinkFinder.Thin(Enumerable.Reverse(found).ToList()));
    }

    [Fact]
    public void ThinOverLimitKeepsEveryPlace()
    {
        // 300 одинаковых по цене спусков решёткой 30 × 10 через 1,05 м: сверх предела остаются по всему куску, а не первые по месту
        var found = Enumerable.Range(0, 300)
            .Select(i => new NavLink(NavLinkKind.Descent, i % 30 * 1.05f, 2, i / 30 * 1.05f, i % 30 * 1.05f, 0, i / 30 * 1.05f + 3, NavLinkFinder.Radius))
            .ToList();

        var kept = NavLinkFinder.Thin(found);

        Assert.True(kept.Count <= NavLinkFinder.MaxPerTile);
        Assert.Contains(kept, l => l.FromX < 4);
        Assert.Contains(kept, l => l.FromX > 28);
    }
}
