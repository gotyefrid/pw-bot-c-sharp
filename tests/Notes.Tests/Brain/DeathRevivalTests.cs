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

/// <summary>
/// Смерть в заданиях группой (этап 4б): прежде «Ближнего города» — дать лекарю пати воскресить. Воскрешают — принять и встать на
/// месте; кто-то берётся — ждать «Ждать воскрешения» группы; некому 3 с, он пропал или время вышло — город.
/// </summary>
public class DeathRevivalTests
{
    private const int Prayer = 18;
    private const uint PriestWid = 0x200;

    private readonly FakeWorld _world = new() { Name = "Гамма", Wid = 0x300, Position = new Position(50, 0, 0) };
    private readonly FakeActions _actions = new();
    private readonly LeaderBoard _leaders = new();
    private readonly List<LogEntry> _log = [];
    private TimeSpan _wait = TimeSpan.FromSeconds(60);
    private bool _inGroup = true;
    private string? _stop;
    private IBotRunner? _brain;

    private sealed class ListSink(List<LogEntry> entries) : ILogSink
    {
        public void Write(LogEntry entry) => entries.Add(entry);
    }

    private IBotRunner Brain
    {
        get
        {
            if (_brain is not null)
                return _brain;
            var context = new BrainContext(new ActionRunner(new GameControl(_actions), NullLogger.Instance), new ClassSkills { Revive = [Prayer] },
                new Logger { MinLevel = LogLevel.Debug }.AddSink(new ListSink(_log)).For("мозг"), new Random(1)) { Settings = new BotSettings() };
            var afterDeath = new DeathReturnBehavior(reviveOnly: _ => _inGroup, revival: new Revival(_leaders, _ => _wait));
            _brain = new BotBrain(context, [afterDeath], afterDeath);
            _brain.StopRequested += reason => _stop = reason;
            return _brain;
        }
    }

    // Жрец в пати и на табло окна: живой, скилл воскрешения выучен, рядом
    private void PriestNear(bool alive = true, float distance = 20)
    {
        _world.Party = new PartyInfo(_world.Wid, [new PartyMember(_world.Wid, "", 10, 0, 500, 0, 500, null),
            new PartyMember(PriestWid, "Бета", 10, 400, 500, 300, 500, new Position(50 + distance, 0, 0))]);
        var priest = new FakeWorld { Name = "Бета", Wid = PriestWid, Position = new Position(50 + distance, 0, 0), Hp = alive ? 400 : 0 };
        priest.Wait((_world.Time - priest.Time).TotalSeconds);
        priest.AddSkill(Prayer);
        _leaders.Publish(priest.Snapshot());
    }

    private void Tick(double seconds = 0.5) => Brain.Tick(_world.Wait(seconds).Snapshot());

    private void Die()
    {
        Tick();
        _world.Hp = 0;
    }

    private bool Logged(string text) => _log.Any(e => e.Message.Contains(text));

    [Fact]
    public void Offer_IsAccepted_RevivedOnSpot_BotGoesOn()
    {
        Die();
        _leaders.PromiseRevive("Бета", "Гамма", _world.Time);
        Tick();
        Tick();
        Assert.Contains("жду воскрешения от Бета", Brain.Status);

        _world.ReviveOffered = true;
        Tick();
        Assert.Equal(["revive-accept"], _actions.Calls);

        (_world.Hp, _world.ReviveOffered) = (100, false);
        for (var i = 0; i < 8; i++)
            Tick();

        Assert.DoesNotContain("revive-town", _actions.Calls);
        Assert.True(Logged("Воскрешён на месте"));
        Assert.True(Logged("Воскрешён на месте — дальше ведут задания"));
        Assert.Null(_stop);
    }

    [Fact]
    public void Promise_Waits_NoTown_UntilTimeIsOut()
    {
        _wait = TimeSpan.FromSeconds(20);
        Die();
        for (var i = 0; i < 30; i++)
        {
            _leaders.PromiseRevive("Бета", "Гамма", _world.Time);
            Tick();
        }
        Assert.DoesNotContain("revive-town", _actions.Calls);

        for (var i = 0; i < 12; i++)
        {
            _leaders.PromiseRevive("Бета", "Гамма", _world.Time);
            Tick();
        }
        Assert.Contains("revive-town", _actions.Calls);
        Assert.True(Logged("Бета не воскресил за 20 с — встаю в ближнем городе"));
    }

    [Fact]
    public void PromiseGone_GoesToTown()
    {
        Die();
        for (var i = 0; i < 4; i++)
        {
            _leaders.PromiseRevive("Бета", "Гамма", _world.Time);
            Tick();
        }
        Assert.DoesNotContain("revive-town", _actions.Calls);

        // Лекарь погиб или ушёл: обещание прожило свои 5 с и пропало
        for (var i = 0; i < 14; i++)
            Tick();

        Assert.Contains("revive-town", _actions.Calls);
        Assert.True(Logged("Бета больше не воскрешает — встаю в ближнем городе"));
    }

    [Fact]
    public void NoReviver_TownAfterThreeSeconds()
    {
        Die();
        Tick();
        Tick();
        Assert.DoesNotContain("revive-town", _actions.Calls);
        Assert.Equal("смотрю, воскресит ли кто", Brain.Status);

        for (var i = 0; i < 6; i++)
            Tick();

        Assert.Contains("revive-town", _actions.Calls);
        Assert.True(Logged("Воскресить некому — встаю в ближнем городе"));
    }

    // Обещания нет, но рядом живой жрец своей пати с воскрешением (его бот стоит — жрецом воскрешает игрок): ждём его
    [Fact]
    public void PriestNearWithoutPromise_IsWaited_DeadOrFarPriestIsNot()
    {
        Die();
        for (var i = 0; i < 10; i++)
        {
            PriestNear();
            Tick();
        }
        Assert.DoesNotContain("revive-town", _actions.Calls);
        Assert.Contains("жду воскрешения от Бета", Brain.Status);

        for (var i = 0; i < 10; i++)
        {
            PriestNear(distance: Revival.Range + 10);
            Tick();
        }
        Assert.Contains("revive-town", _actions.Calls);
    }

    [Theory]
    [InlineData(false, 60)]
    [InlineData(true, 0)]
    public void NotAllowedOrZeroWait_TownAsBefore(bool inGroup, int seconds)
    {
        (_inGroup, _wait) = (inGroup, TimeSpan.FromSeconds(seconds));
        Die();
        _leaders.PromiseRevive("Бета", "Гамма", _world.Time);
        _world.ReviveOffered = true;
        for (var i = 0; i < 6; i++)
            Tick();

        Assert.DoesNotContain("revive-accept", _actions.Calls);
        if (inGroup)
            Assert.Contains("revive-town", _actions.Calls);
        else
            Assert.NotNull(_stop);
    }
}
