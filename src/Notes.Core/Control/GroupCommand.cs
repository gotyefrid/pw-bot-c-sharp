using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using Notes.Core.Brain.Group;
using Notes.Core.Brain.Team;
using Notes.Core.Settings;

namespace Notes.Core.Control;

/// <summary>Что просит команда группы (<see cref="GroupCommand.Parse"/>).</summary>
public enum GroupDo { State, Create, Add, Remove, Leader, Disband, Start, Stop, Wait, KeepLeader, Gather, Revive, Scope }

/// <summary>Разобранный запрос: действие и поля; ненужные действию поля пустые.</summary>
public sealed record GroupRequest(GroupDo Do, int Group, string Nick, IReadOnlyList<string> Nicks, int Minutes, bool On = true, int Meters = 0, int Seconds = 0,
    TeamScope Scope = TeamScope.Any)
{
    /// <summary>Действие меняет группу (состав, лидера, ожидание) или запускает/останавливает ботов — а не только показывает.</summary>
    public bool Changes => Do != GroupDo.State;
}

/// <summary>
/// Протокол команды групп (<c>group</c>): JSON запроса → <see cref="GroupRequest"/>, JSON ответа. Её шлют окно агента (MCP) и страница
/// заданий (только «лидером» и «убрать» в группе своего персонажа). Запрос: <c>do</c> (state | create | add | remove | leader | disband |
/// start | stop | wait | keepleader | gather | revive | scope; нет — только состояние), <c>group</c> (номер), <c>nick</c>, <c>nicks</c> (при create, первый — лидер),
/// <c>minutes</c> (при wait), <c>meters</c> (при gather: радиус сбора перед боем в заданиях), <c>seconds</c> (при revive: сколько
/// погибшему ждать воскрешения, 0 — не ждать), <c>scope</c> (при scope: «Задания группы» — any | most | common), <c>on</c> (при keepleader: возвращать лидерство само, по умолчанию true). Ответ: <c>done</c> (что сделано) и <c>groups</c> — состояние всех групп окна, <c>free</c> — свободные
/// персонажи открытых вкладок.
/// </summary>
public static class GroupCommand
{
    public const string Name = "group";

    /// <summary>Запрос → команда. Ошибка в полях — <see cref="ControlException"/> с понятным текстом.</summary>
    public static GroupRequest Parse(JObject request)
    {
        var what = request["do"] is { Type: not JTokenType.Null } token
            ? token.Type == JTokenType.String ? ((string)token!).Trim().ToLowerInvariant() : throw new ControlException("Не понял команду: do — строка")
            : "state";
        var action = what switch
        {
            "state" => GroupDo.State, "create" => GroupDo.Create, "add" => GroupDo.Add, "remove" => GroupDo.Remove,
            "leader" => GroupDo.Leader, "disband" => GroupDo.Disband, "start" => GroupDo.Start, "stop" => GroupDo.Stop, "wait" => GroupDo.Wait, "keepleader" => GroupDo.KeepLeader,
            "gather" => GroupDo.Gather, "revive" => GroupDo.Revive, "scope" => GroupDo.Scope,
            _ => throw new ControlException("Не понял команду: do — state, create, add, remove, leader, disband, start, stop, wait, keepleader, gather, revive или scope"),
        };

        var group = Int(request, "group");
        var nick = request["nick"]?.Type == JTokenType.String ? ((string)request["nick"]!).Trim() : "";
        var nicks = request["nicks"] is JArray list
            ? list.Select(n => n.Type == JTokenType.String ? ((string)n!).Trim() : "").Where(n => n.Length > 0).ToList()
            : [];
        var minutes = Int(request, "minutes");
        var meters = Int(request, "meters");
        var seconds = Int(request, "seconds");

        switch (action)
        {
            case GroupDo.Create when nicks.Count < GroupBook.MinSize:
                throw new ControlException("Для create нужен список nicks: от двух персонажей, первый — лидер");
            case GroupDo.Add or GroupDo.Wait or GroupDo.Disband or GroupDo.Start or GroupDo.Stop or GroupDo.KeepLeader or GroupDo.Gather or GroupDo.Revive or GroupDo.Scope
                when group <= 0:
                throw new ControlException("Нужен номер группы (group)");
            case GroupDo.Add or GroupDo.Remove or GroupDo.Leader when nick.Length == 0:
                throw new ControlException("Нужен ник (nick)");
            case GroupDo.Wait when minutes <= 0:
                throw new ControlException("Для wait нужно число минут (minutes)");
            case GroupDo.Gather when meters <= 0:
                throw new ControlException("Для gather нужно число метров (meters)");
            case GroupDo.Revive when request["seconds"] is null or { Type: JTokenType.Null } || seconds < 0:
                throw new ControlException("Для revive нужно число секунд (seconds), 0 — не ждать");
        }

        var scope = action == GroupDo.Scope
            ? TeamScopes.Parse(request["scope"]?.Type == JTokenType.String ? (string?)request["scope"] : null)
              ?? throw new ControlException("Для scope нужно поле scope: any (любые), most (нужные большинству) или common (только общие)")
            : TeamScope.Any;
        var on = request["on"] is { Type: not JTokenType.Null } onToken
            ? onToken.Type == JTokenType.Boolean ? (bool)onToken : throw new ControlException("Не понял команду: on — true или false")
            : true;
        return new GroupRequest(action, group, nick, nicks, minutes, on, meters, seconds, scope);
    }

