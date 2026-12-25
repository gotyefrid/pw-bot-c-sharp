using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Notes.Core.Actions;
using Notes.Core.Calls;
using Notes.Core.Logging;
using Notes.Core.Profiles;
using Notes.Core.Travel;
using Notes.Core.World;
using Notes.Tests.Fakes;
using Xunit;

namespace Notes.Tests.Actions;

/// <summary>Подтверждение действий по последовательности подставных снимков.</summary>
public class ActionRunnerTests
{
    private readonly FakeWorld _world = new();
    private readonly FakeActions _actions = new();
    private readonly ActionRunner _runner;
    private static readonly ActionOwner Bot = new("бот");

    public ActionRunnerTests() => _runner = new ActionRunner(new GameControl(_actions), NullLogger.Instance);

    private ActionOutcome Single(IReadOnlyList<ActionOutcome> outcomes) => Assert.Single(outcomes);

    private sealed class ListSink(List<LogEntry> entries) : ILogSink
    {
        public void Write(LogEntry entry) => entries.Add(entry);
    }

    [Fact]
    public void SkillConfirmedByCooldown()
    {
        _world.AddSkill(299);
        var mob = _world.AddMob(0x80104298, "Волк", 20);
        _world.TargetWid = mob.Wid;

        Assert.True(_runner.Submit(Bot, new SkillAction(299, 0, approach: true), _world.Snapshot()).Sent);
        Assert.Empty(_runner.Update(_world.Wait(0.3).Snapshot()));
        _world.SetCooldown(299, 2500);
        var outcome = Single(_runner.Update(_world.Wait(0.3).Snapshot()));

        Assert.Equal(ActionStatus.Confirmed, outcome.Status);
        Assert.Equal(["apply 299 0"], _actions.Calls);
    }

    // На чём закрылся клиент: последнее посланное, даже если вызов не вышел; рецепты — одно действие, скиллы — разные
    [Fact]
    public void LastSentCountsSameActionPerRun()
    {
        _world.AddSkill(299);
        Assert.Null(_runner.LastSent);
        for (var i = 1; i <= 2; i++)
        {
            _runner.Submit(Bot, new NpcMakeItemAction(670 + i, 1, 5293), _world.Snapshot());
            Assert.Equal(i, _runner.LastSent!.Times);
            _runner.Clear();
        }
        _runner.Submit(Bot, new SkillButtonAction(299, "удар"), _world.Snapshot());
        Assert.Equal(1, _runner.LastSent!.Times);
        Assert.IsType<SkillButtonAction>(_runner.LastSent.Action);
    }

    [Fact]
    public void SkillWithoutChiIsNotSent()
    {
        // Игра молча откажет — не жмём и не держим тело до срока подтверждения
        _world.Chi = 30;
        _world.AddSkill(299, chi: 100);

        var result = _runner.Submit(Bot, new SkillAction(299, 0, approach: true), _world.Snapshot());

        Assert.Equal(SubmitStatus.Failed, result.Status);
        Assert.Contains("мало ярости: 30 из 100", result.Outcome!.Details);
        Assert.Empty(_actions.Calls);
    }

    [Fact]
    public void SkillNotResentWhileApproaching()
    {
        // Перс идёт к цели 3 снимка — скилл не отправляется повторно
        _world.AddSkill(299);
        _world.TargetWid = _world.AddMob(0x80104298, "Волк", 30).Wid;

        _runner.Submit(Bot, new SkillAction(299, 0, approach: true), _world.Snapshot());
        for (var i = 0; i < 3; i++)
        {
            _runner.Update(_world.Wait(0.3).Snapshot());
            Assert.Equal(SubmitStatus.AlreadyPending, _runner.Submit(Bot, new SkillAction(299, 0, approach: true), _world.Snapshot()).Status);
        }

        Assert.Single(_actions.Calls);
    }

    [Fact]
    public void SkillTimesOut()
    {
        _world.AddSkill(299);

        _runner.Submit(Bot, new SkillAction(299, 0x80104298, approach: false), _world.Snapshot());
        Assert.Empty(_runner.Update(_world.Wait(7).Snapshot()));
        var outcome = Single(_runner.Update(_world.Wait(1.5).Snapshot()));

        Assert.Equal(ActionStatus.Timeout, outcome.Status);
        Assert.False(_runner.IsPending(new ActionKey(ActionSlot.Skill, 299)));
    }

    // Команда упала с исключением — такой же отказ с причиной, ход бота не сорван и повторить можно
    [Fact]
    public void CommandThatThrowsIsRefusalWithReason()
    {
        _actions.Make = (_, _) => throw new InvalidOperationException("нет доступа");

        var result = _runner.Submit(Bot, new NpcMakeItemAction(671, 1, 5293), _world.Snapshot());

        Assert.Equal(SubmitStatus.Failed, result.Status);
        Assert.Equal((ActionStatus.Failed, "сбой: нет доступа"), (result.Outcome!.Status, result.Outcome.Details));
        Assert.Empty(_runner.Pending);
    }

    [Fact]
    public void SkillOnChangedTargetIsRejected()
    {
        _world.AddSkill(299);
        _world.TargetWid = _world.AddMob(1, "Волк", 20).Wid;

        _runner.Submit(Bot, new SkillAction(299, 0, approach: true), _world.Snapshot());
        _world.TargetWid = _world.AddMob(2, "Медведь", 25).Wid;

        Assert.Equal(ActionStatus.Rejected, Single(_runner.Update(_world.Wait(0.3).Snapshot())).Status);
    }

    [Fact]
    public void SkillOnDeadTargetIsCancelledNotRejected()
    {
        // Скилл заказан по живому, моб умер, бот снял цель — это не отказ игры
        _world.AddSkill(299);
        var mob = _world.AddMob(1, "Волк", 20);
        _world.TargetWid = mob.Wid;

        _runner.Submit(Bot, new SkillAction(299, 0, approach: true), _world.Snapshot());
        _world.Replace(mob, m => m with { State = NpcState.Dead });
        _world.TargetWid = 0;

        var outcome = Single(_runner.Update(_world.Wait(0.3).Snapshot()));
        Assert.Equal(ActionStatus.Cancelled, outcome.Status);
        Assert.Contains("цель умерла", outcome.ToString());
    }

    [Fact]
    public void GatherKnockedDownIsRejectedAtOnce()
    {
        // Копали камень 8 с, моб сбил на 1,8 с — не ждём 30 с
        var stone = new GroundItem(1, 0xC0100AD9, 3079, GroundItemKind.Resource, new Position(2, 0, 0), "Залежи камня");
        _world.Ground.Add(stone);
        _world.Gather = new GatherProgress(false, 8000, 8000);
        _runner.Submit(Bot, new GatherAction(stone), _world.Snapshot());

        _world.Gather = new GatherProgress(true, 200, 8000);
        Assert.Empty(_runner.Update(_world.Wait(0.2).Snapshot()));
        _world.Gather = new GatherProgress(false, 1800, 8000);

        var outcome = Single(_runner.Update(_world.Wait(1.6).Snapshot()));
        Assert.Equal(ActionStatus.Rejected, outcome.Status);
        Assert.Contains("сбили: 1,8 из 8 с", outcome.ToString());
    }

    [Fact]
    public void GatherFinishedWaitsForLoot()
    {
        // Полоска дошла до конца, ресурс ещё виден пару кадров — это не срыв
        var ore = new GroundItem(1, 0xC0100E4B, 3079, GroundItemKind.Resource, new Position(2, 0, 0), "Железная руда");
        _world.Ground.Add(ore);
        _runner.Submit(Bot, new GatherAction(ore), _world.Snapshot());
        _world.Gather = new GatherProgress(true, 2500, 5000);
        Assert.Empty(_runner.Update(_world.Wait(2.5).Snapshot()));

        _world.Gather = new GatherProgress(false, 5000, 5000);
        Assert.Empty(_runner.Update(_world.Wait(2.5).Snapshot()));
        _world.Ground.Clear();

        Assert.Equal(ActionStatus.Confirmed, Single(_runner.Update(_world.Wait(0.2).Snapshot())).Status);
    }

