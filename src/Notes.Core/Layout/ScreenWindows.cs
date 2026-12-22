using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;

namespace Notes.Core.Layout;

/// <summary>Монитор: рабочая область (без панели задач) в пикселях, главный ли.</summary>
public sealed record ScreenInfo(PixelRect Work, PixelRect Bounds, bool Primary);

/// <summary>
/// Окна на экране для «Окна игр» через WinAPI: мониторы, поставить окно, вывести вперёд. В игру ничего не шлёт: двигает и
/// поднимает окно сама Windows, как если бы его перетащили мышью.
/// </summary>
public static class ScreenWindows
{
    /// <summary>Мониторы слева направо (при равной левой границе — сверху вниз).</summary>
    public static List<ScreenInfo> Screens()
    {
        var screens = new List<ScreenInfo>();
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (monitor, _, _, _) =>
        {
            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            if (GetMonitorInfo(monitor, ref info))
                screens.Add(new ScreenInfo(info.Work.ToRect(), info.Monitor.ToRect(), (info.Flags & MonitorInfoFPrimary) != 0));
            return true;
        }, IntPtr.Zero);
        return screens.OrderBy(s => s.Bounds.X).ThenBy(s => s.Bounds.Y).ToList();
    }

    /// <summary>Монитор по номеру из настроек; такого нет — главный.</summary>
    public static ScreenInfo? Screen(int index)
    {
        var screens = Screens();
        return index >= 0 && index < screens.Count ? screens[index] : screens.FirstOrDefault(s => s.Primary) ?? screens.FirstOrDefault();
    }

    /// <summary>Окно целиком, с невидимыми краями для захвата мышью.</summary>
    public static PixelRect WindowRect(IntPtr window) => GetWindowRect(window, out var r) ? r.ToRect() : default;

    /// <summary>Видимая часть окна (без невидимых краёв); не вышло — окно целиком.</summary>
    public static PixelRect VisibleRect(IntPtr window)
        => DwmGetWindowAttribute(window, DwmwaExtendedFrameBounds, out var r, Marshal.SizeOf<Rect>()) == 0 ? r.ToRect() : WindowRect(window);

    public static bool IsMinimized(IntPtr window) => IsIconic(window);

    /// <summary>
    /// Поставить окно в <paramref name="to"/> (размер — тоже), не делая активным и не меняя порядок окон. Окно игры не ждём
    /// (занятая загрузкой игра держала бы окно бота секундами): true — просьба принята, встанет оно чуть позже. Развернуть и
    /// поставить игра выполняет в том же порядке.
    /// </summary>
    public static bool Move(IntPtr window, PixelRect to)
    {
        // Свёрнутое — сразу в обычное на новом месте, даже если до этого было на весь экран: иначе следующая просьба «развернуть»
        // (щелчок по превью, двойной щелчок по вкладке), пока игра занята, вернула бы его на старое место
        var placement = new Placement { Size = Marshal.SizeOf<Placement>() };
        if (IsIconic(window) && GetWindowPlacement(window, ref placement))
        {
            placement.Flags = WpfAsync;
            placement.Show = SwShowNoActivate;
            placement.Normal = new Rect { Left = to.X, Top = to.Y, Right = to.Right, Bottom = to.Bottom };
            SetWindowPlacement(window, ref placement);
        }
        return SetWindowPos(window, IntPtr.Zero, to.X, to.Y, to.Width, to.Height, SwpNoZOrder | SwpNoActivate | SwpAsync);
    }

    /// <summary>
    /// Окно — вперёд и активным (свёрнутое — развернуть). Windows разрешает это программе, по окну которой только что щёлкнули —
    /// так и есть: щёлкают по превью.
    /// </summary>
    public static bool Activate(IntPtr window)
    {
        if (IsIconic(window))
            ShowWindowAsync(window, SwRestore);
        return SetForegroundWindow(window);
    }

    /// <summary>
    /// Окно — вперёд среди обычных (не «поверх всех»), в <paramref name="to"/>, не делая активным: панель превью, её закрывает
    /// любое окно, которое потом выйдет вперёд.
    /// </summary>
    public static bool PlaceOnTop(IntPtr window, PixelRect to)
        => SetWindowPos(window, HwndTop, to.X, to.Y, to.Width, to.Height, SwpNoActivate);

    /// <summary>
    /// Окно — вперёд среди обычных, не трогая место и не делая активным. Просто «вперёд» (HWND_TOP) Windows программе не в фокусе
    /// молча не даёт (проверено: панель осталась под браузером), поэтому на миг «поверх всех» и сразу обратно: окно остаётся первым
    /// среди обычных, а развёрнутое потом окно снова его закроет.
    /// </summary>
    public static bool BringToTop(IntPtr window)
    {
        const uint keep = SwpNoActivate | SwpNoMove | SwpNoSize;
        return SetWindowPos(window, HwndTopmost, 0, 0, 0, 0, keep) & SetWindowPos(window, HwndNoTopmost, 0, 0, 0, 0, keep);
    }

    /// <summary>Активное окно Windows.</summary>
    public static IntPtr Foreground() => GetForegroundWindow();

    private const int SwRestore = 9, SwShowNoActivate = 4;
    private const uint SwpNoSize = 0x0001, SwpNoMove = 0x0002, SwpNoZOrder = 0x0004, SwpNoActivate = 0x0010, SwpAsync = 0x4000;
    private static readonly IntPtr HwndTop = IntPtr.Zero, HwndTopmost = new(-1), HwndNoTopmost = new(-2);
    private const int WpfAsync = 0x0004;
    private const int DwmwaExtendedFrameBounds = 9;
    private const uint MonitorInfoFPrimary = 1;

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left, Top, Right, Bottom;

        public PixelRect ToRect() => PixelRect.FromEdges(Left, Top, Right, Bottom);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Placement
    {
        public int Size, Flags, Show, MinX, MinY, MaxX, MaxY;
        public Rect Normal;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public Rect Monitor;
        public Rect Work;
        public uint Flags;
    }

    private delegate bool MonitorEnumProc(IntPtr monitor, IntPtr dc, IntPtr rect, IntPtr data);

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr dc, IntPtr clip, MonitorEnumProc callback, IntPtr data);

    [DllImport("user32.dll")]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr window, out Rect rect);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out Rect value, int size);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr window);

    [DllImport("user32.dll")]
    private static extern bool ShowWindowAsync(IntPtr window, int command);

    [DllImport("user32.dll")]
    private static extern bool GetWindowPlacement(IntPtr window, ref Placement placement);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPlacement(IntPtr window, ref Placement placement);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr window, IntPtr insertAfter, int x, int y, int width, int height, uint flags);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr window);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();
}

