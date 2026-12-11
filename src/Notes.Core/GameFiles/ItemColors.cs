using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace Notes.Core.GameFiles;

/// <summary>
/// Цвет названия вещи, как в подсказке игры: файл element\configs.pck → configs\item_color.txt, строки «tid цвет». Номер цвета —
/// из таблицы клиента: 0 и 5 — белый, 6 — серый, 9 — не используется (белый); 1 — голубой, 2 — жёлтый, 3 — фиолетовый,
/// 4 — золотой, 7 — зелёный, 8 — красный (Comeback знает и номера больше 9). Нет вещи в файле — у снаряжения цвет от его
/// свойств (есть свойства — голубой), у остального белый.
/// </summary>
public static class ItemColors
{
    // Порядок важен: что прочитано позже, то и верно (configs2 — поверх configs)
    private static readonly string[] Archives = ["configs.pck", "configs2.pck"];
    private static readonly Regex Line = new(@"^[ \t]*(\d+)[ \t]+(\d+)", RegexOptions.Multiline | RegexOptions.Compiled);

    /// <summary>Цвет не белый и не серый — вещь выделена цветом.</summary>
    public static bool Colored(int color) => color is not (0 or 5 or 6 or 9);

    /// <summary>Цвета из папки клиента (tid → номер цвета); не получилось — пусто и причина.</summary>
    public static IReadOnlyDictionary<uint, int> LoadFromGameDirectory(string gameDirectory, PckFormat format, out string? problem)
    {
        problem = "Не найдены configs.pck/configs2.pck в " + gameDirectory;
        var colors = new Dictionary<uint, int>();
        foreach (var archive in Archives)
        {
            var path = Path.Combine(gameDirectory, archive);
            if (!File.Exists(path))
                continue;
            try
            {
                if (PckArchive.ReadFile(path, "\\item_color.txt", format) is not { } data)
                {
                    if (colors.Count == 0)
                        problem = $"В {archive} нет item_color.txt";
                    continue;
                }
                foreach (var pair in Parse(Encoding.GetEncoding(28591).GetString(data)))
                    colors[pair.Key] = pair.Value;
                problem = null;
            }
            catch (Exception e) when (e is IOException or InvalidDataException)
            {
                if (colors.Count == 0)
                    problem = $"{archive}: {e.Message}";
            }
        }
        return colors;
    }

    internal static Dictionary<uint, int> Parse(string text)
    {
        var colors = new Dictionary<uint, int>();
        foreach (Match m in Line.Matches(text))
            colors[uint.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)] = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
        return colors;
    }
}
