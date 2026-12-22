using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Notes.Core.Layout;

namespace Notes.App.Layout;

/// <summary>Превью на панели: окно клиента, подпись (ник), свёрнуто ли, главное ли (тогда ячейка пустая).</summary>
public sealed record ThumbnailItem(IntPtr Window, string Caption, bool Minimized, bool Main);

/// <summary>
/// Панель «Окна игр» сбоку экрана: сетка живых превью клиентов с ником под каждым. Картинку рисует Windows
/// (<see cref="WindowThumbnail"/>) поверх серого прямоугольника ячейки; щелчок по ячейке — этот клиент становится главным.
/// </summary>
public partial class ThumbnailPanel : Window
{
    private const double CaptionHeight = 20, Gap = 6;
    // Пока размер окна игры неизвестен — ячейка такой формы (ширина : высота)
    private const double Aspect = 4.0 / 3.0;

    private static readonly Brush Idle = new SolidColorBrush(Color.FromRgb(0x2A, 0x31, 0x40));
    private static readonly Brush Hover = (Brush)Application.Current.FindResource("Accent");

    private readonly Action<IntPtr> _choose;
    private readonly Dictionary<IntPtr, Slot> _slots = new();
    private List<ThumbnailItem> _items = new();
    private IntPtr _handle;
    private int _columns = 2;
    private PixelRect? _at;
    // Размер окна игры, под который сейчас сделаны ячейки
    private (int Width, int Height) _source;

    private sealed class Slot(Border frame, Grid screen, TextBlock caption, WindowThumbnail thumbnail)
    {
        public Border Frame { get; } = frame;
        public Grid Screen { get; } = screen;
        public TextBlock Caption { get; } = caption;
        public WindowThumbnail Thumbnail { get; } = thumbnail;
    }

    /// <param name="choose">Щёлкнули по превью этого окна.</param>
    public ThumbnailPanel(Action<IntPtr> choose)
    {
        InitializeComponent();
        _choose = choose;
        SourceInitialized += (_, _) =>
        {
            _handle = new WindowInteropHelper(this).Handle;
            if (_at is { } at)
                ScreenWindows.PlaceOnTop(_handle, at);
        };
        SizeChanged += (_, _) => Arrange();
        Closed += (_, _) =>
        {
            foreach (var slot in _slots.Values)
                slot.Thumbnail.Dispose();
            _slots.Clear();
        };
    }

    /// <summary>Встать в <paramref name="at"/> (пиксели экрана), превью — по <paramref name="columns"/> в ряд.</summary>
    public void PlaceAt(PixelRect at, int columns)
    {
        _at = at;
        _columns = Math.Max(1, columns);
        Slots.Columns = _columns;
        if (_handle != IntPtr.Zero)
            ScreenWindows.PlaceOnTop(_handle, at);
        Arrange();
    }

    /// <summary>Выйти вперёд (не делая активной): активным стало окно с панели.</summary>
    public void BringToFront()
    {
        if (_handle != IntPtr.Zero)
            ScreenWindows.BringToTop(_handle);
    }

    /// <summary>Какие окна показать, по порядку. Те же окна — превью остаются, меняются только подписи и пустая ячейка.</summary>
    public void Display(IReadOnlyList<ThumbnailItem> items)
    {
        if (_handle == IntPtr.Zero)
            return;

        var same = items.Select(i => i.Window).SequenceEqual(_items.Select(i => i.Window));
        _items = items.ToList();
        foreach (var item in items)
        {
            if (!_slots.TryGetValue(item.Window, out var slot))
                _slots[item.Window] = slot = NewSlot(item.Window);
            slot.Caption.Text = item.Minimized ? item.Caption + " · свёрнуто" : item.Caption;
            // Hidden, а не Collapsed: место в сетке остаётся за окном
            slot.Frame.Visibility = item.Main ? Visibility.Hidden : Visibility.Visible;
        }

        Empty.Visibility = items.All(i => i.Main) ? Visibility.Visible : Visibility.Collapsed;
        if (same)
        {
            // Окно встаёт на место главного чуть позже просьбы (ScreenWindows.Move) — новый размер меняет и форму ячеек
            if (SourceSize() == _source)
                UpdateThumbnails();
            else
                Arrange();
            return;
        }

        foreach (var gone in _slots.Keys.Where(w => items.All(i => i.Window != w)).ToList())
        {
            _slots[gone].Thumbnail.Dispose();
            _slots.Remove(gone);
        }

        Slots.Children.Clear();
        foreach (var item in items)
            Slots.Children.Add(_slots[item.Window].Frame);
        Arrange();
    }

