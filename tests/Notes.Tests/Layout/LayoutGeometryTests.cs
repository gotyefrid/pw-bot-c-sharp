using System;
using System.IO;
using Notes.Core.Layout;
using Xunit;

namespace Notes.Tests.Layout;

public class LayoutGeometryTests
{
    private static readonly PixelRect Work = new(0, 0, 2560, 1400);

    [Fact]
    public void PanelOnRightTakesItsShareMainTakesRest()
    {
        var (main, panel) = LayoutGeometry.Split(Work, PanelSide.Right, 35);

        Assert.Equal(new PixelRect(0, 0, 1664, 1400), main);
        Assert.Equal(new PixelRect(1664, 0, 896, 1400), panel);
    }

    [Fact]
    public void PanelOnLeftOfSecondMonitor()
    {
        var work = new PixelRect(-1920, 0, 1920, 1040);

        var (main, panel) = LayoutGeometry.Split(work, PanelSide.Left, 25);

        Assert.Equal(new PixelRect(-1920, 0, 480, 1040), panel);
        Assert.Equal(new PixelRect(-1440, 0, 1440, 1040), main);
    }

    [Fact]
    public void PlaceKeepsSizeAndPutsVisiblePartIntoCorner()
    {
        // Окно с невидимыми краями по 7 пикселей слева, справа и снизу
        var window = new PixelRect(493, 200, 1038, 807);
        var visible = new PixelRect(500, 200, 1024, 800);
        var main = new PixelRect(0, 0, 1664, 1400);

        Assert.Equal(new PixelRect(-7, 0, 1038, 807), LayoutGeometry.Place(window, visible, main, stretch: false));
        Assert.Equal(new PixelRect(-7, 0, 1678, 1407), LayoutGeometry.Place(window, visible, main, stretch: true));
    }

    [Fact]
    public void FitKeepsShapeAndCenters()
    {
        var slot = new PixelRect(10, 20, 400, 200);

        Assert.Equal(new PixelRect(76, 20, 267, 200), LayoutGeometry.Fit(1024, 768, slot));
        Assert.Equal(slot, LayoutGeometry.Fit(0, 0, slot));
    }

    [Theory]
    [InlineData("Друля 1234", 1234, "Друля")]
    [InlineData("1234", 1234, "PID 1234")]
    [InlineData("Perfect World", 1234, "Perfect World")]
    [InlineData("Ник с пробелом 77", 77, "Ник с пробелом")]
    public void CaptionIsNickWithoutPid(string title, int pid, string caption)
        => Assert.Equal(caption, LayoutGeometry.Caption(title, pid));

    [Fact]
    public void SettingsSurviveFileAndBadFileGivesDefaults()
    {
        var folder = Path.Combine(Path.GetTempPath(), "notes-layout-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var file = new LayoutFile(folder);
            Assert.Equal(-1, file.Load(out _).Monitor);

            Assert.Null(file.TrySave(new LayoutSettings { Enabled = true, Side = PanelSide.Left, Columns = 3, PanelPercent = 40, Stretch = true }));
            var loaded = file.Load(out var problem);
            Assert.Null(problem);
            Assert.True(loaded.Enabled);
            Assert.Equal(PanelSide.Left, loaded.Side);
            Assert.Equal(3, loaded.Columns);
            Assert.Equal(40, loaded.PanelPercent);
            Assert.True(loaded.Stretch);

            File.WriteAllText(file.Path, "{ испорчен");
            var bad = file.Load(out problem);
            Assert.NotNull(problem);
            Assert.False(bad.Enabled);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
