using System;
using System.Globalization;
using Notes.Core.Navigation;
using Notes.Core.Travel;
using Notes.Core.World;

namespace Notes.Core.Brain;

/// <summary>
/// Перс и вода сейчас. Память игры знает только «плывёт» (<see cref="HostState.InWater"/>); стоит по колено или по пояс — в памяти
/// «на земле», а наземного пета сервер уже не даёт. Поэтому глубину берём из файлов клиента (<see cref="PathPlanner.WaterDepth"/>):
/// в воде — плывёт или под ногами вода. В полёте — не в воде.
/// </summary>
/// <param name="Swimming">Плывёт (память).</param>
/// <param name="Depth">Глубина под ногами по файлам клиента, м: 0 — суша; null — не знаем (место ещё читается, файлов нет).</param>
/// <param name="Shore">На суше, но вода ближе <see cref="ShoreRadius"/> м: наземного пета не призвать — он появляется рядом, в воду.</param>
public readonly record struct WaterHere(bool Swimming, float? Depth, bool Shore = false)
{
    /// <summary>
    /// Ближе столько метров к воде наземного пета не призвать: появляется рядом с персом, бывает — в воде (03.12: перс на суше,
    /// вода в 1 м — «не подтвердилось» раз за разом). 5 м — с запасом, согласовано с владельцем.
    /// </summary>
    public const float ShoreRadius = 5f;

    public static readonly WaterHere Dry = new(false, 0);

    /// <summary>Перс в воде: плывёт или стоит в ней.</summary>
    public bool Wet => Swimming || Depth > 0;

    /// <summary>Стоит в воде ногами (плыть не начал): в памяти «на земле».</summary>
    public bool Wading => !Swimming && Depth > 0;

    public static WaterHere Of(HostState host, PathPlanner? planner)
        => Of(host, planner is null ? null : planner.WaterDepth, planner is null ? null : planner.WaterWithin);

    /// <summary>То же по Местности нового пути (<see cref="Land.WaterDepth"/>, <see cref="Land.WaterWithin"/>).</summary>
    public static WaterHere Of(HostState host, Land? land)
        => Of(host, land is null ? null : land.WaterDepth, land is null ? null : land.WaterWithin);

    private static WaterHere Of(HostState host, Func<float, float, float?, float?>? waterDepth,
        Func<float, float, float, float?, bool?>? waterWithin)
    {
        if (host.Flying == true)
            return Dry;
        // Глубина — под ногами: на мосту над водой — суша
        var at = host.Position;
        var depth = waterDepth?.Invoke(at.X, at.Y, at.Height);
        var water = new WaterHere(host.InWater == true, depth);
        return water.Wet || depth is null ? water
            : water with { Shore = waterWithin!(at.X, at.Y, ShoreRadius, at.Height) == true };
    }

    public override string ToString()
        => Swimming ? $"плывёт{DepthText}" : Depth > 0 ? $"стоит в воде{DepthText}" : Depth is null ? "не знаю, есть ли вода"
            : Shore ? $"на берегу (вода ближе {ShoreRadius:0} м)" : "на суше";

    private string DepthText => Depth > 0 ? string.Format(CultureInfo.CurrentCulture, ", глубина {0:0.0} м", Depth) : "";
}