    [Fact]
    public void GatherNotStartedWhileStandingIsRejected()
    {
        // Подошли, а полоски нет — 4 с стоим и бросаем
        var ore = new GroundItem(1, 0xC0100E4B, 3079, GroundItemKind.Resource, new Position(2, 0, 0), "Железная руда");
        _world.Ground.Add(ore);
        _world.Gather = new GatherProgress(false, 0, 0);
        _runner.Submit(Bot, new GatherAction(ore), _world.Snapshot());

        Assert.Empty(_runner.Update(_world.Wait(1).Snapshot()));
        _world.Position = new Position(1, 0, 0); // ещё бежим
        Assert.Empty(_runner.Update(_world.Wait(1).Snapshot()));
        Assert.Empty(_runner.Update(_world.Wait(3).Snapshot()));

        var outcome = Single(_runner.Update(_world.Wait(1.2).Snapshot()));
        Assert.Equal(ActionStatus.Rejected, outcome.Status);
        Assert.Contains("стоим 4 с, а копание не началось", outcome.ToString());
    }

    private GroundItem Ore(float distance)
    {
        var ore = new GroundItem(1, 0xC0100E4B, 3079, GroundItemKind.Resource, new Position(distance, 0, 0), "Железная руда");
        _world.Ground.Add(ore);
        _world.Gather = new GatherProgress(false, 0, 0);
        return ore;
    }

    // Персонаж бежит к ресурсу: каждый снимок — на шаг ближе
    private WorldState Run(double seconds)
    {
        _world.Position = _world.Position with { X = _world.Position.X + 1 };
        return _world.Wait(seconds).Snapshot();
    }

    [Fact]
    public void GatherFarResourceGetsTimeToWalk()
    {
        // 40 м: 40 / 4 м/с + 3 с = 13 с на дорогу — на 12-й секунде ещё бежим, потом копаем
        var gather = new GatherAction(Ore(40));
        _runner.Submit(Bot, gather, _world.Snapshot());
        for (var i = 0; i < 12; i++)
            Assert.Empty(_runner.Update(Run(1)));
        Assert.Equal(GatherPhase.Approach, gather.Phase);

        _world.Gather = new GatherProgress(true, 100, 5000);
        Assert.Empty(_runner.Update(_world.Wait(0.5).Snapshot()));
        Assert.Equal(GatherPhase.Digging, gather.Phase);
    }

    [Fact]
    public void GatherNotReachedInTimeIsRejected()
    {
        // 20 м: срок 8 с (20 / 4 + 3, но не меньше 8) — бежим и бежим, а копание не начинается
        _runner.Submit(Bot, new GatherAction(Ore(20)), _world.Snapshot());
        for (var i = 0; i < 7; i++)
            Assert.Empty(_runner.Update(Run(1)));

        var outcome = Single(_runner.Update(Run(1)));
        Assert.Equal(ActionStatus.Rejected, outcome.Status);
        Assert.Contains("не дошли до ресурса за 8 с (20 м)", outcome.ToString());
    }

    [Fact]
    public void GatherDiggingLongerThanBarIsRejected()
    {
        // Полоска 5 с, а копка идёт уже 7 с (5 + 2 запаса)
        _runner.Submit(Bot, new GatherAction(Ore(2)), _world.Snapshot());
        _world.Gather = new GatherProgress(true, 100, 5000);
        Assert.Empty(_runner.Update(_world.Wait(0.5).Snapshot()));
        Assert.Empty(_runner.Update(_world.Wait(6.5).Snapshot()));

        var outcome = Single(_runner.Update(_world.Wait(0.5).Snapshot()));
        Assert.Equal(ActionStatus.Rejected, outcome.Status);
        Assert.Contains("копка не кончилась за 7 с", outcome.ToString());
    }

    [Fact]
    public void GatherDugWithoutLootIsRejected()
    {
        // Полоска дошла до конца, но ни добычи, ни пропажи ресурса за 3 с
        var gather = new GatherAction(Ore(2));
        _runner.Submit(Bot, gather, _world.Snapshot());
        _world.Gather = new GatherProgress(true, 100, 5000);
        Assert.Empty(_runner.Update(_world.Wait(0.5).Snapshot()));
        _world.Gather = new GatherProgress(false, 5000, 5000);
        Assert.Empty(_runner.Update(_world.Wait(5).Snapshot()));
        Assert.Equal(GatherPhase.Dug, gather.Phase);
        Assert.Empty(_runner.Update(_world.Wait(2.5).Snapshot()));

        var outcome = Single(_runner.Update(_world.Wait(0.5).Snapshot()));
        Assert.Equal(ActionStatus.Rejected, outcome.Status);
        Assert.Contains("выкопали, а добыча не пришла за 3 с", outcome.ToString());
    }

    [Fact]
    public void GatherIgnoresLootOfPreviousDigWhileWalking()
    {
        // Как в игре 30.10: прошлый ресурс засчитан по пропаже с земли, его добыча упала в сумку, когда шли к следующему
        var gather = new GatherAction(Ore(19));
        _runner.Submit(Bot, gather, _world.Snapshot());
        _world.Bag.Add(new InventoryItem(0, 1834, 0, 4, null, null));

        Assert.Empty(_runner.Update(Run(0.3)));
        Assert.Equal(GatherPhase.Approach, gather.Phase);
    }

    [Fact]
    public void GatherResourceTakenByOtherWhileWalkingIsCancelled()
    {
        // Ресурс пропал, а мы ещё не копали — его выкопал другой: не ошибка и не «выкопали», просто берём следующий
        _runner.Submit(Bot, new GatherAction(Ore(19)), _world.Snapshot());
        Assert.Empty(_runner.Update(Run(1)));
        _world.Ground.Clear();

        var outcome = Single(_runner.Update(Run(1)));
        Assert.Equal(ActionStatus.Cancelled, outcome.Status);
        Assert.Contains("выкопал кто-то другой", outcome.ToString());
    }

    [Fact]
    public void GatherConfirmationTellsWalkAndDigTime()
    {
        // 2 с бежали, 5 с копали, добыча пришла — в логе видно, куда ушло время
        _runner.Submit(Bot, new GatherAction(Ore(8)), _world.Snapshot());
        Assert.Empty(_runner.Update(Run(1)));
        _world.Gather = new GatherProgress(true, 100, 5000);
        Assert.Empty(_runner.Update(_world.Wait(1).Snapshot()));
        _world.Gather = new GatherProgress(false, 5000, 5000);
        Assert.Empty(_runner.Update(_world.Wait(5).Snapshot()));
        _world.Ground.Clear();

        var outcome = Single(_runner.Update(_world.Wait(1).Snapshot()));
        Assert.Equal(ActionStatus.Confirmed, outcome.Status);
        Assert.Contains("путь 2,0 с, копка 5,0 с", outcome.ToString());
    }

    [Fact]
    public void SecondBodyActionWaitsWhileFirstPending()
    {
        // Бег к мобу ещё идёт — скилл «как кнопкой» не отправляется поверх (оба — «работы» персонажа)
        _world.AddSkill(299);
        _world.TargetWid = _world.AddMob(1, "Волк", 20).Wid;
        var move = new MoveAction(new Position(10, 0, 0));

        Assert.True(_runner.Submit(Bot, move, _world.Snapshot()).Sent);
        var skill = _runner.Submit(Bot, new SkillAction(299, 0, approach: true), _world.Snapshot());

        Assert.Equal(SubmitStatus.Busy, skill.Status);
        Assert.Equal(move.Name, skill.Busy);
        Assert.Equal(["move (10,0; 0,0; h 0,0)"], _actions.Calls);
    }

    [Fact]
    public void GroundMoveArrivesByHorizontalDistance()
    {
        // Точку задали на высоте старта, а земля там на 21 м выше (город на холме) — перс пришёл, это не «не дошли 21 м»
        var move = new MoveAction(new Position(30, 0, 0));
        Assert.True(_runner.Submit(Bot, move, _world.Snapshot()).Sent);
        _world.Position = new Position(30, 21, 0);

        Assert.Equal(ActionStatus.Confirmed, Single(_runner.Update(_world.Wait(0.3).Snapshot())).Status);
    }

    // ── Полёт ──────────────────────────────────────────────────────────────────

    [Fact]
    public void TakeOffConfirmedWhenInAir()
    {
        Assert.True(_runner.Submit(Bot, new FlyAction(up: true), _world.Snapshot()).Sent);
        Assert.Empty(_runner.Update(_world.Wait(0.3).Snapshot()));
        _world.Flying = true;

        Assert.Equal(ActionStatus.Confirmed, Single(_runner.Update(_world.Wait(0.3).Snapshot())).Status);
        Assert.Equal(["fly-toggle"], _actions.Calls);
    }

