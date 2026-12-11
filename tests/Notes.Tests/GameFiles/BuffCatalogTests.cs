using System;
using System.Collections.Generic;
using System.IO;
using Notes.Core.GameFiles;
using Notes.Core.Memory;
using Notes.Core.Profiles;
using Xunit;
using static Notes.Tests.GameFiles.SkillIconsTests;

namespace Notes.Tests.GameFiles;

public class BuffCatalogTests
{
    private const string ComebackVariable = "NOTES_COMEBACK146_DIR";
    private static readonly string ComebackDirectory = Environment.GetEnvironmentVariable(ComebackVariable) ?? "";

    [Fact]
    public void NameIsFirstLineInQuotes()
    {
        var names = BuffCatalog.ParseNames("""
            //  Element buff descriptions.

            #_index
            #_begin

            17  "Кровотечение
            Некоторое время отнимает единицы жизненной силы"
            18  "Разрыв
            Снижает физическую защиту."
            19  ""
            """);

        Assert.Equal(new Dictionary<int, string> { [17] = "Кровотечение", [18] = "Разрыв" }, names);
    }

    // Описание состояния: таблица методов, номер, название, иконка
    private static void State(MemoryImage memory, uint address, uint methods, int id, uint name, uint icon)
    {
        memory.WriteUInt32(address, methods);
        memory.WriteUInt32(address + 4, (uint)id);
        memory.WriteUInt32(address + 8, name);
        memory.WriteUInt32(address + 12, icon);
    }

    [Fact]
    public void IconFileComesFromStateDescriptions()
    {
        // Состояния — одного класса (одна таблица методов); у описания скилла номер в другом месте и таблица своя
        var memory = LibraryImage();
        var stateMethods = Constants;
        var skillMethods = Constants + 0x10;
        var name = Text(memory, Constants + 0x40, "名");
        var stun = Text(memory, Constants + 0x100, "致晕.dds");
        var bleed = Text(memory, Constants + 0x120, "放血.dds");
        State(memory, Data, stateMethods, 1, name, stun);
        State(memory, Data + 0x10, stateMethods, 17, name, bleed);
        State(memory, Data + 0x20, skillMethods, 299, name, stun);

        var files = BuffCatalog.ReadIconFiles(memory, Library);

        Assert.Equal(new Dictionary<int, string> { [1] = "致晕.dds", [17] = "放血.dds" }, files);
    }

    [Fact]
    public void NamesAndIconsByNumber()
    {
        var catalog = new BuffCatalog(new() { [18] = "Разрыв", [17] = "Кровотечение" }, new() { [17] = "放血.dds" }, IconAtlas.Empty);

        Assert.Equal([new BuffInfo(17, "Кровотечение"), new BuffInfo(18, "Разрыв")], catalog.All);
        Assert.Equal("Разрыв", catalog.Name(18));
        Assert.Null(catalog.Name(5));
        Assert.Equal("放血.dds", catalog.FileOf(17));
        Assert.Null(catalog.Icon(17));
    }

    [Fact]
    public void ComebackBuffNamesFromClient()
    {
        Assert.SkipUnless(Directory.Exists(ComebackDirectory), $"Не задана {ComebackVariable} — папка element клиента Comeback 1.4.6");

        var names = BuffCatalog.LoadNames(ComebackDirectory, new ProfileCatalog().Load("comeback146").Data.GameFiles.Pck, out var problem);

        Assert.Null(problem);
        Assert.Equal("Кровотечение", names[17]);
        Assert.Equal("Разрыв", names[18]);
    }

    [Fact]
    public void ComebackStateIconsFromClient()
    {
        Assert.SkipUnless(Directory.Exists(ComebackDirectory), $"Не задана {ComebackVariable} — папка element клиента Comeback 1.4.6");

        var atlas = IconAtlas.LoadFromGameDirectory(ComebackDirectory, "state", new ProfileCatalog().Load("comeback146").Data.GameFiles.Pck, out var problem);

        Assert.Null(problem);
        Assert.Equal(16, atlas.Get("放血.dds")!.Width);
    }
}
