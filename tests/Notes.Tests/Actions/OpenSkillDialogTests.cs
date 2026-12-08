using Notes.Core.Actions;
using Notes.Tests.Fakes;
using Xunit;

namespace Notes.Tests.Actions;

/// <summary>Открыть окно «Умения»: только закрытое (открытое та же функция игры прячет), сделано — окно показано.</summary>
public class OpenSkillDialogTests
{
    private readonly FakeWorld _world = new() { SkillDialogOpen = false };
    private readonly FakeActions _calls = new();

    [Fact]
    public void Sends_when_window_closed()
    {
        var open = new OpenSkillDialogAction();

        Assert.Null(open.Precondition(_world.Snapshot()));
        Assert.True(open.Send(new GameControl(_calls), _world.Snapshot()).Ok);
        Assert.Equal(["skills-open"], _calls.Calls);
    }

    [Fact]
    public void Not_sent_when_open_or_not_found()
    {
        _world.SkillDialogOpen = true;
        Assert.Equal("окно умений уже открыто", new OpenSkillDialogAction().Precondition(_world.Snapshot()));

        _world.SkillDialogOpen = null;
        Assert.Equal("окно умений на этом сервере не найдено", new OpenSkillDialogAction().Precondition(_world.Snapshot()));
    }

    [Fact]
    public void Done_when_window_shown()
    {
        var open = new OpenSkillDialogAction();
        var start = _world.Snapshot();
        Assert.Equal(VerdictKind.Pending, open.Check(start, _world.Snapshot()).Kind);

        _world.SkillDialogOpen = true;

        Assert.Equal(VerdictKind.Confirmed, open.Check(start, _world.Snapshot()).Kind);
        Assert.Equal(ActionStatus.Rejected, open.TimeoutStatus);
    }
}