    private Slot NewSlot(IntPtr window)
    {
        var screen = new Grid { Background = Brushes.Black };
        var caption = new TextBlock
        {
            Foreground = Brushes.White, FontWeight = FontWeights.SemiBold, Height = CaptionHeight, Padding = new Thickness(4, 2, 4, 0),
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        DockPanel.SetDock(caption, Dock.Bottom);
        var body = new DockPanel { LastChildFill = true };
        body.Children.Add(caption);
        body.Children.Add(screen);
        var frame = new Border
        {
            BorderThickness = new Thickness(2), BorderBrush = Idle, Background = Idle, Margin = new Thickness(Gap / 2), Cursor = Cursors.Hand,
            Child = body, ToolTip = "Щёлкните — это окно станет большим",
        };
        frame.MouseEnter += (_, _) => frame.BorderBrush = Hover;
        frame.MouseLeave += (_, _) => frame.BorderBrush = Idle;
        frame.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            _choose(window);
        };
        return new Slot(frame, screen, caption, new WindowThumbnail(_handle, window));
    }

    // Крестик: закрыть панель — модуль выключит раскладку (как переключателем в настройках)
    private void CloseClick(object sender, RoutedEventArgs e) => Close();

    // Высота картинок: все ряды помещаются по высоте панели, форма — как у окна игры
    private void Arrange()
    {
        if (_slots.Count == 0 || ActualWidth <= 0)
            return;

        var width = (ActualWidth - 12) / _columns - Gap - 4;
        var rows = (int)Math.Ceiling((double)_items.Count / _columns);
        var fit = (ActualHeight - 12 - CloseButton.ActualHeight) / Math.Max(1, rows) - Gap - 4 - CaptionHeight;
        _source = SourceSize();
        var aspect = _source is { Width: > 0, Height: > 0 } ? (double)_source.Width / _source.Height : Aspect;
        var height = Math.Max(20, Math.Min(width / aspect, fit));
        foreach (var slot in _slots.Values)
            slot.Screen.Height = height;
        UpdateLayout();
        UpdateThumbnails();
    }

    // По размеру этого окна — форма всех ячеек
    private (int Width, int Height) SourceSize() => _slots.Count > 0 ? _slots.Values.First().Thumbnail.SourceSize() : default;

    // Где рисовать каждое превью — в пикселях окна: место серого прямоугольника, без искажения
    private void UpdateThumbnails()
    {
        if (PresentationSource.FromVisual(this)?.CompositionTarget is not { } target)
            return;
        var toPixels = target.TransformToDevice;
        foreach (var slot in _slots.Values)
        {
            if (!slot.Screen.IsVisible)
            {
                slot.Thumbnail.Show(null);
                continue;
            }

            var topLeft = toPixels.Transform(slot.Screen.TransformToAncestor(this).Transform(new Point(0, 0)));
            var size = toPixels.Transform(new Point(slot.Screen.ActualWidth, slot.Screen.ActualHeight));
            var cell = new PixelRect((int)Math.Round(topLeft.X), (int)Math.Round(topLeft.Y), (int)size.X, (int)size.Y);
            var (w, h) = slot.Thumbnail.SourceSize();
            slot.Thumbnail.Show(LayoutGeometry.Fit(w, h, cell));
        }
    }
}
