using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Notes.Core.Clients;
using Notes.Core.Layout;
using Xunit;

namespace Notes.Tests.Layout;

/// <summary>
/// Окно игры занято (загрузка) и сообщений не разбирает: просьбы к нему не ждут, а исполняет оно их, когда освободится. Окно —
/// своё, в другом потоке, за краем экрана.
/// </summary>
public sealed class ScreenWindowsTests : IDisposable
{
    private static readonly PixelRect Target = new(-19000, -18000, 640, 480);
    private readonly ManualResetEventSlim _free = new(), _done = new();
    private readonly Thread _game;
    private IntPtr _window;

    public ScreenWindowsTests()
    {
        using var ready = new ManualResetEventSlim();
        _game = new Thread(() =>
        {
            _window = CreateWindowEx(ToolWindow | NoActivate, "STATIC", "", OverlappedWindow, -20000, -20000, 300, 200, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            ShowWindow(_window, ShowMinNoActive);
            ready.Set();
            _free.Wait();
            while (!_done.Wait(5))
            {
                while (PeekMessage(out var message, IntPtr.Zero, 0, 0, 1))
                    DispatchMessage(ref message);
            }
            DestroyWindow(_window);
        }) { IsBackground = true };
        _game.Start();
        ready.Wait();
    }

    public void Dispose()
    {
        _free.Set();
        _done.Set();
        _game.Join();
    }

    [Fact]
    public void Move_BusyMinimizedWindow_NotWaited_RestoredAndPlacedLater()
    {
        Assert.True(NotWaited(() => ScreenWindows.Move(_window, Target)));
        Assert.True(ScreenWindows.IsMinimized(_window));

        _free.Set();

        Assert.True(Later(() => !ScreenWindows.IsMinimized(_window) && ScreenWindows.WindowRect(_window) == Target));
    }

    [Fact]
    public void PlaceBelow_BusyMinimizedWindow_NotWaited_RestoredLater()
    {
        var above = CreateWindowEx(ToolWindow | NoActivate, "STATIC", "", OverlappedWindow, -20000, -20000, 10, 10, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        try
        {
            Assert.True(NotWaited(() => NativeWindows.PlaceBelow(_window, above)));

            _free.Set();

            Assert.True(Later(() => !ScreenWindows.IsMinimized(_window) && VisibleBelow(above) == _window));
        }
        finally
        {
            DestroyWindow(above);
        }
    }

    // Окна уже нет — «не дала передвинуть» по-прежнему видно сразу
    [Fact]
    public void Move_ClosedWindow_False()
    {
        Dispose();

        Assert.False(ScreenWindows.Move(_window, Target));
    }

    private static bool NotWaited(Func<bool> ask)
    {
        var asked = Task.Run(ask);
        return asked.Wait(TimeSpan.FromSeconds(3)) && asked.Result;
    }

    // Между окнами бывают скрытые служебные окна Windows — их пропускаем
    private static IntPtr VisibleBelow(IntPtr window)
    {
        do
            window = GetWindow(window, Next);
        while (window != IntPtr.Zero && !NativeWindows.IsVisible(window));
        return window;
    }

    private static bool Later(Func<bool> done)
    {
        var watch = Stopwatch.StartNew();
        while (!done())
        {
            if (watch.Elapsed > TimeSpan.FromSeconds(5))
                return false;
            Thread.Sleep(10);
        }
        return true;
    }

    private const uint OverlappedWindow = 0x00CF0000, ToolWindow = 0x80, NoActivate = 0x08000000, Next = 2;
    private const int ShowMinNoActive = 7;

    [StructLayout(LayoutKind.Sequential)]
    private struct Message
    {
        public IntPtr Window;
        public uint Id;
        public IntPtr WParam, LParam;
        public uint Time;
        public int X, Y;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowEx(uint exStyle, string className, string title, uint style, int x, int y, int width, int height,
        IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr window);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr window, int command);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr window, uint relation);

    [DllImport("user32.dll", EntryPoint = "PeekMessageW")]
    private static extern bool PeekMessage(out Message message, IntPtr window, uint first, uint last, uint remove);

    [DllImport("user32.dll", EntryPoint = "DispatchMessageW")]
    private static extern IntPtr DispatchMessage(ref Message message);
}