    // Было: «сесть» — сделано, как только слез с полётника, а перс ещё падал с высоты, и следующие шаги (пет, цель) не срабатывали
    [Fact]
    public void LandingConfirmedOnlyWhenFallEnds()
    {
        // Скорость падения сервер не показывает — судим по высоте
        _world.JumpSpeed = null;
        _world.Flying = true;
        _world.Position = new Position(0, 100, 0);
        Assert.True(_runner.Submit(Bot, new FlyAction(up: false), _world.Snapshot()).Sent);
        _world.Flying = false;

        // Падает дольше прежних 5 с
        for (var h = 98f; h > 60; h -= 2)
        {
            _world.Position = new Position(0, h, 0);
            Assert.Empty(_runner.Update(_world.Wait(0.25).Snapshot()));
        }

        // Встал: высота стоит на двух снимках подряд (сравнений с прошлым — два) — сделано
        Assert.Empty(_runner.Update(_world.Wait(0.25).Snapshot()));
        Assert.Equal(ActionStatus.Confirmed, Single(_runner.Update(_world.Wait(0.25).Snapshot())).Status);
        Assert.Equal(["fly-toggle"], _actions.Calls);
    }

    // ── Каст пета в падении ────────────────────────────────────────────────────

    public static TheoryData<GameAction> PetCasts() => [new SummonPetAction(1), new RecallPetAction(), new RevivePetAction(1, 100)];

    [Theory]
    [MemberData(nameof(PetCasts), DisableDiscoveryEnumeration = true)]
    public void PetCastWaitsForGroundWhileFalling(GameAction action)
    {
        _world.SetPet(1, summoned: action is RecallPetAction, hpRatio: action is RevivePetAction ? 0 : 1);
        _world.AddSkill(100);
        _world.Flying = true;
        _world.Position = new Position(0, 20, 0);
        _runner.Update(_world.Snapshot());

        // Слез: на первом снимке скорость бывает ещё 0 (замер PW Classic)
        _world.Flying = false;
        foreach (var (height, speed) in new[] { (20f, 0f), (19.5f, -3f), (15f, -10f) })
        {
            (_world.Position, _world.JumpSpeed) = (new Position(0, height, 0), speed);
            _runner.Update(_world.Wait(0.25).Snapshot());
            var result = _runner.Submit(Bot, action, _world.Snapshot());
            Assert.Equal(SubmitStatus.Busy, result.Status);
            Assert.Equal("персонаж падает", result.Busy);
        }

        // Земля: скорость 0, высота та же
        (_world.Position, _world.JumpSpeed) = (new Position(0, 10, 0), 0);
        _runner.Update(_world.Wait(0.25).Snapshot());
        _runner.Update(_world.Wait(0.25).Snapshot());
        Assert.True(_runner.Submit(Bot, action, _world.Snapshot()).Sent);
    }

    [Fact]
    public void PetCastWaitsForGroundByHeightWhenSpeedIsUnknown()
    {
        _world.JumpSpeed = null;
        _world.SetPet(1, summoned: false);
        _world.Flying = true;
        _world.Position = new Position(0, 20, 0);
        _runner.Update(_world.Snapshot());
        _world.Flying = false;

        SubmitStatus Try(float height)
        {
            _world.Position = new Position(0, height, 0);
            _runner.Update(_world.Wait(0.25).Snapshot());
            return _runner.Submit(Bot, new SummonPetAction(1), _world.Snapshot()).Status;
        }

        Assert.Equal(SubmitStatus.Busy, Try(18));
        Assert.Equal(SubmitStatus.Busy, Try(10));
        Assert.Equal(SubmitStatus.Busy, Try(10));
        Assert.Equal(SubmitStatus.Sent, Try(10));
    }

    [Fact]
    public void PetCastGoesAtOnceInAirInWaterAndWhenFlightIsUnknown()
    {
        _world.SetPet(1, summoned: false);
        _world.JumpSpeed = -5;
        foreach (var (flying, water) in new (bool?, bool?)[] { (true, false), (false, true), (null, null) })
        {
            (_world.Flying, _world.InWater) = (flying, water);
            var runner = new ActionRunner(new GameControl(_actions), NullLogger.Instance);
            Assert.True(runner.Submit(Bot, new SummonPetAction(1), _world.Wait(1).Snapshot()).Sent);
        }
    }

    [Fact]
    public void StuckFallSpeedDoesNotHoldPetCast()
    {
        // Скорость не ноль, а высота не меняется — поле залипло
        _world.SetPet(1, summoned: false);
        _world.JumpSpeed = -5;
        for (var i = 0; i < 3; i++)
        {
            _runner.Update(_world.Wait(0.25).Snapshot());
            Assert.Equal(SubmitStatus.Busy, _runner.Submit(Bot, new SummonPetAction(1), _world.Snapshot()).Status);
        }
        _runner.Update(_world.Wait(0.25).Snapshot());
        Assert.True(_runner.Submit(Bot, new SummonPetAction(1), _world.Snapshot()).Sent);
    }

    [Fact]
    public void WaitingForGroundDoesNotDisplaceOtherAction()
    {
        _world.SetPet(1);
        Assert.True(_runner.Submit(Other, new MoveAction(new Position(30, 0, 0)), _world.Snapshot()).Sent);
        _world.JumpSpeed = -5;
        _runner.Update(_world.Wait(0.25).Snapshot());

        var recall = _runner.Submit(Bot, new RecallPetAction { Priority = ActionPriority.Urgent }, _world.Snapshot());
        Assert.Equal(SubmitStatus.Busy, recall.Status);
        Assert.True(_runner.IsPending(ActionSlot.Movement));
    }

    [Fact]
    public void LandingInWaterConfirmedAtOnce()
    {
        _world.Flying = true;
        Assert.True(_runner.Submit(Bot, new FlyAction(up: false), _world.Snapshot()).Sent);
        _world.Flying = false;
        _world.InWater = true;

        Assert.Equal(ActionStatus.Confirmed, Single(_runner.Update(_world.Wait(0.25).Snapshot())).Status);
    }

    [Fact]
    public void LandingNotAcceptedIsRejectedSoTheTripPressesAgain()
    {
        _world.Flying = true;
        Assert.True(_runner.Submit(Bot, new FlyAction(up: false), _world.Snapshot()).Sent);

        Assert.Empty(_runner.Update(_world.Wait(9).Snapshot()));
        var outcome = Single(_runner.Update(_world.Wait(1.5).Snapshot()));

        Assert.Equal(ActionStatus.Rejected, outcome.Status);
        Assert.Contains("не слез", outcome.Details);
    }

    [Fact]
    public void EndlessFallCountsAsLanded()
    {
        // Высота меняется всё время (качает, скользит), а скорости сервер не показывает — не ждать вечно и не жать «Полёт» снова: взлетел бы
        _world.JumpSpeed = null;
        _world.Flying = true;
        _world.Position = new Position(0, 100, 0);
        Assert.True(_runner.Submit(Bot, new FlyAction(up: false), _world.Snapshot()).Sent);
        _world.Flying = false;

        ActionOutcome? outcome = null;
        for (var i = 0; i < 300 && outcome is null; i++)
        {
            _world.Position = new Position(0, 100 - i % 2, 0);
            outcome = _runner.Update(_world.Wait(0.25).Snapshot()).SingleOrDefault();
        }

        Assert.Equal(ActionStatus.Confirmed, outcome!.Status);
        Assert.Contains("падение не кончилось", outcome.Details);
    }

    [Theory]
    [InlineData(true, true)]    // уже в воздухе — «взлететь» нажало бы «сесть»
    [InlineData(false, false)]  // уже на земле
    [InlineData(null, true)]    // не знаем, где перс, — не жмём переключатель вслепую
    public void FlyToggleNotPressedWhenAlreadyThere(bool? flying, bool up)
    {
        _world.Flying = flying;

        Assert.False(_runner.Submit(Bot, new FlyAction(up), _world.Snapshot()).Sent);
        Assert.Empty(_actions.Calls);
    }

    [Fact]
    public void FlyToPointOnlyInAirAndConfirmedAtHeight()
    {
        var point = new Position(0, 20, 0);
        Assert.False(_runner.Submit(Bot, new MoveAction(point, fly: true), _world.Snapshot()).Sent);

        _world.Flying = true;
        Assert.True(_runner.Submit(Bot, new MoveAction(point, fly: true), _world.Snapshot()).Sent);
        // Поднимаемся на месте — это движение, а не «стоим»
        for (var h = 3; h <= 15; h += 3)
        {
            _world.Position = new Position(0, h, 0);
            Assert.Empty(_runner.Update(_world.Wait(1).Snapshot()));
        }

        _world.Position = point;
        Assert.Equal(ActionStatus.Confirmed, Single(_runner.Update(_world.Wait(1).Snapshot())).Status);
        Assert.Equal([$"fly {point}"], _actions.Calls);
    }

