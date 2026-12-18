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
    /// в окне (сохранить и отдать работающему боту). Ошибка — <see cref="ControlException"/> с понятным текстом.
    /// </summary>
    /// <param name="who">Кто просит, для лога: «Страница заданий» или «Команда извне: задания».</param>
    public static JObject Rule(CharacterTab tab, JObject request, string who)
    {
        var world = tab.Connection?.LastWorld;
        if (request["do"] is { Type: not JTokenType.Null } && request["id"] is not null && world?.Quests is null && world?.AvailableQuests is null)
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

    /// <summary>Вход страницы заданий (пока в старом формате ответа): та же <see cref="Rule"/> в потоке окна.</summary>
    public static QuestPageReply Page(CharacterTab tab, JObject command)
    {
        try
        {
            return ControlCommands.OnUi(() =>
            {
                try
                {
                    var reply = Rule(tab, command, "Страница заданий");
                    return new QuestPageReply(200, (string?)reply["done"] ?? "");
                }
                catch (ControlException e)
                {
                    return new QuestPageReply(400, e.Message);
                }
            });
        }
        catch (ControlException e)
        {
            return new QuestPageReply(503, e.Message);
        }
    }
}