    private static int Int(JObject request, string name)
        => request[name] is { Type: not JTokenType.Null } token
            ? token.Type == JTokenType.Integer && int.TryParse(token.ToString(), out var number) ? number : throw new ControlException($"Поле {name} — число")
            : 0;

    public static string ToneName(GroupTone tone) => tone.ToString().ToLowerInvariant();

    /// <summary>Группа для ответа: итог, участники с состояниями (и вопрос перед «убрать» — для страницы).</summary>
    public static JObject Json(GroupViewModel view, GroupInfo group, Func<string, bool> connected) => new()
    {
        ["id"] = view.Id,
        ["server"] = view.Server,
        ["waitMinutes"] = view.WaitMinutes,
        ["gatherRadius"] = group.GatherRadius,
        ["reviveWaitSeconds"] = group.ReviveWaitSeconds,
        ["keepLeader"] = group.KeepLeader,
        ["scope"] = TeamScopes.Name(TeamScopes.Valid(group.Scope)),
        ["scopeText"] = TeamScopes.Text(TeamScopes.Valid(group.Scope)),
        ["autoGather"] = group.AutoGather,
        ["started"] = view.Started,
        ["tone"] = ToneName(view.Tone),
        ["summary"] = view.Summary,
        ["hint"] = view.Hint,
        ["warning"] = view.Warning,
        ["attention"] = view.Attention,
        ["step"] = view.Step,
        ["members"] = new JArray(view.Members.Select(m => new JObject
        {
            ["nick"] = m.Nick,
            ["leader"] = m.Chosen,
            ["tone"] = ToneName(m.Tone),
            ["text"] = m.Text,
            ["tab"] = m.Open,
            ["connected"] = m.Connected,
            ["started"] = m.Started,
            ["role"] = m.Role,
            ["askRemove"] = GroupQuestions.Remove(group, m.Nick, connected(m.Nick)),
        })),
    };
}

/// <summary>Вопросы перед действиями, которые уводят персонажей из пати: одни слова в окне и на странице.</summary>
public static class GroupQuestions
{
    /// <summary>Убрать <paramref name="nick"/> из группы; <paramref name="connected"/> — клиент подключён (выйти из пати есть кому).</summary>
    public static string Remove(GroupInfo group, string nick, bool connected)
    {
        var next = group.Members.FirstOrDefault(m => !string.Equals(m, nick, StringComparison.OrdinalIgnoreCase));
        // Клиент не подключён — из пати бот его не выведет: говорим это вместе с остальным, а не вместо него
        var offline = connected ? "" : " Из пати бот его не выведет: клиент не подключён.";
        if (group.Members.Count <= GroupBook.MinSize)
            return connected ? $"{nick} выйдет из пати, группа {group.Id} исчезнет: в группе должно быть от двух. Убрать?"
                : $"{nick} уйдёт из группы {group.Id}, группа исчезнет: в группе должно быть от двух.{offline} Убрать?";
        if (!connected)
            return $"{nick} уйдёт из группы {group.Id}.{offline} Убрать?";
        if (string.Equals(group.Members[0], nick, StringComparison.OrdinalIgnoreCase))
            return $"{nick} выйдет из пати и из группы {group.Id}, лидером станет {next}. Командные задания {nick} могут провалиться. Убрать?";
        return $"{nick} выйдет из пати и из группы {group.Id}. Его командные задания могут провалиться. Убрать?";
    }

    public static string Disband(GroupInfo group)
        => $"{(group.Members.Count == 2 ? "Оба выйдут" : "Все выйдут")} из пати, группа {group.Id} исчезнет. Командные задания могут провалиться. Распустить?";
}