    [Fact]
    public void SwimToPointOnlyInWaterAndStopsOnShore()
    {
        var point = new Position(10, -5, 0);
        Assert.False(_runner.Submit(Bot, new MoveAction(point, swim: true), _world.Snapshot()).Sent);

        _world.InWater = true;
        Assert.True(_runner.Submit(Bot, new MoveAction(point, swim: true), _world.Snapshot()).Sent);
        Assert.Equal([$"fly {point}"], _actions.Calls);
        // Погружаемся на месте — это движение, а не «стоим»
        for (var h = -1; h >= -4; h--)
        {
            _world.Position = new Position(0, h, 0);
            Assert.Empty(_runner.Update(_world.Wait(1).Snapshot()));
        }

        // Вышли на берег, не доплыв, — отказ: дальше обычным ходом
        _world.InWater = false;
        var outcome = Single(_runner.Update(_world.Wait(1).Snapshot()));
        Assert.Equal(ActionStatus.Rejected, outcome.Status);
        Assert.StartsWith("вышли из воды", outcome.Details);
    }

    // ── Важность: кто кого перебивает ──────────────────────────────────────────

    private SkillAction UrgentHeal() => new(330, FakeWorld.PetWid, approach: true, "лечение пета") { Priority = ActionPriority.Urgent };

    [Fact]
    public void UrgentDropsNormalPendingAndGoesAtOnce()
    {
        _world.AddSkill(330);
        var move = new MoveAction(new Position(30, 0, 0));
        _runner.Submit(Bot, move, _world.Snapshot());

        var heal = _runner.Submit(Bot, UrgentHeal(), _world.Snapshot());

        Assert.Equal(SubmitStatus.Sent, heal.Status);
        Assert.Equal([$"move {move.Point}", $"apply 330 {FakeWorld.PetWid:X}"], _actions.Calls);
        Assert.IsType<SkillAction>(_runner.BodyAction);
    }

    [Fact]
    public void NormalWaitsForUrgent()
    {
        _world.AddSkill(330);
        _runner.Submit(Bot, UrgentHeal(), _world.Snapshot());

        Assert.Equal(SubmitStatus.Busy, _runner.Submit(Bot, new MoveAction(new Position(30, 0, 0)), _world.Snapshot()).Status);
    }

    [Fact]
    public void UrgentBreaksOtherKnownCastButNotItsOwn()
    {
        _world.AddSkill(330);
        _world.Casting = true;

        _world.CastingSkillId = 330;
        Assert.Equal("кастуется этот же скилл", _runner.Submit(Bot, UrgentHeal(), _world.Snapshot()).Busy);
        Assert.Empty(_actions.Calls);

        _world.CastingSkillId = 299;
        Assert.Equal(SubmitStatus.Busy, _runner.Submit(Bot, UrgentHeal(), _world.Snapshot()).Status);
        Assert.Equal(["cancel"], _actions.Calls);
    }

    // Каст пакетом: байта «кастует» нет, виден только номер скилла. Перезарядка пошла — каст ещё не кончился, следующий игра молча не
    // примет: ждём, не прерывая
    [Fact]
    public void PacketCastTail_NextCastAndMoveWait()
    {
        _world.AddSkill(115);
        _world.AddSkill(113);
        SkillAction Heal(int skill) => new(skill, 0x200, approach: false);
        Assert.True(_runner.Submit(Bot, Heal(115), _world.Snapshot()).Sent);
        _world.CastingSkillId = 115;
        _world.SetCooldown(115, 3000);
        Assert.Equal(ActionStatus.Confirmed, Single(_runner.Update(_world.Wait(1).Snapshot())).Status);

        Assert.Equal("персонаж кастует", _runner.BodyBusy(_world.Snapshot()));
        Assert.Equal("персонаж кастует", _runner.Submit(Bot, Heal(113), _world.Snapshot()).Busy);
        Assert.Equal("персонаж кастует", _runner.Submit(Bot, new MoveAction(new Position(5, 0, 0)), _world.Snapshot()).Busy);
        _world.AddSkill(330);
        Assert.Equal("персонаж кастует", _runner.Submit(Bot, UrgentHeal(), _world.Snapshot()).Busy);

        _world.CastingSkillId = 0;
        Assert.True(_runner.Submit(Bot, Heal(113), _world.Wait(1).Snapshot()).Sent);
        Assert.Equal(["cast 115 200", "cast 113 200"], _actions.Calls);
    }

    // Каст сорвали, а номер скилла остался: дольше самого долгого каста ему не верим. Новый каст — счёт заново
    [Fact]
    public void StuckCastingSkill_DoesNotHoldBodyForever()
    {
        _world.CastingSkillId = 115;
        _runner.Update(_world.Snapshot());
        _runner.Update(_world.Wait(12).Snapshot());
        Assert.NotNull(_runner.BodyBusy(_world.Snapshot()));

        _runner.Update(_world.Wait(9).Snapshot());
        Assert.Null(_runner.BodyBusy(_world.Snapshot()));
        Assert.True(_runner.Submit(Bot, new MoveAction(new Position(5, 0, 0)), _world.Snapshot()).Sent);
        _runner.Clear();

        _world.CastingSkillId = 113;
        _runner.Update(_world.Wait(1).Snapshot());
        Assert.NotNull(_runner.BodyBusy(_world.Snapshot()));
    }

    [Fact]
    public void UnknownCastIsNeverBroken()
    {
        _world.AddSkill(330);
        _world.Casting = true;
        _world.CastingSkillId = null;

        Assert.Equal("персонаж кастует", _runner.Submit(Bot, UrgentHeal(), _world.Snapshot()).Busy);
        Assert.Empty(_actions.Calls);
    }

    [Fact]
    public void NormalBreaksDiggingButNotCast()
    {
        // Копание — фон: бой его прерывает; чужой каст обычное действие не трогает
        var ore = new GroundItem(1, 0xC0100E4B, 3079, GroundItemKind.Resource, new Position(2, 0, 0), "Железная руда");
        _world.Ground.Add(ore);
        _runner.Submit(Bot, new GatherAction(ore), _world.Snapshot());
        _world.Gather = new GatherProgress(true, 1000, 5000);

        Assert.Equal("прерываю копание", _runner.Submit(Bot, new NormalAttackAction(), _world.Snapshot()).Busy);
        Assert.Equal(["gather C0100E4B", "cancel"], _actions.Calls);
        Assert.Null(_runner.Pending.OfType<GatherAction>().FirstOrDefault());

        _world.Gather = new GatherProgress(false, 1200, 5000);
        _world.Casting = true;
        _world.CastingSkillId = 299;
        Assert.Equal(SubmitStatus.Busy, _runner.Submit(Bot, new MoveAction(new Position(5, 0, 0)), _world.Snapshot()).Status);
        Assert.Equal(2, _actions.Calls.Count);
    }

    [Fact]
    public void BodyActionWaitsWhileCasting()
    {
        // Новое действие с телом сбило бы каст; банка — нет
        _world.AddSkill(299);
        _world.TargetWid = _world.AddMob(1, "Волк", 20).Wid;
        var potion = _world.AddPotion(2, 8618, 25, hp: 80);
        _world.Casting = true;

        var skill = _runner.Submit(Bot, new SkillAction(299, 0, approach: true), _world.Snapshot());

        Assert.Equal(SubmitStatus.Busy, skill.Status);
        Assert.Equal("персонаж кастует", skill.Busy);
        Assert.True(_runner.Submit(Bot, new UseItemAction(potion, ItemUse.Potion), _world.Snapshot()).Sent);
    }

    [Fact]
    public void FreeActionsGoAlongsideBody()
    {
        // Банка и приказ пету тело не занимают — идут, пока бежим
        var potion = _world.AddPotion(2, 8618, 25, hp: 80);
        _world.TargetWid = _world.AddMob(1, "Волк", 20).Wid;
        _world.SetPet(1);
        _runner.Submit(Bot, new MoveAction(new Position(10, 0, 0)), _world.Snapshot());

        Assert.True(_runner.Submit(Bot, new UseItemAction(potion, ItemUse.Potion), _world.Snapshot()).Sent);
        Assert.True(_runner.Submit(Bot, new PetAttackAction(1), _world.Snapshot()).Sent);
    }

    private void PetFights(uint mob)
        => _world.Replace(_world.Npcs.Single(n => n.Kind == NpcKind.Pet), p => p with { TargetWid = mob, State = NpcState.Attacking });

