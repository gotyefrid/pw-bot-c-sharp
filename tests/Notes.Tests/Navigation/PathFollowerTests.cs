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
        // До цели 1 км: путь считается только на ~200 м вперёд (этап — точка грубого пути в 200 м по нему: грубый путь по клеткам
        // 4 м чуть петляет, точный — прямой), остаток до цели — по грубому пути; перс всё равно доходит
        var follower = new PathFollower(Planner(new Space((_, _) => 0)), new Position(1000, 0, 0), PathMode.Ground);
        follower.Tick(T0, new Position(0, 0, 0));
        Assert.InRange(follower.Path!.Length, PathFollower.Horizon - 15, PathFollower.Horizon);
        Assert.InRange(follower.Path.Rest!.Value * 5.1f, 790, 830);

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
    public void ForbidsPlaceWhereStuckAndGoesAround()
    {
        // Поперёк прямой — преграда, которой файлы не знают (трос): x 9,4…10,6, |y| < 3. Перс в неё упирается и стоит; ведение
        // запрещает место впереди и обходит
        var follower = new PathFollower(Planner(new Space((_, _) => 0)), new Position(20, 0, 0), PathMode.Ground);
        var here = new Position(0, 0, 0);
        Position? target = null;
        FollowStep step = default;
        for (var i = 0; i < 600 && step.State is not (FollowState.Arrived or FollowState.Failed); i++)
        {
            step = follower.Tick(T0.AddSeconds(i * 0.1), here);
            if (step.State == FollowState.Go)
                target = step.Point;
            if (target is not { } t || here.HorizontalDistanceTo(t) is var d && d < 1e-3f)
                continue;
            var move = Math.Min(d, 0.5f);
            var next = new Position(here.X + (t.X - here.X) * move / d, 0, here.Y + (t.Y - here.Y) * move / d);
            if (!(next.X > 9.4f && next.X < 10.6f && Math.Abs(next.Y) < 3))
                here = next;
        }

        Assert.Equal(FollowState.Arrived, step.State);
        Assert.NotEmpty(follower.Blocks);
        Assert.InRange(follower.Blocks.Count, 1, PathFollower.MaxBlocks);
    }

    [Fact]
    public void GoesAroundWhenBouncedBack()
    {
        // Клиент пускает в преграду (x 9,4…10,6, |y| < 3), а сервер отбрасывает на метр назад: перс сдвигается всё время, но к
        // точке не ближе — ведение считает это застреванием, запрещает место и обходит
        var follower = new PathFollower(Planner(new Space((_, _) => 0)), new Position(20, 0, 0), PathMode.Ground);
        var here = new Position(0, 0, 0);
        Position? target = null;
        FollowStep step = default;
        var bounces = 0;
        for (var i = 0; i < 600 && step.State is not (FollowState.Arrived or FollowState.Failed); i++)
        {
            step = follower.Tick(T0.AddSeconds(i * 0.1), here);
            if (step.State == FollowState.Go)
                target = step.Point;
            if (target is not { } t || here.HorizontalDistanceTo(t) is var d && d < 1e-3f)
                continue;
            var move = Math.Min(d, 0.5f);
            float dx = (t.X - here.X) / d, dy = (t.Y - here.Y) / d;
            var next = new Position(here.X + dx * move, 0, here.Y + dy * move);
            if (next.X > 9.4f && next.X < 10.6f && Math.Abs(next.Y) < 3)
            {
                next = new Position(here.X - dx, 0, here.Y - dy);
                bounces++;
            }
            here = next;
        }

        Assert.Equal(FollowState.Arrived, step.State);
        Assert.True(bounces > 0);
        Assert.InRange(follower.Blocks.Count, 1, PathFollower.MaxBlocks);
    }

    [Fact]
    public void FailsWhenStuckEverywhere()
    {
        // Перс не двигается вовсе: место за местом запрещается, но не больше MaxBlocks — не кружит бесконечно
        var follower = new PathFollower(Planner(new Space((_, _) => 0)), new Position(40, 0, 0), PathMode.Ground);
        FollowStep step = default;
        var i = 0;
        for (; i < 2000 && step.State != FollowState.Failed; i++)
            step = follower.Tick(T0.AddSeconds(i * 0.1), new Position(0, 0, 0));
        Assert.Equal(FollowState.Failed, step.State);
        Assert.InRange(follower.Blocks.Count, 1, PathFollower.MaxBlocks);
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

    // ----- Этажи: плиты, пандусы, мосты (кирпичи-тела) -----

    // Перс бежит к последней посланной точке по 0,5 м за ход (0,1 с) и стоит на полу, куда попал: вверх — не выше уступа, вниз — на
    // любой; опоры нет (стена плиты) — стоит на месте. Прыжков здесь нет
    private static (bool Arrived, Position Here, List<string> Notes) WalkOnFloors(PathFollower follower, IAirSpace space, Position start, int limit = 600)
    {
        var here = start;
        Position? target = null;
        var notes = new List<string>();
        for (var i = 0; i < limit; i++)
        {
            var step = follower.Tick(T0.AddSeconds(i * 0.1), here);
            if (step.Note is { } note)
                notes.Add(note);
            if (step.State == FollowState.Arrived)
                return (true, here, notes);
            if (step.State is FollowState.Failed or FollowState.Jump)
                return (false, here, notes);
            if (step.State == FollowState.Go)
                target = step.Point;
            if (target is { } t && here.HorizontalDistanceTo(t) is var d and > 0)
            {
                var move = Math.Min(d, 0.5f);
                float x = here.X + (t.X - here.X) * move / d, y = here.Y + (t.Y - here.Y) * move / d;
                if (space.SupportAt(x, y, here.Height) is { } floor)
                    here = new Position(x, floor.Height, y);
            }
        }
        return (false, here, notes);
    }

    // Плита 1,4 м x 0…20, y 0…20; пандус 19° к ней с запада у y 8…12
    private static AirSpace PlateWithRamp() => Bricks.Space(0, Bricks.Box(0, 0, -1, 20, 20, 1.4f), Bricks.Ramp(-4, 8, -1, 0, 12, 0, 1.4f));

    [Fact]
    public void ClimbsRampOntoPlate()
    {
        // Цель на плите, перс внизу: путь через пандус, высоты точек растут, перс дошёл и стоит на плите
        var space = PlateWithRamp();
        var follower = new PathFollower(Planner(space), new Position(5, 1.4f, 10), PathMode.Ground);

        var (arrived, here, notes) = WalkOnFloors(follower, space, new Position(-10, 0, 2));

        Assert.True(arrived, string.Join("; ", notes));
        Assert.Equal(1.4f, here.Height, 2);
        var points = follower.Path!.Points;
        for (var i = 1; i < points.Count; i++)
            Assert.True(points[i].Height >= points[i - 1].Height - 0.01f, $"точка {i} ниже прошлой: {string.Join(" ", points)}");
        Assert.DoesNotContain(notes, n => n.Contains("стою") || n.Contains("застрял"));
    }

    [Fact]
    public void GoalOnPlateIsNotReachedFromBelowItsEdge()
    {
        // 06.12: главный на плите у края, помощник внизу у её края — по горизонтали ближе допуска, но этаж не тот: не «дошли», а путь
        // (через пандус)
        var follower = new PathFollower(Planner(PlateWithRamp()), new Position(0.5f, 1.4f, 5), PathMode.Ground);

        var step = follower.Tick(T0, new Position(-0.4f, 0, 5));

        Assert.NotEqual(FollowState.Arrived, step.State);
        Assert.Equal(FollowState.Go, step.State);
        Assert.Contains(follower.Path!.Points, p => p.X is > -5 and < 1 && p.Y is > 7 and < 13);
    }

    // Мост 3…3,5 м над дорогой (x −10…10, y −6…6), пандус к нему с запада; на мосту столб (x −1…1, y −6…2) — обход по северу моста
    private static AirSpace BridgeWithPost()
        => Bricks.Space(0, Bricks.Box(-10, -6, 3, 10, 6, 3.5f), Bricks.Ramp(-22, -6, -1, -10, 6, 0, 3.5f), Bricks.Box(-1, -6, 3.5f, 1, 2, 6));

    [Fact]
    public void PointOnBridgeIsNotPassedFromRoadUnderIt()
    {
        var space = BridgeWithPost();
        var follower = new PathFollower(Planner(space), new Position(8, 3.5f, -4), PathMode.Ground);
        Assert.Equal(FollowState.Go, follower.Tick(T0, new Position(-30, 0, -4)).State);
        var points = follower.Path!.Points;
        var deck = points[1];
        Assert.True(points.Count > 2 && deck.Height > 3 && Math.Abs(deck.X) < 10 && Math.Abs(deck.Y) < 6, string.Join(" ", points));

        // Перс на дороге прямо под точкой на мосту — не пройдена; на мосту в ней — пройдена
        follower.Tick(T0.AddSeconds(0.05), new Position(deck.X, 0, deck.Y));
        Assert.Equal(1, follower.Next);
        follower.Tick(T0.AddSeconds(0.1), new Position(deck.X, 3.5f, deck.Y));
        Assert.Equal(2, follower.Next);
    }

    [Fact]
    public void GoalOnBridgeIsNotReachedFromRoadUnderIt()
    {
        // Цель на мосту, перс под ней на дороге: не «дошли» — путь наверх через пандус; на мосту — дошли
        var space = BridgeWithPost();
        var follower = new PathFollower(Planner(space), new Position(5, 3.5f, 0), PathMode.Ground);

        Assert.NotEqual(FollowState.Arrived, follower.Tick(T0, new Position(5, 0, 0)).State);
        Assert.Contains(follower.Path!.Points, p => p.X < -9);
        Assert.Equal(FollowState.Arrived, follower.Tick(T0.AddSeconds(0.1), new Position(5, 3.5f, 0.3f)).State);
    }

    // Пандус в 50 м (плита 1,4 м x 0…20, y 0…60), цель — у края плиты: на плиту — прыжком
    private static PathFollower JumpOntoPlate(out Position landing)
    {
        var space = Bricks.Space(0, Bricks.Box(0, 0, -1, 20, 60, 1.4f), Bricks.Ramp(-4, 52, -1, 0, 56, 0, 1.4f));
        var planner = new PathPlanner((_, _, _, _) => space) { Ground = new GroundPathOptions { Jumps = true } };
        var follower = new PathFollower(planner, new Position(1.5f, 1.4f, 5), PathMode.Ground);
        var here = new Position(-10, 0, 5);
        for (var i = 0; i < 20; i++)
        {
            var step = follower.Tick(T0.AddSeconds(i * 0.1), here);
            if (step.State == FollowState.Jump)
            {
                landing = step.Point!.Value;
                return follower;
            }
            Assert.Equal(FollowState.Go, step.State);
            here = step.Point!.Value; // добежали до места прыжка
        }
        throw new InvalidOperationException("прыжка нет: " + follower.Path);
    }

    [Fact]
    public void JumpOntoPlateCountsOnlyWhenLandedOnIt()
    {
        var follower = JumpOntoPlate(out var landing);
        Assert.True(landing.Height > 1.3f, $"прыжок не на плиту: {landing}");
        Assert.True(follower.JumpDone(T0.AddSeconds(5), new Position(landing.X + 0.3f, 1.4f, landing.Y)));

        // Сел ниже точки на этаж (по горизонтали — в 2 м от неё, раньше это считалось «вышел»): прыжок не вышел, путь заново
        var fell = JumpOntoPlate(out landing);
        var below = new Position(landing.X - 2, 0, landing.Y);
        Assert.True(below.HorizontalDistanceTo(landing) <= PathFollower.JumpLanded);
        Assert.False(fell.JumpDone(T0.AddSeconds(5), below));
    }

    [Fact]
    public void ClimbsStepsWithoutGettingStuck()
    {
        // Лестница: ступени по 0,3 м через метр (x 0…9), наверху площадка 3 м (x 9…20); бока — отвесные стены 3 м
        var steps = Enumerable.Range(0, 10).Select(k => Bricks.Box(k, -3, -1, 20, 3, 0.3f * (k + 1))).ToArray();
        var space = Bricks.Space(0, steps);
        var follower = new PathFollower(Planner(space), new Position(15, 3, 0), PathMode.Ground);

        var (arrived, here, notes) = WalkOnFloors(follower, space, new Position(-5, 0, 0));

        Assert.True(arrived, string.Join("; ", notes));
        Assert.Equal(3f, here.Height, 2);
        Assert.DoesNotContain(notes, n => n.Contains("стою") || n.Contains("застрял"));
    }

    [Fact]
    public void StageOnPlateIsOnItsTop()
    {
        // Цель в 1 км, точка этапа (~200 м) — на плите 1,4 м (x 190…210, y −30…30, пандус с запада): этап — на её верху, а не на
        // рельефе внутри плиты (к такой точке «не подойти», и этап уходил в сторону)
        var space = Bricks.Space(0, Bricks.Box(190, -30, -1, 210, 30, 1.4f), Bricks.Ramp(186, -2, -1, 190, 2, 0, 1.4f));
        var follower = new PathFollower(Planner(space), new Position(1000, 0, 0), PathMode.Ground);

        follower.Tick(T0, new Position(0, 0, 0));

        // Этап — точка грубого пути (у ~200 м по нему): на пандусе или на плите, на их полу
        var end = follower.Path!.Points[follower.Path.Points.Count - 1];
        Assert.InRange(end.X, 180, 210);
        if (end.X >= 190 && Math.Abs(end.Y) <= 30)
            Assert.Equal(1.4f, end.Height, 2);
        else if (end.X >= 186)
            Assert.InRange(end.Height, (end.X - 186) / 4 * 1.4f - 0.1f, (end.X - 186) / 4 * 1.4f + 0.1f);
    }

    [Fact]
    public void FallingToLowerFloorInPlaceIsNotStuck()
    {
        // Сошёл с края плиты: 1,6 с по горизонтали на месте, но падает вниз — это ход, а не «стою»
        var follower = new PathFollower(Planner(PlateWithRamp()), new Position(40, 0, 5), PathMode.Ground);
        var notes = new List<string>();
        for (var i = 0; i <= 16; i++)
            if (follower.Tick(T0.AddSeconds(i * 0.1), new Position(20.3f, 1.4f - i * 0.0875f, 5)).Note is { } note)
                notes.Add(note);
        Assert.DoesNotContain(notes, n => n.Contains("стою"));
    }
}
