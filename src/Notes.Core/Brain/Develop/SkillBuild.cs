using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace Notes.Core.Brain.Develop;

/// <summary>Строка сценария скиллов: скилл <see cref="Skill"/> учить до уровня <see cref="UpTo"/>, начиная с уровня перса <see cref="FromLevel"/>.</summary>
public sealed record SkillGoal(int Skill, string Name, int UpTo, int FromLevel);

/// <summary>Сценарий скиллов (skill-builds.jsonc) для класса <see cref="Class"/>: строки по порядку — сверху важнее.</summary>
public sealed record SkillBuild(string Id, string Name, int Class, IReadOnlyList<SkillGoal> Skills);

/// <summary>
/// Сценарии скиллов: вшитый skill-builds.jsonc, файл с тем же именем в папке builds рядом с ботом важнее. Испорченный файл —
/// сценариев нет, причина — в <see cref="Problem"/>.
/// </summary>
public sealed class SkillBuilds
{
    public const string FileName = "skill-builds.jsonc";

    private static readonly Lazy<SkillBuilds> Shared = new(() => Load(BuildFile.Folder));

    /// <summary>Сценарии бота (вшитые или из папки builds), читаются раз.</summary>
    public static SkillBuilds Default => Shared.Value;

    public IReadOnlyList<SkillBuild> All { get; }

    /// <summary>Почему сценариев нет (файл испорчен); null — прочитаны.</summary>
    public string? Problem { get; }

    private SkillBuilds(IReadOnlyList<SkillBuild> all, string? problem) => (All, Problem) = (all, problem);

    public SkillBuild? Find(string id) => All.FirstOrDefault(b => b.Id == id);

    /// <summary>Из папки <paramref name="directory"/> (если там есть файл), иначе вшитые.</summary>
    public static SkillBuilds Load(string? directory)
    {
        try
        {
            return Parse(BuildFile.Read(directory, FileName));
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            return new SkillBuilds([], $"{FileName}: {e.Message}");
        }
    }

    public static SkillBuilds Parse(string json)
    {
        try
        {
            var builds = new List<SkillBuild>();
            foreach (var item in JArray.Parse(json).Children<JObject>())
                builds.Add(ParseBuild(item));
            if (builds.GroupBy(b => b.Id).FirstOrDefault(g => g.Count() > 1) is { } twice)
                throw new FormatException($"сценарий «{twice.Key}» дважды");
            return new SkillBuilds(builds, null);
        }
        // Любое: поле не того типа — ArgumentException, слишком большое число — OverflowException; падать нельзя (Lazy запомнит)
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            return new SkillBuilds([], $"{FileName}: {e.Message}");
        }
    }

    private static SkillBuild ParseBuild(JObject o)
    {
        var id = (string?)o["id"] is { Length: > 0 } s ? s : throw new FormatException("у сценария нет id");
        var cls = (int?)o["class"] is >= 0 and <= 9 and var c ? c : throw new FormatException($"«{id}»: class — номер класса 0…9");
        var skills = new List<SkillGoal>();
        foreach (var line in (o["skills"] as JArray ?? throw new FormatException($"«{id}»: нет skills")).Children<JObject>())
        {
            var skill = (int?)line["skill"] is > 0 and var n ? n : throw new FormatException($"«{id}»: skill — номер скилла");
            var upTo = (int?)line["upTo"] is > 0 and var u ? u : throw new FormatException($"«{id}»: у скилла {skill} upTo — уровень скилла с 1");
            var from = (int?)line["fromLevel"] ?? 1;
            skills.Add(new SkillGoal(skill, (string?)line["name"] is { Length: > 0 } name ? name : $"скилл {skill}", upTo, from));
        }
        return new SkillBuild(id, (string?)o["name"] ?? id, cls, skills);
    }
}
