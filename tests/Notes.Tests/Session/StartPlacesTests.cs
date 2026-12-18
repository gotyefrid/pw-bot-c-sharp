using System.Linq;
using Notes.Core.Session;
using Notes.Core.Settings;
using Notes.Core.World;
using Xunit;

namespace Notes.Tests.Session;

/// <summary>Какие места готовятся при «Старт» (карта места): сохранённая точка фарма — только у «Бить мобов».</summary>
public class StartPlacesTests
{
    private static readonly Position Here = new(1, 0, 1);
    private static readonly Position Farm = new(500, 0, 500);
    private static readonly Position Sit = new(700, 0, 700);

    private static BotSettings Settings()
    {
        var s = new BotSettings();
        s.Target.FarmPoints = [FarmPoint.At("Поляна", Farm)];
        s.Target.FarmCenter = "Поляна";
        s.Meditation.Enabled = true;
        s.Meditation.Points = [FarmPoint.At("Сесть", Sit)];
        s.Meditation.Point = "Сесть";
        return s;
    }

    [Fact]
    public void FarmPointIsPreparedOnlyForFarmMobs()
    {
        Assert.Contains(Farm, ClientConnection.StartPlaces(BotMode.FarmMobs, Settings(), Here));
        foreach (var mode in new[] { BotMode.LevelUp, BotMode.GatherResources, BotMode.Follow, BotMode.Clicker })
            Assert.DoesNotContain(Farm, ClientConnection.StartPlaces(mode, Settings(), Here));
    }

    [Fact]
    public void OtherPlacesAreUnchangedForQuestsAndRoute()
    {
        // Перс и точка медитации по-прежнему готовятся и в заданиях
        Assert.Equal([Here, Sit], ClientConnection.StartPlaces(BotMode.LevelUp, Settings(), Here).ToArray());
    }
}
