using Notes.Core.World;
using Xunit;

namespace Notes.Tests.World;

/// <summary>Тело моба или NPC по ящику модели: радиус круга на земле и рост.</summary>
public class NpcBodyTests
{
    [Fact]
    public void RadiusCoversTheBoxCornersAndHeightIsBothHalves()
    {
        var body = NpcBody.FromExtents(0.3f, 0.85f, 0.4f);

        Assert.NotNull(body);
        Assert.Equal(0.5f, body!.Value.Radius, 3);
        Assert.Equal(1.7f, body.Value.Height, 3);
    }

    [Theory]
    [InlineData(0f, 0.85f, 0.4f)]       // модель не загрузилась — нули
    [InlineData(-0.3f, 0.85f, 0.4f)]
    [InlineData(0.3f, float.NaN, 0.4f)]
    [InlineData(0.3f, 0.85f, 1e9f)]     // мусор в памяти
    public void NotABoxIsUnknown(float x, float height, float y)
        => Assert.Null(NpcBody.FromExtents(x, height, y));
}
