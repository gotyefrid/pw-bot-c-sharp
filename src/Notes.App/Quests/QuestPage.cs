using System.IO;
using System.Text;

namespace Notes.App.Quests;

/// <summary>Страница заданий — файл <c>quests.html</c>, вшитый в сборку.</summary>
internal static class QuestPage
{
    private const string Resource = "Notes.App.Quests.quests.html";

    public static string Text()
    {
        using var stream = typeof(QuestPage).Assembly.GetManifestResourceStream(Resource);
        if (stream is null)
            return "<!doctype html><meta charset=\"utf-8\"><p>Страница заданий не вшита в сборку.</p>";
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd().Replace("{{autoSections}}", Notes.Core.Brain.QuestAutoFill.SectionsText);
    }
}
