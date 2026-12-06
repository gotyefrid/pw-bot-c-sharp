using System;
using System.Collections.Generic;

namespace Notes.Core.Navigation;

/// <summary>Чем пол: рельеф, поверхность воды или верх модели (плита, пандус, мост, крыша).</summary>
public enum FloorKind
{
    Ground,
    Water,
    Model,
}

/// <summary>Пол в столбе над точкой — высота, на которой перс может стоять (полов в столбе бывает несколько: дорога и мост над ней).</summary>
/// <param name="Height">Высота пола.</param>
/// <param name="Kind">Рельеф, вода или верх модели.</param>
/// <param name="Slope">Крутизна, градусы: у модели — по плоскости, давшей верх; у рельефа — по соседним высотам (±0,5 м); у воды — 0.</param>
/// <param name="Clearance">Свободно над полом до низа следующего тела модели, м; выше тел нет — бесконечность.</param>
public readonly record struct Floor(float Height, FloorKind Kind, float Slope, float Clearance)
{
    /// <summary>
    /// Можно стоять: над полом хватает места на рост, верх модели не круче предела (круче — ребро или скос тела, перс с него
    /// съезжает). Рельеф — любой крутизны: по крутому перс съезжает, но стоит на нём; пройти ли по склону, решает путь.
    /// </summary>
    public bool Standable => Clearance >= FloorRules.BodyHeight && (Kind != FloorKind.Model || Slope <= FloorRules.MaxSlope);
}

/// <summary>Перс и пол: замеры в игре (Comeback 1.3.6, Город Драконов, 06.12).</summary>
public static class FloorRules
{
    /// <summary>
    /// Рост, м: пол, над которым свободно меньше, — не пол (стол, скамья, ступени под настилом); тела выше ног на столько пути не
    /// мешают (<see cref="GroundPathOptions.BodyHeight"/>). Замер под настилом на сваях (PW Classic): где просвет по файлам 2,1 и
    /// 1,8 м — перс проходит и стоит, где 1,7 — упирается. Игра держит рост около 1,75 м; 1,8 — проходит.
    /// </summary>
    public const float BodyHeight = 1.8f;

    /// <summary>
    /// Круче — не пол и не пройти вверх, градусы (<see cref="GroundPathOptions.MaxSlope"/>). Верх модели: на камень с гранью 47° перс
    /// забежал, на 60° упёрся, с 63° соскользнул. Рельеф (30.11): склон 59° по файлу перс проходит, на 64–67° встаёт; 55° — с
    /// запасом: внутри клетки рельефа крутизна неровная.
    /// </summary>
    public const float MaxSlope = 55f;

    /// <summary>
    /// Предел шага, м: отвесный уступ 0,32 / 0,59 / 0,62 м перс берёт сам, 0,68 / 0,76 / 0,86 — упирается. Берём 0,6 — с запасом.
    /// </summary>
    public const float StepHeight = 0.6f;

    /// <summary>
    /// Перс опирается не на точку под центром, а на самое высокое место пола в круге такого радиуса, м: на верхушке камня он
    /// стоял на 221,2 при поле под центром 220,79, выше всего в круге 0,5 м — 221,14, в 0,6 м — 221,19.
    /// </summary>
    public const float FootRadius = 0.5f;
}

/// <summary>
/// Полы по файлам клиента: рельеф, вода и верх моделей (<see cref="AirSpace"/>). Где этого не знают (проверки без файлов) — один
/// пол, рельеф (<see cref="FloorSpace.FloorsAt"/>).
/// </summary>
public interface IFloorSpace
{
    /// <summary>Полы столба над (x, y) снизу вверх; пусто — встать негде (тело до неба или рельефа не знаем).</summary>
    IReadOnlyList<Floor> Floors(float x, float y);

    /// <summary>
    /// На чём стоит перс с центром в (x, y) и ногами на высоте около <paramref name="h"/>: выше всего пол для стояния в круге
    /// <see cref="FloorRules.FootRadius"/> (верх моделей; рельеф и вода — под центром), не выше h + <see cref="FloorRules.StepHeight"/>.
    /// Вода — опора и снизу: из-под воды перс всплывает. null — опоры нет.
    /// </summary>
    Floor? Support(float x, float y, float h);

    /// <summary>
    /// Есть ли у круга радиуса <paramref name="radius"/> вокруг (x, y) тела моделей, с которых может выйти пол между
    /// <paramref name="low"/> и <paramref name="high"/>: верх тела не ниже low, а самое низкое место верха — не выше high. По коробкам
    /// тел, с запасом: false — полы здесь только рельеф и вода (путь проверяет их по-старому, без опоры по кругу).
    /// </summary>
    bool ModelsNear(float x, float y, float radius, float low, float high);
}

/// <summary>Полы любого воздуха: у <see cref="IFloorSpace"/> — его, у прочих — один пол, рельеф (в воде — её поверхность).</summary>
public static class FloorSpace
{
    public static IReadOnlyList<Floor> FloorsAt(this IAirSpace space, float x, float y)
        => space is IFloorSpace floors ? floors.Floors(x, y) : Base(space, x, y) is { } floor ? [floor] : [];

    public static Floor? SupportAt(this IAirSpace space, float x, float y, float h)
        => space is IFloorSpace floors ? floors.Support(x, y, h) : Base(space, x, y) is { } floor && Reaches(floor, h) ? floor : null;

    /// <summary>Пол на высоте не выше h + шаг; вода — и выше (из-под воды перс всплывает).</summary>
    internal static bool Reaches(Floor floor, float h) => floor.Kind == FloorKind.Water || floor.Height <= h + FloorRules.StepHeight;

    /// <summary>
    /// Рельеф (в воде — её поверхность, как в <see cref="GroundPathFinder"/>) без тел над ним: просвет бесконечный, крутизна — по
    /// высотам в полуметре в четыре стороны (<paramref name="slope"/> = false — 0, не считаем). null — рельефа здесь не знаем.
    /// </summary>
    internal static Floor? Base(IAirSpace space, float x, float y, bool slope = true)
    {
        if (space.Ground(x, y) is not { } ground)
            return null;
        var water = space as IWaterSpace;
        if (water?.WaterSurface(x, y) is { } surface && surface > ground)
            return new Floor(surface, FloorKind.Water, 0, float.PositiveInfinity);

        const float d = 0.5f;
        float? Level(float px, float py)
            => space.Ground(px, py) is { } g && water?.WaterSurface(px, py) is { } s && s > g ? s : space.Ground(px, py);
        var degrees = 0f;
        if (slope && Level(x - d, y) is { } w && Level(x + d, y) is { } e && Level(x, y - d) is { } s && Level(x, y + d) is { } n)
        {
            float gx = (e - w) / (2 * d), gy = (n - s) / (2 * d);
            degrees = (float)(Math.Atan(Math.Sqrt(gx * gx + gy * gy)) * 180 / Math.PI);
        }
        return new Floor(ground, FloorKind.Ground, degrees, float.PositiveInfinity);
    }
}
