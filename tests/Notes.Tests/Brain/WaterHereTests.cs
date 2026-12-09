using Notes.Core.Brain;
using Notes.Core.GameFiles;
using Notes.Core.Navigation;
using Notes.Core.Travel;
using Notes.Core.World;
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

    [Fact]
    public void OnBridgeOverWater_IsDryButUnderItIsWet()
    {
        // Мост над водой, как у (1794,5; 1090) на 1.3.6: вода 216, дно 204, настил 218,04…218,54. По рельефу под мостом — 12 м воды
        var water = SceneWater.Of([new SceneWater.Area(1, -50, -50, 100, 1, 1, 216, [1])]);
        var planner = new PathPlanner((_, _, _, _) => new AirSpace((_, _) => 204, [Notes.Tests.Navigation.Bricks.Box(0, 0, 218.04f, 10, 4, 218.54f)], water));
        planner.SpaceAround(new Position(5, 0, 2), new Position(5, 0, 2));

        Assert.Equal(0f, WaterHere.Of(Host(5, 218.54f, 2), planner).Depth);         // на настиле — суша
        Assert.Equal(12f, WaterHere.Of(Host(5, 214f, 2, swimming: true), planner).Depth); // плывёт под мостом — вода
        Assert.Equal(12f, WaterHere.Of(Host(20, 216f, 2), planner).Depth);          // рядом с мостом — вода, как раньше
        Assert.Equal(12f, planner.WaterDepth(5, 2));                                 // без высоты — по рельефу, как раньше
        // С полёта над мостом садимся на него — под нами суша; над водой рядом — вода
        Assert.Equal(0f, planner.WaterDepth(5, 2, 240));
        Assert.Equal(12f, planner.WaterDepth(20, 2, 240));
    }

    [Fact]
    public void OnLand_BridgeIsDryUnderItWetShoreNearWater()
    {
        // Тот же мост по Местности нового пути
        var land = new Land((_, _) => 204, [Notes.Tests.Travel.Bricks.Box(0, 0, 218.04f, 10, 4, 218.54f)],
            Notes.Tests.Travel.Bricks.Pool(-50, -50, 100, 216));

        Assert.Equal(12f, WaterHere.Of(Host(-5, 214f, 2, swimming: true), land).Depth);  // плывёт — вода
        var bridge = WaterHere.Of(Host(2, 218.54f, 2), land);
        Assert.Equal(0f, bridge.Depth);                                                // на настиле — суша
        Assert.True(bridge.Shore);                                                     // вода у края настила — берег
        Assert.Equal(WaterHere.Dry, WaterHere.Of(Host(-5, 240f, 2) with { Flying = true }, land)); // в полёте — не в воде
        Assert.Equal(new WaterHere(false, null), WaterHere.Of(Host(2, 218.54f, 2), (Land?)null)); // Местности нет — не знаем
    }

    private static HostState Host(float x, float h, float y, bool swimming = false)
        => new(0, 1, "Перс", 10, 100, 100, 0, null, new Position(x, h, y), 0, false, 0) { Flying = false, InWater = swimming };
}
