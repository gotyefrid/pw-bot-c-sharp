using System.Collections.Generic;
using System.Text;

namespace Notes.Core.Custom.Jade;

/// <summary>
/// Диалоги автояшмы: точная нормализация, классификация и отпечаток окна.
/// Перенос pwmt::jade::NormalizeDialogText, ClassifyDialogText, DialogFingerprint, Fnv1a64.
/// Сравнение всегда целой строки — никаких поисков подстроки.
/// </summary>
public static class JadeDialog
{
    // Константы 3.1. Offset отличается от канонического FNV-1a 64, но менять его
    // нельзя: тогда хэши перестанут совпадать с эталоном.
    public const ulong FnvOffset = 1469598103934665603UL;
    public const ulong FnvPrime = 1099511628211UL;

    private static readonly string[] QuestOffers =
    {
        "Ценный камень",
        "Безумный камень",
    };

    private static readonly string[] Rewards =
    {
        "Получить награду",
        "Лучшая награда",
    };

    private static readonly string[] Ambiguous =
    {
        "Ценный камень - Лучшая награда",
    };

    private static readonly string[] TaskMenus =
    {
        "Задание",
        "Задания",
    };

    private static readonly string[] TaskRows =
    {
        "Ценный камень - Сила пяти элементов",
        "Сила пяти элементов",
        "Безумный камень - Сила пяти элементов",
    };

    private static readonly string[] Confirms =
    {
        "Хорошо",
        "Хорошо пойду к нему",
        "Хорошо пойду к ней",
        "Хорошо пойду к торговцу",
        "Да",
        "Сдать",
        "Завершить",
        "Принять",
    };

    // Живой ответ Ду Жо после выбора «Лучшая награда»: этим пунктом страница
    // подтверждения закрывается и награда выдаётся. Отдельный вид, чтобы не
    // нажать его случайно на взятии или сдаче.
    private static readonly string[] RewardConfirms =
    {
        "Ну не скажи",
    };

    private static readonly string[] Declines =
    {
        "Не сейчас",
        "Отмена",
    };

    private static readonly string[] Farewells =
    {
        "До встречи",
    };

    /// <summary>FNV-1a 64 по UTF-8: так же, как C++ считает байты строки.</summary>
    public static ulong Fnv1a64(string? text)
    {
        ulong hash = FnvOffset;
        if (string.IsNullOrEmpty(text))
            return hash;

        foreach (byte value in Encoding.UTF8.GetBytes(text))
        {
            hash ^= value;
            hash *= FnvPrime;
        }
        return hash;
    }

    /// <summary>
    /// Приводит пункт диалога к виду для точного сравнения: убирает цветовые коды
    /// клиента (^ffffff), BOM и zero-width space, заменяет NBSP/узкие пробелы,
    /// тире и минус, схлопывает пробелы, точки и запятые, обрезает хвост.
    /// </summary>
    public static string NormalizeDialogText(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return "";

        string source = text!;
        var expanded = new StringBuilder(source.Length);
        for (int index = 0; index < source.Length;)
        {
            char value = source[index];

            if (value == '\uFEFF' || value == '\u200B')
            {
                index++;
                continue;
            }
            if (value == '\u00A0' || value == '\u202F')
            {
                expanded.Append(' ');
                index++;
                continue;
            }
            if (value == '\u2011' || value == '\u2013' || value == '\u2014' || value == '\u2212')
            {
                expanded.Append('-');
                index++;
                continue;
            }
            if (value == '^' && index + 7 <= source.Length && IsColorCode(source, index + 1))
            {
                index += 7;
                continue;
            }
            if (value < 0x20 || value == 0x7F)
            {
                expanded.Append(' ');
                index++;
                continue;
            }

            expanded.Append(value);
            index++;
        }

        var normalized = new StringBuilder(expanded.Length);
        bool previousSpace = false;
        foreach (char value in expanded.ToString())
        {
            // Пунктуация не должна ломать точное сравнение: «Хорошо.» и
            // «Хорошо, пойду к нему» — те же пункты, что и без точки/запятой.
            if (IsSpace(value) || value == '.' || value == ',')
            {
                if (!previousSpace)
                    normalized.Append(' ');
                previousSpace = true;
            }
            else
            {
                normalized.Append(value);
                previousSpace = false;
            }
        }

        if (normalized.Length > 0 && normalized[normalized.Length - 1] == ' ')
            normalized.Length--;
        return normalized.ToString();
    }

