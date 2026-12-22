using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Newtonsoft.Json.Linq;
using Notes.Core.Control;
using Notes.Core.Settings;
using Notes.Core.World;

namespace Notes.Core.Brain;

/// <summary>
/// Команды игрока на этот запуск окна бота: «пройти сейчас» (одно задание). Неизменяемый снимок.
/// </summary>
/// <param name="Serial">Сколько раз нажали «пройти сейчас»: повторное «сейчас» с тем же номером тоже меняет отпечаток и снимает отсрочки
/// задания; другие команды («не брать»…) отсрочек не снимают.</param>
public sealed record QuestOrderState(int? Now, int Serial = 0)
{
    public static readonly QuestOrderState Empty = new(Now: null);

    /// <summary>Отпечаток для мозга: сменился — правила изменились.</summary>
    public string Fingerprint => $"{Now}|{Serial}";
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
            {
                NowSeen = null;
                return;
            }
    }

    private int _nowSeen = int.MinValue;

    /// <summary>
    /// Задание «сейчас», которое бот видел в журнале (пишет мозг): пропало из журнала после этого — задание кончилось (сдали, засчитала
    /// игра, провал, бросили) и «сейчас» снимается. Живёт с вкладкой, поэтому работает и когда бот стоял, пока задание пропало.
    /// </summary>
    public int? NowSeen
    {
        get => Volatile.Read(ref _nowSeen) is var seen && seen != int.MinValue ? seen : null;
        set => Volatile.Write(ref _nowSeen, value ?? int.MinValue);
    }

    public void Clear() => State = QuestOrderState.Empty;

    /// <summary>
    /// Бот просит положить задание (по названию) в «не брать» персонажа — NPC не принимает сдачу: окно правит его настройки. null — окна
    /// нет; бот всё равно не трогает задание до конца запуска.
    /// </summary>
    public Action<string>? NeverTake { get; set; }
}

/// <summary>
/// Команда игрока заданию: <see cref="Do"/> — now | never | stones | chase; <see cref="Id"/> — номер задания,
/// <see cref="Name"/> — название (пусто — нет); <see cref="Order"/> — у stones: камни души в награде по важности (пусто — не брать камни); <see cref="Meters"/> — у chase: предел
/// погони за мобом задания (0 — без предела). Разбор запроса — <c>Control.QuestCommand</c>.
/// </summary>
public sealed record QuestRuleCommand(string Do, bool On, int? Id, string Name, IReadOnlyList<string>? Order = null, int Meters = 0);

/// <summary>Что сделала команда: текст для лога и ответа, менялись ли настройки персонажа (тогда их надо сохранить и отдать боту).</summary>
public sealed record QuestRuleResult(string Text, bool SettingsChanged);

/// <summary>
/// Правила игрока для заданий — одни на бот, страницу и агента: «пройти сейчас», «не брать никогда». «Не брать» лежит в настройках персонажа (<see cref="QuestSettings"/>),
/// «сейчас» — в <see cref="QuestOrders"/> (до сдачи задания или перезапуска окна). Правило по названию (два задания с одним
/// названием — одно правило); действует и на подзадания (проверка родителей).
/// </summary>
public static class QuestRules
{
    private const int ParentDepth = 8;

    /// <summary>
    /// Проверить и применить команду: правка настроек и/или команд запуска. Ошибка (<see cref="ControlException"/>) — ничего не
    /// изменилось. Правило «побеждает последняя»: «не брать» снимает «сейчас», «сейчас» — «не брать».
    /// </summary>
    /// <param name="find">Задание по номеру: из журнала или «Доступных»; нет — null.</param>
    public static QuestRuleResult Apply(QuestRuleCommand command, QuestSettings settings, QuestOrders orders, Func<int, QuestInfo?> find)
    {
        var (what, on, id, name) = (command.Do, command.On, command.Id, command.Name);
        if (what is "stones" or "chase")
            return Fight(command, settings);

        var quest = id is { } known ? find(known) : null;
        // «Сейчас» — по номеру; остальные — по названию (номер даёт только название)
        if (what == "now")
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
                throw new ControlException($"У служебного задания нет названия — постоянное правило поставить нельзя (оно {quest.Id}); можно «сейчас»");
        }

        var skip = settings.SkipNames.ToList();
        var state = orders.State;
        var now = state.Now;

        string title;
        switch (what)
        {
            case "now":
                title = QuestPlanner.Title(quest!);
                if (on)
                {
                    now = id;
                    Unskip(quest!.Name);
                }
                else if (now == id)
                    now = null;
                return Done(on ? $"Пройти сейчас: {title}" : $"Отменено «сейчас»: {title}");

            case "never":
                Remove(skip, name);
                if (on)
                {
                    skip.Add(name);
                    if (now is { } current && find(current)?.Name.Trim().Equals(name, StringComparison.OrdinalIgnoreCase) == true)
                        now = null;
                }
                return Done(on ? $"Не брать никогда: «{name}»" : $"Возвращено из «не брать»: «{name}»");

            default:
                throw new ControlException("Не понял команду");
        }

        // Задание вернули в работу: из «не брать» (все задания с этим названием)
        void Unskip(string title)
        {
            if (title.Trim().Length > 0)
                Remove(skip, title);
        }

