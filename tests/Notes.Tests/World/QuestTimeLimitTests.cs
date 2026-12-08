using System;
using Notes.Core.World;
using Xunit;

namespace Notes.Tests.World;

public class QuestTimeLimitTests
{
    private static readonly DateTimeOffset Taken = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);

    private static QuestInfo Gate(int limit, DateTimeOffset? taken) =>
        new(3430, "Врата", 3429, QuestGoals.Collect, 0, [], []) { TimeLimit = limit, TakenAt = taken };

    [Fact]
    public void SecondsLeft_CountsFromTaken()
    {
        Assert.Equal(180, Gate(300, Taken).SecondsLeft(Taken.AddSeconds(120)));
    }

    [Fact]
    public void SecondsLeft_ZeroWhenExpired()
    {
        Assert.Equal(0, Gate(300, Taken).SecondsLeft(Taken.AddMinutes(10)));
    }

    [Fact]
    public void SecondsLeft_NullWithoutLimitOrTakenTime()
    {
        Assert.Null(Gate(0, Taken).SecondsLeft(Taken));
        Assert.Null(Gate(300, null).SecondsLeft(Taken));
    }
}
