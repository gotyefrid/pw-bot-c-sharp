using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Threading;
using Notes.Core.Clients;
using Notes.Core.Layout;
using Notes.Core.Logging;

namespace Notes.App.Layout;

/// <summary>
/// «Окна игр» — отдельный модуль окна бота: главный клиент большой, остальные — живые превью на панели сбоку
/// (<see cref="ThumbnailPanel"/>). Щелчок по превью — этот клиент встаёт на место главного и становится активным, прежний
/// уходит за него и появляется на панели. Все клиенты стоят в одном месте друг под другом и не сворачиваются: превью
/// свёрнутого окна Windows не рисует. Персонажей, ботов и игру не трогает — только окна. Настройки — layout.json.
/// </summary>
public sealed class GameWindowsLayout : IDisposable
{
    // Как часто смотреть, какие окна игры есть и какое из них активное (переключились Alt+Tab — главный теперь он)
    private static readonly TimeSpan Every = TimeSpan.FromMilliseconds(500);

    private readonly LayoutFile _file;
    private readonly Func<ILogger> _log;
    private readonly DispatcherTimer _timer;
    // Окна, уже поставленные на место главного: новые клиенты ставятся, когда появятся
    private readonly HashSet<IntPtr> _placed = new();
    private ThumbnailPanel? _panel;
    private IntPtr _main;

    /// <param name="folder">Папка бота: layout.json.</param>
    /// <param name="log">Куда писать (лог окна выбранной вкладки).</param>
    public GameWindowsLayout(string folder, Func<ILogger> log)
    {
        _file = new LayoutFile(folder);
        _log = log;
        Settings = _file.Load(out var problem);
        if (problem is not null)
            _log().Warning("Окна игр: " + problem);
        _timer = new DispatcherTimer { Interval = Every };
        _timer.Tick += (_, _) => Refresh();
    }

    /// <summary>Текущие настройки (менять — через <see cref="Update"/>).</summary>
    public LayoutSettings Settings { get; private set; }

    /// <summary>Включили или выключили (окну настроек — обновить переключатель).</summary>
    public event Action? Changed;

    /// <summary>Окно бота показано: была включена в прошлый раз — включить.</summary>
    public void StartUp()
    {
        if (Settings.Enabled)
            TurnOn();
    }

    /// <summary>Новые настройки: сохранить и сразу разложить окна заново.</summary>
    public void Update(LayoutSettings settings)
    {
        var wasOn = Settings.Enabled;
        Settings = settings.Clone();
        if (_file.TrySave(Settings) is { } problem)
            _log().Warning("Окна игр: настройки не сохранены — " + problem);

        if (Settings.Enabled && !wasOn)
            TurnOn();
        else if (!Settings.Enabled && wasOn)
            TurnOff();
        else if (Settings.Enabled)
            Relayout();
        Changed?.Invoke();
    }

    private void TurnOn()
    {
        if (ScreenWindows.Screen(Settings.Monitor) is null)
        {
            _log().Warning("Окна игр: монитор не найден");
            return;
        }

        // Сначала место панели и окон, потом показать: панель сразу встаёт на своё место, а не посреди экрана
        _panel = new ThumbnailPanel(Choose);
        _panel.Closed += PanelClosed;
        Relayout();
        _panel.Show();
        Refresh();
        _log().Info("Окна игр: включено");
        _timer.Start();
    }

    private void TurnOff()
    {
        _timer.Stop();
        _placed.Clear();
        _main = IntPtr.Zero;
        if (_panel is { } panel)
        {
            _panel = null;
            panel.Closed -= PanelClosed;
            panel.Close();
        }
        _log().Info("Окна игр: выключено — окна игры остались, где стоят");
    }

    // Панель закрыли сами (Alt+F4) — выключаем, как переключателем
    private void PanelClosed(object? sender, EventArgs e)
    {
        _panel = null;
        Update(WithEnabled(false));
    }

    private LayoutSettings WithEnabled(bool on)
    {
        var settings = Settings.Clone();
        settings.Enabled = on;
        return settings;
    }

    // Настройки сменились или только включили: панель — на место, все клиенты — на место главного
    private void Relayout()
    {
        if (_panel is null || ScreenWindows.Screen(Settings.Monitor) is not { } screen)
            return;
        var (_, panel) = LayoutGeometry.Split(screen.Work, Settings.Side, Settings.PanelPercent);
        _panel.PlaceAt(panel, Settings.Columns);
        _placed.Clear();
        Refresh();
    }

    private void Refresh()
    {
        if (_panel is null)
            return;

        var windows = NativeWindows.FindClientWindows();
        _placed.IntersectWith(windows.Select(w => w.Window));
        var foreground = ScreenWindows.Foreground();
        if (windows.Any(w => w.Window == foreground))
            _main = foreground;
        else if (windows.All(w => w.Window != _main))
            _main = windows.Count > 0 ? windows[0].Window : IntPtr.Zero;

        foreach (var (window, _) in windows)
        {
            if (_placed.Add(window))
                Place(window);
        }

        _panel.Display(windows.Where(w => w.Window != _main)
            .Select(w => new ThumbnailItem(w.Window, LayoutGeometry.Caption(NativeWindows.GetTitle(w.Window), w.Pid),
                ScreenWindows.IsMinimized(w.Window)))
            .ToList());
    }

    // Окно клиента — на место главного (размер — по настройке «Растягивать»)
    private void Place(IntPtr window)
    {
        if (ScreenWindows.Screen(Settings.Monitor) is not { } screen)
            return;
        var (main, _) = LayoutGeometry.Split(screen.Work, Settings.Side, Settings.PanelPercent);
        var to = LayoutGeometry.Place(ScreenWindows.WindowRect(window), ScreenWindows.VisibleRect(window), main, Settings.Stretch);
        if (!ScreenWindows.Move(window, to))
            _log().Warning($"Окна игр: Windows не дала передвинуть окно «{NativeWindows.GetTitle(window)}»");
    }

    // Щёлкнули по превью: этот клиент — главный
    private void Choose(IntPtr window)
    {
        Place(window);
        _placed.Add(window);
        if (!ScreenWindows.Activate(window))
            _log().Info($"Окна игр: Windows не дала сделать окно «{NativeWindows.GetTitle(window)}» активным");
        _main = window;
        Refresh();
    }

    public void Dispose()
    {
        _timer.Stop();
        if (_panel is { } panel)
        {
            _panel = null;
            panel.Closed -= PanelClosed;
            panel.Close();
        }
    }
}