    /// <summary>
    /// Точная классификация по нормализованному тексту. <paramref name="rewardExpected"/>
    /// оставлен для совместимости с C++: в v2 он не влияет на решение.
    /// </summary>
    public static DialogKind ClassifyDialogText(string? text, bool rewardExpected = false)
    {
        string normalized = NormalizeDialogText(text);
        if (normalized.Length == 0)
            return DialogKind.Unknown;

        if (MatchesAny(normalized, Rewards))
            return DialogKind.Reward;
        if (MatchesAny(normalized, Ambiguous))
            return DialogKind.QuestOrReward;
        if (MatchesAny(normalized, QuestOffers))
            return DialogKind.QuestOffer;
        if (MatchesAny(normalized, TaskMenus))
            return DialogKind.TaskMenu;
        if (MatchesAny(normalized, TaskRows))
            return DialogKind.TaskRowJade;
        if (MatchesAny(normalized, RewardConfirms))
            return DialogKind.RewardConfirm;
        if (MatchesAny(normalized, Confirms))
            return DialogKind.Confirm;
        if (MatchesAny(normalized, Declines))
            return DialogKind.Decline;
        if (MatchesAny(normalized, Farewells))
            return DialogKind.Farewell;

        // «Ценный камень - Лучшая награда» — единственная строка, которую нельзя
        // классифицировать без контекста. Здесь контекст не нужен: вид уже определён.
        _ = rewardExpected;
        return DialogKind.Unknown;
    }

    /// <summary>Отпечаток окна: id, вид, число пунктов и их индексы/хэши/виды.</summary>
    public static ulong DialogFingerprint(uint windowId, uint windowKind,
        IReadOnlyList<DialogOption> options)
    {
        ulong hash = FnvOffset;
        Mix(ref hash, windowId);
        Mix(ref hash, windowKind);
        Mix(ref hash, (ulong)options.Count);
        foreach (DialogOption option in options)
        {
            Mix(ref hash, option.Index);
            Mix(ref hash, option.TextHash);
            Mix(ref hash, (ulong)option.Kind);
        }
        return hash;
    }

    private static void Mix(ref ulong hash, ulong value)
    {
        for (int byteIndex = 0; byteIndex < 8; byteIndex++)
        {
            hash ^= (value >> (byteIndex * 8)) & 0xFFUL;
            hash *= FnvPrime;
        }
    }

    private static bool IsColorCode(string text, int start)
    {
        for (int offset = 0; offset < 6; offset++)
        {
            char value = text[start + offset];
            bool digit = value >= '0' && value <= '9';
            bool lower = value >= 'a' && value <= 'f';
            bool upper = value >= 'A' && value <= 'F';
            if (!digit && !lower && !upper)
                return false;
        }
        return true;
    }

    private static bool IsSpace(char value)
    {
        return value == ' ' || value == '\t' || value == '\r' || value == '\n' ||
               value == '\f' || value == '\v';
    }

    private static bool MatchesAny(string normalized, string[] expected)
    {
        foreach (string value in expected)
        {
            if (SameDialogText(normalized, value))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Регистр не важен для точного сравнения: сервер пишет «Хорошо. Пойду к ней.»
    /// с заглавной после точки. Понижаем только ASCII и русские А-Я/Ё, как в C++.
    /// </summary>
    private static bool SameDialogText(string normalized, string expected)
    {
        return LowerForCompare(normalized) == LowerForCompare(expected);
    }

    private static string LowerForCompare(string text)
    {
        var lowered = new StringBuilder(text.Length);
        foreach (char value in text)
        {
            if (value >= 'A' && value <= 'Z')
                lowered.Append((char)(value - 'A' + 'a'));
            else if (value >= 'А' && value <= 'Я')
                lowered.Append((char)(value - 'А' + 'а'));
            else if (value == 'Ё')
                lowered.Append('ё');
            else
                lowered.Append(value);
        }
        return lowered.ToString();
    }
}
