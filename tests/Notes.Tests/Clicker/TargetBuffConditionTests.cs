using Notes.Core.Clicker;
using Notes.Tests.Fakes;
using Xunit;

namespace Notes.Tests.Clicker;

/// <summary>Условие «Баф/дебаф у цели»: нет его или есть; бафы цели неизвестны — не выполнено ни то, ни другое.</summary>
public class TargetBuffConditionTests
{
    private readonly FakeWorld _world = new();

    private string? Check(BuffOnTarget @is, int buff = 17)
        => new TargetBuffCondition { Buff = buff, BuffName = "Кровотечение", Is = @is }.Check(ClickerScript.Context(_world.Snapshot()));

    private void Target(params int[] buffs)
    {
        var mob = _world.AddMob(0x80104298, "Призрак", 10);
        _world.TargetWid = mob.Wid;
        _world.TargetBuffs = [.. buffs];
    }

    [Fact]
    public void MissingBuff()
    {
        // Дебаф спал — выполнено «нет»
        Target(18);

        Assert.Equal("у цели Призрак нет «Кровотечение»", Check(BuffOnTarget.Missing));
        Assert.Null(Check(BuffOnTarget.Present));
    }

    [Fact]
    public void PresentBuff()
    {
        Target(18, 17);

        Assert.Equal("у цели Призрак есть «Кровотечение»", Check(BuffOnTarget.Present));
        Assert.Null(Check(BuffOnTarget.Missing));
    }

    [Fact]
    public void UnknownBuffsAreNotMet()
    {
        // Цели нет или в цели игрок — бафов не знаем
        Assert.Null(Check(BuffOnTarget.Missing));
        Assert.Null(Check(BuffOnTarget.Present));
    }

    [Fact]
    public void NotChosenIsNotMet()
    {
        Target();

        Assert.Null(Check(BuffOnTarget.Missing, buff: 0));
    }

    [Fact]
    public void NewConditionIsMissing() => Assert.Equal(BuffOnTarget.Missing, new TargetBuffCondition().Is);

    [Fact]
    public void FileKeepsBuff()
    {
        var read = ClickerScript.RoundTrip(new TargetBuffCondition { Buff = 17, BuffName = "Кровотечение", Is = BuffOnTarget.Present });

        Assert.Equal((17, "Кровотечение", BuffOnTarget.Present), (read.Buff, read.BuffName, read.Is));
    }

    [Fact]
    public void Described()
    {
        Assert.Equal("у цели нет «Кровотечение»", new TargetBuffCondition { Buff = 17, BuffName = "Кровотечение" }.Describe());
        Assert.Equal("у цели есть баф 17", new TargetBuffCondition { Buff = 17, Is = BuffOnTarget.Present }.Describe());
        Assert.Equal("баф не выбран", new TargetBuffCondition().Describe());
    }
}
