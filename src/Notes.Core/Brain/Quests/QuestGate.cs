using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Settings;
using Notes.Core.World;

namespace Notes.Core.Brain.Quests;

/// <summary>
/// Какие задания бот может брать и сдавать. Полная сборка — любые (<see cref="Open"/>); публичная — только подготовленные
/// (<see cref="PreparedQuests"/>) и их подзадания (<see cref="Only"/>). Издание сборки решается здесь и только здесь (константа
/// FULL_EDITION — из <c>-p:Edition=Full</c>); остальной код спрашивает правило, поэтому тесты проверяют оба варианта в любой сборке.
/// </summary>
public sealed class QuestGate
{
#if FULL_EDITION
    /// <summary>Сборка публичная: задания — только подготовленные, страницы заданий и управления извне нет.</summary>
    public static bool PublicEdition => false;
#else
    /// <summary>Сборка публичная: задания — только подготовленные, страницы заданий и управления извне нет.</summary>
    public static bool PublicEdition => true;
#endif

    // Глубже по родителям не ищем: у заданий игры не больше трёх уровней
    private const int ParentDepth = 8;

    private readonly HashSet<int>? _ids;

    private QuestGate(HashSet<int>? ids) => _ids = ids;

    /// <summary>Любые задания — полная сборка.</summary>
    public static QuestGate Open { get; } = new(null);

    /// <summary>Только эти номера и их подзадания.</summary>
    public static QuestGate Only(IEnumerable<int> ids) => new(ids.ToHashSet());

    /// <summary>Правило этой сборки для сервера (профиль).</summary>
    public static QuestGate ForServer(string server) => Edition(PublicEdition, server);

    /// <summary>Правило издания: публичное — подготовленные квесты сервера <paramref name="server"/>, полное — любые.</summary>
    public static QuestGate Edition(bool isPublic, string server)
        => isPublic ? Only(PreparedQuests.Embedded.For(server).SelectMany(q => q.Ids)) : Open;

    /// <summary>Задания ограничены списком (публичная сборка): без автосбора, цепочек, группы и «не брать».</summary>
    public bool Limited => _ids is not null;

    /// <summary>
    /// Правило для режима: «Следовать» повторяет за главным любые задания, как в полной сборке (решение владельца), — список на него
    /// не действует; остальным — это правило.
    /// </summary>
    public QuestGate For(BotMode mode) => mode == BotMode.Follow ? Open : this;

    /// <summary>
    /// Почему задание <paramref name="id"/> брать и сдавать нельзя; null — можно. Подзадание — по родителям из карточки
    /// <paramref name="card"/>: карточка не прочиталась — нельзя (не проверить); карточек нет совсем — только номера списка.
    /// </summary>
    public string? Refusal(int id, Func<int, QuestCard?>? card)
    {
        if (_ids is null || _ids.Contains(id))
            return null;
        if (card is null)
            return $"задание {id} не из списка подготовленных квестов";
        var at = id;
        for (var depth = 0; depth < ParentDepth; depth++)
        {
            if (card(at) is not { } read)
                return $"задание {id}: карточка не прочиталась — из списка ли оно, не проверить";
            at = read.Quest.ParentId;
            if (at == 0)
                break;
            if (_ids.Contains(at))
                return null;
        }
        return $"задание {id} не из списка подготовленных квестов";
    }

    public bool Allows(int id, Func<int, QuestCard?>? card) => Refusal(id, card) is null;
}
