using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Newtonsoft.Json.Linq;
using Notes.Core.Control;
using Notes.Core.Settings;
using Notes.Core.World;

namespace Notes.Core.Brain;

/// <summary>Команды игрока на этот запуск окна бота: «пройти сейчас» (одно задание) и «пропустить сейчас» (по номерам). Неизменяемый снимок.</summary>
/// <param name="Serial">Сколько команд было: повторное «сейчас» с тем же номером тоже меняет отпечаток и снимает отсрочки задания.</param>
public sealed record QuestOrderState(int? Now, IReadOnlyList<int> SkipNow, int Serial = 0)
{
    public static readonly QuestOrderState Empty = new(null, []);

    /// <summary>Отпечаток для мозга: сменился — правила изменились.</summary>
    public string Fingerprint => $"{Now}|{string.Join(",", SkipNow)}|{Serial}";
}

/// <summary>
/// Держатель <see cref="QuestOrderState"/>: пишут поток окна (команды) и поток мозга (после сдачи «сейчас» снимается), читает мозг —
/// снимок подменяется целиком (<see cref="TryReplace"/> — только если за это время его никто не сменил). Живёт столько же, сколько вкладка (переживает «Стоп → Старт»); при смене персонажа вкладка делает <see cref="Clear"/>.
/// </summary>
public sealed class QuestOrders
{
    private QuestOrderState _state = QuestOrderState.Empty;

    public QuestOrderState State { get => Volatile.Read(ref _state); set => Volatile.Write(ref _state, value); }

    /// <summary>Подменить снимок, если он всё ещё <paramref name="expected"/>; false — его успели сменить.</summary>
    public bool TryReplace(QuestOrderState expected, QuestOrderState next) => Interlocked.CompareExchange(ref _state, next, expected) == expected;

    /// <summary>Задание сдано — «пройти сейчас» с ним кончилось.</summary>
    public void ClearNow(int quest)
    {
        while (State is { } state && state.Now == quest)
            if (TryReplace(state, state with { Now = null }))
                return;
    }

    public void Clear() => State = QuestOrderState.Empty;
}

/// <summary>Что сделала команда: текст для лога и ответа, менялись ли настройки персонажа (тогда их надо сохранить и отдать боту).</summary>
public sealed record QuestRuleResult(string Text, bool SettingsChanged);

/// <summary>
/// Правила игрока для заданий — одни на бот, страницу и агента: «пройти сейчас», «закрепить первым», «пропустить сейчас», «не брать
/// никогда», «всё равно брать». Закреплённые, «не брать» и «всё равно брать» лежат в настройках персонажа
/// (<see cref="QuestSettings"/>), «сейчас» и «пропустить» — в <see cref="QuestOrders"/>. Правило по названию (два задания с одним
/// названием — одно правило); действует и на подзадания (проверка родителей).
/// </summary>
public static class QuestRules
{
    /// <summary>Тело команды больше этого, байт, не разбираем.</summary>
    public const int MaxBody = 4096;

    private const int ParentDepth = 8;

