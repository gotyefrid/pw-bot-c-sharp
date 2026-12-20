using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using Notes.Core.World;

namespace Notes.Core.Brain.Quests;

/// <summary>
/// Подсказка к заданию (quest-hints.jsonc): куда идти вместо места из справочника — точная точка цели с высотой (ящик на мосту, а
/// не земля под ним) и, по желанию, точки подхода по порядку. Путь к ним строит автопуть, подсказка только уточняет «куда».
/// </summary>
/// <param name="Server">Профиль сервера (id), чьи это координаты.</param>
/// <param name="Quest">Номер задания.</param>
/// <param name="Target">Ресурс или моб цели (tid); null — любая цель задания.</param>
/// <param name="At">Точная точка цели; null — место из справочника.</param>
/// <param name="Via">Точки подхода по порядку (вход на мост): ведёт автопуть (<see cref="Travel.ViaDrive"/>), недостижимая — мимо.</param>
/// <param name="FlightOnly">Без полёта задание не брать.</param>
public sealed record QuestHint(string Server, int Quest, uint? Target, Position? At, IReadOnlyList<Position> Via, bool FlightOnly);

/// <summary>
/// Подсказки к заданиям: вшитый quest-hints.jsonc, а файл с тем же именем в папке builds рядом с ботом важнее (как профили).
/// Испорченный файл — подсказок нет, причина — в <see cref="Problem"/>.
/// </summary>
public sealed class QuestHints
{
    public const string FileName = "quest-hints.jsonc";

    private static readonly Lazy<QuestHints> Shared = new(() => Load(BuildFile.Folder));

    /// <summary>Подсказки бота (вшитые или из папки builds), читаются раз.</summary>
    public static QuestHints Default => Shared.Value;

    public IReadOnlyList<QuestHint> All { get; }

    /// <summary>Почему подсказок нет (файл испорчен); null — прочитаны.</summary>
    public string? Problem { get; }

    private QuestHints(IReadOnlyList<QuestHint> all, string? problem) => (All, Problem) = (all, problem);

    /// <summary>Подсказки сервера <paramref name="server"/> (координаты у каждого свои).</summary>
    public IReadOnlyList<QuestHint> For(string server) => All.Where(h => h.Server == server).ToList();

    /// <summary>Из папки <paramref name="directory"/> (если там есть файл), иначе вшитые.</summary>
    public static QuestHints Load(string? directory)
    {
        try
        {
            return Parse(BuildFile.Read(directory, FileName));
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            return new QuestHints([], $"{FileName}: {e.Message}");
        }
    }

    public static QuestHints Parse(string json)
    {
        try
        {
            var hints = JArray.Parse(json).Children<JObject>().Select(ParseHint).ToList();
            if (hints.GroupBy(h => (h.Server, h.Quest, h.Target)).FirstOrDefault(g => g.Count() > 1) is { } twice)
                throw new FormatException($"задание {twice.Key.Quest} на {twice.Key.Server} дважды");
            return new QuestHints(hints, null);
        }
        // Любое: поле не того типа, лишнее число в точке; падать нельзя (Lazy запомнит)
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            return new QuestHints([], $"{FileName}: {e.Message}");
        }
    }

    private static QuestHint ParseHint(JObject o)
    {
        var quest = (int?)o["quest"] is > 0 and var q ? q : throw new FormatException("у подсказки нет quest (номер задания)");
        var server = (string?)o["server"] is { Length: > 0 } s ? s : throw new FormatException($"задание {quest}: нет server (профиль, например comeback146)");
        var at = o["at"] is { } a ? Point(a, quest, "at") : (Position?)null;
        var via = (o["via"] as JArray)?.Select(p => Point(p, quest, "via")).ToList() ?? [];
        var flightOnly = (bool?)o["flightOnly"] ?? false;
        if (at is null && via.Count == 0 && !flightOnly)
            throw new FormatException($"задание {quest}: подсказка пустая (нет at, via, flightOnly)");
        return new QuestHint(server, quest, (uint?)o["target"], at, via, flightOnly);
    }

    // Точка — [x, y, h], как координаты мира в логе бота: «(x; y; h высота)»
    private static Position Point(JToken token, int quest, string field)
        => token is JArray { Count: 3 } p && p.All(v => v.Type is JTokenType.Float or JTokenType.Integer)
            ? new Position((float)p[0], (float)p[2], (float)p[1])
            : throw new FormatException($"задание {quest}: {field} — точка [x, y, h]");
}

/// <summary>Файл бота: из папки builds рядом с ботом, если он там есть (важнее, как профили), иначе вшитый.</summary>
internal static class BuildFile
{
    public static string Folder => Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "builds");

    public static string Read(string? directory, string fileName)
    {
        var path = directory is null ? null : Path.Combine(directory, fileName);
        if (path is not null && File.Exists(path))
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            return new StreamReader(file).ReadToEnd();
        }
        using var stream = typeof(BuildFile).Assembly.GetManifestResourceStream("Notes.Core.Builds." + fileName)!;
        return new StreamReader(stream).ReadToEnd();
    }
}
