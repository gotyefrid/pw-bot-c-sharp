using System;
using System.IO;
using Notes.Core.GameFiles;
using Notes.Core.Profiles;
using Xunit;

namespace Notes.Tests.GameFiles;

public class JumpLimitsTests
{
    [Theory]
    [InlineData("pwclassic136", "NOTES_PWCLASSIC136_DIR")]
    [InlineData("comeback136", "NOTES_COMEBACK136_DIR")]
    [InlineData("comeback146", "NOTES_COMEBACK146_DIR")]
    public void RealClientLimitsDungeonsOnly(string server, string variable)
    {
        var directory = Environment.GetEnvironmentVariable(variable) ?? "";
        Assert.SkipUnless(Directory.Exists(directory), $"Не задана {variable} — папка element клиента {server}");
        var pck = new ProfileCatalog().Load(server).Data.GameFiles.Pck;

        // Основной мир — обычный, подземелье a08 — с ограничением (у PW Classic — из configs2.pck: в configs.pck старый формат без флага)
        Assert.False(JumpLimits.Limited(directory, "world", pck, out var problem));
        Assert.Null(problem);
        Assert.True(JumpLimits.Limited(directory, "a08", pck, out problem));
        Assert.Null(problem);
    }

    [Fact]
    public void FlagAfterMapSizeLimitsJump()
    {
        // Новый формат: после «строк, столбцов» — флаг, файлы автопути, картинки карты; названия придуманные
        const string text = """
            // Client instance description file
            "Большой мир"
            {
            1		//  ID
            "world"		//  path
            11, 8		  //  row, column
            0				  //	флаг
            "r1_5-c4_5-l0.cfg","r3_3-c6_6-l0.cfg"	//	автопуть
            {}
            }

            "Тихая пещера"
            {
            108		//  ID
            "a08"		//  path
            1, 1		//  row, column
            1
            ""
            {}
            }

            "Остров"
            {
            120
            "A20"
            3, 3
            0
            ""
            { 10 20 100 100 "island_1.dds" }
            }
            """;

        var maps = JumpLimits.Parse(text);

        Assert.False(maps["world"]);
        Assert.True(maps["a08"]);
        Assert.False(maps["a20"]);
        Assert.Equal(3, maps.Count);
    }

    [Fact]
    public void OldFormatWithoutFlagIsNotLimited()
    {
        // Старый формат (без флага): блок кончается после размера
        const string text = """
            "Мир"
            {
            1		//  ID
            "world"		//  path
            11, 8		//  row, column
            }
            "Пещера"
            {
            101
            "a01"
            1, 1
            }
            """;

        var maps = JumpLimits.Parse(text);

        Assert.False(maps["world"]);
        Assert.False(maps["a01"]);
    }

    [Fact]
    public void FolderWithSeveralIdsIsLimitedIfAnyIs()
    {
        const string text = """
            "Башня 1" { 172 "a72" 1, 1 0 "" {} }
            "Башня 2" { 173 "a72" 1, 1 1 "" {} }
            "Башня 3" { 174 "a72" 1, 1 0 "" {} }
            """;

        Assert.True(JumpLimits.Parse(text)["a72"]);
    }
}