    /// <summary>
    /// Разобрать команду страницы, проверить и применить: правка настроек и/или команд запуска. Ошибка (<see cref="ControlException"/>) —
    /// ничего не изменилось. Правило «побеждает последняя»: «не брать» убирает задание из закреплённых, «всё равно брать» и «сейчас»;
    /// «закрепить», «сейчас», «всё равно брать» — из «не брать» и «пропустить»; «пропустить» снимает «сейчас».
    /// </summary>
    /// <param name="find">Задание по номеру: из журнала или «Доступных»; нет — null.</param>
    public static QuestRuleResult Apply(JObject command, QuestSettings settings, QuestOrders orders, Func<int, QuestInfo?> find)
    {
        var what = command["do"]?.Type == JTokenType.String ? (string)command["do"]! : null;
        if (what is not ("now" or "skip" or "pin" or "never" or "force"))
            throw new ControlException("Не понял команду");
        var on = true;
        if (command["on"] is { Type: not JTokenType.Null } onToken)
            on = onToken.Type == JTokenType.Boolean ? (bool)onToken : throw new ControlException("Не понял команду: on — true или false");

        int? id = null;
        if (command["id"] is { Type: not JTokenType.Null } idToken)
            id = idToken.Type == JTokenType.Integer && int.TryParse(idToken.ToString(), out var number) ? number : throw new ControlException("Номер задания — число");
        var name = command["name"]?.Type == JTokenType.String ? ((string)command["name"]!).Trim() : "";
        if (id is null && name.Length == 0)
            throw new ControlException("Нужен номер задания (id) или название (name)");

        var quest = id is { } known ? find(known) : null;
        // «Сейчас» и «пропустить» — по номеру; остальные — по названию (номер даёт только название)
        if (what is "now" or "skip")
        {
            if (id is null)
                throw new ControlException("Нужен номер задания (id)");
            if (quest is null)
                throw new ControlException("Задания нет ни в журнале, ни в доступных");
        }
        else if (name.Length == 0)
        {
            if (quest is null)
                throw new ControlException("Задания нет ни в журнале, ни в доступных");
            name = quest.Name.Trim();
            if (name.Length == 0)
                throw new ControlException($"У служебного задания нет названия — постоянное правило поставить нельзя (оно {quest.Id}); можно «сейчас» и «пропустить»");
        }

        var skip = settings.SkipNames.ToList();
        var pinned = settings.PinnedNames.ToList();
        var force = settings.ForceNames.ToList();
        var state = orders.State;
        var now = state.Now;
        var skipNow = state.SkipNow.ToList();

        string title;
        switch (what)
        {
            case "now":
                title = QuestPlanner.Title(quest!);
                if (on)
                {
                    now = id;
                    skipNow.Remove(id!.Value);
                    Unskip(quest!.Name);
                }
                else if (now == id)
                    now = null;
                return Done(on ? $"Пройти сейчас: {title}" : $"Отменено «сейчас»: {title}");

            case "skip":
                title = QuestPlanner.Title(quest!);
                skipNow.Remove(id!.Value);
                if (on)
                {
                    skipNow.Add(id.Value);
                    if (now == id)
                        now = null;
                }
                return Done(on ? $"Пропустить сейчас: {title}" : $"Возвращено в очередь: {title}");

            case "pin":
                Remove(pinned, name);
                if (on)
                {
                    pinned.Insert(0, name);
                    Unskip(name);
                }
                return Done(on ? $"Закреплено первым: «{name}»" : $"Откреплено: «{name}»");

            case "never":
                Remove(skip, name);
                if (on)
                {
                    skip.Add(name);
                    Remove(pinned, name);
                    Remove(force, name);
                    if (now is { } current && find(current)?.Name.Trim().Equals(name, StringComparison.OrdinalIgnoreCase) == true)
                        now = null;
                }
                return Done(on ? $"Не брать никогда: «{name}»" : $"Возвращено из «не брать»: «{name}»");

            default:
                Remove(force, name);
                if (on)
                {
                    force.Add(name);
                    Unskip(name);
                }
                return Done(on ? $"Всё равно брать: «{name}»" : $"Снято «всё равно брать»: «{name}»");
        }

        // Задание вернули в работу: из «не брать» и «пропустить» (все задания с этим названием)
        void Unskip(string title)
        {
            if (title.Trim().Length == 0)
                return;
            Remove(skip, title);
            skipNow.RemoveAll(n => find(n)?.Name.Trim().Equals(title.Trim(), StringComparison.OrdinalIgnoreCase) == true);
        }

        QuestRuleResult Done(string text)
        {
            var changed = !skip.SequenceEqual(settings.SkipNames) || !pinned.SequenceEqual(settings.PinnedNames) || !force.SequenceEqual(settings.ForceNames);
            // Бот мог снять «сейчас» (сдал задание) между чтением и записью — ничего не меняем, пусть нажмут ещё раз
            if (!orders.TryReplace(state, new QuestOrderState(now, skipNow, state.Serial + 1)))
                throw new ControlException("Бот только что изменил команды — нажмите ещё раз");
            if (changed)
                (settings.SkipNames, settings.PinnedNames, settings.ForceNames) = (skip, pinned, force);
            return new QuestRuleResult(text, changed);
        }
    }

