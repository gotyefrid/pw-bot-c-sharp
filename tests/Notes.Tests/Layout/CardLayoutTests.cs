using Notes.Core.Layout;
using Xunit;

namespace Notes.Tests.Layout;

/// <summary>Карточки окна: две колонки в широком окне, одна в узком, и в какую колонку идёт карточка.</summary>
public class CardLayoutTests
{
    [Theory]
    [InlineData(340, 1)]
    [InlineData(510, 1)]
    [InlineData(859.9, 1)]
    [InlineData(860, 2)]
    [InlineData(1900, 2)]
    [InlineData(double.PositiveInfinity, 1)]
    public void Number_of_columns_depends_on_the_width(double width, int columns) => Assert.Equal(columns, CardLayout.Columns(width));

    [Fact]
    public void Two_columns_share_the_width_without_the_gap()
    {
        Assert.Equal(455, CardLayout.ColumnWidth(920));
        Assert.Equal(500, CardLayout.ColumnWidth(500));
    }

    [Fact]
    public void Card_goes_to_its_column_or_by_turns_and_always_to_the_only_one()
    {
        Assert.Equal([1, 0], new[] { CardLayout.ColumnOf(0, 1, 2), CardLayout.ColumnOf(1, 0, 2) });
        Assert.Equal([0, 1, 0], new[] { CardLayout.ColumnOf(0, -1, 2), CardLayout.ColumnOf(1, -1, 2), CardLayout.ColumnOf(2, -1, 2) });
        Assert.Equal([0, 0], new[] { CardLayout.ColumnOf(1, 1, 1), CardLayout.ColumnOf(1, -1, 1) });
    }
}
