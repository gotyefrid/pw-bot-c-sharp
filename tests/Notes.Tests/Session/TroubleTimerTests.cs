using System;
using Notes.Core.Session;
using Xunit;

namespace Notes.Tests.Session;

/// <summary>Когда писать о неполадке, которая повторяется на каждом снимке: не сразу, не на каждом и не ни разу.</summary>
public class TroubleTimerTests
{
    private static readonly DateTime Start = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void TellsAfterPatienceThenOnceAMinute()
    {
        var timer = new TroubleTimer(TimeSpan.FromSeconds(15));
        bool At(int second) => timer.Due(Start.AddSeconds(second), "мир");

        Assert.Equal([false, false, true, false, true], new[] { At(0), At(14), At(15), At(74), At(75) });
        timer.Over();
        Assert.Equal([false, true], new[] { At(80), At(95) });
    }

    [Fact]
    public void WithoutPatienceTellsAtOnceAndAnotherTroubleToo()
    {
        var timer = new TroubleTimer(TimeSpan.Zero);

        Assert.True(timer.Due(Start, "а"));
        Assert.False(timer.Due(Start.AddSeconds(1), "а"));
        Assert.True(timer.Due(Start.AddSeconds(2), "б"));
        // Чередуются — о каждой раз в минуту, а не на каждом снимке
        Assert.False(timer.Due(Start.AddSeconds(3), "а"));
        Assert.False(timer.Due(Start.AddSeconds(4), "б"));
        Assert.True(timer.Due(Start.AddSeconds(60), "а"));
    }
}
