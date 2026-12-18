using System.Linq;
using Notes.Core.Actions;
using Notes.Core.World;
using Notes.Tests.Fakes;
using Xunit;

namespace Notes.Tests.Actions;

/// <summary>Команды пати: что отправляется, когда действие считается сделанным и когда его не шлют.</summary>
public class PartyActionsTests
{
    private const uint Leader = 0xAA, Mate = 0xBB;
    private readonly FakeWorld _world = new();
    private readonly FakeActions _calls = new();

    private PartyInfo Party(uint leader) => new(leader, [new PartyMember(Leader, "А", 1, 1, 1, 1, 1, null), new PartyMember(Mate, "Б", 1, 1, 1, 1, 1, null)]);

    [Fact]
    public void InviteSendsAndIsDoneAtOnce()
    {
        var invite = new PartyInviteAction(Mate, "Б");
        var start = _world.Snapshot();

        Assert.True(invite.Send(new GameControl(_calls), start).Ok);

        Assert.Equal(["party-invite BB"], _calls.Calls);
        Assert.Equal(Verdict.Confirmed(), invite.Check(start, start));
    }

    [Fact]
    public void AcceptIsDoneWhenInPartyOfThatLeader()
    {
        var accept = new PartyAcceptAction(Leader, 7, "А");
        var start = _world.Snapshot();
        Assert.Null(accept.Precondition(start));

        Assert.True(accept.Send(new GameControl(_calls), start).Ok);
        Assert.Equal(["party-accept AA 7"], _calls.Calls);
        Assert.Equal(Verdict.Pending, accept.Check(start, start));

        _world.Party = Party(Mate);
        Assert.Equal(Verdict.Pending, accept.Check(start, _world.Snapshot()));

        _world.Party = Party(Leader);
        Assert.Equal(Verdict.Confirmed(), accept.Check(start, _world.Snapshot()));
    }

    [Fact]
    public void AcceptIsNotSentFromParty()
    {
        _world.Party = Party(Leader);

        Assert.NotNull(new PartyAcceptAction(Mate, 1, "Б").Precondition(_world.Snapshot()));
    }

    [Fact]
    public void LeaveNeedsPartyAndIsDoneWhenItIsGone()
    {
        var leave = new PartyLeaveAction();
        Assert.NotNull(leave.Precondition(_world.Snapshot()));

        _world.Party = Party(Leader);
        var start = _world.Snapshot();
        Assert.Null(leave.Precondition(start));
        Assert.True(leave.Send(new GameControl(_calls), start).Ok);
        Assert.Equal(["party-leave"], _calls.Calls);
        Assert.Equal(Verdict.Pending, leave.Check(start, start));

        _world.Party = PartyInfo.None;
        Assert.Equal(Verdict.Confirmed(), leave.Check(start, _world.Snapshot()));
    }

    [Theory]
    [InlineData(true, "party-loot free")]
    [InlineData(false, "party-loot random")]
    public void LootSendsModeOutsideParty(bool free, string call)
    {
        var loot = new PartyLootAction(free);
        var start = _world.Snapshot();
        Assert.Null(loot.Precondition(start));

        Assert.True(loot.Send(new GameControl(_calls), start).Ok);

        Assert.Equal([call], _calls.Calls);
        Assert.Equal(Verdict.Confirmed(), loot.Check(start, start));
        _world.Party = Party(Leader);
        Assert.NotNull(loot.Precondition(_world.Snapshot()));
    }

    [Fact]
    public void LeaderNeedsToBeThePartyLeaderAndIsDoneWhenTheHeirLeads()
    {
        var give = new PartyLeaderAction(Mate, "Б");
        Assert.NotNull(give.Precondition(_world.Snapshot()));

        // Лидер — сам персонаж (его WID — Host.Wid снимка)
        var me = _world.Snapshot().Host.Wid;
        _world.Party = new PartyInfo(me, [new PartyMember(me, "А", 1, 1, 1, 1, 1, null), new PartyMember(Mate, "Б", 1, 1, 1, 1, 1, null)]);
        var start = _world.Snapshot();
        Assert.Null(give.Precondition(start));
        Assert.True(give.Send(new GameControl(_calls), start).Ok);
        Assert.Equal(["party-leader BB"], _calls.Calls);
        Assert.Equal(Verdict.Pending, give.Check(start, start));

        _world.Party = Party(Mate);
        Assert.Equal(Verdict.Confirmed(), give.Check(start, _world.Snapshot()));
        // Не лидер — лидерство не передать
        Assert.NotNull(give.Precondition(_world.Snapshot()));
    }

    [Fact]
    public void AllPartyCommandsShareOneSlot()
        => Assert.Single(new GameAction[] { new PartyInviteAction(1, "а"), new PartyAcceptAction(1, 1, "а"), new PartyLeaveAction(), new PartyLootAction(true), new PartyLeaderAction(2, "б") }
            .Select(a => a.Key).Distinct());
}
