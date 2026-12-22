using System;
using System.Linq;
using Newtonsoft.Json.Linq;
using Notes.Core.Brain;
using Notes.Core.Control;
using Notes.Core.Logging;

namespace Notes.App.Quests;

/// <summary>
/// Команда очереди заданий (<c>quest_queue</c>) на вкладке: очередь персонажа (<see cref="QuestQueues"/>), звенья — по цепочкам его
/// клиента, сданным и взятым. Протокол — <see cref="QuestQueueCommand"/>.
/// </summary>
internal static class QuestQueueCommands
{
    /// <summary>Выполнить запрос на вкладке (в потоке окна). Ошибка — <see cref="ControlException"/> с понятным текстом.</summary>
    /// <param name="who">Кто просит, для лога.</param>
    public static JObject Run(CharacterTab tab, JObject request, string who)
    {
        var nick = tab.CharacterNick is { Length: > 0 } known ? known
            : throw new ControlException("Персонаж вкладки ещё не известен — подключите клиент");
        var conn = tab.Connection;
        var world = conn?.LastWorld;
        var chains = conn?.Chains();
        var asked = (string?)(request["do"] as JValue) == "add" && (bool?)(request["chain"] as JValue) != false;
        if (asked && chains is null && conn?.ChainsKnown == true)
            throw new ControlException("Цепочки заданий ещё читаются — повторите через пару секунд");
        // Сделанный выбор — сданные вместе с взятыми
        var chosen = (world?.QuestsDone ?? []).Where(d => !d.Failed).Select(d => d.Id).Concat((world?.Quests ?? []).Select(q => q.Id)).ToHashSet();
        var links = QuestQueue.LinksOf(chains, world?.Host.Class, chosen);
        string Title(int id) => conn?.QuestCard(id)?.Quest is { } q ? QuestPlanner.Title(q) : $"задание {id}";

        // Есть в игре: карточка или полная таблица (задания, которые выдаёт сервер, карточкой по номеру не находятся)
        bool Known(int id) => conn?.QuestCard(id) is not null || chains?.Exists(id) == true;
        var reply = QuestQueueCommand.Run(request, QuestQueues.Shared.OfCharacter(tab.Remembered.Server, nick), links, Title, Known, DateTime.UtcNow);
        if (reply["done"] is { } done)
            tab.WindowLog.Info($"{who}: {done}");
        if (asked && chains is null)
            reply["warning"] = "На этом сервере цепочки не читаются — в очереди только само задание";
        if (tab.GroupId != 0)
            reply["warning"] = "Персонаж в группе: очередь пока работает только у одиночки — бот группы делает задания, как раньше";
        return reply;
    }
}
