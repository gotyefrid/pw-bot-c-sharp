using System;
using Notes.Core.Actions;
using Notes.Core.Clients;
using Xunit;

namespace Notes.Tests.Clients;

/// <summary>Второе закрытие клиента подряд сразу после того же действия — повтор; случайные закрытия (бой, обрыв связи) — нет.</summary>
public class CrashLoopTests
{
    private static readonly DateTime T0 = new(2026, 12, 24, 20, 0, 0, DateTimeKind.Utc);
    private readonly CrashLoop _loop = new();

    private static GameAction Make(int recipe) => new NpcMakeItemAction(recipe, 1, 5293);
    private static GameAction Skill(int skill) => new SkillButtonAction(skill, "удар");

    // Клиент закрылся через after секунд после действия, посланного за запуск times раз
    private bool Closed(GameAction action, double minute, double after = 1, int times = 1)
    {
        var now = T0.AddMinutes(minute);
        return _loop.Repeats(new SentAction(action, now.AddSeconds(-after), times), now);
    }

    [Fact]
    public void CraftCrashOnDifferentRecipesIsLoop()
    {
        Assert.False(Closed(Make(685), 0, times: 2));
        Assert.True(Closed(Make(692), 1, times: 2));
    }

    [Fact]
    public void SameSkillIsLoopAnotherIsNot()
    {
        Assert.False(Closed(Skill(299), 0));
        Assert.False(Closed(Skill(300), 1));
        Assert.True(Closed(Skill(300), 2));
    }

    // Бой: тот же удар послан десятки раз и клиент не ронял
    [Fact]
    public void TwoAccidentalClosesInFightAreNotLoop()
    {
        Assert.False(Closed(Skill(299), 0, times: 80));
        Assert.False(Closed(Skill(299), 10, times: 40));
    }

    [Fact]
    public void LongAfterActionOrLongAgoIsNotLoop()
    {
        Assert.False(Closed(Make(685), 0));
        Assert.False(Closed(Make(685), 1, after: 6));
        Assert.False(Closed(Make(685), 2));
        Assert.False(Closed(Make(685), 33));
    }

    [Fact]
    public void LostLinkBetweenAndManualStartResetCount()
    {
        Assert.False(Closed(Make(685), 0));
        Assert.False(_loop.Repeats(null, T0.AddMinutes(1)));
        Assert.False(Closed(Make(685), 2));
        _loop.Reset();
        Assert.False(Closed(Make(685), 3));
        Assert.True(Closed(Make(685), 4));
    }
}
