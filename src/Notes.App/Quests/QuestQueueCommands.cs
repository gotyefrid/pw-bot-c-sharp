using System;
using System.Linq;
using System.Threading.Tasks;
using Notes.Core.Settings;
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
        var queue = QuestQueues.Shared.OfCharacter(tab.Remembered.Server, nick);

        // «Собрать автоматически»: план по взятым и «Доступным» игры (из потока окна игру не зовём) — в фоне, окно не замирает; строки
        // и итог (что не взято и почему) страница покажет при следующем обновлении
        string Gather()
        {
            if (conn is null || world?.Quests is not { } taken)
                throw new ControlException("Журнал заданий ещё не прочитан — подождите пару секунд");
            if (!queue.TryStartGather())
                return "Уже собираю — строки появятся через пару секунд";
            var rules = new QuestSettings { SkipNames = tab.Settings.Quests.SkipNames.ToList(), ForceNames = tab.Settings.Quests.ForceNames.ToList() };
            var log = tab.WindowLog;
            Task.Run(() =>
            {
                try
                {
                    var fill = QuestAutoFill.Collect(new GatherFacts(world, taken, world.AvailableQuests ?? [], conn.QuestCard, conn.QuestPlaces, rules,
                        id => conn.QuestCard(id) is { } card ? conn.Where(card) : null, queue, chains, chosen));
                    QuestAutoFill.Gather(queue, fill, links, Title, DateTime.UtcNow);
                    log.Info($"{who}: {QuestAutoFill.Text(queue.Gathered!)}");
                }
                catch (Exception e)
                {
                    // Итог автосбора на странице — с причиной, а не прошлый итог
                    queue.Gathered = new QuestGather(DateTime.UtcNow, 0, []) { Error = e.Message };
                    log.Warning($"{who}: собрать очередь не вышло — {e.Message}");
                }
                finally
                {
                    queue.EndGather();
                }
            });
            return "Собираю очередь — строки появятся через пару секунд";
        }

        // Галка «собирать автоматически по окончании» — в настройках персонажа, как правка в окне
        string Auto(bool on)
        {
            if (!tab.HasOwnSettings)
                throw new ControlException("Клиент персонажа в этом запуске окна ещё не подключался — его настройки окно не открыло");
            if (tab.Settings.Quests.AutoGather != on)
            {
                tab.Settings.Quests.AutoGather = on;
                tab.SettingsChangedOutside();
            }
            return on ? "По окончании очереди — собирать новую автоматически" : "По окончании очереди — сдать готовое и остановиться";
        }

        var reply = QuestQueueCommand.Run(request, queue, links, Title, Known, DateTime.UtcNow, Gather, Auto);
        if (reply["done"] is { } done)
            tab.WindowLog.Info($"{who}: {done}");
        if (asked && chains is null)
            reply["warning"] = "На этом сервере цепочки не читаются — в очереди только само задание";
        if (tab.GroupId != 0)
            reply["warning"] = "Персонаж в группе: очередь пока работает только у одиночки — бот группы делает задания, как раньше";
        return reply;
    }
}
