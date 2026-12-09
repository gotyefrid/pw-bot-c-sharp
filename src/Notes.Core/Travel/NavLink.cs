namespace Notes.Core.Travel;

/// <summary>Вид перехода (off-mesh связи): где перс попадает с одного места сетки на другое не шагом. Числа — в файлах склада.</summary>
public enum NavLinkKind : byte
{
    /// <summary>Сход с края выше ступеньки (плита, крыша, обрыв) и съезд по стене круче предела склона — часть 8.</summary>
    Descent = 1,

    /// <summary>Прыжок — часть 8.</summary>
    Jump = 2,
}

/// <summary>
/// Переход между точками мира (x — восток, h — высота, y — север). В сжатых слоях TileCache переходов нет: они хранятся в
/// части склада отдельно и подаются при каждой перестройке куска. Пока не строятся — в частях пустой список.
/// </summary>
public readonly record struct NavLink(NavLinkKind Kind, float FromX, float FromH, float FromY, float ToX, float ToH, float ToY, float Radius);
