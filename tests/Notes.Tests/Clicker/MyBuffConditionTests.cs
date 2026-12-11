using Notes.Core.Clicker;
using Notes.Tests.Fakes;
using Xunit;

namespace Notes.Tests.Clicker;

/// <summary>Условие «Баф/дебаф у меня»: нет его или есть; бафы перса неизвестны — не выполнено ни то, ни другое.</summary>
public class MyBuffConditionTests
{
    private readonly FakeWorld _world = new();

    private string? Check(BuffOnTarget @is, int buff = 75)
        => new MyBuffCondition { Buff = buff, BuffName = "Превращение зооморфа", Is = @is }.Check(ClickerScript.Context(_world.Snapshot()));

    [Fact]
    public void MissingBuff()
    {
        // Перс в облике человека — выполнено «нет»; цель не нужна
        _world.MyBuffs = [3];

        Assert.Equal("у меня нет «Превращение зооморфа»", Check(BuffOnTarget.Missing));
        Assert.Null(Check(BuffOnTarget.Present));
    }

    [Fact]
    public void PresentBuff()
    {
        _world.MyBuffs = [3, 75];

        Assert.Equal("у меня есть «Превращение зооморфа»", Check(BuffOnTarget.Present));
        Assert.Null(Check(BuffOnTarget.Missing));
    }

    [Fact]
    public void UnknownBuffsAreNotMet()
    {
        Assert.Null(Check(BuffOnTarget.Missing));
        Assert.Null(Check(BuffOnTarget.Present));
    }

    [Fact]
    public void NotChosenIsNotMet()
    {
        _world.MyBuffs = [];

        Assert.Null(Check(BuffOnTarget.Missing, buff: 0));
    }

    [Fact]
    public void FileKeepsBuff()
    {
        var read = ClickerScript.RoundTrip(new MyBuffCondition { Buff = 75, BuffName = "Превращение зооморфа", Is = BuffOnTarget.Present });

        Assert.Equal((75, "Превращение зооморфа", BuffOnTarget.Present), (read.Buff, read.BuffName, read.Is));
    }

    [Fact]
    public void Described()
    {
        Assert.Equal("у меня нет «Превращение зооморфа»", new MyBuffCondition { Buff = 75, BuffName = "Превращение зооморфа" }.Describe());
        Assert.Equal("у меня есть баф 75", new MyBuffCondition { Buff = 75, Is = BuffOnTarget.Present }.Describe());
        Assert.Equal("баф не выбран", new MyBuffCondition().Describe());
    }
}
