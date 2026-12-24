using System;
using Notes.Core.Actions;
using Notes.Core.Clients;
using Xunit;

namespace Notes.Tests.Clients;

/// <summary>Клиент закрылся второй раз подряд на том же действии — повтор; другое действие, давно или без действия — нет.</summary>
public class CrashLoopTests
{
    private static readonly DateTime T0 = new(2026, 12, 24, 20, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(typeof(NpcMakeItemAction), typeof(NpcMakeItemAction), 1, true)]
    [InlineData(typeof(NpcMakeItemAction), typeof(NpcMakeItemAction), 31, false)]
    [InlineData(typeof(NpcMakeItemAction), typeof(NpcHelloAction), 1, false)]
    [InlineData(null, null, 1, false)]
    public void SecondCrashOnSameActionSoonIsLoop(Type? first, Type? second, int minutes, bool repeats)
    {
        var loop = new CrashLoop();

        Assert.False(loop.Repeats(first, T0));
        Assert.Equal(repeats, loop.Repeats(second, T0.AddMinutes(minutes)));
    }
}
