using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace Notes.App;

/// <summary>
/// Выбор одного варианта с поиском: щелчок (или просто начать печатать) — список, сверху строка поиска, ищется по любой
/// части названия. Как <see cref="TagPicker"/>, только выбирается одно — <see cref="Value"/> (имя варианта).
/// </summary>
public partial class ChoicePicker : UserControl
{
    public static readonly DependencyProperty OptionsProperty = DependencyProperty.Register(
        nameof(Options), typeof(IReadOnlyList<PickOption>), typeof(ChoicePicker), new PropertyMetadata(null, OnShownChanged));

    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
        nameof(Value), typeof(string), typeof(ChoicePicker),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnShownChanged));

    public static readonly DependencyProperty ValueTextProperty = DependencyProperty.Register(
        nameof(ValueText), typeof(string), typeof(ChoicePicker),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnShownChanged));

    public static readonly DependencyProperty PlaceholderProperty = DependencyProperty.Register(
        nameof(Placeholder), typeof(string), typeof(ChoicePicker), new PropertyMetadata(null, OnShownChanged));

    public static readonly DependencyProperty OptionsSourceProperty = DependencyProperty.Register(
        nameof(OptionsSource), typeof(Func<IReadOnlyList<PickOption>>), typeof(ChoicePicker), new PropertyMetadata(null, OnShownChanged));

    // Что в открытом списке: меняющиеся варианты берутся при открытии
    private IReadOnlyList<PickOption> _listed = [];

    public ChoicePicker() => InitializeComponent();

    /// <summary>Варианты по порядку — как в списке.</summary>
    public IReadOnlyList<PickOption>? Options
    {
        get => (IReadOnlyList<PickOption>?)GetValue(OptionsProperty);
        set => SetValue(OptionsProperty, value);
    }

    /// <summary>Варианты, которые меняются (корм в сумке), — вместо <see cref="Options"/>: берутся заново при каждом открытии списка.</summary>
    public Func<IReadOnlyList<PickOption>>? OptionsSource
    {
        get => (Func<IReadOnlyList<PickOption>>?)GetValue(OptionsSourceProperty);
        set => SetValue(OptionsSourceProperty, value);
    }

    private IReadOnlyList<PickOption> CurrentOptions() => OptionsSource?.Invoke() ?? Options ?? [];

    /// <summary>Имя выбранного варианта (<see cref="PickOption.Name"/>).</summary>
    public string? Value
    {
        get => (string?)GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    /// <summary>
    /// Подпись выбранного варианта — пишется при выборе (название скилла): по ней видно, что выбрано, и когда вариантов нет
    /// (бот не подключён, сценарий другого персонажа).
    /// </summary>
    public string? ValueText
    {
        get => (string?)GetValue(ValueTextProperty);
        set => SetValue(ValueTextProperty, value);
    }

    /// <summary>Что показать, когда выбранного нет среди вариантов и подписи нет («Выберите скилл»); не задано — имя как есть.</summary>
    public string? Placeholder
    {
        get => (string?)GetValue(PlaceholderProperty);
        set => SetValue(PlaceholderProperty, value);
    }

    // Варианта с таким именем нет (вид из другой версии бота, скилл другого персонажа) — подпись, иначе подсказка или имя как есть
    private static void OnShownChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var picker = (ChoicePicker)d;
        picker.Shown.Text = picker.CurrentOptions().FirstOrDefault(o => o.Name == picker.Value)?.Text
                            ?? NonEmpty(picker.ValueText) ?? picker.Placeholder ?? picker.Value ?? "";
    }

    private static string? NonEmpty(string? text) => string.IsNullOrEmpty(text) ? null : text;

    private void BoxClicked(object sender, RoutedEventArgs e) => Open("");

    private void BoxKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.Down or Key.F4 || e.SystemKey == Key.Down)
        {
            Open("");
            e.Handled = true;
        }
    }

    // Начали печатать на закрытом списке — открыть его, напечатанное — в поиск
    private void BoxTextInput(object sender, TextCompositionEventArgs e)
    {
        if (e.Text.Length == 0 || char.IsControl(e.Text[0]))
            return;
        Open(e.Text);
        e.Handled = true;
    }

    private void Open(string search)
    {
        _listed = CurrentOptions();
        OptionList.Tag = WidestRow(_listed);
        Search.Text = search;
        Search.CaretIndex = search.Length;
        Filter();
        DropDown.IsOpen = true;
        Dispatcher.BeginInvoke(new Action(() => Search.Focus()), DispatcherPriority.Input);
    }

    // Ширина строки самого длинного варианта (текст и значок 16 + отступ 6) — тем же шрифтом, что в списке
    private double WidestRow(IReadOnlyList<PickOption> options)
    {
        var typeface = new Typeface(OptionList.FontFamily, OptionList.FontStyle, OptionList.FontWeight, OptionList.FontStretch);
        var mode = TextOptions.GetTextFormattingMode(OptionList);
        var dip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        return options.Select(o => Math.Ceiling(new FormattedText(o.Text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, typeface,
                OptionList.FontSize, Brushes.Black, null, mode, dip).WidthIncludingTrailingWhitespace) + (o.Icon is null ? 0 : 22))
            .DefaultIfEmpty(0).Max();
    }

    // Пока список открыт, щелчок по полю только закрывает его, а не открывает снова
    private void DropDownOpened(object? sender, EventArgs e) => Box.IsHitTestVisible = false;

    private void DropDownClosed(object? sender, EventArgs e) => Box.IsHitTestVisible = true;

    private void SearchChanged(object sender, TextChangedEventArgs e)
    {
        SearchHint.Visibility = Search.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        Filter();
    }

    // Пока поиск пуст — выделен выбранный сейчас вариант, иначе — первый найденный
    private void Filter()
    {
        var text = Search.Text.Trim();
        var shown = _listed.Where(o => text.Length == 0 || o.Text.IndexOf(text, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
        OptionList.ItemsSource = shown;
        OptionList.SelectedItem = (text.Length == 0 ? shown.FirstOrDefault(o => o.Name == Value) : null) ?? shown.FirstOrDefault();
        if (OptionList.SelectedItem is not null)
            OptionList.ScrollIntoView(OptionList.SelectedItem);
        NothingHint.Visibility = shown.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SearchKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Enter:
                Choose(OptionList.SelectedItem as PickOption);
                e.Handled = true;
                break;
            case Key.Down when OptionList.Items.Count > 0:
                OptionList.SelectedIndex = Math.Min(OptionList.SelectedIndex + 1, OptionList.Items.Count - 1);
                OptionList.ScrollIntoView(OptionList.SelectedItem);
                e.Handled = true;
                break;
            case Key.Up when OptionList.Items.Count > 0:
                OptionList.SelectedIndex = Math.Max(OptionList.SelectedIndex - 1, 0);
                OptionList.ScrollIntoView(OptionList.SelectedItem);
                e.Handled = true;
                break;
            case Key.Escape:
                Close();
                e.Handled = true;
                break;
        }
    }

    private void OptionsKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            Choose(OptionList.SelectedItem as PickOption);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            Close();
            e.Handled = true;
        }
    }

    private void OptionClicked(object sender, MouseButtonEventArgs e)
    {
        if ((e.OriginalSource as FrameworkElement)?.DataContext is PickOption option)
            Choose(option);
    }

    private void Choose(PickOption? option)
    {
        if (option is null)
            return;
        ValueText = option.Text;
        Value = option.Name;
        Close();
    }

    private void Close()
    {
        DropDown.IsOpen = false;
        Box.Focus();
    }
}
