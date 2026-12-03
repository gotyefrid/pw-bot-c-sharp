using System.Globalization;
using Notes.Core.Navigation;
using Notes.Core.World;

namespace Notes.Core.Brain;

/// <summary>
/// Перс и вода сейчас. Память игры знает только «плывёт» (<see cref="HostState.InWater"/>); стоит по колено или по пояс — в памяти
/// «на земле», а наземного пета сервер уже не даёт. Поэтому глубину берём из файлов клиента (<see cref="PathPlanner.WaterDepth"/>):
/// в воде — плывёт или под ногами вода. В полёте — не в воде.
/// </summary>
/// <param name="Swimming">Плывёт (память).</param>
/// <param name="Depth">Глубина под ногами по файлам клиента, м: 0 — суша; null — не знаем (место ещё читается, файлов нет).</param>
public readonly record struct WaterHere(bool Swimming, float? Depth)
{
    public static readonly WaterHere Dry = new(false, 0);

    /// <summary>Перс в воде: плывёт или стоит в ней.</summary>
    public bool Wet => Swimming || Depth > 0;

    /// <summary>Стоит в воде ногами (плыть не начал): в памяти «на земле».</summary>
    public bool Wading => !Swimming && Depth > 0;

    public static WaterHere Of(HostState host, PathPlanner? planner)
    {
        if (host.Flying == true)
            return Dry;
        var depth = planner?.WaterDepth(host.Position.X, host.Position.Y);
        return new WaterHere(host.InWater == true, depth);
    }

    public override string ToString()
        => Swimming ? $"плывёт{DepthText}" : Depth > 0 ? $"стоит в воде{DepthText}" : Depth is null ? "не знаю, есть ли вода" : "на суше";

    private string DepthText => Depth > 0 ? string.Format(CultureInfo.CurrentCulture, ", глубина {0:0.0} м", Depth) : "";
}