    private static void Remove(List<string> names, string name)
        => names.RemoveAll(n => string.Equals(n.Trim(), name.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Задание само или его родитель не берётся и не делается: «не брать» (настройки) или «пропустить сейчас». Уже выполненное само —
    /// сдаётся, если NPC по пути (<see cref="QuestPlanStep.Along"/>).
    /// </summary>
    /// <param name="parent">Задание по номеру (родитель); нет — null.</param>
    public static bool Skipped(QuestInfo quest, QuestSettings settings, QuestOrders? orders, Func<int, QuestInfo?> parent)
    {
        var now = orders?.State.SkipNow;
        for (var (q, depth) = (quest, 0); q is not null && depth < ParentDepth; depth++)
        {
            if (settings.Skips(q.Name) || now?.Contains(q.Id) == true)
                return true;
            q = q.ParentId == 0 ? null : parent(q.ParentId);
        }
        return false;
    }

    /// <summary>
    /// Место задания среди важных: 0 — «пройти сейчас», 1… — закреплённые по списку; null — обычное. Правило родителя действует на
    /// подзадание (берётся лучшее место). Пропущенное не важно.
    /// </summary>
    public static int? Urgent(QuestInfo quest, QuestSettings settings, QuestOrders? orders, Func<int, QuestInfo?> parent)
    {
        if (Skipped(quest, settings, orders, parent))
            return null;
        int? best = null;
        var now = orders?.State.Now;
        for (var (q, depth) = (quest, 0); q is not null && depth < ParentDepth; depth++)
        {
            var rank = q.Id == now ? 0 : settings.PinIndex(q.Name) is var i and >= 0 ? i + 1 : (int?)null;
            if (rank is { } r && (best is null || r < best))
                best = r;
            q = q.ParentId == 0 ? null : parent(q.ParentId);
        }
        return best;
    }

    /// <summary>
    /// План по правилам игрока без памяти бота (отказы, отложенное, «уже дошёл» ему неизвестны): для страницы, когда бот стоит, и для
    /// агента. Доступные — без «не брать», «пропустить сейчас» и целей, которые бот не умеет.
    /// </summary>
    public static QuestPlan Plan(WorldState w, IReadOnlyList<QuestInfo> taken, IEnumerable<QuestInfo> offers, Func<int, QuestCard?> card,
        Func<QuestCard, Position, IReadOnlyList<QuestPlace>> places, QuestSettings settings, QuestOrders? orders)
    {
        QuestInfo? Parent(int id) => taken.FirstOrDefault(q => q.Id == id);
        return QuestPlanner.Plan(w, taken, offers.Where(q => !Skipped(q, settings, orders, Parent) && CannotDo(q, settings, orders) is null), card, places,
            w.Host.Position, skipped: q => Skipped(q, settings, orders, Parent), urgent: q => Urgent(q, settings, orders, Parent));
    }

    /// <summary>
    /// Почему бот не берёт это задание, а не его вина, — цель, которую бот не умеет (вопрос, мини-игра, охрана NPC…); null — берёт.
    /// «Всё равно брать» и «пройти сейчас» это перебивают.
    /// </summary>
    public static string? CannotDo(QuestInfo quest, QuestSettings settings, QuestOrders? orders = null)
        => quest.Goal is QuestGoals.Parts or QuestGoals.Kill or QuestGoals.Collect or QuestGoals.Talk or QuestGoals.Reach or QuestGoals.Instant
           || settings.Forces(quest.Name) || orders?.State.Now == quest.Id
            ? null
            : $"цель «{QuestGoals.Text(quest.Goal)}» — бот её пока не делает";

    /// <summary>
    /// Проверки канала команд страницы до разбора тела: код отказа или null — можно. Не с этого компьютера — 403; не POST — 405;
    /// нет ключа или не тот — 403; тело больше <see cref="MaxBody"/> — 413.
    /// </summary>
    public static int? Refusal(string method, bool isLocal, string? token, string expected, long bodyLength)
        => !isLocal ? 403
            : !string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase) ? 405
            : token is null || expected.Length == 0 || token != expected ? 403
            : bodyLength > MaxBody ? 413
            : null;
}
