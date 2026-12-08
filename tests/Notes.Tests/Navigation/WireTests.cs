using Notes.Core.GameFiles;
using Notes.Core.Navigation;
using Xunit;
using static Notes.Tests.Navigation.Bricks;

namespace Notes.Tests.Navigation;

/// <summary>Тросы (растяжки шатров): тело-линия без толщины — раздуто для столкновений, полом не бывает.</summary>
public class WireTests
{
    // Трос поперёк пути: линия x = 5, высота h, y от −len/2 до len/2 — две пары встречных плоскостей без зазора и торцы, как в
    // файлах клиента
    private static ConvexBrush Rope(float h, float len = 40)
        => new(5, h, -len / 2, 5, h, len / 2,
        [
            new ConvexBrush.Plane(1, 0, 0, 5), new ConvexBrush.Plane(-1, 0, 0, -5),
            new ConvexBrush.Plane(0, 1, 0, h), new ConvexBrush.Plane(0, -1, 0, -h),
            new ConvexBrush.Plane(0, 0, 1, len / 2), new ConvexBrush.Plane(0, 0, -1, len / 2),
        ]);

    // Столб-линия: x = 5, y = 0, высота 0…len
    private static ConvexBrush Pole(float len)
        => new(5, 0, 0, 5, len, 0,
        [
            new ConvexBrush.Plane(1, 0, 0, 5), new ConvexBrush.Plane(-1, 0, 0, -5),
            new ConvexBrush.Plane(0, 0, 1, 0), new ConvexBrush.Plane(0, 0, -1, 0),
            new ConvexBrush.Plane(0, 1, 0, len), new ConvexBrush.Plane(0, -1, 0, 0),
        ]);

    [Fact]
    public void LineWithoutThicknessIsWire()
    {
        Assert.True(Rope(2).Wire);
        Assert.False(Box(0, 0, 0, 10, 0.1f, 2).Wire); // тонкая, но плита
        Assert.False(Rope(2, len: 1).Wire); // мелкая вещь без толщины
        Assert.False(Pole(5).Wire); // отвесный столб
    }

    [Fact]
    public void WireAboveHeadStillBlocks()
    {
        // Трос на 2,2 м выше земли — выше роста (1,8), но игра к нему не пускает: прямая под ним не проходит
        Assert.Null(new GroundPathFinder(Space(0, Rope(2.2f))).Segment(0, 0, 0, 10, 0));
        // Брус толщиной 0,3 м там же — обычное тело: под ним проходим
        Assert.NotNull(new GroundPathFinder(Space(0, Box(4.85f, -20, 2.05f, 5.15f, 20, 2.35f))).Segment(0, 0, 0, 10, 0));
        // Высоко натянутый трос — не помеха
        Assert.NotNull(new GroundPathFinder(Space(0, Rope(3.5f))).Segment(0, 0, 0, 10, 0));
    }

    [Fact]
    public void WireIsNotFloor()
    {
        // Трос на 0,3 м над землёй: не пол (по нему не встать) — в столбе над ним только рельеф
        var space = Space(0, Rope(0.3f));
        Assert.All(space.Floors(5, 0), f => Assert.Equal(FloorKind.Ground, f.Kind));
    }
}
