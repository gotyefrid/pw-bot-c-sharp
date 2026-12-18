using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.Brain;
using Notes.Core.Logging;
using Notes.Core.Profiles;
using Notes.Core.Settings;
using Notes.Core.World;
using Notes.Tests.Fakes;
using Xunit;

namespace Notes.Tests.Brain;

/// <summary>Бой «только защиты» по заявкам доски (<see cref="FightState.Orders"/>): кого берёт, когда бросает, что важнее.</summary>
public class FightOrderCombatTests
{
    private const uint WolfWid = 0x80000001, BoarWid = 0x80000002, BossWid = 0x80000003;

    private readonly FakeWorld _world = new();
    private readonly FakeActions _actions = new();
    private readonly BotSettings _settings = new();
    private readonly List<LogEntry> _log = [];
    private readonly Asker _own = new("задания"), _together = new("ассист");
    private readonly BrainContext _context;
    private readonly IBotRunner _brain;

    private sealed class ListSink(List<LogEntry> entries) : ILogSink
    {
        public void Write(LogEntry entry) => entries.Add(entry);
    }

    // Просит бой убить моба: заявки ставит и снимает тест напрямую, как делали бы проситель
    private sealed class Asker(string name) : IBehavior
    {
        public string Name => name;
        public string? Status => null;
        public bool Tick(BrainContext c) => false;
        public void OnOutcome(BrainContext c, ActionOutcome outcome) { }
        public void Reset() { }
    }

    public FightOrderCombatTests()
    {
        _settings.Combat.UseSword = true;
        _settings.Potions.MpPercent = 0;
        _world.AddMob(WolfWid, "Волк", 5);
        _world.AddMob(BoarWid, "Кабан", 8);

        var driver = new FakeDriver(_actions, _world);
        var runner = new ActionRunner(new GameControl(_actions, driver: driver), NullLogger.Instance);
        _context = new BrainContext(runner, new ClassSkills(), new Logger { MinLevel = LogLevel.Debug }.AddSink(new ListSink(_log)).For("мозг"), new Random(1))
            { Settings = _settings.Clone(), Land = FakeLand.Flat() };
        var combat = new CombatBehavior(defendOnly: true);
        _brain = new BotBrain(_context, [_own, _together, combat], combat);
    }

    private FightOrders Orders => _context.Fight.Orders;

    private void Tick(double seconds = 0.25) => _brain.Tick(_world.Wait(seconds).Snapshot());

    private void Ask(Asker who, uint wid, FightRank rank) => Orders.Ask(new FightOrder(who, wid, rank));

    // Бой выбрал цель — игра приняла выбор
    private void Select(uint wid)
    {
        for (var i = 0; i < 3 && !_actions.Calls.Contains($"select {wid:X}"); i++)
            Tick();
        Assert.Contains($"select {wid:X}", _actions.Calls);
        _world.TargetWid = wid;
        _actions.Calls.Clear();
    }

    [Fact]
    public void NoOrders_NothingToFight()
    {
        Tick();
        Tick();

        Assert.Empty(_actions.Calls);
    }

    [Fact]
    public void Order_FightStartsAndLogsWhoAsked()
    {
        Ask(_own, WolfWid, FightRank.Own);

        Select(WolfWid);
        Tick();

        Assert.Contains(_log, e => e.Message.Contains("Волк") && e.Message.Contains("просят: задания"));
    }

    [Fact]
    public void Aggressor_BeatenBeforeAnyOrder()
    {
        Ask(_together, WolfWid, FightRank.Together);
        _world.AddMob(BossWid, "Босс", 12, targetWid: FakeWorld.HostWid);

        Tick();

        Assert.Equal([$"select {BossWid:X}"], _actions.Calls);
    }