    [Fact]
    public void PetOrderPressedAllTimesThenChecked()
    {
        // Приказ иногда теряется: жмём все нажатия (не чаще ограничителя игры), даже если пет уже взялся, и только потом проверяем
        _world.SetPet(1);
        var mob = _world.AddMob(0x80000001, "Волк", 10);
        Assert.True(_runner.Submit(Bot, new PetAttackAction(mob.Wid, presses: 3), _world.Snapshot()).Sent);
        PetFights(mob.Wid);

        Assert.Empty(_runner.Update(_world.Wait(0.5).Snapshot()));
        Assert.Empty(_runner.Update(_world.Wait(0.5).Snapshot()));
        Assert.Equal(3, _actions.Calls.Count);

        Assert.Equal(ActionStatus.Confirmed, Single(_runner.Update(_world.Wait(0.25).Snapshot())).Status);
        Assert.Equal(Enumerable.Repeat("pet-attack 80000001", 3), _actions.Calls);
    }

    [Fact]
    public void PetOrderNotPressedAgainBeforeGameLimit()
    {
        // Чаще 400 мс клиент приказ пету молча выбрасывает: повтор — через 450 мс, а не через обычные 200
        _world.SetPet(1);
        _runner.Submit(Bot, new PetAttackAction(1, presses: 2), _world.Snapshot());

        _runner.Update(_world.Wait(0.25).Snapshot());
        _runner.Update(_world.Wait(0.15).Snapshot());
        Assert.Single(_actions.Calls);
        _runner.Update(_world.Wait(0.05).Snapshot());
        Assert.Equal(2, _actions.Calls.Count);
    }

    [Fact]
    public void OtherPetOrderWaitsForGameLimit()
    {
        // Скилл пета сразу после «атакуй» игра бы выбросила: исполнитель отвечает «занято», поведение попробует позже
        _world.SetPet(1);
        Assert.True(_runner.Submit(Bot, new PetAttackAction(1, presses: 1), _world.Snapshot()).Sent);

        var early = _runner.Submit(Bot, new PetSkillAction(759, "«Прочная шкура»", FakeWorld.PetWid), _world.Wait(0.25).Snapshot());
        Assert.Equal(SubmitStatus.Busy, early.Status);
        Assert.Contains("ограничитель", early.Busy);
        Assert.Single(_actions.Calls);

        var pet = _world.Pet!;
        _world.Pet = pet with { Cages = [pet.Cages[0] with { Skills = [new SkillInfo(759, 1, 0, 60000, 0, null)] }] };
        Assert.True(_runner.Submit(Bot, new PetSkillAction(759, "«Прочная шкура»", FakeWorld.PetWid), _world.Wait(0.25).Snapshot()).Sent);
        Assert.Equal(2, _actions.Calls.Count);
    }

    [Fact]
    public void PetOrderTimeoutCountsFromLastPress()
    {
        // Срок 6 с (расстояние не известно) — от третьего нажатия, а не от первого
        _world.SetPet(1);
        _runner.Submit(Bot, new PetAttackAction(1, presses: 3), _world.Snapshot());
        _runner.Update(_world.Wait(0.5).Snapshot());
        _runner.Update(_world.Wait(0.5).Snapshot());

        Assert.Empty(_runner.Update(_world.Wait(5.75).Snapshot()));
        Assert.Equal(ActionStatus.Timeout, Single(_runner.Update(_world.Wait(0.25).Snapshot())).Status);
    }

    [Fact]
    public void PetOrderStopsPressingWhenPetIsRecalled()
    {
        _world.SetPet(1);
        _runner.Submit(Bot, new PetAttackAction(1, presses: 3), _world.Snapshot());
        _world.SetPet(1, summoned: false);

        _runner.Update(_world.Wait(0.25).Snapshot());
        _runner.Update(_world.Wait(0.25).Snapshot());

        Assert.Single(_actions.Calls);
        Assert.True(_runner.IsPending(ActionSlot.PetOrder));
    }

    [Fact]
    public void PetOrderPressesTwoOrThreeTimes()
    {
        var presses = Enumerable.Range(0, 200).Select(_ => new PetAttackAction(1).Presses).Distinct().OrderBy(n => n);
        Assert.Equal([2, 3], presses);
    }

    [Fact]
    public void BodyFreesWhenActionCompletes()
    {
        _world.AddSkill(299);
        _world.TargetWid = _world.AddMob(1, "Волк", 20).Wid;
        _runner.Submit(Bot, new MoveAction(new Position(10, 0, 0)), _world.Snapshot());

        _world.Position = new Position(10, 0, 0);
        Assert.Equal(ActionStatus.Confirmed, Single(_runner.Update(_world.Wait(0.3).Snapshot())).Status);

        Assert.Null(_runner.BodyAction);
        Assert.True(_runner.Submit(Bot, new SkillAction(299, 0, approach: true), _world.Snapshot()).Sent);
    }

    [Fact]
    public void SkillOnCooldownIsNotSent()
    {
        _world.AddSkill(299, cooldownLeftMs: 1500);

        var result = _runner.Submit(Bot, new SkillAction(299, 0, approach: false), _world.Snapshot());

        Assert.Equal(SubmitStatus.Failed, result.Status);
        Assert.Contains("перезарядка", result.Outcome!.Details);
        Assert.Empty(_actions.Calls);
    }

    [Fact]
    public void PotionConfirmedWhenStackShrinks()
    {
        var potion = _world.AddPotion(2, 8618, 25, hp: 80);

        _runner.Submit(Bot, new UseItemAction(potion, ItemUse.Potion), _world.Snapshot());
        _world.Consume(2);
        var outcome = Single(_runner.Update(_world.Wait(0.3).Snapshot()));

        Assert.Equal(ActionStatus.Confirmed, outcome.Status);
        Assert.Contains("25 → 24", outcome.Details);
    }

    [Fact]
    public void PotionNotAcceptedIsRejected()
    {
        var potion = _world.AddPotion(2, 8618, 25, hp: 80);

        _runner.Submit(Bot, new UseItemAction(potion, ItemUse.Potion), _world.Snapshot());
        Assert.Empty(_runner.Update(_world.Wait(0.8).Snapshot()));
        var outcome = Single(_runner.Update(_world.Wait(0.3).Snapshot()));

        Assert.Equal(ActionStatus.Rejected, outcome.Status);
    }

    // Корм подтверждается дольше банки (до 1,3 с) — через секунду ещё ждём
    [Fact]
    public void PetFoodWaitsLongerThanPotion()
    {
        var food = _world.AddPotion(2, 8796, 25, hp: 80);

        _runner.Submit(Bot, new UseItemAction(food, ItemUse.PetFood), _world.Snapshot());
        Assert.Empty(_runner.Update(_world.Wait(1.5).Snapshot()));
        var outcome = Single(_runner.Update(_world.Wait(2).Snapshot()));

        Assert.Equal(ActionStatus.Rejected, outcome.Status);
    }

    [Fact]
    public void LastPotionGoneIsConfirmed()
    {
        var potion = _world.AddPotion(3, 8617, 1, hp: 30);

        _runner.Submit(Bot, new UseItemAction(potion, ItemUse.Potion), _world.Snapshot());
        _world.Bag.Clear();

        Assert.Equal(ActionStatus.Confirmed, Single(_runner.Update(_world.Wait(0.3).Snapshot())).Status);
    }

    [Fact]
    public void PickupConfirmedWhenItemDisappears()
    {
        var coin = new GroundItem(1, 0xC0126480, 3044, GroundItemKind.Money, new Position(6, 0, 0), "Монета");
        _world.Ground.Add(coin);

        _runner.Submit(Bot, new PickupAction(coin), _world.Snapshot());
        Assert.Empty(_runner.Update(_world.Wait(1).Snapshot()));
        _world.Ground.Clear();

        Assert.Equal(ActionStatus.Confirmed, Single(_runner.Update(_world.Wait(1).Snapshot())).Status);
        Assert.Equal(["pickup-approach C0126480"], _actions.Calls);
    }

    [Fact]
    public void PickupGivesUpAfter3sStandingNextToItem()
    {
        var fur = new GroundItem(1, 0xC01040F7, 830, GroundItemKind.Item, new Position(2, 0, 0), "Мех животных");
        _world.Ground.Add(fur);

        _runner.Submit(Bot, new PickupAction(fur), _world.Snapshot());
        Assert.Empty(_runner.Update(_world.Wait(1).Snapshot()));
        Assert.Empty(_runner.Update(_world.Wait(1).Snapshot()));
        Assert.Empty(_runner.Update(_world.Wait(1).Snapshot()));
        var outcome = Single(_runner.Update(_world.Wait(2.5).Snapshot()));

        Assert.Equal(ActionStatus.Rejected, outcome.Status);
        Assert.Contains("не отдаёт", outcome.Details);
    }

