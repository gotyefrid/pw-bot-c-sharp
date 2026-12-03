using Notes.Core.Brain;
using Xunit;

namespace Notes.Tests.Brain;

/// <summary>Перс и вода: плывёт (память) или стоит в воде (по файлам клиента — мелкую память не показывает).</summary>
public class WaterHereTests
{
    [Fact]
    public void WadingInShallowWater_IsWet()
    {
        // 03.12: по колено в пруду (1,4 м) — в памяти «земля», а пета сервер не даёт
        var water = new WaterHere(Swimming: false, Depth: 1.4f);

        Assert.True(water.Wet);
        Assert.True(water.Wading);
        Assert.StartsWith("стоит в воде", water.ToString());
    }

    [Fact]
    public void Swimming_IsWetButNotWading()
    {
        var water = new WaterHere(Swimming: true, Depth: 14f);

        Assert.True(water.Wet);
        Assert.False(water.Wading);
        Assert.StartsWith("плывёт", water.ToString());
    }

    [Fact]
    public void DryOrUnknown_IsNotWet()
    {
        Assert.False(WaterHere.Dry.Wet);
        Assert.False(new WaterHere(false, null).Wet);
        Assert.Equal("на суше", WaterHere.Dry.ToString());
    }
}
