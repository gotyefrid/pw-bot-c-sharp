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
        _layout.DropClosedExclusions();
        Fill();

        EnabledBox.Click += (_, _) => Apply();
        LeftBox.Checked += (_, _) => Apply();
        RightBox.Checked += (_, _) => Apply();
        StretchBox.Click += (_, _) => Apply();
        MonitorBox.SelectionChanged += (_, _) => Apply();
        WidthBox.SelectionChanged += (_, _) => Apply();
        ColumnsBox.SelectionChanged += (_, _) => Apply();
        // Список открытых окон — каждый раз при открытии: окна приходят и уходят
        AddBox.DropDownOpened += (_, _) => AddBox.ItemsSource = OpenWindows.List()
            .Where(w => _layout.Settings.Extra.All(e => !(string.Equals(e.Process, w.Process, System.StringComparison.OrdinalIgnoreCase) && e.Title == w.Title)))
            .OrderBy(w => w.Process).ThenBy(w => w.Title).ToList();
        AddBox.SelectionChanged += (_, _) => AddExtra();
        ExcludeBox.DropDownOpened += (_, _) => ExcludeBox.ItemsSource = OpenWindows.Clients()
            .Where(w => !Exclusions.Contains(_layout.Settings.Excluded, w.Title, w.Pid))
            .OrderBy(w => w.Pid).Select(w => new ClientChoice(w)).ToList();
        ExcludeBox.SelectionChanged += (_, _) => AddExcluded();
        _layout.Changed += Fill;
        Closed += (_, _) => _layout.Changed -= Fill;
    }

    // Показать настройки модуля (и после выключения не отсюда — крестиком на панели)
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
        FillExtra();
        FillExcluded();
        _filling = false;
    }

    // Добавленные окна: название, программа, открыто ли сейчас; «Растягивать» и крестик у каждого
    private void FillExtra()
    {
        ExtraList.Children.Clear();
        foreach (var (match, index) in _layout.ExtraStatus().Select((m, i) => (m, i)))
        {
            var row = new DockPanel { Margin = new Thickness(0, 3, 0, 3) };
            var remove = new Button { Style = (Style)FindResource("FlatButton"), Content = "✕", Padding = new Thickness(4, 0, 4, 0), ToolTip = "Убрать с панели" };
            remove.Click += (_, _) => Change(s => s.Extra.RemoveAt(index));
            DockPanel.SetDock(remove, Dock.Right);
            var stretch = new CheckBox
            {
                Style = (Style)FindResource("Switch"), Content = "Растягивать", IsChecked = match.Wanted.Stretch, Margin = new Thickness(8, 0, 6, 0),
                ToolTip = "На всё место главного окна. Другая игра может от этого сменить разрешение — тогда выключите",
            };
            stretch.Click += (_, _) => Change(s => s.Extra[index].Stretch = stretch.IsChecked == true);
            DockPanel.SetDock(stretch, Dock.Right);
            var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            text.Children.Add(new TextBlock { Text = match.Wanted.Title, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = match.Wanted.Title });
            text.Children.Add(new TextBlock
            {
                Style = (Style)FindResource("Muted"), Text = match.Found is null ? match.Wanted.Process + " · не открыто" : match.Wanted.Process,
            });
            row.Children.Add(remove);
            row.Children.Add(stretch);
            row.Children.Add(text);
            ExtraList.Children.Add(row);
        }
    }

    private void AddExtra()
    {
        if (_filling || AddBox.SelectedItem is not OpenWindow window)
            return;
        Change(s => s.Extra.Add(new ExtraWindow { Process = window.Process, Title = window.Title }));
        _filling = true;
        AddBox.SelectedIndex = -1;
        _filling = false;
    }

    // Исключения: ник или заголовок, программа и как держится (по нику или по PID, пока клиент открыт); крестик у каждого
    private void FillExcluded()
    {
        ExcludedList.Children.Clear();
        foreach (var (match, index) in _layout.ExcludedStatus().Select((m, i) => (m, i)))
        {
            var row = new DockPanel { Margin = new Thickness(0, 3, 0, 3) };
            var remove = new Button { Style = (Style)FindResource("FlatButton"), Content = "✕", Padding = new Thickness(4, 0, 4, 0), ToolTip = "Вернуть на панель" };
            remove.Click += (_, _) => Change(s => s.Excluded.RemoveAt(index));
            DockPanel.SetDock(remove, Dock.Right);
            var wanted = match.Wanted;
            var how = wanted.Pid != 0 ? $"PID {wanted.Pid} · пока открыто" : match.Open ? "по нику" : "по нику · не открыто";
            var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            text.Children.Add(new TextBlock { Text = wanted.Title, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = wanted.Title });
            text.Children.Add(new TextBlock { Style = (Style)FindResource("Muted"), Text = $"{wanted.Process} · {how}" });
            row.Children.Add(remove);
            row.Children.Add(text);
            ExcludedList.Children.Add(row);
        }
    }

    private void AddExcluded()
    {
        if (_filling || ExcludeBox.SelectedItem is not ClientChoice choice)
            return;
        Change(s => s.Excluded.Add(Exclusions.For(choice.Window)));
        _filling = true;
        ExcludeBox.SelectedIndex = -1;
        _filling = false;
    }

    private void Change(System.Action<LayoutSettings> change)
    {
        var s = _layout.Settings.Clone();
        change(s);
        _layout.Update(s);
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