    [Fact]
    public void PickupWaitsWhileWalkingToItem()
    {
        var fur = new GroundItem(1, 0xC01040F7, 830, GroundItemKind.Item, new Position(8, 0, 0), "Мех животных");
        _world.Ground.Add(fur);

        _runner.Submit(Bot, new PickupAction(fur), _world.Snapshot());
        Assert.Empty(_runner.Update(_world.Wait(4).Snapshot())); // ещё идём — 8 м
        _world.Position = new Position(6, 0, 0);
        Assert.Empty(_runner.Update(_world.Wait(1).Snapshot())); // подошли
        _world.Ground.Clear();

        Assert.Equal(ActionStatus.Confirmed, Single(_runner.Update(_world.Wait(0.5).Snapshot())).Status);
    }

    [Fact]
    public void ResourceIsNeverPickedUp()
    {
        var ore = new GroundItem(1, 0xC0100AD9, 3089, GroundItemKind.Resource, new Position(5, 0, 0), "Шахта крупного угля");

        Assert.Equal(SubmitStatus.Failed, _runner.Submit(Bot, new PickupAction(ore), _world.Snapshot()).Status);
        Assert.Empty(_actions.Calls);
    }

    [Fact]
    public void SelectTargetConfirmed()
    {
        var mob = _world.AddMob(0x80104298, "Волк", 10);

        _runner.Submit(Bot, new SelectTargetAction(mob), _world.Snapshot());
        _world.TargetWid = mob.Wid;

        Assert.Equal(ActionStatus.Confirmed, Single(_runner.Update(_world.Wait(0.2).Snapshot())).Status);
    }

    [Fact]
    public void AttackDoneOnceSentAndFreesBody()
    {
        // Моб не повернулся и HP не убыло — всё равно сделано: тело свободно на следующем снимке, можно идти
        var mob = _world.AddMob(0x80104298, "Волк", 10, hp: 500);
        _world.TargetWid = mob.Wid;

        Assert.True(_runner.Submit(Bot, new NormalAttackAction(), _world.Snapshot()).Sent);
        Assert.Equal(ActionStatus.Confirmed, Single(_runner.Update(_world.Wait(0.25).Snapshot())).Status);

        Assert.True(_runner.Submit(Bot, new MoveAction(new Position(5, 0, 0)), _world.Snapshot()).Sent);
    }

    [Fact]
    public void AttackSuccessGoesToDetailedLogOnly()
    {
        // Удар раз в секунду — «✓» только в подробный лог, иначе строка на каждый удар
        var log = new List<LogEntry>();
        var runner = new ActionRunner(new GameControl(_actions), new Logger { MinLevel = LogLevel.Debug }.AddSink(new ListSink(log)).For("действия"));
        _world.TargetWid = _world.AddMob(0x80104298, "Волк", 10, hp: 500).Wid;

        runner.Submit(Bot, new NormalAttackAction(), _world.Snapshot());
        runner.Update(_world.Wait(0.25).Snapshot());

        Assert.Single(log, e => e.Message.StartsWith("обычная атака: ✓") && e.Level == LogLevel.Debug);
        Assert.DoesNotContain(log, e => e.Level != LogLevel.Debug);
    }

    [Fact]
    public void MoveConfirmedNearPointAndRejectedWhenStuck()
    {
        var point = new Position(20, 0, 0);
        _runner.Submit(Bot, new MoveAction(point), _world.Snapshot());
        _world.Position = new Position(19, 0, 0);
        Assert.Equal(ActionStatus.Confirmed, Single(_runner.Update(_world.Wait(4).Snapshot())).Status);

        _world.Position = new Position(0, 0, 0); // нас отбросило: бежим, но медленно — не успеваем за время на дорогу
        _runner.Submit(Bot, new MoveAction(point), _world.Snapshot());
        for (var x = 1; x <= 10; x++)
        {
            _world.Position = new Position(x * 0.5f, 0, 0);
            Assert.Empty(_runner.Update(_world.Wait(1).Snapshot()));
        }
        Assert.Equal(ActionStatus.Rejected, Single(_runner.Update(_world.Wait(10).Snapshot())).Status);
    }

    [Fact]
    public void MoveRejectedSoonWhenStandingShortOfPoint()
    {
        // Бег на 25 м (времени на дорогу 15 с), а перс встал в 7 м от точки — отказ через 2.5 с стояния, не через 15
        var point = new Position(25, 0, 0);
        _runner.Submit(Bot, new MoveAction(point), _world.Snapshot());
        _world.Position = new Position(10, 0, 0);
        Assert.Empty(_runner.Update(_world.Wait(2).Snapshot()));
        _world.Position = new Position(18, 0, 0);
        Assert.Empty(_runner.Update(_world.Wait(2).Snapshot()));
        Assert.Empty(_runner.Update(_world.Wait(2).Snapshot()));

        var outcome = Single(_runner.Update(_world.Wait(1).Snapshot()));
        Assert.Equal(ActionStatus.Rejected, outcome.Status);
        Assert.StartsWith("стоим", outcome.Details);
    }

    [Fact]
    public void SummonAndReviveFollowPetState()
    {
        _world.SetPet(1, hpRatio: 0, summoned: false);
        _world.AddSkill(329);

        Assert.Equal(SubmitStatus.Failed, _runner.Submit(Bot, new SummonPetAction(1), _world.Snapshot()).Status); // мёртв

        Assert.True(_runner.Submit(Bot, new RevivePetAction(1, 329), _world.Snapshot()).Sent);
        _world.CastingSkillId = 329;
        Assert.Empty(_runner.Update(_world.Wait(5).Snapshot()));
        // Как в игре: пет ожил на снимке, где каст ещё виден
        _world.SetPet(1, hpRatio: 0.1f, summoned: false);
        Assert.Equal(ActionStatus.Confirmed, Single(_runner.Update(_world.Wait(6.4).Snapshot())).Status);
        _world.CastingSkillId = 0;

        Assert.True(_runner.Submit(Bot, new SummonPetAction(1), _world.Snapshot()).Sent);
        _world.SetPet(1, hpRatio: 0.1f, summoned: true);
        Assert.Equal(ActionStatus.Confirmed, Single(_runner.Update(_world.Wait(3.5).Snapshot())).Status);

        Assert.Equal(["cast 329 0", "summon 1"], _actions.Calls);
    }

    [Fact]
    public void ReviveRejectedSoonWhenCastBroken()
    {
        // Каст сбили на 7-й секунде — отказ через полсекунды, а не через 20 с
        _world.SetPet(1, hpRatio: 0, summoned: false);
        _world.AddSkill(329);
        _runner.Submit(Bot, new RevivePetAction(1, 329), _world.Snapshot());
        _world.CastingSkillId = 329;
        Assert.Empty(_runner.Update(_world.Wait(7).Snapshot()));

        _world.CastingSkillId = 0;
        Assert.Empty(_runner.Update(_world.Wait(0.25).Snapshot()));
        Assert.Empty(_runner.Update(_world.Wait(0.25).Snapshot()));
        var outcome = Single(_runner.Update(_world.Wait(0.25).Snapshot()));

        Assert.Equal(ActionStatus.Rejected, outcome.Status);
        Assert.StartsWith("каст сбили через 7", outcome.Details);
    }

    [Fact]
    public void ReviveCastMissedOnceIsNotBroken()
    {
        // Номер скилла разок не прочитался — каст идёт дальше
        _world.SetPet(1, hpRatio: 0, summoned: false);
        _world.AddSkill(329);
        _runner.Submit(Bot, new RevivePetAction(1, 329), _world.Snapshot());
        _world.CastingSkillId = 329;
        Assert.Empty(_runner.Update(_world.Wait(3).Snapshot()));
        _world.CastingSkillId = 0;
        Assert.Empty(_runner.Update(_world.Wait(0.25).Snapshot()));
        _world.CastingSkillId = 329;

        for (var i = 0; i < 20; i++)
            Assert.Empty(_runner.Update(_world.Wait(0.25).Snapshot()));
    }

    [Fact]
    public void ReviveRejectedWhenCastDidNotStart()
    {
        _world.SetPet(1, hpRatio: 0, summoned: false);
        _world.AddSkill(329);
        _runner.Submit(Bot, new RevivePetAction(1, 329), _world.Snapshot());

        Assert.Empty(_runner.Update(_world.Wait(1.5).Snapshot()));
        var outcome = Single(_runner.Update(_world.Wait(0.5).Snapshot()));

        Assert.Equal(ActionStatus.Rejected, outcome.Status);
        Assert.StartsWith("каст не начался", outcome.Details);
    }

