using System;
using Newtonsoft.Json;
using Notes.Core.Layout;
using Xunit;

namespace Notes.Tests.Layout;

public class ExclusionsTests
{
    private static OpenWindow Client(int pid, string title) => new(new IntPtr(pid), pid, "client.exe", title);

    [Fact]
    public void BotTitleIsExcludedByNick()
    {
        var excluded = Exclusions.For(Client(1234, "Друля 1234"));

        Assert.Equal("Друля", excluded.Title);
        Assert.Equal(0, excluded.Pid);
        Assert.Equal("client.exe", excluded.Process);
    }

    [Theory]
    [InlineData("Perfect World")]
    [InlineData("1234")]
    [InlineData("Друля 5678")]
    public void TitleWithoutNickIsExcludedByPid(string title)
    {
        var excluded = Exclusions.For(Client(1234, title));

        Assert.Equal(1234, excluded.Pid);
        Assert.Equal(title, excluded.Title);
    }

    [Fact]
    public void NickExclusionHoldsAfterRestart()
    {
        var excluded = new[] { new ExcludedWindow { Process = "client.exe", Title = "Друля" } };

        // Клиент перезапущен — новый PID, ник тот же; без бота в заголовке ника нет
        Assert.True(Exclusions.Contains(excluded, "Друля 5678", 5678));
        Assert.False(Exclusions.Contains(excluded, "Друля", 5678));
        Assert.False(Exclusions.Contains(excluded, "Друля2 5678", 5678));
        Assert.False(Exclusions.Contains(excluded, "Perfect World", 5678));
    }

    [Fact]
    public void PidExclusionTakesOnlyThatClient()
    {
        var excluded = new[] { new ExcludedWindow { Process = "client.exe", Title = "Perfect World", Pid = 1234 } };

        // Второй клиент с тем же названием остаётся; к исключённому подключили бота — всё равно исключён
        Assert.True(Exclusions.Contains(excluded, "Perfect World", 1234));
        Assert.False(Exclusions.Contains(excluded, "Perfect World", 5678));
        Assert.True(Exclusions.Contains(excluded, "Друля 1234", 1234));
    }

    [Fact]
    public void ClosedPidExclusionsAreDropped()
    {
        var excluded = new[]
        {
            new ExcludedWindow { Title = "Друля" },
            new ExcludedWindow { Title = "Perfect World", Pid = 1234 },
            new ExcludedWindow { Title = "Perfect World", Pid = 5678 },
        };

        var left = Exclusions.WithoutClosed(excluded, e => e.Pid == 5678);

        Assert.Equal(new[] { 0, 5678 }, left.ConvertAll(e => e.Pid));
    }

    [Fact]
    public void ChoiceShowsNickAndPid()
    {
        Assert.Equal("Друля · PID 1234", new ClientChoice(Client(1234, "Друля 1234")).Display);
        Assert.Equal("Perfect World · PID 1234", new ClientChoice(Client(1234, "Perfect World")).Display);
    }

    [Fact]
    public void CloneCopiesExcludedList()
    {
        var settings = new LayoutSettings { Excluded = { new ExcludedWindow { Title = "A" } } };

        var copy = settings.Clone();
        copy.Excluded[0].Title = "B";
        copy.Excluded.Add(new ExcludedWindow());

        Assert.Single(settings.Excluded);
        Assert.Equal("A", settings.Excluded[0].Title);
    }

    [Fact]
    public void OldLayoutFileHasNoExclusions()
    {
        var settings = JsonConvert.DeserializeObject<LayoutSettings>("{ \"Enabled\": true, \"Extra\": [] }")!;

        Assert.Empty(settings.Excluded);
    }
}