    [Fact]
    public void TwoOrders_MoreImportantFirst_ThenTheOtherWhenWithdrawn()
    {
        Ask(_own, WolfWid, FightRank.Own);
        Ask(_together, BoarWid, FightRank.Together);

        Select(BoarWid);
        Tick();
        Assert.DoesNotContain($"select {WolfWid:X}", _actions.Calls);

        // Важную сняли — бой бросает кабана (он не бьёт нас) и берёт волка
        Orders.Withdraw(_together);
        Tick();
        Assert.Contains("unselect", _actions.Calls);
        _world.TargetWid = 0;
        _actions.Calls.Clear();

        Select(WolfWid);
    }

    [Fact]
    public void MoreImportantAppearsMidFight_NotAttackingUs_SwitchesToIt()
    {
        Ask(_own, WolfWid, FightRank.Own);
        Select(WolfWid);
        Tick();
        _actions.Calls.Clear();

        Ask(_together, BoarWid, FightRank.Together);
        Tick();

        Assert.Contains("unselect", _actions.Calls);
        Assert.Contains(_log, e => e.Message.Contains("больше не нужен"));
        _world.TargetWid = 0;
        _actions.Calls.Clear();
        Select(BoarWid);
    }

    [Fact]
    public void MoreImportantAppearsMidFight_MobHitsUs_FightContinues()
    {
        Ask(_own, WolfWid, FightRank.Own);
        Select(WolfWid);
        _world.Replace(_world.Npcs.Single(n => n.Wid == WolfWid), m => m with { TargetWid = FakeWorld.HostWid, State = NpcState.Attacking });

        Ask(_together, BoarWid, FightRank.Together);
        Tick();
        Tick();

        Assert.DoesNotContain("unselect", _actions.Calls);
        Assert.Equal(WolfWid, _context.Fight.Mob);
    }

    [Fact]
    public void OrderWithdrawnMidFight_FightDroppedAndTargetCleared()
    {
        Ask(_own, WolfWid, FightRank.Own);
        Select(WolfWid);
        Tick();

        Orders.Withdraw(_own);
        Tick();

        Assert.Contains("unselect", _actions.Calls);
        Assert.False(_context.Fight.Busy);
    }

    // Тот же хозяин заменил заявку на другого моба посреди боя — бой бросает старого (он не бьёт нас) и берёт нового
    [Fact]
    public void SameOwnerReplacesOrderMidFight_SwitchesToNewMob()
    {
        Ask(_own, WolfWid, FightRank.Own);
        Select(WolfWid);
        Tick();
        _actions.Calls.Clear();

        Ask(_own, BoarWid, FightRank.Own);
        Tick();

        Assert.Contains("unselect", _actions.Calls);
        _world.TargetWid = 0;
        _actions.Calls.Clear();
        Select(BoarWid);
    }

    [Fact]
    public void SameRank_FightInProgressIsNotInterrupted()
    {
        Ask(_own, WolfWid, FightRank.Own);
        Select(WolfWid);
        Tick();

        // Вторая заявка той же важности — бой с волком не бросается
        Ask(_together, BoarWid, FightRank.Own);
        Tick();

        Assert.DoesNotContain("unselect", _actions.Calls);
        Assert.Equal(WolfWid, _context.Fight.Mob);
    }

    [Fact]
    public void MobOfOrderDead_NextOrderTaken_OrderStaysOnBoard()
    {
        Ask(_together, WolfWid, FightRank.Together);
        Ask(_own, BoarWid, FightRank.Own);
        _world.Replace(_world.Npcs.Single(n => n.Wid == WolfWid), m => m with { State = NpcState.Dead });

        Select(BoarWid);

        // Заявка на убитого остаётся, пока хозяин её не снимет
        Assert.NotNull(Orders.Of(_together));
    }

    [Fact]
    public void MobOutOfSight_NextOrderTaken()
    {
        Ask(_together, BossWid, FightRank.Together);
        Ask(_own, WolfWid, FightRank.Own);

        Select(WolfWid);
    }

    // ── Предел погони ────────────────────────────────────────────────────────