/// <summary>
/// Живое превью окна в нашем окне — то же, что Windows показывает над значком на панели задач: рисует видеокарта (DWM), бот
/// картинку не копирует и процессор на это не тратит. Свёрнутое окно в превью не рисуется.
/// </summary>
public sealed class WindowThumbnail : IDisposable
{
    private IntPtr _handle;

    /// <param name="target">Наше окно, где рисовать.</param>
    /// <param name="source">Окно, которое показывать.</param>
    public WindowThumbnail(IntPtr target, IntPtr source)
    {
        Source = source;
        if (DwmRegisterThumbnail(target, source, out var handle) == 0)
            _handle = handle;
    }

    public IntPtr Source { get; }

    /// <summary>Превью заведено (Windows согласилась).</summary>
    public bool Ok => _handle != IntPtr.Zero;

    /// <summary>Размер картинки окна (только внутренняя часть, без рамки); не вышло — 0×0.</summary>
    public (int Width, int Height) SourceSize()
    {
        if (!Ok)
            return (0, 0);
        // Показываем только внутреннюю часть окна (без рамки и заголовка) — её размер; не вышло — размер от DWM
        if (GetClientRect(Source, out var client) && client.Right > 0 && client.Bottom > 0)
            return (client.Right, client.Bottom);
        return DwmQueryThumbnailSourceSize(_handle, out var size) == 0 ? (size.X, size.Y) : (0, 0);
    }

    /// <summary>Где рисовать — в пикселях внутренней части нашего окна; null — спрятать.</summary>
    public void Show(PixelRect? at)
    {
        if (!Ok)
            return;
        var props = new ThumbnailProperties
        {
            Flags = DwmTnpVisible | DwmTnpRectDestination | DwmTnpOpacity | DwmTnpSourceClientAreaOnly,
            Visible = at is not null,
            Opacity = 255,
            SourceClientAreaOnly = true,
        };
        if (at is { } r)
            props.Destination = new Rect { Left = r.X, Top = r.Y, Right = r.Right, Bottom = r.Bottom };
        DwmUpdateThumbnailProperties(_handle, ref props);
    }

    public void Dispose()
    {
        if (_handle == IntPtr.Zero)
            return;
        DwmUnregisterThumbnail(_handle);
        _handle = IntPtr.Zero;
    }

    private const uint DwmTnpRectDestination = 0x1, DwmTnpOpacity = 0x4, DwmTnpVisible = 0x8, DwmTnpSourceClientAreaOnly = 0x10;

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Size
    {
        public int X, Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ThumbnailProperties
    {
        public uint Flags;
        public Rect Destination;
        public Rect Source;
        public byte Opacity;
        [MarshalAs(UnmanagedType.Bool)] public bool Visible;
        [MarshalAs(UnmanagedType.Bool)] public bool SourceClientAreaOnly;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmRegisterThumbnail(IntPtr destination, IntPtr source, out IntPtr thumbnail);

    [DllImport("dwmapi.dll")]
    private static extern int DwmUnregisterThumbnail(IntPtr thumbnail);

    [DllImport("dwmapi.dll")]
    private static extern int DwmUpdateThumbnailProperties(IntPtr thumbnail, ref ThumbnailProperties properties);

    [DllImport("dwmapi.dll")]
    private static extern int DwmQueryThumbnailSourceSize(IntPtr thumbnail, out Size size);

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr window, out Rect rect);
}
