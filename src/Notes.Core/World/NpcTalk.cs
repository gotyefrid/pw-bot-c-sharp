using System.Collections.Generic;
using System.Text.RegularExpressions;
using Notes.Core.Memory;
using Notes.Core.Profiles;

namespace Notes.Core.World;

/// <summary>
/// Открытое окно разговора с NPC: текст и варианты ответа по порядку, как в окне (ответить — номером варианта). Так же выглядит и
/// задание-сообщение, которое сервер открывает без NPC рядом.
/// </summary>
public sealed record NpcTalk(string Text, IReadOnlyList<string> Options);

/// <summary>Читает окно разговора с NPC по <see cref="NpcTalkOffsets"/> профиля. Только чтение.</summary>
public sealed class NpcTalkReader(IMemory memory, GameRoots roots, ProfileData profile)
{
    // Больше вариантов в окне не бывает (у услуг NPC — десяток строк); длиннее текст не нужен
    private const int MaxOptions = 32;
    private const int MaxText = 2048;
    private const int MaxOption = 128;
    private static readonly Regex Color = new(@"\^[0-9A-Fa-f]{6}");
    // Перед вариантом разговора игра ставит точку «●»
    private static readonly char[] Bullet = ['●', ' ', '\t'];

    /// <summary>Читается ли окно на этом клиенте (всё нужное есть в профиле).</summary>
    public bool Supported
    {
        get
        {
            var t = profile.NpcTalk;
            return t.Options != 0 && t.Content != 0 && t.ListItems != 0 && t.ListCount != 0 && t.ItemSize != 0
                   && profile.LoginScreen.ControlText != 0;
        }
    }

    /// <summary>Текст и варианты окна (показано оно или нет — смотрит вызывающий); null — не читается или нет в профиле.</summary>
    public NpcTalk? Read()
    {
        if (!Supported || !roots.TryNpcDialog(out var dialog))
            return null;
        try
        {
            return Read(dialog);
        }
        catch (MemoryAccessException)
        {
            // Окно перестраивают, пока читаем: строка уже освобождена — прочитаем следующим снимком
            return null;
        }
    }

    private NpcTalk? Read(uint dialog)
    {
        var t = profile.NpcTalk;
        if (!memory.TryReadUInt32(dialog + t.Options, out var list) || list == 0
            || !memory.TryReadUInt32(dialog + t.Content, out var content) || content == 0)
            return null;

        var text = Text(content, MaxText) ?? "";
        var options = new List<string>();
        if (memory.TryReadUInt32(list + t.ListCount, out var count) && count <= MaxOptions
            && memory.TryReadUInt32(list + t.ListItems, out var items) && items != 0)
        {
            for (var i = 0u; i < count; i++)
            {
                if (!memory.TryReadUInt32(items + i * t.ItemSize, out var pointer) || pointer == 0)
                    break;
                options.Add(Clean(memory.ReadUnicodeString(pointer, MaxOption)).TrimStart(Bullet));
            }
        }

        return new NpcTalk(text, options);
    }

    // Текст элемента окна (без цветовых кодов игры «^RRGGBB»)
    private string? Text(uint control, int max)
        => memory.TryReadUInt32(control + profile.LoginScreen.ControlText, out var pointer) && pointer != 0
            ? Clean(memory.ReadUnicodeString(pointer, max))
            : null;

    private static string Clean(string text) => Color.Replace(text, "").Trim();
}
