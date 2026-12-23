using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Notes.Core.Settings;
using Newtonsoft.Json.Linq;
using Notes.Core.Brain;
using Notes.Core.Brain.Quests;
using Notes.Core.Control;
using Notes.Core.Logging;
using Notes.Core.World;

namespace Notes.App.Quests;

/// <summary>
/// Команда очереди заданий (<c>quest_queue</c>) на вкладке: очередь персонажа (<see cref="QuestQueues"/>), в группе — очередь группы
/// (одна на всех), звенья — по цепочкам клиента вкладки, её сданным и взятым. Протокол — <see cref="QuestQueueCommand"/>.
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
        var group = tab.GroupId;
        // Подготовленный квест: строка одна на все уровни, цепочкой он не бывает. В группе — как обычное задание
        var ready = group != 0 || conn is null ? [] : conn.Prepared;
        var prepared = PreparedQuests.Links(ready, world?.Quests, world?.Host.Level ?? 0);
        if (request["id"] is JValue { Type: JTokenType.Integer } number && prepared((int)number) is not null)
            (request = (JObject)request.DeepClone())["chain"] = false;
        var asked = (string?)(request["do"] as JValue) == "add" && (bool?)(request["chain"] as JValue) != false;
        if (asked && chains is null && conn?.ChainsKnown == true)
            throw new ControlException("Цепочки заданий ещё читаются — повторите через пару секунд");
        string Title(int id) => conn?.QuestCard(id)?.Quest is { } q ? QuestPlanner.Title(q) : $"задание {id}";

        // Есть в игре: карточка или полная таблица (задания, которые выдаёт сервер, карточкой по номеру не находятся)
        bool Known(int id) => conn?.QuestCard(id) is not null || chains?.Exists(id) == true;
        var queue = group != 0 ? QuestQueues.Shared.OfGroup(group.ToString()) : QuestQueues.Shared.OfCharacter(tab.Remembered.Server, nick);
        // Кто собирает: персонаж или все участники группы с подключённым клиентом (правила — копии: окно их правит)
        var members = (group != 0 ? tab.AllTabs().Where(t => t.GroupId == group) : [tab])
            .Select(t => (Nick: t.CharacterNick ?? "", Conn: t.Connection, World: t.Connection?.LastWorld,
                Rules: new QuestSettings { SkipNames = t.Settings.Quests.SkipNames.ToList() }))
            .Where(m => m.Nick.Length > 0 && m.Conn is not null && m.World?.Quests is not null).ToList();
        // Звенья строк — у группы всех участников; сделанный выбор — сданные вместе с взятыми
        static (int? Class, ICollection<int> Chosen) Side(WorldState? w)
            => (w?.Host.Class, (w?.QuestsDone ?? []).Where(d => !d.Failed).Select(d => d.Id).Concat((w?.Quests ?? []).Select(q => q.Id)).ToHashSet());
        var links = QuestQueue.LinksOf(chains, members.Select(m => m.World).Where(w => w != world).Prepend(world).Select(Side).ToList(), prepared);
        var scope = group != 0 ? Notes.Core.Brain.Team.TeamScopes.Valid(tab.GroupService.Book.ById(group)?.Scope ?? default) : default;

        // «Собрать автоматически»: план по взятым и «Доступным» игры (из потока окна игру не зовём) — в фоне, окно не замирает; строки
        // и итог (что не взято и почему) страница покажет при следующем обновлении. Группа — сборы участников вместе (QuestAutoFill.Merge)
        string Gather()
        {
            if (conn is null || world?.Quests is null || members.Count == 0)
                throw new ControlException("Журнал заданий ещё не прочитан — подождите пару секунд");
            if (members.FirstOrDefault(m => m.Conn!.ChainsKnown && m.Conn.Chains() is null) is { Conn: not null } unread)
                throw new ControlException($"{unread.Nick}: игра ещё грузит список заданий — повторите через пару секунд");
            if (!queue.TryStartGather())
                return "Уже собираю — строки появятся через пару секунд";
            var log = tab.WindowLog;
            Task.Run(() =>
            {
                try
                {
                    var fills = members.Select(m =>
                    {
                        var (c, w) = (m.Conn!, m.World!);
                        var done = (w.QuestsDone ?? []).Where(d => !d.Failed).Select(d => d.Id).Concat(w.Quests!.Select(q => q.Id)).ToHashSet();
                        return new MemberFill(m.Nick, w.Host.Level, QuestAutoFill.Collect(new GatherFacts(w, w.Quests!, w.AvailableQuests ?? [], c.QuestCard,
                            c.QuestPlaces, m.Rules, id => c.QuestCard(id) is { } card ? c.Where(card) : null, queue, c.Chains(), done) { Prepared = ready }));
                    }).ToList();
                    var fill = group != 0 ? QuestAutoFill.Merge(fills, scope, conn.QuestCard) : fills[0].Fill;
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

        // Галка «собирать автоматически по окончании» — в настройках персонажа, как правка в окне; у группы — в настройках группы
        string Auto(bool on)
        {
            if (group != 0)
                return tab.GroupService.SetAutoGather(group, on);
            if (!tab.HasOwnSettings)
                throw new ControlException("Клиент персонажа в этом запуске окна ещё не подключался — его настройки окно не открыло");
            if (tab.Settings.Quests.AutoGather != on)
            {
                tab.Settings.Quests.AutoGather = on;
                tab.SettingsChangedOutside();
            }
            return on ? "По окончании очереди — собирать новую автоматически" : "По окончании очереди — остановиться";
        }

        var reply = QuestQueueCommand.Run(request, queue, links, Title, Known, DateTime.UtcNow, Gather, Auto);
        if (reply["done"] is { } done)
            tab.WindowLog.Info($"{who}: {done}");
        if (asked && chains is null)
            reply["warning"] = "На этом сервере цепочки не читаются — в очереди только само задание";
        return reply;
    }
}
