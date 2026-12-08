using Notes.Core.Actions;
using Notes.Tests.Fakes;
using Xunit;

namespace Notes.Tests.Actions;

/// <summary>Закрыть окно «Умения»: только открытое (та же функция игры прячет его), сделано — окно скрыто.</summary>
public class CloseSkillDialogTests
{
    private readonly FakeWorld _world = new() { SkillDialogOpen = true };

    [Fact]
    public void Not_sent_when_closed_or_not_found()
    {
        Assert.Null(new CloseSkillDialogAction().Precondition(_world.Snapshot()));

        _world.SkillDialogOpen = false;
        Assert.Equal("окно умений уже закрыто", new CloseSkillDialogAction().Precondition(_world.Snapshot()));

        _world.SkillDialogOpen = null;
        Assert.Equal("окно умений на этом сервере не найдено", new CloseSkillDialogAction().Precondition(_world.Snapshot()));
    }

    [Fact]
    public void Done_when_window_hidden()
    {
        var close = new CloseSkillDialogAction();
        var start = _world.Snapshot();
        Assert.Equal(VerdictKind.Pending, close.Check(start, _world.Snapshot()).Kind);

        _world.SkillDialogOpen = false;
        Assert.Equal(VerdictKind.Confirmed, close.Check(start, _world.Snapshot()).Kind);
    }
}
