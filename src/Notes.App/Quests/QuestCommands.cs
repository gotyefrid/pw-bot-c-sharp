using System;
using System.Collections.Generic;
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
    /// правило ставится и остальным её участникам с вкладками в этом окне (у кого задания нет — мимо), их ники — в <c>group</c>;
    /// <c>"scope": "me"</c> — только этому. Порядок (<c>order</c>) — одинаковый всем; в <c>done</c> — у кого записан и кому нет (почему).
    /// </summary>
    /// <param name="who">Кто просит, для лога: «Страница заданий» или «Команда извне: задания».</param>
    public static JObject Rule(CharacterTab tab, JObject request, string who)
    {
        var scope = request["scope"] is { Type: not JTokenType.Null } scopeToken ? scopeToken.Type == JTokenType.String ? (string)scopeToken! : "" : "group";
        if (scope is not ("me" or "group"))
            throw new ControlException("Не понял команду: scope — me или group");
        var order = (string?)(request["do"] as JValue) == "order";
        if (scope == "me" || request["do"] is null or { Type: JTokenType.Null } || tab.GroupId == 0)
        {
            var mine = Apply(tab, request, who);
            if (order)
                mine["done"] = (string?)mine["done"] + " у персонажа";
            return mine;
        }

        // Всей группе: у кого задания нет — мимо (и у этой вкладки тоже: страница группы показывает задания всех); ни у кого — ошибка
        JObject? reply = null;
        ControlException? refused = null;
        try
        {
            reply = Apply(tab, request, who);
        }
        catch (ControlException e)
        {
            refused = e;
        }
        var group = new JArray();
        // Кому порядок не записан — «ник (почему)»: в ответ order
        var missing = refused is null ? new List<string>() : [$"{tab.CharacterNick} ({refused.Message})"];
        foreach (var other in tab.AllTabs().Where(t => t != tab && t.GroupId == tab.GroupId))
        {
            try
            {
                var done = Apply(other, request, $"{who} (для группы)");
                reply ??= done;
                group.Add(other.CharacterNick);
            }
            catch (ControlException e)
            {
                // Задания у него нет или задания не читаются — правило не для него
                missing.Add($"{other.CharacterNick} ({e.Message})");
            }
            catch (Exception e)
            {
                // Своё правило уже стоит: сбой у другого участника ответ не роняет
                other.WindowLog.Warning($"{who} (для группы): не вышло — {e.Message}");
                missing.Add($"{other.CharacterNick} (сбой, подробности в логе)");
            }
        }
        if (reply is null)
            throw refused!;
        reply["group"] = group;
        if (order)
        {
            missing.AddRange((tab.GroupService.Book.Of(tab.CharacterNick ?? "")?.Members ?? [])
                .Where(m => !tab.AllTabs().Any(t => string.Equals(t.CharacterNick, m, StringComparison.OrdinalIgnoreCase)))
                .Select(m => $"{m} (вкладки в окне нет)"));
            reply["done"] = (string?)reply["done"] + " " + QuestCommand.GroupWhose(group.Count + (refused is null ? 1 : 0), missing);
        }
        return reply;
    }

    private static JObject Apply(CharacterTab tab, JObject request, string who)
    {
        if (request["do"] is { Type: not JTokenType.Null } && !tab.HasOwnSettings)
            throw new ControlException("клиент персонажа в этом запуске окна ещё не подключался — его настройки окно не открыло");
        var world = tab.Connection?.LastWorld;
        if (request["do"] is { Type: not JTokenType.Null } && request["id"] is { Type: not JTokenType.Null } && world?.Quests is null && world?.AvailableQuests is null)
            throw new ControlException(tab.Connection is { QuestsKnown: false }
                ? "На этом сервере журнал заданий не читается"
                : "Журнал заданий ещё не прочитан: откройте страницу заданий (или режим «Выполнение квестов») и подождите пару секунд");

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
    /// сервер). Вкладку выбирает <c>for</c> запроса (<see cref="QuestPageFor"/>): персонаж — его вкладка, группа — та же вкладка, что
    /// собирает её страницу; <c>who</c> — участник этой группы, выбранный в полоске: правило — ему одному.
    /// </summary>
    public static JToken? Page(GroupService groups, IEnumerable<CharacterTab> tabs, JObject request)
        => ControlCommands.OnUi(() =>
        {
            var (nick, _) = QuestPageFor.Tab(groups, request["for"]?.Type == JTokenType.String ? (string?)request["for"] : null);
            // Настройки группы — без вкладки и клиента: от них не зависят
            if ((string?)request["command"] == GroupCommand.Name)
                return groups.Run(GroupCommand.Parse(request), "Страница заданий", nick);
            var tab = QuestPageState.TabOf(tabs, nick);
            // Очередь — только своя, у персонажа без группы
            if ((string?)request["command"] == QuestQueueCommand.Name)
                return tab.GroupId == 0 ? QuestQueueCommands.Run(tab, request, "Страница заданий")
                    : throw new ControlException("У группы очередь пока не работает — группа выбирает задания, как раньше");
            var who = request["who"]?.Type == JTokenType.String ? (string?)request["who"] : null;
            if (tab.GroupService.PageMember(tab.CharacterNick ?? "", who) is not { } member)
                return Rule(tab, request, "Страница заданий");
            var target = tab.AllTabs().FirstOrDefault(t => string.Equals(t.CharacterNick, member, StringComparison.OrdinalIgnoreCase))
                         ?? throw new ControlException($"{member}: вкладки персонажа в окне нет");
            request["scope"] = "me";
            return Rule(target, request, "Страница заданий");
        });
}
