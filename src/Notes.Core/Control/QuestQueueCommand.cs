using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using Notes.Core.Brain;

namespace Notes.Core.Control;

/// <summary>
/// Протокол команды очереди заданий (<c>quest_queue</c>): запрос → действие над <see cref="QuestQueue"/>, ответ — очередь. Запрос:
/// <c>do</c> (add | remove | move | first | retry | choose | clear | gather | auto; нет — только показать), <c>id</c> — задание, у add —
/// <c>chain</c> (по умолчанию true: вся цепочка; и у first — задания нет в очереди: добавить первым), у move — <c>before</c> (перед строкой какого задания; нет — в конец), у choose (ветка развилки
/// или вариант «одно из», номер — в <c>id</c>) — <c>who</c> (ник участника группы; нет — персонаж вкладки), у auto — <c>on</c>
/// («собирать автоматически по окончании»). Ответ: <c>done</c> (что сделано), <c>rows</c> — строки по порядку (звенья, заметка бота,
/// застрявшее), <c>doneCount</c> — сколько строк сделано, <c>gathered</c> — итог последнего автосбора (что не взято и почему).
/// </summary>
public static class QuestQueueCommand
{
    /// <summary>Имя команды канала: <c>{"command":"quest_queue", …}</c>.</summary>
    public const string Name = "quest_queue";

    /// <summary>
    /// Выполнить запрос и ответить. Ошибка — <see cref="ControlException"/> с понятным текстом (ничего не изменилось).
    /// </summary>
    /// <param name="links">Звенья строки сейчас (<see cref="QuestQueue.LinksOf"/>).</param>
    /// <param name="title">Название задания для ответа и лога.</param>
    /// <param name="known">Такое задание есть в игре (добавлять можно только его).</param>
    /// <param name="gather">«Собрать автоматически» (нет — на этом месте не умеем: отказ); текст итога.</param>
    /// <param name="auto">Галка «собирать автоматически по окончании»; текст итога.</param>
    /// <param name="owner">Чью строку ставить (<see cref="QuestChoices.Owner"/>): у варианта «одно из» — его родителя, а сам он — сразу выбор.</param>
    /// <param name="unfit">Почему вариант «одно из» персонажу вкладки не подходит (<see cref="QuestChoices.Unfit"/>); подходит — null.</param>
    /// <param name="pick">Выбор варианта: ник (null — персонаж вкладки) и номер; такого выбора в очереди нет — null.</param>
    public static JObject Run(JObject request, QuestQueue queue, Func<QuestQueueRow, IReadOnlyList<int>> links, Func<int, string> title,
        Func<int, bool> known, DateTime now, Func<string>? gather = null, Func<bool, string>? auto = null, Func<int, int>? owner = null,
        Func<string?, int, QuestPick?>? pick = null, Func<int, string?>? unfit = null)
    {
        // Поставить задание; вариант «одно из» — строкой родителя (она уже может стоять; first — тогда наверх) и сразу выбором
        string Put(Func<int, string> put, bool first = false)
        {
            var id = Id(request);
            var row = owner?.Invoke(id) ?? id;
            if (row == id)
                return put(id);
            if (unfit?.Invoke(id) is { } why)
                throw new ControlException($"{title(id)} не подходит: {why}");
            var text = !first && queue.State.Rows.SelectMany(links).Contains(row) ? null : put(row);
            return string.Join("; ", new[] { text, pick?.Invoke(null, id) is { } chosen ? queue.Choose(chosen, title) : null }.OfType<string>()) is { Length: > 0 } done
                ? done : throw new ControlException($"{title(row)} уже в очереди, и выбирать в нём нечего");
        }

        var what = request["do"] is { Type: not JTokenType.Null } token
            ? token.Type == JTokenType.String ? (string)token! : throw new ControlException("Не понял команду")
            : null;
        string? done = what switch
        {
            null => null,
            "add" => known(Id(request)) ? Put(id => queue.Add(id, Flag(request, "chain") ?? true, links, title))
                : throw new ControlException($"Задания {Id(request)} нет в игре"),
            "remove" => queue.Remove(Id(request), links, title),
            "move" => queue.Move(Id(request), Number(request, "before"), links, title),
            "first" => queue.State.Rows.SelectMany(links).Contains(Id(request)) || known(Id(request))
                ? Put(id => queue.MakeFirst(id, Flag(request, "chain") ?? true, links, title), first: true)
                : throw new ControlException($"Задания {Id(request)} нет в игре"),
            "retry" => queue.Retry(Id(request), links, title),
            "choose" => pick?.Invoke((string?)(request["who"] as JValue), Id(request)) is { } chosen ? queue.Choose(chosen, title)
                : throw new ControlException($"{title(Id(request))}: такого выбора в очереди нет — уже взято, сдано или строку убрали"),
            "clear" => queue.Clear(),
            "gather" => (gather ?? throw new ControlException("Собрать автоматически здесь нельзя"))(),
            "auto" => (auto ?? throw new ControlException("Галку автосбора здесь не поставить"))(Flag(request, "on") ?? throw new ControlException("on — true или false")),
            _ => throw new ControlException("Не понял команду: do — add, remove, move, first, retry, choose, clear, gather или auto"),
        };
        var reply = View(queue, links, title, now);
        if (done is not null)
            reply["done"] = done;
        return reply;
    }

    /// <summary>Очередь для ответа: строки (номер, задание, звенья с застрявшим, заметка бота) и сколько сделано.</summary>
    public static JObject View(QuestQueue queue, Func<QuestQueueRow, IReadOnlyList<int>> links, Func<int, string> title, DateTime now)
    {
        var notes = queue.Notes;
        return new JObject
        {
            ["rows"] = new JArray(queue.State.Rows.Select((row, i) => new JObject
            {
                ["n"] = i + 1,
                ["id"] = row.Id,
                ["name"] = title(row.Id),
                ["chain"] = row.Chain,
                ["links"] = new JArray(links(row).Select(id => Link(queue, id, title, now))),
                ["note"] = notes.TryGetValue(row.Id, out var note) ? note : null,
            })),
            ["doneCount"] = queue.DoneCount,
            ["gathered"] = queue.Gathered is { } g
                ? new JObject
                {
                    ["text"] = QuestAutoFill.Text(g),
                    ["at"] = g.At.ToLocalTime().ToString("HH:mm"),
                    ["skipped"] = new JArray(g.Skipped.Select(s => new JObject { ["id"] = s.Id, ["name"] = s.Name, ["why"] = s.Why })),
                }
                : null,
        };
    }

    private static JObject Link(QuestQueue queue, int id, Func<int, string> title, DateTime now)
    {
        var link = new JObject { ["id"] = id, ["name"] = title(id) };
        if (queue.Stuck.TryGetValue(id, out var stuck) && queue.IsStuck(id, now))
            link["stuck"] = stuck.Until is { } until ? $"{stuck.Why} — повтор в {until.ToLocalTime():HH:mm}" : $"{stuck.Why} — только по «Повторить»";
        return link;
    }

    private static int Id(JObject request) => Number(request, "id") ?? throw new ControlException("Нужен номер задания (id)");

    private static int? Number(JObject request, string name)
        => request[name] is { Type: not JTokenType.Null } token
            ? token.Type == JTokenType.Integer && int.TryParse(token.ToString(), out var n) ? n : throw new ControlException($"{name} — номер задания, число")
            : null;

    private static bool? Flag(JObject request, string name)
        => request[name] is { Type: not JTokenType.Null } token
            ? token.Type == JTokenType.Boolean ? (bool)token : throw new ControlException($"{name} — true или false")
            : null;
}
