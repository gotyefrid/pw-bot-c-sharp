using System.Linq;
using Notes.Core.Travel;
using Notes.Core.World;
using Notes.Tests.Fakes;
using Xunit;

namespace Notes.Tests.Travel;

public class DriveWorldOfTests
{
    private readonly FakeWorld _world = new();
    private readonly DriveWorldOf _of = new();

    // Агрессивный моб в (x; y) с агром 10 м
    private NpcInfo Wolf(uint wid, float x, float y = 0)
    {
        var wolf = new NpcInfo(wid, wid, NpcKind.Mob, NpcState.Standing, 0, new Position(x, 0, y), "Волк", 100)
            { Aggressive = true, AggroRadius = 10 };
        _world.Npcs.Add(wolf);
        return wolf;
    }

    // Волк за секунду прошёл от (x; y) со скоростью (vx; vy) м/с: четыре чтения мира уже были, пятое — за тестом
    private void Walk(NpcInfo wolf, float x, float y, float vx, float vy)
    {
        for (var i = 0; i <= 4; i++)
        {
            _world.Replace(wolf, w => w with { Position = new Position(x + vx * i * 0.25f, 0, y + vy * i * 0.25f) });
            if (i < 4)
            {
                Read();
                _world.Wait(0.25);
            }
        }
    }

    private DriveWorld Read(Position? goal = null, float margin = 0, Position? near = null) => _of.Read(_world.Snapshot(), goal, margin, near);

    [Fact]
    public void DoorsAreBoxesExceptTheOneWeGoInto()
    {
        // Вход в подземелье (ящик ±10 м) и второй вход подальше
        var cave = new Notes.Core.GameFiles.MapTransfer(106, 1, 0, new Position(-303, 311, 708), new Position(10, 10, 10), default);
        var pit = new Notes.Core.GameFiles.MapTransfer(107, 1, 0, new Position(100, 220, 100), new Position(6, 5, 5), default);
        var of = new DriveWorldOf { Doors = [cave, pit] };

        // Идём мимо — обе двери препятствия: коробка от низа ящика на всю высоту
        var aside = of.Read(_world.Snapshot(), new Position(0, 0, 0), 0).Npcs;
        Assert.Equal([new NavNpc(-1, new Position(-303, 301, 708), 10, 20), new NavNpc(-2, new Position(100, 215, 100), 6, 10)], aside);
        // Идём в «нору» (цель — середина ящика) — её дверь не препятствие
        var into = of.Read(_world.Snapshot(), new Position(-303, 311, 708), 0).Npcs;
        Assert.Equal([-2L], into.Select(n => n.Id));
    }

    [Fact]
    public void NpcsAreBoxesByBodyAndDeadAreSkipped()
    {
        _world.Npcs.Add(new NpcInfo(1, 1, NpcKind.Npc, NpcState.Standing, 0, new Position(5, 0, 5), "Банкир", 100)
            { Body = new NpcBody(0.8f, 2.5f) });
        _world.Npcs.Add(new NpcInfo(2, 2, NpcKind.Npc, NpcState.Dead, 0, new Position(7, 0, 7), "Стражник", 0));

        var npc = Assert.Single(Read().Npcs);

        Assert.Equal(new NavNpc(1, new Position(5, 0, 5), 0.8f, 2.5f), npc);
    }

    // «Камень грез»: радиус с запасом сразу — и пока модель не загрузилась (тело в памяти как у человека или неизвестно)
    [Theory]
    [InlineData(0f)]
    [InlineData(0.4f)]
    [InlineData(1.1f)]
    public void DreamStoneIsWideBeforeAndAfterModelLoads(float body)
    {
        _world.Npcs.Add(new NpcInfo(1, 1, NpcKind.Npc, NpcState.Standing, 0, new Position(5, 0, 5), "Камень грез", 100)
            { Tid = NavNpc.DreamStone, Body = body > 0 ? new NpcBody(body, 1.7f) : null });

        Assert.Equal(NavNpc.DreamStoneRadius, Assert.Single(Read().Npcs).Radius);
    }

    [Fact]
    public void OnlyLivingAggressiveMobsNotInTargetAreObstacles()
    {
        Wolf(1, 50);
        Wolf(2, 60);
        _world.Npcs.Add(new NpcInfo(3, 3, NpcKind.Mob, NpcState.Standing, 0, new Position(70, 0, 0), "Заяц", 100) { Aggressive = false, AggroRadius = 10 });
        _world.Npcs.Add(new NpcInfo(4, 4, NpcKind.Mob, NpcState.Dead, 0, new Position(80, 0, 0), "Волк", 0) { Aggressive = true, AggroRadius = 10 });
        _world.TargetWid = 2;

        var mob = Assert.Single(Read().Mobs);

        Assert.Equal(new NavMob(1, new Position(50, 0, 0), 10), mob);
    }

    [Fact]
    public void GuardOfGoalIsNotObstacle()
    {
        // Ресурс в 8 м от волка — в его агре: волк — сторож, его не обходим; второй волк в стороне — обходим
        Wolf(1, 50);
        Wolf(2, 50, 40);

        var mobs = Read(goal: new Position(58, 0, 0)).Mobs;

        Assert.Equal([2L], mobs.Select(m => m.Id));
    }

    [Fact]
    public void GuardOfGoalStaysInGuardsWithRealBallForLanding()
    {
        // Сторож убран из препятствий пути, но не пропал: водитель в воздухе не сядет в его агр. Шар — настоящий, где моб сейчас
        Wolf(1, 50);
        Wolf(2, 50, 40);

        var world = Read(goal: new Position(58, 0, 0));

        Assert.Equal(new NavMob(1, new Position(50, 0, 0), 10), Assert.Single(world.Guards!));
        Assert.DoesNotContain(world.Mobs, m => m.Id == 1);
    }

