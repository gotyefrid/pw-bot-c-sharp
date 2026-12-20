using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using Notes.Core.Brain;
using Notes.Core.Settings;
using Notes.Core.World;

namespace Notes.Core.Control;

/// <summary>Что сделал запрос <see cref="QuestCommand.Run"/>: ответ (<c>done</c> и <c>rules</c>), менялись ли настройки, строка для лога.</summary>
public sealed record QuestCommandResult(JObject Reply, bool SettingsChanged, string? Done);

/// <summary>
/// Протокол команды заданий (<c>quest_rule</c>): JSON запроса → <see cref="QuestRuleCommand"/>, JSON ответа. Правила сами — в
/// <see cref="QuestRules"/>. Запрос: <c>do</c> (now | skip | pin | never | force | order; нет — только показать правила), <c>id</c> или
/// <c>name</c>, <c>on</c> (по умолчанию true); у order — <c>names</c> (названия по порядку после перетаскивания от верха до
/// перенесённого, пусто — сбросить порядок) и <c>moved</c> (перенесённое). Ответ: <c>done</c> (что сделано) и <c>rules</c> — действующие правила.
/// </summary>
public static class QuestCommand
{
    /// <summary>Имя команды канала: <c>{"command":"quest_rule", …}</c>. Страница заданий шлёт только её (<see cref="PageServer"/>).</summary>
    public const string Name = "quest_rule";

    /// <summary>Запрос → команда; null — <c>do</c> нет (ничего не менять). Ошибка в полях — <see cref="ControlException"/>.</summary>
    public static QuestRuleCommand? Parse(JObject request)
    {
        if (request["do"] is null || request["do"]!.Type == JTokenType.Null)
            return null;
        var what = request["do"]!.Type == JTokenType.String ? (string)request["do"]! : null;
        if (what is not ("now" or "skip" or "pin" or "never" or "force" or "order" or "stones" or "chase"))
            throw new ControlException("Не понял команду");
        if (what == "stones")
        {
            if (request["names"] is not JArray stones || stones.Any(n => n.Type != JTokenType.String))
                throw new ControlException("Не понял команду: names — список камней по порядку важности");
            return new QuestRuleCommand(what, true, null, "", stones.Select(n => ((string)n!).Trim()).ToList());
        }
        if (what == "chase")
        {
            if (request["meters"] is not { Type: JTokenType.Integer or JTokenType.Float } meters)
                throw new ControlException("Не понял команду: meters — число метров");
            return new QuestRuleCommand(what, true, null, "", Meters: (int)Math.Round((double)meters));
        }
        if (what == "order")
        {
            if (request["names"] is not JArray names || names.Any(n => n.Type != JTokenType.String))
                throw new ControlException("Не понял команду: names — список названий");
            var moved = request["moved"]?.Type == JTokenType.String ? (string?)request["moved"] : null;
            return new QuestRuleCommand(what, true, null, "", QuestRules.OrderUpTo(names.Select(n => (string)n!), moved));
        }
        var on = true;
        if (request["on"] is { Type: not JTokenType.Null } onToken)
            on = onToken.Type == JTokenType.Boolean ? (bool)onToken : throw new ControlException("Не понял команду: on — true или false");

        int? id = null;
        if (request["id"] is { Type: not JTokenType.Null } idToken)
            id = idToken.Type == JTokenType.Integer && int.TryParse(idToken.ToString(), out var number) ? number : throw new ControlException("Номер задания — число");
        var name = request["name"]?.Type == JTokenType.String ? ((string)request["name"]!).Trim() : "";
        if (id is null && name.Length == 0)
            throw new ControlException("Нужен номер задания (id) или название (name)");
        return new QuestRuleCommand(what, on, id, name);
    }

    /// <summary>
    /// У кого записано правило группы — хвост ответа «Порядок: …»: у всех или у скольких из скольких и кому не записано.
    /// </summary>
    /// <param name="missing">Кому не записано — «ник (почему)».</param>
    public static string GroupWhose(int written, IReadOnlyCollection<string> missing)
        => missing.Count == 0
            ? $"у всех {written} участников"
            : $"у {written} из {written + missing.Count} участников; не записано: {string.Join(", ", missing)}";

    /// <summary>Действующие правила: now, skipNow, pinned, never, force, stones (камни души по важности), chase (предел погони, м).</summary>
    public static JObject Rules(QuestSettings settings, QuestOrderState orders) => new()
    {
        ["now"] = orders.Now,
        ["skipNow"] = new JArray(orders.SkipNow),
        ["pinned"] = new JArray(orders.Pinned),
        ["never"] = new JArray(settings.SkipNames),
        ["force"] = new JArray(settings.ForceNames),
        ["stones"] = new JArray(settings.StoneNames),
        ["chase"] = settings.FightRadius,
    };

    /// <summary>
    /// Списки правил группы одним списком для страницы «Вся группа»: never, pinned, force — <c>{name, only}</c>; <c>only</c> — у кого
    /// из участников оно есть, если не у всех (у всех — пусто). Порядок — первого участника, у кого правило есть (лидер — первый).
    /// </summary>
    /// <param name="members">Участники, их настройки и команды запуска (закреплённые).</param>
    public static JObject GroupRules(IReadOnlyList<(string Nick, QuestSettings Rules, QuestOrderState Orders)> members)
    {
        JArray Merge(Func<(string Nick, QuestSettings Rules, QuestOrderState Orders), IEnumerable<string>> list)
        {
            var names = new List<string>();
            foreach (var name in members.SelectMany(list).Select(n => n.Trim()).Where(n => n.Length > 0))
                if (!names.Any(n => n.Equals(name, StringComparison.OrdinalIgnoreCase)))
                    names.Add(name);
            return new JArray(names.Select(name =>
            {
                var who = members.Where(m => list(m).Any(n => n.Trim().Equals(name, StringComparison.OrdinalIgnoreCase))).Select(m => m.Nick).ToList();
                return new JObject { ["name"] = name, ["only"] = new JArray(who.Count == members.Count ? [] : who) };
            }));
        }

        return new JObject
        {
            ["never"] = Merge(m => m.Rules.SkipNames),
            ["pinned"] = Merge(m => m.Orders.Pinned),
            ["force"] = Merge(m => m.Rules.ForceNames),
        };
    }

    /// <summary>
    /// Разобрать запрос, применить и ответить. Без <c>do</c> — только <c>rules</c>, ничего не меняется. Ошибка — <see cref="ControlException"/>
    /// с понятным текстом (ничего не изменилось).
    /// </summary>
    /// <param name="find">Задание по номеру (журнал, «Доступные»); нет — null.</param>
    public static QuestCommandResult Run(JObject request, QuestSettings settings, QuestOrders orders, Func<int, QuestInfo?> find)
    {
        if (Parse(request) is not { } command)
            return new QuestCommandResult(new JObject { ["rules"] = Rules(settings, orders.State) }, false, null);
        var result = QuestRules.Apply(command, settings, orders, find);
        return new QuestCommandResult(new JObject { ["done"] = result.Text, ["rules"] = Rules(settings, orders.State) }, result.SettingsChanged, result.Text);
    }
}
