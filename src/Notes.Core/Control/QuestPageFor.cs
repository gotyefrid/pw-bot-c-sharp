using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using Notes.Core.Brain.Group;
using Notes.Core.Settings;

namespace Notes.Core.Control;

/// <summary>
/// Кого показывает страница заданий (одна на окно): <c>for</c> в адресе страницы и в её командах — <c>group:N</c> (группа из книги)
/// или <c>nick:Ник</c> (персонаж вкладки). Персонаж из группы — это его группа: задания группы страница показывает целиком.
/// </summary>
public static class QuestPageFor
{
    public const string GroupPrefix = "group:", NickPrefix = "nick:";

    /// <summary>Какие команды канала может слать страница заданий (<see cref="PageServer"/>): правила, очередь, настройки группы, «Старт» и «Стоп».</summary>
    public static readonly IReadOnlyList<string> Commands = [QuestCommand.Name, QuestQueueCommand.Name, GroupCommand.Name, RunCommand];

    /// <summary>«Старт» и «Стоп» страницы — только у неё (<see cref="GroupService.PageRun"/>).</summary>
    public const string RunCommand = "quest_run";

    /// <summary>Выбор для персонажа: в группе — его группа, иначе он сам; персонаж не выбран — null.</summary>
    public static string? Of(GroupService groups, string? nick)
        => string.IsNullOrWhiteSpace(nick) ? null : groups.Book.Of(nick!) is { } group ? GroupPrefix + group.Id : NickPrefix + nick;

    /// <summary>
    /// Чья вкладка собирает страницу для <paramref name="for"/> (<c>Tab</c> — ник) и выбор как есть (<c>For</c>: персонаж из группы —
    /// его группа). Группа — лидер, не подключён — следующий подключённый (<see cref="GroupLayout.QuestsPageOf"/>); не подключён никто —
    /// первый с вкладкой в окне, вкладок нет — лидер: страница всё равно показывает настройки группы. Нельзя — <see cref="ControlException"/>
    /// с текстом для страницы.
    /// </summary>
    public static (string Tab, string For) Tab(GroupService groups, string? @for)
    {
        var value = @for?.Trim() ?? "";
        GroupInfo? group;
        if (value.StartsWith(GroupPrefix, StringComparison.Ordinal))
            group = int.TryParse(value.Substring(GroupPrefix.Length), out var id)
                ? groups.Book.ById(id) ?? throw new ControlException($"Группы {id} нет — выберите вверху другую")
                : throw new ControlException("Выберите вверху персонажа или группу");
        else if (value.StartsWith(NickPrefix, StringComparison.Ordinal) && value.Substring(NickPrefix.Length).Trim() is { Length: > 0 } nick)
        {
            group = groups.Book.Of(nick);
            if (group is null)
                return (nick, NickPrefix + nick);
        }
        else
            throw new ControlException("Выберите вверху персонажа или группу");

        var tab = GroupLayout.QuestsPageOf(group.Members.Select(n => (n, groups.StateOf(n).Connected)).ToList())
                  ?? group.Members.FirstOrDefault(n => groups.StateOf(n).Open) ?? group.Members[0];
        return (tab, GroupPrefix + group.Id);
    }

    /// <summary>
    /// Кого можно выбрать — для полоски вверху страницы: группы из книги по номерам (участники, первый — лидер), потом персонажи вкладок
    /// вне групп. <c>connected</c> — подключён клиент (у группы — хоть у одного участника): без него показывать нечего.
    /// </summary>
    public static JArray Choices(GroupService groups)
        => new(groups.Book.Groups.OrderBy(g => g.Id).Select(g => new JObject
            {
                ["for"] = GroupPrefix + g.Id,
                ["group"] = g.Id,
                ["members"] = new JArray(g.Members),
                ["connected"] = g.Members.Any(n => groups.StateOf(n).Connected),
            })
            .Concat(groups.Free().Select(f => new JObject
            {
                ["for"] = NickPrefix + f.Nick,
                ["nick"] = f.Nick,
                ["connected"] = f.Connected,
            })));
}
