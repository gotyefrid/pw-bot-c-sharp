using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Settings;

namespace Notes.Core.Brain.Group;

/// <summary>Свободный персонаж в списке «Новая группа»: отмечен ли и выбран ли лидером.</summary>
public sealed record NewGroupPick(string Nick, string Server, bool Checked, bool Leader);

/// <summary>Что показать под списком «Новая группа»: можно ли собрать, подпись, кто войдёт (лидер первым), у кого какой отказ.</summary>
public sealed record NewGroupPlan(bool CanCreate, string Text, IReadOnlyList<string> Nicks, IReadOnlyDictionary<string, string?> Why, string? Leader);

/// <summary>Чистые решения вкладки «Группа» и кнопки «Задания»: порядок карточек, сборка новой группы, вопрос про режим.</summary>
public static class GroupLayout
{
    /// <summary>Группа этого персонажа — первой, дальше по номерам.</summary>
    public static IReadOnlyList<GroupInfo> Order(IEnumerable<GroupInfo> groups, string? current)
        => groups.OrderByDescending(g => current is not null && g.Members.Contains(current, StringComparer.OrdinalIgnoreCase)).ThenBy(g => g.Id).ToList();

    /// <summary>
    /// Новая группа из отмеченных: собрать можно от двух; сервер группы — первого отмеченного, с другого сервера отметить нельзя
    /// («другой сервер»); лидер — выбранный среди отмеченных, иначе первый отмеченный.
    /// </summary>
    public static NewGroupPlan PlanNew(IReadOnlyList<NewGroupPick> picks)
    {
        var chosen = picks.Where(p => p.Checked).ToList();
        var server = chosen.FirstOrDefault()?.Server;
        var why = picks.ToDictionary(p => p.Nick, p => server is not null && p.Server != server && !p.Checked ? "другой сервер" : null, StringComparer.OrdinalIgnoreCase);
        if (chosen.Count < GroupBook.MinSize)
            return new NewGroupPlan(false, "отметьте от двух персонажей", [], why, chosen.FirstOrDefault(p => p.Leader)?.Nick ?? chosen.FirstOrDefault()?.Nick);
        var leader = chosen.FirstOrDefault(p => p.Leader) ?? chosen[0];
        var nicks = new[] { leader.Nick }.Concat(chosen.Where(p => p != leader).Select(p => p.Nick)).ToList();
        return new NewGroupPlan(true, $"{leader.Nick} ♛ и {string.Join(", ", nicks.Skip(1))}", nicks, why, leader.Nick);
    }

    /// <summary>
    /// Чья страница заданий открывается кнопкой «Задания» у вкладки из группы: лидер, а не подключён — следующий подключённый участник
    /// (участники в порядке группы, первый — лидер); null — клиенты группы не подключены.
    /// </summary>
    public static string? QuestsPageOf(IReadOnlyList<(string Nick, bool Connected)> members)
        => members.Where(m => m.Connected).Select(m => m.Nick).FirstOrDefault();

    /// <summary>Вместо списка «Новой группы», когда свободных меньше двух: почему и что делать; пусто — список нужен.</summary>
    public static string FreeText(IReadOnlyList<string> free, bool anyGroups)
        => free.Count >= GroupBook.MinSize ? ""
            : free.Count == 1 ? $"Для новой группы нужны двое свободных персонажей. Сейчас свободен один — {free[0]}: добавьте его в группу кнопкой «+ {free[0]}» или откройте вкладку ещё одного персонажа."
            : anyGroups ? "Свободных персонажей нет: все открытые вкладки уже в группах."
            : "Для новой группы нужны двое свободных персонажей: откройте их вкладки и подключитесь.";

    /// <summary>
    /// Вопрос кнопки «Задания», когда у кого-то из группы режим не «Выполнение квестов»; у кого бот работает — он остановится при смене
    /// режима, это сказано в вопросе. «Нет» — страница открывается без переключения (журнал она читает в любом режиме).
    /// </summary>
    public static string SwitchToQuestsAsk(IEnumerable<(string Nick, BotMode Mode, bool Running)> members)
    {
        var stops = members.Where(m => m.Mode != BotMode.LevelUp && m.Running).Select(m => $"{m.Nick} ({BotModes.Title(m.Mode)})").ToList();
        return SwitchToQuestsQuestion + (stops.Count > 0 ? $" Бот остановится у: {string.Join(", ", stops)}." : "") + SwitchToQuestsNo;
    }

    public const string SwitchToQuestsQuestion = "Переключить режим у всех участников группы на «Выполнение квестов»?";

    private const string SwitchToQuestsNo = " «Нет» — страница заданий откроется без переключения.";

    /// <summary>Ники участников группы, чей режим не «Выполнение квестов» (открытые вкладки).</summary>
    public static IReadOnlyList<string> NotInQuestMode(IEnumerable<(string Nick, BotMode Mode)> members)
        => members.Where(m => m.Mode != BotMode.LevelUp).Select(m => m.Nick).ToList();
}
