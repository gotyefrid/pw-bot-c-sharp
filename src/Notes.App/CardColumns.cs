using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using Notes.Core.Layout;

namespace Notes.App;

/// <summary>
/// Карточки в две колонки, в узком окне — в одну, в том порядке, как записаны. Колонка карточки — <c>CardColumns.Column</c>, не
/// задана — по очереди (<see cref="CardLayout"/>). Отступ между карточками — их собственный.
/// </summary>
public sealed class CardColumns : Panel
{
    public static readonly DependencyProperty ColumnProperty = DependencyProperty.RegisterAttached("Column", typeof(int), typeof(CardColumns),
        new FrameworkPropertyMetadata(-1, FrameworkPropertyMetadataOptions.AffectsParentMeasure));

    public static int GetColumn(UIElement card) => (int)card.GetValue(ColumnProperty);

    public static void SetColumn(UIElement card, int value) => card.SetValue(ColumnProperty, value);

    protected override Size MeasureOverride(Size available)
    {
        var each = new Size(CardLayout.ColumnWidth(available.Width), double.PositiveInfinity);
        foreach (UIElement card in InternalChildren)
            card.Measure(each);
        var width = InternalChildren.Cast<UIElement>().Select(c => c.DesiredSize.Width).DefaultIfEmpty().Max();
        return new Size(double.IsInfinity(available.Width) ? width : available.Width, Place(available.Width, null));
    }

    protected override Size ArrangeOverride(Size final)
    {
        Place(final.Width, (card, place) => card.Arrange(place));
        return final;
    }

    // Карточки по местам; ответ — высота самой длинной колонки
    private double Place(double width, Action<UIElement, Rect>? put)
    {
        var bottom = new double[CardLayout.Columns(width)];
        var each = CardLayout.ColumnWidth(width);
        for (var i = 0; i < InternalChildren.Count; i++)
        {
            var card = InternalChildren[i];
            var column = CardLayout.ColumnOf(i, GetColumn(card), bottom.Length);
            put?.Invoke(card, new Rect(column * (each + CardLayout.Gap), bottom[column], each, card.DesiredSize.Height));
            bottom[column] += card.DesiredSize.Height;
        }
        return bottom.Max();
    }
}
