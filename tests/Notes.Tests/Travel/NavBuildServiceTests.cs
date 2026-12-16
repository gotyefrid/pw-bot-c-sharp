using System;
using System.Collections.Generic;
using Notes.Core.Travel;
using Xunit;

namespace Notes.Tests.Travel;

public class NavBuildServiceTests
{
    // Процесс не запускается: проверяется решение «можно ли строить квадрат», код выхода подаётся напрямую
    private sealed class Clock
    {
        public DateTime Now = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
    }

    [Fact]
    public void FailedQuadIsPausedForFiveMinutesOthersAreNot()
    {
        var clock = new Clock();
        var log = new List<string>();
        var service = new NavBuildService("нет-такого.exe", new NavBuildJob(), log.Add, () => clock.Now);
        Assert.True(service.CanStart(5));

        service.Finished(5, NavBuildJob.Failed);
        Assert.False(service.CanStart(5));
        Assert.False(service.Request(5, 0, 0));
        Assert.True(service.CanStart(6));

        clock.Now += TimeSpan.FromMinutes(4.9);
        Assert.False(service.CanStart(5));
        clock.Now += TimeSpan.FromMinutes(0.2);
        Assert.True(service.CanStart(5));

        // В лог — одна строка на провал
        Assert.Single(log);
        Assert.Contains("квадрат 5 не построился (код 2)", log[0]);
        Assert.Contains("повтор через 5 мин", log[0]);
    }

    [Fact]
    public void DoneAndBusyAreNotFailures()
    {
        var service = new NavBuildService("нет-такого.exe", new NavBuildJob());
        service.Finished(5, NavBuildJob.Ok);
        service.Finished(5, NavBuildJob.Busy);
        Assert.True(service.CanStart(5));

        service.Finished(5, NavBuildJob.BadArguments);
        Assert.False(service.CanStart(5));
    }
}
