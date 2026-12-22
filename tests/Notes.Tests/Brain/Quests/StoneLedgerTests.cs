using System;
using System.IO;
using Notes.Core.Brain.Quests;
using Xunit;

namespace Notes.Tests.Brain.Quests;

/// <summary>Учёт добычи камней за день: по ключу квеста, новый день — с нуля, файл переживает перезапуск окна.</summary>
public class StoneLedgerTests
{
    private static readonly DateTime Noon = new(2026, 12, 23, 12, 0, 0, DateTimeKind.Local);

    [Fact]
    public void Today_ByQuestKey_NextDayFresh()
    {
        var ledger = new StoneLedger();
        ledger.Save("jade", new StoneDay(StoneLedger.DayOf(Noon), 15, 1, "стоп"));

        Assert.Equal(15, ledger.Today("jade", Noon.AddHours(5)).Ordered);
        Assert.Equal("стоп", ledger.Today("jade", Noon).Blocked);
        Assert.Equal(StoneDay.Fresh(Noon.Date), ledger.Today("other", Noon));
        Assert.Equal(StoneDay.Fresh(Noon.Date.AddDays(1)), ledger.Today("jade", Noon.AddDays(1)));
    }

    [Fact]
    public void File_SurvivesWindowRestart()
    {
        var path = Path.Combine(Path.GetTempPath(), $"stones-{Guid.NewGuid():N}", "Ник.stones.json");
        try
        {
            new StoneLedger(path).Save("jade", new StoneDay(StoneLedger.DayOf(Noon), 45, 0, null));

            Assert.Equal(45, new StoneLedger(path).Today("jade", Noon).Ordered);
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
        }
    }

    [Fact]
    public void BrokenFile_StartsFromZero()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "{ испорчен");
            Assert.Equal(0, new StoneLedger(path).Today("jade", Noon).Ordered);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
