using Notes.Core.GameFiles;
using Xunit;

namespace Notes.Tests.GameFiles;

public class ItemColorsTests
{
    [Fact]
    public void ParsesTidAndColor()
    {
        // Кусок configs\item_color.txt: «tid<Tab>цвет», строки через CR LF
        var colors = ItemColors.Parse("14900\t7\r\n12835\t1\r\n\r\n4499 3\r\n");

        Assert.Equal(7, colors[14900]);
        Assert.Equal(1, colors[12835]);
        Assert.Equal(3, colors[4499]);
        Assert.Equal(3, colors.Count);
    }

    [Fact]
    public void WhiteAndGrayAreNotColored()
    {
        Assert.False(ItemColors.Colored(0));
        Assert.False(ItemColors.Colored(5));
        Assert.False(ItemColors.Colored(6));
        Assert.True(ItemColors.Colored(7));
        Assert.True(ItemColors.Colored(1));
    }
}