        QuestRuleResult Done(string text)
        {
            var changed = !skip.SequenceEqual(settings.SkipNames);
            // Бот мог снять «сейчас» (сдал задание) между чтением и записью — ничего не меняем, пусть нажмут ещё раз
            if (!orders.TryReplace(state, new QuestOrderState(now, state.Serial + (what == "now" ? 1 : 0))))
                throw new ControlException("Бот только что изменил команды — нажмите ещё раз");
            // Новое «сейчас» — заново ждём, когда задание появится в журнале (старая отметка от прошлого раза не годится)
            if (what == "now")
                orders.NowSeen = null;
            if (changed)
                settings.SkipNames = skip;
            return new QuestRuleResult(text, changed);
        }
    }

    /// <summary>Награда и бой: камни души по важности (только из <see cref="QuestSettings.StoneChoices"/>, иначе отказ) и предел погони (0–500 м).</summary>
    private static QuestRuleResult Fight(QuestRuleCommand command, QuestSettings settings)
    {
        if (command.Do == "chase")
        {
            var meters = Math.Max(0, Math.Min(500, command.Meters));
            var was = settings.FightRadius;
            settings.FightRadius = meters;
            return new QuestRuleResult(meters == 0 ? "Предел погони: без предела" : $"Предел погони: {meters} м", meters != was);
        }

        var stones = new List<string>();
        foreach (var asked in command.Order ?? [])
        {
            var stone = QuestSettings.StoneChoices.FirstOrDefault(s => Same(s, asked))
                        ?? throw new ControlException($"Не знаю камня «{asked}»: можно {string.Join(", ", QuestSettings.StoneChoices)}");
            if (!stones.Contains(stone))
                stones.Add(stone);
        }
        var changed = !stones.SequenceEqual(settings.StoneNames);
        if (changed)
            settings.StoneNames = stones;
        return new QuestRuleResult(stones.Count == 0 ? "Камни души в награде: не брать" : $"Камни души в награде: {string.Join(", ", stones)}", changed);
    }

    private static void Remove(List<string> names, string name) => names.RemoveAll(n => Same(n, name));

    private static bool Same(string a, string b) => string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Задание само или его родитель не берётся и не делается: «не брать» (настройки). Уже выполненное само — сдаётся, если NPC по
    /// пути (<see cref="QuestPlanStep.Along"/>).
    /// </summary>
    /// <param name="parent">Задание по номеру (родитель); нет — null.</param>
    public static bool Skipped(QuestInfo quest, QuestSettings settings, Func<int, QuestInfo?> parent)
    {
        for (var (q, depth) = (quest, 0); q is not null && depth < ParentDepth; depth++)
        {
            if (settings.Skips(q.Name))
                return true;
            q = q.ParentId == 0 ? null : parent(q.ParentId);
        }
        return false;
    }

    /// <summary>
    /// Место задания среди важных: 0 — «пройти сейчас» (само или его родитель); null — обычное. Задание из «не брать» не важно.
    /// </summary>
    public static int? Urgent(QuestInfo quest, QuestSettings settings, QuestOrders? orders, Func<int, QuestInfo?> parent)
    {
        if (Skipped(quest, settings, parent) || orders?.State.Now is not { } now)
            return null;
        for (var (q, depth) = (quest, 0); q is not null && depth < ParentDepth; depth++)
        {
            if (q.Id == now)
                return 0;
            q = q.ParentId == 0 ? null : parent(q.ParentId);
        }
        return null;
    }

    /// <summary>
    /// План по правилам игрока без памяти бота (отказы, отложенное, «уже дошёл» ему неизвестны): для страницы, когда бот стоит, и для
    /// агента. Доступные — без «не брать» и целей, которые бот не умеет.
    /// </summary>
    public static QuestPlan Plan(WorldState w, IReadOnlyList<QuestInfo> taken, IEnumerable<QuestInfo> offers, Func<int, QuestCard?> card,
        Func<QuestCard, Position, IReadOnlyList<QuestPlace>> places, QuestSettings settings, QuestOrders? orders)
    {
        QuestInfo? Parent(int id) => taken.FirstOrDefault(q => q.Id == id);
        return QuestPlanner.Plan(w, taken, offers.Where(q => !Skipped(q, settings, Parent) && CannotDo(q, settings, orders) is null), card, places,
            w.Host.Position, skipped: q => Skipped(q, settings, Parent), urgent: q => Urgent(q, settings, orders, Parent));
    }

    /// <summary>
    /// Почему бот не берёт это задание, а не его вина, — цель, которую бот не умеет (вопрос, мини-игра, охрана NPC…); null — берёт.
    /// «Пройти сейчас» это перебивает; задание в очереди бот берёт и так (его поставил игрок).
    /// </summary>
    public static string? CannotDo(QuestInfo quest, QuestSettings settings, QuestOrders? orders = null)
        => quest.Goal is QuestGoals.Parts or QuestGoals.Kill or QuestGoals.Collect or QuestGoals.Talk or QuestGoals.Reach or QuestGoals.Instant
           || orders?.State.Now == quest.Id
            ? null
            : $"цель «{QuestGoals.Text(quest.Goal)}» — бот её пока не делает";
}
