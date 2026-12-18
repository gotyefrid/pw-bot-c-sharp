using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.Brain;
using Notes.Core.Brain.Follow;
using Notes.Core.Logging;
using Notes.Core.Profiles;
using Notes.Core.Settings;
using Notes.Core.World;
using Notes.Tests.Fakes;
using Xunit;

namespace Notes.Tests.Brain;

/// <summary>«Задания за главным» и заявки на бой: заявка на своего моба стоит всегда, но «попросили» — только когда ассист не важнее.</summary>
public class FollowQuestOrderTests
{
    private const uint LeaderWid = 0x0015B000;
    private const uint Giver = 3518;
    private const int Task = 1204;

    private readonly FakeWorld _me = new() { Name = "Помощник", Quests = [], QuestCandidates = [] };
    private readonly FakeWorld _leader = new() { Name = "Главный", Wid = LeaderWid, Quests = [] };
    private readonly LeaderBoard _board = new();
    private readonly List<LogEntry> _log = [];
    private readonly FollowQuestBehavior _quests;
    private readonly Stub _assist = new();
    private readonly BrainContext _context;
    private readonly IBotRunner _brain;

    private sealed class ListSink(List<LogEntry> entries) : ILogSink
    {
        public void Write(LogEntry entry) => entries.Add(entry);
    }

    private sealed class Stub : IBehavior
    {
        public string Name => "ассист";
        public string? Status => null;
        public bool Tick(BrainContext c) => false;
        public void OnOutcome(BrainContext c, ActionOutcome outcome) { }
        public void Reset() { }
    }

    private static QuestInfo Quest(int done) => new(Task, "Мотыльки", 0, QuestGoals.Kill, Giver, [new QuestTarget(1000, 10, done)], []);

    public FollowQuestOrderTests()
    {
        var settings = new BotSettings { Mode = BotMode.Follow };
        settings.Follow.Leader = "Главный";
        var actions = new FakeActions();
        var runner = new ActionRunner(new GameControl(actions, driver: new FakeDriver(actions, _me)), NullLogger.Instance);
        _context = new BrainContext(runner, new ClassSkills(), new Logger { MinLevel = LogLevel.Debug }.AddSink(new ListSink(_log)).For("мозг"), new Random(1))
            { Settings = settings.Clone(), Land = FakeLand.Flat() };
        _quests = new FollowQuestBehavior(_board);
        _brain = new BotBrain(_context, [_quests], _quests);

        // Главный сдал задание, у нас оно не выполнено; моб цели рядом
        _me.Quests = [Quest(3)];
        _leader.Quests = [Quest(10)];
        Tick();
        _leader.Quests = [];
        _me.Npcs.Add(new NpcInfo(0x80200002, 0x80200002, NpcKind.Mob, NpcState.Standing, 0, new Position(10, 0, 0), "Мотылёк", 0) { Tid = 1000 });
    }

    private void Tick()
    {
        _leader.Wait(0.25);
        _board.Publish(_leader.Snapshot());
        _brain.Tick(_me.Wait(0.25).Snapshot());
    }

    private bool Hunting => _log.Any(e => e.Message.Contains("добиваю Мотылёк"));

    [Fact]
    public void NoOneAhead_AsksForMyMob()
    {
        Tick();

        Assert.Equal(0x80200002u, _context.Fight.Orders.Of(_quests)?.Wid);
        Assert.Equal(FightRank.Own, _context.Fight.Orders.Of(_quests)!.Rank);
        Assert.True(Hunting);
    }

    [Fact]
    public void AssistAhead_OrderStandsButNotAnswered_ThenAnsweredWhenAssistEnds()
    {
        _context.Fight.Orders.Ask(new FightOrder(_assist, 0x80200009, FightRank.Together));

        Tick();
        Tick();
        // Заявка на своего моба стоит (ассист кончится — бой возьмёт её сразу), но «добиваю» не заявлено: ход идёт к заданиям главного
        Assert.Equal(0x80200002u, _context.Fight.Orders.Of(_quests)?.Wid);
        Assert.False(Hunting);

        _context.Fight.Orders.Withdraw(_assist);
        Tick();
        Assert.True(Hunting);
    }

    [Fact]
    public void NoMobNearby_OrderWithdrawn()
    {
        Tick();
        Assert.NotNull(_context.Fight.Orders.Of(_quests));

        _me.Npcs.Clear();
        Tick();

        Assert.Null(_context.Fight.Orders.Of(_quests));
    }

    [Fact]
    public void QuestDone_OrderWithdrawn()
    {
        Tick();
        Assert.NotNull(_context.Fight.Orders.Of(_quests));

        _me.Quests = [Quest(10)];
        Tick();

        Assert.Null(_context.Fight.Orders.Of(_quests));
    }

    [Fact]
    public void FollowQuestsTurnedOff_OrderWithdrawn()
    {
        Tick();
        Assert.NotNull(_context.Fight.Orders.Of(_quests));

        var settings = _context.Settings.Clone();
        settings.Follow.Quests = false;
        _brain.UpdateSettings(settings);
        Tick();

        Assert.Null(_context.Fight.Orders.Of(_quests));
    }

    [Fact]
    public void LeaderGone_OrderWithdrawn()
    {
        Tick();
        Assert.NotNull(_context.Fight.Orders.Of(_quests));

        // Снимок главного пропал с табло (устарел): главного нет
        _leader.Wait(60);
        _brain.Tick(_me.Wait(60).Snapshot());

        Assert.Null(_context.Fight.Orders.Of(_quests));
    }
}