    [Fact]
    public void ReviveWaitsForPetWhenCastIsNotShown()
    {
        // Сервер не показывает, что кастуется: ни «сбили», ни «не начался» не понять — ждём пета весь срок
        _world.CastingSkillId = null;
        _world.SetPet(1, hpRatio: 0, summoned: false);
        _world.AddSkill(329);
        _runner.Submit(Bot, new RevivePetAction(1, 329), _world.Snapshot());

        Assert.Empty(_runner.Update(_world.Wait(15).Snapshot()));
        Assert.Equal(ActionStatus.Timeout, Single(_runner.Update(_world.Wait(5).Snapshot())).Status);
    }

    [Fact]
    public void NoPetMeansPetActionsAreNotSent()
    {
        // Не друид: Pet = null — никаких вызовов, просто «не отправлено»
        Assert.Equal(SubmitStatus.Failed, _runner.Submit(Bot, new SummonPetAction(1), _world.Snapshot()).Status);
        Assert.Equal(SubmitStatus.Failed, _runner.Submit(Bot, new PetAttackAction(1), _world.Snapshot()).Status);
        Assert.Empty(_actions.Calls);
    }

    [Fact]
    public void FailedCallIsReportedAndNotPending()
    {
        _actions.Result = CallResult.Refused("selectTarget: по адресу не те байты");
        var outcomes = new List<ActionOutcome>();
        _runner.Completed += outcomes.Add;

        var result = _runner.Submit(Bot, new SelectTargetAction(_world.AddMob(1, "Волк", 5)), _world.Snapshot());

        Assert.Equal(SubmitStatus.Failed, result.Status);
        Assert.Contains("не те байты", Assert.Single(outcomes).Details);
        Assert.Empty(_runner.Pending);
    }

    [Fact]
    public void ClearForgetsPending()
    {
        _world.AddSkill(299);
        _runner.Submit(Bot, new SkillAction(299, 0, approach: false), _world.Snapshot());

        _runner.Clear();

        Assert.True(_runner.Submit(Bot, new SkillAction(299, 0, approach: false), _world.Snapshot()).Sent);
    }

    private static readonly ActionOwner Other = new("другое поведение");

    [Fact]
    public void OwnPendingInSlotWaitsOtherOwnersEqualIsBusy()
    {
        var wolf = _world.AddMob(0x80104298, "Волк", 20);
        var bear = _world.AddMob(0x80104299, "Медведь", 25);

        Assert.True(_runner.Submit(Bot, new SelectTargetAction(wolf), _world.Snapshot()).Sent);
        Assert.Equal(SubmitStatus.AlreadyPending, _runner.Submit(Bot, new SelectTargetAction(bear), _world.Snapshot()).Status);
        var other = _runner.Submit(Other, new SelectTargetAction(bear), _world.Snapshot());

        Assert.Equal(SubmitStatus.Busy, other.Status);
        Assert.Contains("Волк", other.Busy);
        Assert.Single(_actions.Calls);
    }

    [Fact]
    public void BackgroundMoveGivesWayToOtherOwnersMoveAndHearsWhy()
    {
        // Возврат в центр (фон) бежит — подход к мобу вытесняет его через слот, «отменено» уходит хозяину возврата
        var outcomes = new List<ActionOutcome>();
        _runner.Completed += outcomes.Add;
        var back = new MoveAction(new Position(50, 0, 0)) { Priority = ActionPriority.Background };
        Assert.True(_runner.Submit(Bot, back, _world.Snapshot()).Sent);

        Assert.True(_runner.Submit(Other, new MoveAction(new Position(10, 0, 0)), _world.Snapshot()).Sent);

        var cancelled = Assert.Single(outcomes);
        Assert.Same(back, cancelled.Action);
        Assert.Equal(ActionStatus.Cancelled, cancelled.Status);
        Assert.Same(Bot, cancelled.Action.Owner);
        Assert.Equal(SubmitStatus.Busy, _runner.Submit(Bot, back, _world.Snapshot()).Status); // обратно не вытеснит
    }

    [Fact]
    public void ReplaceTouchesOnlyOwnPending()
    {
        var mine = new MoveAction(new Position(10, 0, 0));
        _runner.Submit(Bot, mine, _world.Snapshot());

        Assert.Equal(SubmitStatus.Busy, _runner.Replace(Other, new MoveAction(new Position(20, 0, 0)), _world.Snapshot()).Status);
        Assert.Equal([mine], _runner.Pending);

        Assert.True(_runner.Replace(Bot, new MoveAction(new Position(30, 0, 0)), _world.Snapshot()).Sent);
        Assert.Equal(2, _actions.Calls.Count);
    }

    [Fact]
    public void UrgentRecallDisplacesOtherOwnersSummon()
    {
        // Призван пет из клетки 1, поведение пета зовёт второго — уход от опасного отзывает: призыв не держит слот
        _world.SetPets(1, new PetInCage(1, 1, 0), new PetInCage(2, 1, 0));
        var outcomes = new List<ActionOutcome>();
        _runner.Completed += outcomes.Add;
        Assert.True(_runner.Submit(Other, new SummonPetAction(2), _world.Snapshot()).Sent);

        Assert.True(_runner.Submit(Bot, new RecallPetAction { Priority = ActionPriority.Urgent }, _world.Snapshot()).Sent);

        Assert.Equal(ActionStatus.Cancelled, Assert.Single(outcomes).Status);
        Assert.Equal(["summon 2", "recall"], _actions.Calls);
    }

    [Fact]
    public void SameThingFromOtherOwnerIsNotPressedTwice()
    {
        // Маршрут взлетает — уход от опасного тоже хочет взлететь: второе нажатие «Полёт» посреди взлёта его бы отменило
        Assert.True(_runner.Submit(Other, new FlyAction(up: true), _world.Snapshot()).Sent);

        var urgent = _runner.Submit(Bot, new FlyAction(up: true) { Priority = ActionPriority.Urgent }, _world.Snapshot());

        Assert.Equal(SubmitStatus.AlreadyPending, urgent.Status);
        Assert.Equal(["fly-toggle"], _actions.Calls);
    }

    [Fact]
    public void CastIsBrokenOnBehalfOfWhoNeedsIt()
    {
        _world.AddSkill(330);
        _world.Casting = true;
        _world.CastingSkillId = 299;

        Assert.Equal(SubmitStatus.Busy, _runner.Submit(Bot, UrgentHeal(), _world.Snapshot()).Status);

        Assert.Same(Bot, Assert.Single(_runner.Pending.OfType<CancelAction>()).Owner);
    }

    /// <summary>Действие, которое нечем проверять (как будущее нажатие клавиши): подтверждено сразу.</summary>
    private sealed class ImmediateAction : GameAction
    {
        public override string Name => "сразу";
        public override ActionSlot Slot => ActionSlot.Attack;
        public override ActionResource Resource => ActionResource.Body;
        public override TimeSpan Timeout => TimeSpan.FromSeconds(5);
        public override CallResult Send(GameControl control, WorldState now) => control.Calls.NormalAttack();
        public override Verdict Check(WorldState start, WorldState now) => Verdict.Confirmed();
    }

    [Fact]
    public void ImmediateConfirmationFreesBodyOnNextSnapshot()
    {
        Assert.True(_runner.Submit(Bot, new ImmediateAction(), _world.Snapshot()).Sent);
        Assert.NotNull(_runner.BodyAction);

        Assert.Equal(ActionStatus.Confirmed, Single(_runner.Update(_world.Wait(0.25).Snapshot())).Status);

        Assert.Null(_runner.BodyAction);
    }

    [Fact]
    public void CallsNeverOverlap()
    {
        // Два потока отправляют действия одновременно — вызовы в игре всё равно идут по одному
        var slow = new SlowActions();
        var runner = new ActionRunner(new GameControl(slow), NullLogger.Instance);
        var snapshot = _world.Snapshot();
        var mobs = Enumerable.Range(1, 20).Select(i => new NpcInfo(0, (uint)i, NpcKind.Mob, NpcState.Standing, 0, default, "м", 0)).ToList();

        Parallel.ForEach(mobs, mob =>
        {
            runner.Submit(Bot, new SelectTargetAction(mob), snapshot);
            runner.Clear();
        });

        Assert.Equal(1, slow.MaxParallel);
    }

    private sealed class SlowActions : IGameActions
    {
        private int _active;
        public int MaxParallel { get; private set; }
        public string Mode => "тест";
        public Capabilities Capabilities => Capabilities.All;

