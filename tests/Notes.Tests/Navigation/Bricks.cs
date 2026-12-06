using System;
using Notes.Core.GameFiles;
using Notes.Core.Navigation;

namespace Notes.Tests.Navigation;

/// <summary>Тела-кирпичи из плоскостей (как настоящие <see cref="ConvexBrush"/>) для проверок полов и пути без игры.</summary>
internal static class Bricks
{
    // Кирпич-коробка: x minX…maxX, y minY…maxY, высота low…high
    public static ConvexBrush Box(float minX, float minY, float low, float maxX, float maxY, float high, BrushKind kind = BrushKind.Model)
        => new(minX, low, minY, maxX, high, maxY,
        [
            new ConvexBrush.Plane(0, 1, 0, high), new ConvexBrush.Plane(0, -1, 0, -low),
            new ConvexBrush.Plane(1, 0, 0, maxX), new ConvexBrush.Plane(-1, 0, 0, -minX),
            new ConvexBrush.Plane(0, 0, 1, maxY), new ConvexBrush.Plane(0, 0, -1, -minY),
        ]) { Kind = kind };

    // Пандус вдоль x: верх от from (при x = minX) до to (при x = maxX), низ — low
    public static ConvexBrush Ramp(float minX, float minY, float low, float maxX, float maxY, float from, float to)
    {
        var k = (to - from) / (maxX - minX);
        return new ConvexBrush(minX, low, minY, maxX, to, maxY,
        [
            new ConvexBrush.Plane(-k, 1, 0, from - k * minX), new ConvexBrush.Plane(0, -1, 0, -low),
            new ConvexBrush.Plane(1, 0, 0, maxX), new ConvexBrush.Plane(-1, 0, 0, -minX),
            new ConvexBrush.Plane(0, 0, 1, maxY), new ConvexBrush.Plane(0, 0, -1, -minY),
        ]);
    }

    // Ровный рельеф на высоте ground и тела
    public static AirSpace Space(float ground, params ConvexBrush[] brushes) => new((_, _) => ground, brushes);

    public static float Slope(float degrees) => (float)Math.Tan(degrees * Math.PI / 180);
}
