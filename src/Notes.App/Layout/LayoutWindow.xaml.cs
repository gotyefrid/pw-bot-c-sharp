using System.Linq;
using System.Windows;
using System.Windows.Controls;
using Notes.Core.Layout;

namespace Notes.App.Layout;

/// <summary>Окно настроек «Окна игр» (кнопка в шапке бота). Любая правка — сразу в модуль: сохраняется и раскладывает окна заново.</summary>
public partial class LayoutWindow : Window
{
    private static readonly int[] Widths = [25, 30, 35, 40, 50];
    private static readonly int[] Columns = [1, 2, 3];

    private readonly GameWindowsLayout _layout;
    private bool _filling;

    public LayoutWindow(GameWindowsLayout layout)
    {
        InitializeComponent();
        _layout = layout;
        WidthBox.ItemsSource = Widths.Select(w => $"{w} %").ToList();
        ColumnsBox.ItemsSource = Columns;
        Fill();

        EnabledBox.Click += (_, _) => Apply();
        LeftBox.Checked += (_, _) => Apply();
        RightBox.Checked += (_, _) => Apply();
        StretchBox.Click += (_, _) => Apply();
        MonitorBox.SelectionChanged += (_, _) => Apply();
        WidthBox.SelectionChanged += (_, _) => Apply();
        ColumnsBox.SelectionChanged += (_, _) => Apply();
        _layout.Changed += Fill;
        Closed += (_, _) => _layout.Changed -= Fill;
    }

    // Показать настройки модуля (и после выключения панели не отсюда — Alt+F4 по ней)
    private void Fill()
    {
        _filling = true;
        var s = _layout.Settings;
        EnabledBox.IsChecked = s.Enabled;
        var screens = ScreenWindows.Screens();
        MonitorBox.ItemsSource = screens.Select((m, i) => $"{i + 1} — {m.Bounds.Width}×{m.Bounds.Height}" + (m.Primary ? ", главный" : "")).ToList();
        MonitorBox.SelectedIndex = s.Monitor >= 0 && s.Monitor < screens.Count ? s.Monitor : screens.FindIndex(m => m.Primary);
        LeftBox.IsChecked = s.Side == PanelSide.Left;
        RightBox.IsChecked = s.Side == PanelSide.Right;
        WidthBox.SelectedIndex = Nearest(Widths, s.PanelPercent);
        ColumnsBox.SelectedIndex = Nearest(Columns, s.Columns);
        StretchBox.IsChecked = s.Stretch;
        _filling = false;
    }

    private static int Nearest(int[] values, int value)
        => values.Select((v, i) => (Distance: System.Math.Abs(v - value), Index: i)).OrderBy(x => x.Distance).First().Index;

    private void Apply()
    {
        if (_filling)
            return;
        var s = _layout.Settings.Clone();
        s.Enabled = EnabledBox.IsChecked == true;
        s.Monitor = System.Math.Max(0, MonitorBox.SelectedIndex);
        s.Side = LeftBox.IsChecked == true ? PanelSide.Left : PanelSide.Right;
        s.PanelPercent = Widths[System.Math.Max(0, WidthBox.SelectedIndex)];
        s.Columns = Columns[System.Math.Max(0, ColumnsBox.SelectedIndex)];
        s.Stretch = StretchBox.IsChecked == true;
        _layout.Update(s);
    }
}
