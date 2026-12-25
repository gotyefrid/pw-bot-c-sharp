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
        // Кто собирает: персонаж или все участники группы с подключённым клиентом (правила — копии: окно их правит)
        var members = (group != 0 ? tab.AllTabs().Where(t => t.GroupId == group) : [tab])
            .Select(t => (Nick: t.CharacterNick ?? "", Conn: t.Connection, World: t.Connection?.LastWorld,
                Rules: new QuestSettings { SkipNames = t.Settings.Quests.SkipNames.ToList() }))
            .Where(m => m.Nick.Length > 0 && m.Conn is not null && m.World?.Quests is not null).ToList();
        // Звенья строк — у группы всех участников, сначала персонажа страницы
        var worlds = members.Select(m => m.World).Where(w => w != world).Prepend(world).ToList();
        // Подготовленный квест: строка одна на все уровни (в группе — и на всех участников), цепочкой он не бывает
        var ready = conn?.Prepared ?? [];
        var prepared = PreparedQuests.Links(ready, worlds.Select(w => (w?.Quests, w?.Host.Level ?? 0)).ToList());
        if (request["id"] is JValue { Type: JTokenType.Integer } number && prepared((int)number) is not null)
            (request = (JObject)request.DeepClone())["chain"] = false;
        var asked = (string?)(request["do"] as JValue) == "add" && (bool?)(request["chain"] as JValue) != false;
        if (asked && chains is null && conn?.ChainsKnown == true)
            throw new ControlException("Цепочки заданий ещё читаются — повторите через пару секунд");
        string Title(int id) => conn?.QuestCard(id)?.Quest is { } q ? QuestPlanner.Title(q) : $"задание {id}";

        // Есть в игре: карточка или полная таблица (задания, которые выдаёт сервер, карточкой по номеру не находятся)
        bool Known(int id) => conn?.QuestCard(id) is not null || chains?.Exists(id) == true;
        var queue = group != 0 ? QuestQueues.Shared.OfGroup(group.ToString()) : QuestQueues.Shared.OfCharacter(tab.Remembered.Server, nick);
        // Сделанный выбор — сданные вместе с взятыми и то, что выбрано на странице
        (int? Class, ICollection<int> Chosen) Side(WorldState? w)
            => (w?.Host.Class, QuestChoices.Chosen(queue.State.Picks, w?.Host.Name ?? "",
                (w?.QuestsDone ?? []).Where(d => !d.Failed).Select(d => d.Id).Concat((w?.Quests ?? []).Select(q => q.Id)).ToHashSet()));
        // Каждый раз заново: выбор в этой же команде меняет цепочку
        IReadOnlyList<int> links(QuestQueueRow row) => QuestQueue.LinksOf(chains, worlds.Select(Side).ToList(), prepared)(row);
        var book = group != 0 ? tab.GroupService.Book.ById(group) : null;
        var scope = Notes.Core.Brain.Team.TeamScopes.Valid(book?.Scope ?? default);
        // Кто в группе, а собрать за него нельзя: клиент не подключён или журнал не прочитан
        var unknown = (book?.Members ?? []).Except(members.Select(m => m.Nick), StringComparer.OrdinalIgnoreCase).ToList();

        // «Собрать автоматически»: план по взятым и тому, что игра даёт сейчас (её проверка, как у бота), — в фоне, окно не замирает; строки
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
                    // Проверка у каждого клиента — до пары секунд: у всех сразу
                    var fresh = members.AsParallel().AsOrdered().WithDegreeOfParallelism(members.Count).Select(m =>
                    {
                        var offers = QuestOffers.Takeable(m.World!, ids => m.Conn!.QuestChecksGently(m.World!, ids), new QuestSettings { SkipNames = [] }, out var problem);
                        if (problem is not null)
                            log.Warning($"{m.Nick}: проверка «можно взять» не вышла ({problem}) — беру из списка игры");
                        return (World: m.World! with { AvailableQuests = offers }, Stale: problem is not null);
                    }).ToList();
                    var fills = members.Zip(fresh, (m, f) =>
                    {
                        var (c, w) = (m.Conn!, f.World);
                        var done = (w.QuestsDone ?? []).Where(d => !d.Failed).Select(d => d.Id).Concat(w.Quests!.Select(q => q.Id)).ToHashSet();
                        return new MemberFill(m.Nick, w.Host.Level, QuestAutoFill.Collect(new GatherFacts(w, w.Quests!, w.AvailableQuests ?? [], c.QuestCard,
                            c.QuestPlaces, m.Rules, id => c.QuestCard(id) is { } card ? c.Where(card) : null, queue, c.Chains(), done) { Prepared = ready }));
                    }).ToList();
                    var fill = group != 0 ? QuestAutoFill.Merge(fills, scope, conn.QuestCard, ready, unknown) : fills[0].Fill;
                    QuestAutoFill.Gather(queue, fill, links, Title, DateTime.UtcNow);
                    queue.Gathered = queue.Gathered! with { Stale = fresh.Any(f => f.Stale) };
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

        // Чей выбор и из чего — по тем же фактам, что кнопки в строке (QueueJson.PicksOf)
        QuestPick? Pick(string? member, int id)
        {
            var name = member ?? nick;
            if (members.FirstOrDefault(m => string.Equals(m.Nick, name, StringComparison.OrdinalIgnoreCase)) is not { Conn: { } c, World: { } w })
                throw new ControlException($"{name}: клиент не подключён или журнал заданий ещё не прочитан");
            var have = QueueFacts.DoneOf(w.QuestsDone, queue, w.Host.Name, c.ByJournal).Concat(w.Quests!.Select(q => q.Id)).ToHashSet();
            // Круг обменов: выбирают награду
            if (queue.State.Rows.Select(r => ready.FirstOrDefault(q => q.Has(r.Id))?.Chain?.RewardPick(w.Host.Name, w.Host.Level, queue.State.Picks, c.QuestCard))
                    .FirstOrDefault(p => p?.Options.Contains(id) == true) is { } reward)
                return reward with { Id = id };
            return queue.State.Rows.Where(r => prepared(r.Id) is null)
                .SelectMany(r => QuestChoices.Of(w.Host.Name, r, c.Chains(), w.Host.Class, w.Host.Level, have, queue.State.Picks, c.QuestCard))
                .FirstOrDefault(p => p.Options.Contains(id)) is { } open ? open with { Id = id } : null;
        }

        var reply = QuestQueueCommand.Run(request, queue, links, Title, Known, DateTime.UtcNow, Gather, Auto,
            id => conn is null ? id : QuestChoices.Owner(id, conn.QuestCard), Pick,
            id => world is null ? null : QuestChoices.Unfit(conn?.QuestCard(id), world.Host.Class, world.Host.Level));
        if (reply["done"] is { } done)
            tab.WindowLog.Info($"{who}: {done}");
        if (asked && chains is null)
            reply["warning"] = "На этом сервере цепочки не читаются — в очереди только само задание";
        return reply;
    }
}
