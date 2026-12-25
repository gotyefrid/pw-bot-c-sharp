using Notes.Core.Brain;
using Notes.Core.Settings;
using Xunit;

namespace Notes.Tests.Brain;

/// <summary>Подпись и настройка «Учить на каждом N-м уровне» (сами ступени — LearnErrandTests).</summary>
public class LearnScheduleTests
{
    [Theory]
    [InlineData(5, 23, "5, 10, 15, 20… следующий: 25")]
    [InlineData(5, 25, "5, 10, 15, 20… следующий: 30")]
    [InlineData(3, null, "3, 6, 9, 12…")]
    [InlineData(1, 23, "каждый уровень подряд, следующий: 24")]
    public void Example_in_window(int every, int? level, string expected) => Assert.Equal(expected, LearnSchedule.Example(every, level));

    [Theory]
    [InlineData(0, 1)]
    [InlineData(500, 50)]
    [InlineData(3, 3)]
    public void Setting_stays_in_range(int value, int expected) => Assert.Equal(expected, new DevelopSettings { LearnEvery = value }.LearnEvery);
}
