namespace Notes.Core.Travel;

/// <summary>
/// Вид пола клетки навсетки (area Recast/Detour, 0…63). Пишется в сжатые слои склада — числа не менять, новые — в конец.
/// Цену каждого вида решает поиск пути.
/// </summary>
public enum NavArea : byte
{
    /// <summary>Не пол: стена, крона, трос, под землёй, под водой, круче предела.</summary>
    Null = 0,

    /// <summary>Земля, верх моделей (плиты, мосты, пандусы) и дно брода (<see cref="NavSettings.FordDepth"/>).</summary>
    Ground = 1,

    /// <summary>Поверхность воды глубже брода (<see cref="NavSettings.FordDepth"/>): плывём по ней, как идём по земле.</summary>
    Water = 2,

    /// <summary>
    /// Полоса у края проходимого (у тел, стволов, обрывов) шириной <see cref="NavSettings.WallBand"/>: проходима, но дороже —
    /// путь держится дальше от препятствий, где есть место (сервер откидывает перса у деревьев и тел).
    /// </summary>
    WallBand = 3,

    /// <summary>Агр мобов: ставит рантайм препятствием TileCache с видом пола, в складе его нет.</summary>
    Aggro = 4,

    /// <summary>Переход-спуск (<see cref="NavLinkKind.Descent"/>): только у многоугольника перехода, в слоях склада нет.</summary>
    Descent = 5,

    /// <summary>Переход-прыжок (<see cref="NavLinkKind.Jump"/>).</summary>
    Jump = 6,

    /// <summary>Переход — двойной прыжок (<see cref="NavLinkKind.Jump2"/>).</summary>
    Jump2 = 7,

    /// <summary>Переход — прыжок по склону (<see cref="NavLinkKind.SlopeJump"/>).</summary>
    SlopeJump = 8,

    /// <summary>Переход — спуск прыжком (<see cref="NavLinkKind.DescentJump"/>).</summary>
    DescentJump = 9,
}