        private CallResult Slow()
        {
            var now = Interlocked.Increment(ref _active);
            MaxParallel = Math.Max(MaxParallel, now);
            Thread.Sleep(5);
            Interlocked.Decrement(ref _active);
            return CallResult.Done;
        }

        public CallResult SelectTarget(uint wid) => Slow();
        public CallResult Unselect() => Slow();
        public CallResult NormalAttack() => Slow();
        public CallResult CastSkill(int skillId, uint targetWid) => Slow();
        public CallResult ApplySkill(int skillId, uint targetWid) => Slow();
        public CallResult PetAttack(uint targetWid) => Slow();
        public CallResult PetSkill(int skillId, uint targetWid) => Slow();
        public CallResult CancelAction() => Slow();
        public CallResult OpenBank() => Slow();
        public CallResult OpenShop() => Slow();
        public CallResult ReviveInTown() => Slow();
        public CallResult ReviveAccept() => Slow();
        public CallResult RepairAll() => Slow();
        public CallResult NpcSell(IReadOnlyList<(InventoryItem Item, int Count)> items) => Slow();
        public CallResult NpcHello(uint wid) => Slow();
        public CallResult NpcDialogClose() => Slow();
        public CallResult NpcDialogChoose(int index) => Slow();
        public CallResult ShopDialogClose() => Slow();
        public CallResult NpcBuy(IReadOnlyList<(uint Tid, int Index, int Count)> goods) => Slow();
        public CallResult OpenSkillDialog() => Slow();
        public CallResult NpcOpenBank() => Slow();
        public CallResult NpcReturnTask(int taskId, int choice = 0) => Slow();
        public CallResult NpcAcceptTask(int taskId) => Slow();
        public CallResult NpcLearnSkill(int skillId) => Slow();
        public CallResult NpcMakeItem(int recipe, int count, int skill = 0) => Slow();
        public CallResult NpcTeleport(int index) => Slow();
        public CallResult TeleportRune(InventoryItem rune, int waypoint) => Slow();
        public CallResult TeamAssist(uint wid) => Slow();
        public CallResult PartyInvite(uint wid) => Slow();
        public CallResult PartyAccept(uint leaderWid, uint inviteId) => Slow();
        public CallResult PartyLeave() => Slow();
        public CallResult PartyLeader(uint wid) => Slow();
        public CallResult PartyLoot(bool free) => Slow();
        public CallResult Meditate(bool sit) => Slow();
        public CallResult EquipItem(int bagSlot, int equipSlot) => Slow();
        public CallResult AddStats(int vitality, int energy, int strength, int agility) => Slow();
        public CallResult Follow(uint wid) => Slow();
        public CallResult PrivateChat(string nick, string text, uint wid = 0) => Slow();
        public CallResult Jump() => Slow();
        public CallResult QuestChecks(IReadOnlyList<int> taskIds) => Slow();
        public CallResult NpcHatchPet(int slot, uint eggTid) => Slow();
        public CallResult TalkTo(uint wid) => Slow();
        public CallResult BagMove(int fromSlot, int toSlot, int count) => Slow();
        public CallResult BankExchange(int bagSlot, int bankSlot) => Slow();
        public CallResult BankPutCount(int bagSlot, int bankSlot, int count) => Slow();
        public CallResult PickupObject(GroundItem item) => Slow();
        public CallResult UseItem(InventoryItem item) => Slow();
        public CallResult SummonPet(int cage) => Slow();
        public CallResult RecallPet() => Slow();
        public CallResult MoveTo(Position point) => Slow();
        public CallResult Gather(GroundItem resource) => Slow();
        public CallResult ToggleFly() => Slow();
        public CallResult FlyTo(Position point) => Slow();
    }

    // ── Поход водителем (DriveAction) ──────────────────────────────────────────

    private (ActionRunner Runner, FakeDriver Driver) WithDriver()
    {
        var driver = new FakeDriver(_actions, _world);
        return (new ActionRunner(new GameControl(_actions, driver: driver), NullLogger.Instance), driver);
    }

    private static DriveAction Trip(float x = 30) => new(new Position(x, 0, 0), new DriveOptions { What = "банкиру" });

    [Fact]
    public void DriveDisplacedBySkill_ReleasedBeforeCast()
    {
        // Иначе шаг водителя пошлёт «бежать» сразу после каста и собьёт его
        var (runner, driver) = WithDriver();
        _world.AddSkill(330);
        var trip = Trip();
        Assert.True(runner.Submit(Bot, trip, _world.Snapshot()).Sent);

        Assert.True(runner.Submit(Bot, UrgentHeal(), _world.Snapshot()).Sent);

        Assert.Equal([$"drive {trip.Goal} — банкиру", "drive отпущен", $"apply 330 {FakeWorld.PetWid:X}"], _actions.Calls);
        Assert.Equal(DriveStatus.Stopped, driver.State.Status);
    }

    [Fact]
    public void DriveForgottenByOwner_Stands()
    {
        var (runner, _) = WithDriver();
        var trip = Trip();
        runner.Submit(Bot, trip, _world.Snapshot());

        runner.Forget(trip);

        Assert.Equal($"drive {_world.Position} стоять", _actions.Calls.Last());
        Assert.Empty(runner.Pending);
    }

    [Fact]
    public void DriveTimeout_Released()
    {
        var (runner, _) = WithDriver();
        var trip = new DriveAction(new Position(30, 0, 0), new DriveOptions { Limit = TimeSpan.FromSeconds(5) });
        runner.Submit(Bot, trip, _world.Snapshot());

        Assert.Empty(runner.Update(_world.Wait(4).Snapshot()));
        Assert.Equal(ActionStatus.Timeout, Single(runner.Update(_world.Wait(1.5).Snapshot())).Status);
        Assert.Equal("drive отпущен", _actions.Calls.Last());
    }

    [Fact]
    public void DriveReplaced_ReleasedAndCleared_Stands()
    {
        // Заменили — новый поход сам скажет, куда; бот остановлен — «стоять», а не лететь дальше к последней точке команды
        var (runner, driver) = WithDriver();
        runner.Submit(Bot, Trip(), _world.Snapshot());
        runner.Replace(Bot, Trip(40), _world.Snapshot());
        Assert.Equal("drive отпущен", _actions.Calls[1]);
        Assert.Equal(2, driver.State.Trip);
        Assert.False(driver.State.Done);

        runner.Clear();
        Assert.Equal($"drive {_world.Position} стоять", _actions.Calls.Last());
        Assert.True(driver.State.Done);
    }

    [Theory]
    [InlineData(DriveStatus.Arrived, ActionStatus.Confirmed)]
    [InlineData(DriveStatus.Failed, ActionStatus.Rejected)]
    [InlineData(DriveStatus.Stopped, ActionStatus.Cancelled)]
    public void DriveOutcomeIsTripOutcome(DriveStatus status, ActionStatus expected)
    {
        var (runner, driver) = WithDriver();
        runner.Submit(Bot, Trip(), _world.Snapshot());
        Assert.Empty(runner.Update(_world.Wait(0.3).Snapshot()));

        driver.Finish(status, "почему");
        var outcome = Single(runner.Update(_world.Wait(0.3).Snapshot()));

        Assert.Equal(expected, outcome.Status);
        Assert.Equal("почему", outcome.Details);
    }

    [Fact]
    public void DriveCancelledWhenDriverTookOtherTrip_AndDoesNotMoveItsGoal()
    {
        var (runner, driver) = WithDriver();
        var trip = Trip();
        runner.Submit(Bot, trip, _world.Snapshot());
        driver.Go(new Position(0, 0, 50));     // поход начал кто-то другой (агент)

        trip.MoveGoal(new Position(35, 0, 0));
        Assert.Equal(50, driver.State.Goal.Y);
        Assert.Equal(ActionStatus.Cancelled, Single(runner.Update(_world.Wait(0.3).Snapshot())).Status);
    }

    [Fact]
    public void DriveTeleportArrives_AndWithoutDriverNotSent()
    {
        var (runner, driver) = WithDriver();
        driver.Teleport = true;
        runner.Submit(Bot, Trip(), _world.Snapshot());
        Assert.Equal(ActionStatus.Confirmed, Single(runner.Update(_world.Wait(0.3).Snapshot())).Status);
        Assert.Equal(30, _world.Position.X);

        var refused = _runner.Submit(Bot, Trip(), _world.Snapshot());
        Assert.Equal(SubmitStatus.Failed, refused.Status);
        Assert.Equal("водителя нет", refused.Outcome!.Details);
    }
}
