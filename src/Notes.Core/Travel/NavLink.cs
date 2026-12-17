using System;

namespace Notes.Core.Travel;

/// <summary>
/// Вид перехода (off-mesh связи): где перс попадает с одного места сетки на другое не шагом. Числа — в файлах склада, не менять;
/// у многоугольника перехода вид пола — <see cref="NavLink.AreaOf"/> (5…9).
/// </summary>
public enum NavLinkKind : byte
{
    /// <summary>Сход с края выше ступеньки (плита, крыша, обрыв) и съезд по стене круче предела склона: бег с края и отвесное падение.</summary>
    Descent = 1,

    /// <summary>Одинарный прыжок: на уступ, камень, через щель.</summary>
    Jump = 2,

    /// <summary>Двойной прыжок: второй — при скорости вверх <see cref="JumpArc.SecondAt"/>.</summary>
    Jump2 = 3,

    /// <summary>Одинарный прыжок по крутому склону (вверх или вниз) — быстрее бега по нему.</summary>
    SlopeJump = 4,

    /// <summary>
    /// Спуск прыжком: с края вниз с разбега, в воздухе бег к месту посадки, «стоять» над ним нет (ход вперёд не теряется). Кладётся
    /// рядом с отвесным спуском (<see cref="Descent"/>) там, где прыжок садится дальше.
    /// </summary>
    DescentJump = 5,
}

/// <summary>
/// Признаки перехода. В файле склада — байт; в сетке — флаги многоугольника перехода (<c>offMeshConFlags</c>) как есть: поиск
/// читает их в цене (у многоугольников пола флаги свои, с переходами не смешиваются — цена смотрит флаги только у перехода).
/// </summary>
[Flags]
public enum NavLinkFlags : byte
{
    None = 0,

    /// <summary>Прыжок на верх модели (крыша, камень), а не на уступ рельефа: выше 2 м — надбавка (<see cref="JumpArc.Extra"/>).</summary>
    OntoModel = 1,
}

/// <summary>
/// Переход между точками мира (x — восток, h — высота, y — север). В сжатых слоях TileCache переходов нет: они хранятся в
/// части склада отдельно и подаются при каждой перестройке куска.
/// </summary>
public readonly record struct NavLink(NavLinkKind Kind, float FromX, float FromH, float FromY, float ToX, float ToH, float ToY, float Radius,
    NavLinkFlags Flags = NavLinkFlags.None)
{
    /// <summary>Вид пола многоугольника перехода этого вида: <see cref="NavArea.Descent"/>…<see cref="NavArea.DescentJump"/>.</summary>
    public static NavArea AreaOf(NavLinkKind kind) => (NavArea)((int)kind + 4);

    /// <summary>Вид перехода по виду пола; не переход — null.</summary>
    public static NavLinkKind? KindOf(NavArea area)
        => area is >= NavArea.Descent and <= NavArea.DescentJump ? (NavLinkKind)((int)area - 4) : null;
}