    // Заявка с пределом: от точки (0, 0, 0) не дальше radius метров — как скажет проситель
    private void AskLeashed(Asker who, uint wid, float radius, FightRank rank = FightRank.Own)
        => Orders.Ask(new FightOrder(who, wid, rank, Anchor: new Position(0, 0, 0), Radius: radius));

    private void MoveMob(uint wid, Position to) => _world.Replace(_world.Npcs.Single(n => n.Wid == wid), m => m with { Position = to });

    [Fact]
    public void Leash_MobOutsideIsNotTaken_ThenTakenWhenBack()
    {
        // Кабан в 8 м, предел 6 м
        AskLeashed(_own, BoarWid, 6);
        for (var i = 0; i < 4; i++)
            Tick();
        Assert.Empty(_actions.Calls);

        MoveMob(BoarWid, new Position(5, 0, 0));
        Select(BoarWid);
    }

    [Fact]
    public void Leash_MobOutsideSkippedForNextOrder()
    {
        AskLeashed(_together, BoarWid, 6, FightRank.Together);
        AskLeashed(_own, WolfWid, 6);

        Select(WolfWid);
    }

    [Fact]
    public void Leash_MobRunsOffNotHittingUs_ReleasedAndTargetCleared_TakenAgainWhenBack()
    {
        AskLeashed(_own, WolfWid, 6);
        Select(WolfWid);
        Tick();
        _actions.Calls.Clear();

        // Запас 5 м: в 10 м (6 + 5 = 11) ещё бьём
        MoveMob(WolfWid, new Position(10, 0, 0));
        Tick();
        Assert.DoesNotContain("unselect", _actions.Calls);
        Assert.True(_context.Fight.Busy);

        MoveMob(WolfWid, new Position(12, 0, 0));
        Tick();
        Assert.Contains("unselect", _actions.Calls);
        Assert.False(_context.Fight.Busy);
        Assert.Contains(_log, e => e.Message.Contains("ушёл за предел") && e.Message.Contains("не гонюсь"));
        // Заявка остаётся: снимает её только хозяин
        Assert.NotNull(Orders.Of(_own));

        // В зоне запаса (6–11 м) заново не берём, вернулся в радиус — берём
        _world.TargetWid = 0;
        _actions.Calls.Clear();
        MoveMob(WolfWid, new Position(9, 0, 0));
        for (var i = 0; i < 3; i++)
            Tick();
        Assert.Empty(_actions.Calls);

        MoveMob(WolfWid, new Position(5, 0, 0));
        Select(WolfWid);
    }

    [Fact]
    public void Leash_MobHitsUs_ChasedAnywhere()
    {
        AskLeashed(_own, WolfWid, 6);
        Select(WolfWid);
        _world.Replace(_world.Npcs.Single(n => n.Wid == WolfWid), m => m with { TargetWid = FakeWorld.HostWid, State = NpcState.Attacking });

        MoveMob(WolfWid, new Position(40, 0, 0));
        Tick();
        Tick();

        Assert.DoesNotContain("unselect", _actions.Calls);
        Assert.Equal(WolfWid, _context.Fight.Mob);
    }

    [Fact]
    public void Leash_NoAnchor_ChasedAnyDistanceAsBefore()
    {
        Ask(_own, WolfWid, FightRank.Own);
        Select(WolfWid);

        MoveMob(WolfWid, new Position(60, 0, 0));
        Tick();
        Tick();

        Assert.DoesNotContain("unselect", _actions.Calls);
        Assert.Equal(WolfWid, _context.Fight.Mob);
    }

    [Fact]
    public void Leash_CountsHeight_MobOnCliffAbovePlaneCircleIsOutside()
    {
        // По плоскости волк в 5 м, но он этажом выше (40 м): с высотой это 40 м — вне предела 20 м
        MoveMob(WolfWid, new Position(5, 40, 0));
        AskLeashed(_own, WolfWid, 20);
        for (var i = 0; i < 4; i++)
            Tick();

        Assert.Empty(_actions.Calls);
    }
}
