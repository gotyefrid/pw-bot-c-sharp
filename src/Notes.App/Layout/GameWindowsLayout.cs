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
/// возвращается в свою ячейку панели (у главного она пустая — остальные не переезжают). Кроме клиентов PW — окна, добавленные вручную (другая игра, браузер); клиенты из
/// исключений модуль не трогает (<see cref="Exclusions"/>). Панель — не «поверх всех»: другое окно (браузер) её закрывает, а
/// стало активным окно с панели — она выходит вперёд вместе с ним. Все окна
/// стоят в одном месте друг под другом и не сворачиваются: превью свёрнутого окна Windows не рисует. Персонажей, ботов и игру не трогает — только окна. Настройки — layout.json.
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
    // Активное окно в прошлый раз: панель выходит вперёд, только когда активным стало окно с панели, — один раз, не споря с другими
    private IntPtr _foreground;
    private List<Entry> _entries = new();
    // Порядок ячеек панели: новое окно — в конец (PID у нового клиента бывает меньше, чем у открытых)
    private readonly List<IntPtr> _order = new();

    /// <param name="folder">Папка бота: layout.json.</param>
    /// <param name="log">Куда писать (лог окна выбранной вкладки).</param>
    public GameWindowsLayout(string folder, Func<ILogger> log)
    {
        _file = new LayoutFile(folder);
        _log = log;
        Settings = _file.Load(out var problem);
        if (problem is not null)
            _log().Warning("Окна игр: " + problem);
        DropClosedExclusions();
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
        Save();

        if (Settings.Enabled && !wasOn)
            TurnOn();
        else if (!Settings.Enabled && wasOn)
            TurnOff();
        else if (Settings.Enabled)
            Relayout();
        Changed?.Invoke();
    }

    /// <summary>
    /// Убрать исключения по PID, чьи клиенты закрыты. Окна не раскладывает заново: остальные клиенты остаются, где стоят.
    /// </summary>
    public void DropClosedExclusions()
    {
        var left = Exclusions.WithoutClosed(Settings.Excluded, e => OpenWindows.IsRunning(e.Pid, e.Process));
        if (left.Count == Settings.Excluded.Count)
            return;
        var settings = Settings.Clone();
        settings.Excluded = left;
        Settings = settings;
        Save();
        Changed?.Invoke();
    }

    private void Save()
    {
        if (_file.TrySave(Settings) is { } problem)
            _log().Warning("Окна игр: настройки не сохранены — " + problem);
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
        _order.Clear();
        _main = IntPtr.Zero;
        _foreground = IntPtr.Zero;
        if (_panel is { } panel)
        {
            _panel = null;
            panel.Closed -= PanelClosed;
            panel.Close();
        }
        _log().Info("Окна игр: выключено — окна игры остались, где стоят");
    }

    // Панель закрыли (крестик в её углу, Alt+F4) — выключаем, как переключателем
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

    // Окно на панели: клиент PW или добавленное вручную; растягивать ли на место главного
    private sealed record Entry(IntPtr Window, string Caption, bool Stretch);

    /// <summary>Добавленные вручную окна и какие из них сейчас открыты — для окна настроек.</summary>
    public List<ExtraMatch> ExtraStatus() => OpenWindows.Match(Settings.Extra, Settings.Extra.Count > 0 ? OpenWindows.List() : []);

    /// <summary>Исключения и открыты ли сейчас их клиенты — для окна настроек.</summary>
    public List<ExcludedMatch> ExcludedStatus()
    {
        var clients = Settings.Excluded.Count > 0 ? OpenWindows.Clients() : [];
        return Settings.Excluded
            .Select(e => new ExcludedMatch(e, clients.Any(c => Exclusions.Contains([e], c.Title, c.Pid))))
            .ToList();
    }

    // Клиенты PW по возрастанию PID без исключённых, за ними — добавленные вручную, как в списке настроек
    private List<Entry> Entries()
    {
        var entries = NativeWindows.FindClientWindows()
            .Select(w => (w.Window, w.Pid, Title: NativeWindows.GetTitle(w.Window)))
            .Where(w => !Exclusions.Contains(Settings.Excluded, w.Title, w.Pid))
            .Select(w => new Entry(w.Window, LayoutGeometry.Caption(w.Title, w.Pid), Settings.Stretch))
            .ToList();
        foreach (var match in ExtraStatus())
        {
            if (match.Found is { } found && entries.All(e => e.Window != found.Window))
                entries.Add(new Entry(found.Window, found.Title, match.Wanted.Stretch));
        }
        return entries;
    }

    private void Refresh()
    {
        if (_panel is null)
            return;

        DropClosedExclusions();
        var entries = Entries();
        _order.RemoveAll(w => entries.All(e => e.Window != w));
        _order.AddRange(entries.Select(e => e.Window).Except(_order));
        entries = entries.OrderBy(e => _order.IndexOf(e.Window)).ToList();
        _entries = entries;
        _placed.IntersectWith(entries.Select(w => w.Window));
        var foreground = ScreenWindows.Foreground();
        var switched = foreground != _foreground;
        _foreground = foreground;
        if (entries.Any(w => w.Window == foreground))
        {
            _main = foreground;
            if (switched)
                _panel.BringToFront();
        }
        else if (entries.All(w => w.Window != _main))
            _main = entries.Count > 0 ? entries[0].Window : IntPtr.Zero;

        foreach (var entry in entries)
        {
            if (_placed.Add(entry.Window))
                Place(entry);
        }

        _panel.Display(entries
            .Select(w => new ThumbnailItem(w.Window, w.Caption, ScreenWindows.IsMinimized(w.Window), w.Window == _main))
            .ToList());
    }

    // Окно — на место главного; растянуть под всё место — по его настройке
    private void Place(Entry entry)
    {
        if (ScreenWindows.Screen(Settings.Monitor) is not { } screen)
            return;
        var (main, _) = LayoutGeometry.Split(screen.Work, Settings.Side, Settings.PanelPercent);
        var to = LayoutGeometry.Place(ScreenWindows.WindowRect(entry.Window), ScreenWindows.VisibleRect(entry.Window), main, entry.Stretch);
        if (!ScreenWindows.Move(entry.Window, to))
            _log().Warning($"Окна игр: Windows не дала передвинуть окно «{entry.Caption}»");
    }

    // Щёлкнули по превью: это окно — главное
    private void Choose(IntPtr window)
    {
        if (_entries.FirstOrDefault(e => e.Window == window) is { } entry)
            Place(entry);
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
