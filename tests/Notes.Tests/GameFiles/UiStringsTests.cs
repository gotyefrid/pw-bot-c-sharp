using System;
using System.IO;
using System.Linq;
using Notes.Core.Calls;
using Notes.Core.GameFiles;
using Notes.Core.Profiles;
using Notes.Core.World;
using Xunit;

namespace Notes.Tests.GameFiles;

/// <summary>Строки окон игры из interfaces\ingame.stf и строка «Вы говорите с …» по шаблону оттуда.</summary>
public class UiStringsTests
{
    [Fact]
    public void ReadsNumberedLines()
    {
        var strings = UiStrings.Parse("1\t\"Заголовок\"\r\n199\t\"Осталось: %d:%02d\\r\"\r\n233\t\"Вы говорите с &%s&: %s\"\r\nмусор\r\n");

        Assert.Equal(3, strings.Count);
        Assert.Equal("Вы говорите с &%s&: %s", strings.Get(233));
        Assert.Equal("Осталось: %d:%02d\\r", strings.Get(199));
        Assert.Null(strings.Get(2));
    }

    [Fact]
    public void WhisperLineLikeChatWindow()
    {
        Assert.Equal("Вы говорите с &Друг&: привет", GameCaller.FormatChatLine("Вы говорите с &%s&: %s", "Друг", "привет"));
        // ^ и & — разметка игры: перед ними ^, как у окна чата
        Assert.Equal("Вы говорите с &Друг&: a ^& b ^^ 100%", GameCaller.FormatChatLine("Вы говорите с &%s&: %s", "Друг", "a & b ^ 100%"));
        Assert.Equal("50% у &Друг&", GameCaller.FormatChatLine("50%% у &%s&", "Друг"));
    }

    [Theory]
    [InlineData("Вы говорите с &%s&")]
    [InlineData("&%s& %d: %s")]
    [InlineData("%s %s %s")]
    public void WrongTemplateGivesNothing(string template)
        => Assert.Null(GameCaller.FormatChatLine(template, "Друг", "текст"));

    [Fact]
    public void MissingFileIsReported()
    {
        Assert.Null(UiStrings.LoadFromGameDirectory(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")), new PckFormat(),
            out var problem));
        Assert.Contains("ingame.stf", problem);
    }

    // На файлах настоящих клиентов (папка element — в переменной окружения, нет — пропуск). Comeback — отдельный файл в папке
    // interfaces, PW Classic — только внутри interfaces2.pck
    [Theory]
    [InlineData("comeback146", "NOTES_COMEBACK146_DIR")]
    [InlineData("comeback136", "NOTES_COMEBACK136_DIR")]
    [InlineData("pwclassic136", "NOTES_PWCLASSIC136_DIR")]
    public void RealClientHasWhisperSentLine(string server, string variable)
    {
        var directory = Environment.GetEnvironmentVariable(variable) ?? "";
        Assert.SkipUnless(Directory.Exists(directory), $"Не задана {variable} — папка element клиента {server}");

        var profile = new ProfileCatalog().Load(server).Data;
        var strings = UiStrings.LoadFromGameDirectory(directory, profile.GameFiles.Pck, out var problem);

        Assert.Null(problem);
        Assert.Equal("Вы говорите с &%s&: %s", strings!.Get(profile.Ui.WhisperSentText));
    }

    // Названия и цвета категорий заданий — где они есть в профиле
    [Theory]
    [InlineData("comeback146", "NOTES_COMEBACK146_DIR")]
    [InlineData("comeback136", "NOTES_COMEBACK136_DIR")]
    public void RealClientHasQuestCategories(string server, string variable)
    {
        var directory = Environment.GetEnvironmentVariable(variable) ?? "";
        Assert.SkipUnless(Directory.Exists(directory), $"Не задана {variable} — папка element клиента {server}");

        var profile = new ProfileCatalog().Load(server).Data;
        var q = profile.Quests;
        var strings = UiStrings.LoadFromGameDirectory(directory, profile.GameFiles.Pck, out _);
        QuestCategory? Named(int id) => new QuestCategory(id).Named(strings, q.CategoryNames, q.CategoryColors);

        Assert.Equal(new QuestCategory(101, "Престиж", "#EE9C0F"), Named(101));
        Assert.Equal(new QuestCategory(103, "Основные", "#FFFFFF"), Named(103));
        Assert.Equal(new QuestCategory(102, "Главная линия", "#FF96FF"), Named(102));
        Assert.Equal(new QuestCategory(107, "Функции", "#78FF78"), Named(107));
        // Автосбор знает эти разделы по названию из файлов клиента — остальные не ставит
        Assert.Equal([101, 102, 103], Enumerable.Range(100, 11).Where(id => Notes.Core.Brain.QuestAutoFill.SectionWhy(
            new QuestCard(new QuestInfo(1, "", 0, 0, 0, [], [])) { Category = Named(id) }) is null));
        Assert.Equal(new QuestCategory(108, "Сюжет", "#FF0000"), Named(108));
        // Разделов 0…9 на Comeback нет: 0 — неизвестный номер
        Assert.Null(Named(0));
    }

    // PW Classic: ещё разделы 0…9 (без цвета), и всё это — только в новом архиве interfaces2.pck
    [Fact]
    public void RealPwClassicHasQuestCategories()
    {
        var directory = Environment.GetEnvironmentVariable("NOTES_PWCLASSIC136_DIR") ?? "";
        Assert.SkipUnless(Directory.Exists(directory), "Не задана NOTES_PWCLASSIC136_DIR — папка element клиента pwclassic136");

        var profile = new ProfileCatalog().Load("pwclassic136").Data;
        var q = profile.Quests;
        var strings = UiStrings.LoadFromGameDirectory(directory, profile.GameFiles.Pck, out _);
        QuestCategory? Named(int id) => new QuestCategory(id).Named(strings, q.CategoryNames, q.CategoryColors);

        Assert.Equal(new QuestCategory(0, "Оснв."), Named(0));
        Assert.Equal(new QuestCategory(4, "Вызов"), Named(4));
        Assert.Equal(new QuestCategory(103, "Основные", "#FFFFFF"), Named(103));
    }
}
