using System;
using System.IO;
using System.Linq;
using Notes.Core.GameFiles;
using Notes.Core.World;
using Xunit;

namespace Notes.Tests.GameFiles;

/// <summary>Области мира (precinct.clt): какой город у места.</summary>
public class TownAreasTests
{
    private static string Area(int priority, float left, float right, float town, int to = 1, int from = 1, string marks = "", int markCount = 0)
        => $"""

            "Область, с запятой"
            11  5  {markCount}  {priority}  {to}  1  60  1  {from}  0  0
            {town}.000000, 219.500000, -7.250000
            {left}.000000  0.100000  100.000000
            {right}.000000  0.100000  100.000000
            {right}.000000  0.100000  -100.000000
            {left}.000000  0.100000  -100.000000
            {left}.000000  0.100000  100.000000

            {marks}
            ""
            "Music\a.mp3"
            ""
            """;

    private static TownAreas Parse(params string[] areas) => TownAreas.Parse("//  файл\n\nversion  7\n1442234257\n" + string.Join("\n", areas));

    private static float? Town(TownAreas areas, float x, float y = 0) => areas.Town(new Position(x, 50, y))?.X;

    [Fact]
    public void LowerPriorityNumberWins_ThenLastInFile()
    {
        var areas = Parse(Area(5, -100, 100, 1), Area(0, -50, 0, 2), Area(5, 50, 100, 3));

        Assert.Null(areas.Problem);
        Assert.Equal(1, Town(areas, 20));
        Assert.Equal(2, Town(areas, -20));
        Assert.Equal(3, Town(areas, 70));
        Assert.Null(Town(areas, 200));
        Assert.Equal(new Position(1, 219.5f, -7.25f), areas.Town(new Position(20, 0, 0)));
    }

    [Fact]
    public void PointOnBorder_BelongsToExactlyOneNeighbour()
    {
        var left = Parse(Area(0, -100, 0, 1));
        var right = Parse(Area(0, 0, 100, 2));

        Assert.True(Town(left, 0) is null != Town(right, 0) is null);
        Assert.NotNull(Town(Parse(Area(0, -100, 0, 1), Area(0, 0, 100, 2)), 0));
    }

    [Fact]
    public void OtherMaps_AreNotOurTown()
    {
        // Главная область ведёт на другую карту — не знаем (а не город области под ней); области чужой карты не в счёт
        Assert.Null(Town(Parse(Area(5, -100, 100, 1), Area(0, -100, 100, 2, to: 137)), 0));
        Assert.Equal(1, Town(Parse(Area(5, -100, 100, 1), Area(0, -100, 100, 2, from: 137)), 0));
    }

    [Fact]
    public void MarksAreSkipped()
        => Assert.Equal(1, Town(Parse(Area(0, -100, 100, 1, marks: "\"Метка\" 1.0 2.0 3.0", markCount: 1), Area(5, -100, 100, 2)), 0));

    [Theory]
    [InlineData("")]
    [InlineData("version 99\n1\n")]
    [InlineData("version 7\n1\n")]
    public void BrokenFile_NoAreasAndReason(string text)
    {
        var areas = TownAreas.Parse(text);

        Assert.NotNull(areas.Problem);
        Assert.Null(Town(areas, 0));
    }

    [Fact]
    public void CutFile_NoAreasAtAll()
    {
        // Файл оборван на второй области: по первой города не говорим — вторая могла быть главнее
        var text = "version 7\n1\n" + Area(5, -100, 100, 1) + Area(0, -100, 100, 2);
        var areas = TownAreas.Parse(text.Substring(0, text.Length - 60));

        Assert.NotNull(areas.Problem);
        Assert.Null(Town(areas, 0));
    }

    [Fact]
    public void MissingFile_Reason() => Assert.NotNull(TownAreas.Of(Path.Combine(Path.GetTempPath(), "нет-такого", "precinct.clt")).Problem);

    [Fact]
    public void RealClient_EveryPlaceHasTown()
    {
        var directory = Environment.GetEnvironmentVariable("NOTES_COMEBACK146_DIR") ?? "";
        Assert.SkipUnless(Directory.Exists(directory), "Не задана NOTES_COMEBACK146_DIR — папка element клиента Comeback 1.4.6");
        var file = new Core.Profiles.ProfileCatalog().Load("comeback146").Data.GameFiles.TownAreas;
        var areas = TownAreas.Of(Path.Combine(directory, file));

        Assert.Null(areas.Problem);
        Assert.Equal(382, areas.Count);
        Assert.Equal(86, areas.Towns.Count());
        for (var x = -4000; x <= 4000; x += 100)
            for (var y = -5500; y <= 5500; y += 100)
                Assert.NotNull(areas.Town(new Position(x, 0, y)));
    }
}
