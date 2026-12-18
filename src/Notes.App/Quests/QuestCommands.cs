using System;
using System.Linq;
using Newtonsoft.Json.Linq;
using Notes.Core.Control;
using Notes.Core.Logging;
using Notes.Core.World;

namespace Notes.App.Quests;

/// <summary>
/// Команды заданий в окне: одна функция <see cref="Rule"/> для всех, кто командует, — канала управления (агент, MCP) и страницы
/// заданий. Правила — <c>Notes.Core.Brain.QuestRules</c>, протокол — <see cref="QuestCommand"/>; здесь — вкладка, её настройки,
/// сохранение и лог.
/// </summary>
internal static class QuestCommands
{
    /// <summary>
    /// Выполнить запрос <c>quest_rule</c> на вкладке (в потоке окна): ответ — <c>done</c> и <c>rules</c>. Правка настроек — как правка
    /// в окне (сохранить и отдать работающему боту). Ошибка — <see cref="ControlException"/> с понятным текстом. Персонаж в группе —
    /// правило ставится и остальным её участникам с вкладками в этом окне (у кого задания нет — молча мимо), их ники — в <c>group</c>;
    /// <c>"scope": "me"</c> — только этому.
    /// </summary>
    /// <param name="who">Кто просит, для лога: «Страница заданий» или «Команда извне: задания».</param>
    public static JObject Rule(CharacterTab tab, JObject request, string who)
    {
        var scope = request["scope"] is { Type: not JTokenType.Null } scopeToken ? scopeToken.Type == JTokenType.String ? (string)scopeToken! : "" : "group";
        if (scope is not ("me" or "group"))
            throw new ControlException("Не понял команду: scope — me или group");
        var reply = Apply(tab, request, who);
        if (scope == "me" || request["do"] is null or { Type: JTokenType.Null } || tab.GroupId == 0)
            return reply;

        var group = new JArray();
        foreach (var other in tab.AllTabs().Where(t => t != tab && t.GroupId == tab.GroupId))
        {
            try
            {
                Apply(other, request, $"{who} (для группы)");
                group.Add(other.CharacterNick);
            }
            catch (ControlException)
            {
                // Задания у него нет или задания не читаются — правило не для него
            }
            catch (Exception e)
            {
                // Своё правило уже стоит: сбой у другого участника ответ не роняет
                other.WindowLog.Warning($"{who} (для группы): не вышло — {e.Message}");
            }
        }
        reply["group"] = group;
        return reply;
    }

    private static JObject Apply(CharacterTab tab, JObject request, string who)
    {
        var world = tab.Connection?.LastWorld;
        if (request["do"] is { Type: not JTokenType.Null } && request["id"] is { Type: not JTokenType.Null } && world?.Quests is null && world?.AvailableQuests is null)
            throw new ControlException("Задания не читаются: включите режим «Выполнение квестов» и запустите бота");

        var result = QuestCommand.Run(request, tab.Settings.Quests, tab.QuestOrders, id => Find(world, id));
        if (result.SettingsChanged)
            tab.SettingsChangedOutside();
        if (result.Done is { } done)
            tab.WindowLog.Info($"{who}: {done}");
        return result.Reply;
    }

    // Задание по номеру: журнал, «Доступные» и кандидаты (те, что игра не даёт сейчас, но на странице они есть)
    private static QuestInfo? Find(WorldState? world, int id)
        => world is null ? null
            : (world.Quests ?? []).Concat(world.AvailableQuests ?? []).Concat(world.QuestCandidates ?? []).FirstOrDefault(q => q.Id == id);

    /// <summary>
    /// Вход страницы заданий: обработчик запроса канала для <see cref="PageServer"/> (какие команды страница может слать, проверяет
    /// сервер). Вкладку выбирает сервер вкладки, а не запрос.
    /// </summary>
    public static JToken? Page(CharacterTab tab, JObject request)
        => ControlCommands.OnUi(() => (string?)request["command"] == GroupCommand.Name
            ? tab.GroupService.Run(GroupCommand.Parse(request), "Страница заданий", tab.CharacterNick ?? "")
            : Rule(tab, request, "Страница заданий"));
}
