using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace Notes.Core.GameFiles;

/// <summary>
/// Карты с ограничением прыжка (подземелья): element\configs.pck → configs\instance.txt (UTF-16). На карту — блок
/// <c>"название" { номер "папка" строк, столбцов прыжок … }</c>: число после размера не 0 — прыжок ограничен (на такой карте перс падает
/// в 4 раза быстрее, прыжок в 4 раза ниже). В старом формате (PW Classic configs.pck) числа нет — клиент берёт файл из configs2.pck,
/// там оно есть.
/// </summary>
public static class JumpLimits
{
    // Порядок важен: берём первый, где файл есть (configs2 клиент открывает первым)
    private static readonly string[] Archives = ["configs2.pck", "configs.pck"];
    private static readonly Regex Comment = new(@"//[^\n]*", RegexOptions.Compiled);
    private static readonly Regex Block = new(@"""[^""]*""\s*\{\s*\d+\s*""([^""]*)""\s*\d+\s*,\s*\d+\s+(\d+)?", RegexOptions.Compiled);

    /// <summary>Ограничен ли прыжок на карте (папка в maps: «a08»); файла нет или карты в нём нет — нет (<paramref name="problem"/>).</summary>
    public static bool Limited(string gameDirectory, string map, PckFormat format, out string? problem)
    {
        if (ReadText(gameDirectory, format, out problem) is not { } text)
            return false;
        if (Parse(text).TryGetValue(map, out var limited))
            return limited;
        problem = $"В instance.txt нет карты {map}";
        return false;
    }

    /// <summary>Текст instance.txt клиента (список карт); нет файла — null и причина в <paramref name="problem"/>.</summary>
    internal static string? ReadText(string gameDirectory, PckFormat format, out string? problem)
    {
        problem = "Не найдены configs.pck/configs2.pck в " + gameDirectory;
        foreach (var archive in Archives)
        {
            var path = Path.Combine(gameDirectory, archive);
            if (!File.Exists(path))
                continue;
            try
            {
                if (PckArchive.ReadFile(path, "\\instance.txt", format) is not { } data)
                {
                    problem = $"В {archive} нет instance.txt";
                    continue;
                }
                problem = null;
                return Encoding.Unicode.GetString(data);
            }
            catch (Exception e) when (e is IOException or InvalidDataException)
            {
                problem = $"{archive}: {e.Message}";
            }
        }
        return null;
    }

    /// <summary>Папка карты → ограничен ли прыжок. У одной папки бывает несколько номеров: ограничен хоть один — ограничена.</summary>
    internal static Dictionary<string, bool> Parse(string text)
    {
        var maps = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in Block.Matches(Comment.Replace(text, "")))
        {
            var limited = m.Groups[2].Success && m.Groups[2].Value.Trim('0').Length > 0;
            var folder = m.Groups[1].Value;
            maps[folder] = limited || maps.TryGetValue(folder, out var was) && was;
        }
        return maps;
    }
}