    [Fact]
    public void WalkingGuardIsOneRealBallInGuards()
    {
        // Сторож идёт: в препятствиях ни одного его шара, в сторожах — один, где он сейчас, без шаров вперёд по ходу
        var wolf = Wolf(1, 4);
        _world.Position = new Position(100, 0, 0);
        Walk(wolf, 8, 0, -4, 0);

        var world = Read(goal: new Position(2, 0, 0));

        Assert.Empty(world.Mobs);
        Assert.Equal(new Position(4, 0, 0), Assert.Single(world.Guards!).At);
    }

    [Fact]
    public void GuardCountsMarginOfDriver()
    {
        // Цель в 11 м от волка: без запаса — не в агре, с запасом водителя (2 м) — в агре
        Wolf(1, 50);

        Assert.Single(Read(goal: new Position(61, 0, 0)).Mobs);
        Assert.Empty(Read(goal: new Position(61, 0, 0), margin: Driver.AggroExtra).Mobs);
    }

    [Fact]
    public void GuardOfWhatWeApproachIsNotObstacle()
    {
        // Встать на дальности от моба-цели боя: место вне агра волка, а сам моб (near) — у волка
        Wolf(1, 50);

        Assert.Empty(Read(goal: new Position(30, 0, 0), near: new Position(55, 0, 0)).Mobs);
    }

    [Fact]
    public void WalkingMobHasBallsAheadWithOwnIds()
    {
        // Волк идёт по y со скоростью 2 м/с: шары вперёд по ходу (до 5 с × 2 м/с), номера разные, назад — нет
        var wolf = Wolf(1, 50);
        for (var i = 0; i <= 4; i++)
        {
            _world.Replace(wolf, w => w with { Position = new Position(50, 0, -2 + i * 0.5f) });
            if (i < 4)
            {
                Read();
                _world.Wait(0.25);
            }
        }

        var mobs = Read().Mobs;

        Assert.True(mobs.Count > 1);
        Assert.Equal(mobs.Count, mobs.Select(m => m.Id).Distinct().Count());
        Assert.All(mobs, m => Assert.Equal(1u, (uint)m.Id));
        Assert.Contains(mobs, m => m.At.Y >= 9);
        Assert.DoesNotContain(mobs, m => m.At.Y < 0);
    }

    [Fact]
    public void ForecastBallOverGoalIsDroppedButRealBallStays()
    {
        // Волк идёт к цели с 30 м (4 м/с): шар-прогноз накрывает цель, но настоящий шар волка — нет, он остаётся препятствием
        var wolf = Wolf(1, 34);
        _world.Position = new Position(100, 0, 0);
        Walk(wolf, 34, 0, -4, 0);

        var mobs = Read(goal: new Position(2, 0, 0)).Mobs;

        Assert.Contains(mobs, m => m.Id == 1 && m.At.X == 30);
        Assert.DoesNotContain(mobs, m => m.At.DistanceTo(new Position(2, 1, 0)) <= 10);
    }

    [Fact]
    public void MobWithRealBallOverGoalIsGuardEvenWhenWalking()
    {
        // Настоящий шар накрывает цель — сторож: убираются все шары моба, и тот, что идёт мимо цели
        var wolf = Wolf(1, 4);
        _world.Position = new Position(100, 0, 0);
        Walk(wolf, 8, 0, -4, 0);

        Assert.Empty(Read(goal: new Position(2, 0, 0)).Mobs);
    }

    [Fact]
    public void BallsAheadStayWhenWeAreAtEdgeOfAggro()
    {
        // Перс у самого края агра идущего волка (10 м от волка, 2 м/с): полоса вперёд полная — 8 с × 2 м/с
        var wolf = Wolf(1, 10);
        _world.Position = new Position(0, 0, 0);
        Walk(wolf, 10, 0, 0, 2);

        var mobs = Read().Mobs;

        Assert.True(mobs.Count > 1);
        Assert.Equal(16f, mobs.Max(m => m.At.DistanceTo(new Position(10, 0, 2))), 1);
    }

    [Fact]
    public void StripIsNotLongerThan25MetresAndNotLongerThanCeilingInTime()
    {
        // Быстрый волк (4 м/с): полоса не длиннее 25 м; медленный (1 м/с): не дальше потолка 8 с — 8 м
        var fast = Wolf(1, 200);
        Walk(fast, 200, 0, 0, 4);
        Assert.Equal(25f, Read().Mobs.Where(m => (uint)m.Id == 1).Max(m => m.At.DistanceTo(new Position(200, 0, 4))), 1);

        var slow = Wolf(2, 100);
        Walk(slow, 100, 0, 0, 1);
        Assert.Equal(8f, Read().Mobs.Where(m => (uint)m.Id == 2).Max(m => m.At.DistanceTo(new Position(100, 0, 1))), 1);
    }

    [Fact]
    public void StripDoesNotDependOnDistanceToHost()
    {
        // Перс в 60 м от идущего волка и в 10 м — шары те же: полоса не сокращается на подходе
        var wolf = Wolf(1, 0);
        _world.Position = new Position(60, 0, 0);
        Walk(wolf, 0, 0, 0, 2);
        var far = Read().Mobs.ToList();

        _world.Position = new Position(10, 0, 0);
        var near = Read().Mobs.ToList();

        Assert.True(far.Count > 1);
        Assert.Equal(far, near);
    }

    [Fact]
    public void StandingMobHasOneBall()
    {
        var wolf = Wolf(1, 20);
        for (var i = 0; i < 5; i++)
        {
            Read();
            _world.Wait(0.25);
        }

        Assert.Single(Read().Mobs);
    }
}
