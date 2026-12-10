using System;
using Notes.Core.GameFiles;
using Notes.Core.Travel;

namespace Notes.Tests.Travel;

/// <summary>Тела-кирпичи из плоскостей (как настоящие <see cref="ConvexBrush"/>) и простая местность для проверок без игры.</summary>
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
        return new ConvexBrush(minX, low, minY, maxX, Math.Max(from, to), maxY,
        [
            new ConvexBrush.Plane(-k, 1, 0, from - k * minX), new ConvexBrush.Plane(0, -1, 0, -low),
            new ConvexBrush.Plane(1, 0, 0, maxX), new ConvexBrush.Plane(-1, 0, 0, -minX),
            new ConvexBrush.Plane(0, 0, 1, maxY), new ConvexBrush.Plane(0, 0, -1, -minY),
        ]);
    }

    // Трос поперёк x = 5 на высоте h, y от −len/2 до len/2: две пары встречных плоскостей без зазора и торцы, как в файлах клиента
    public static ConvexBrush Rope(float h, float len = 40)
        => new(5, h, -len / 2, 5, h, len / 2,
        [
            new ConvexBrush.Plane(1, 0, 0, 5), new ConvexBrush.Plane(-1, 0, 0, -5),
            new ConvexBrush.Plane(0, 1, 0, h), new ConvexBrush.Plane(0, -1, 0, -h),
            new ConvexBrush.Plane(0, 0, 1, len / 2), new ConvexBrush.Plane(0, 0, -1, len / 2),
        ]);

    // Трос — линия без толщины вдоль x на высоте h над y (пары встречных плоскостей без зазора, как у растяжек шатра)
    public static ConvexBrush Wire(float minX, float maxX, float y, float h)
        => new(minX, h, y, maxX, h, y,
        [
            new ConvexBrush.Plane(0, 1, 0, h), new ConvexBrush.Plane(0, -1, 0, -h),
            new ConvexBrush.Plane(0, 0, 1, y), new ConvexBrush.Plane(0, 0, -1, -y),
            new ConvexBrush.Plane(1, 0, 0, maxX), new ConvexBrush.Plane(-1, 0, 0, -minX),
        ]);

    // Перила поперёк x = 520 (y minY…maxY, высота −1…high, толщина 0,1 м) со скосами, как в файлах клиента: две встречные пары
    // без зазора с разным d — все плоскости вместе тела не дают (перила павильона PWC)
    public static ConvexBrush Railing(float minY, float maxY, float high)
        => new(519.95f, -1, minY, 520.05f, high, maxY,
        [
            new ConvexBrush.Plane(0, 1, 0, high), new ConvexBrush.Plane(0, -1, 0, 1),
            new ConvexBrush.Plane(1, 0, 0, 520.05f), new ConvexBrush.Plane(-1, 0, 0, -519.95f),
            new ConvexBrush.Plane(0, 0, 1, maxY), new ConvexBrush.Plane(0, 0, -1, -minY),
            new ConvexBrush.Plane(1, 0, 0, 519.99f, true), new ConvexBrush.Plane(-1, 0, 0, -519.99f, true),
            new ConvexBrush.Plane(1, 0, 0, 520.02f, true), new ConvexBrush.Plane(-1, 0, 0, -520.02f, true),
        ]);

    // Вода одной клеткой: квадрат minX…minX+side, minY…minY+side, поверхность surface
    public static SceneWater Pool(float minX, float minY, float side, float surface)
        => SceneWater.Of([new SceneWater.Area(1, minX, minY, side, 1, 1, surface, [1])]);

    // Ровный рельеф на высоте ground и тела
    public static Land Flat(float ground, params ConvexBrush[] bodies) => new((_, _) => ground, bodies);

    public static float Slope(float degrees) => (float)Math.Tan(degrees * Math.PI / 180);
}
