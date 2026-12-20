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
/// Команды игрока на этот запуск окна бота: «пройти сейчас» (одно задание), «пропустить сейчас» (по номерам) и закреплённые первыми
/// (<see cref="Pinned"/>, по названиям). Неизменяемый снимок.
/// </summary>
/// <param name="Serial">Сколько раз нажали «пройти сейчас»: повторное «сейчас» с тем же номером тоже меняет отпечаток и снимает отсрочки
/// задания; другие команды (закрепить, не брать…) отсрочек не снимают.</param>
public sealed record QuestOrderState(int? Now, IReadOnlyList<int> SkipNow, int Serial = 0)
{
    public static readonly QuestOrderState Empty = new(null, []);

    /// <summary>
    /// Закреплённые первыми: шаги этих заданий — раньше остальных, по порядку списка (без учёта регистра). Живут до сдачи задания
    /// (<see cref="QuestOrders.Unpin"/>) или до перезапуска окна бота — в файл настроек не пишутся.
    /// </summary>
    public IReadOnlyList<string> Pinned { get; init; } = [];

    /// <summary>Место названия среди закреплённых (с 0); -1 — не закреплено.</summary>
    public int PinIndex(string name)
    {
        for (var i = 0; i < Pinned.Count; i++)
            if (string.Equals(Pinned[i].Trim(), name.Trim(), StringComparison.OrdinalIgnoreCase))
                return i;
        return -1;
    }

    /// <summary>Отпечаток для мозга: сменился — правила изменились.</summary>
    public string Fingerprint => $"{Now}|{string.Join(",", SkipNow)}|{Serial}" + (Pinned.Count > 0 ? "|" + string.Join(";", Pinned) : "");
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

    /// <summary>Задание сдано — его закрепление кончилось (по названию: закреплено одно правило на все задания с ним).</summary>
    public void Unpin(string name)
    {
        if (name.Trim().Length == 0)
            return;
        while (State is { } state && state.PinIndex(name) >= 0)
            if (TryReplace(state, state with { Pinned = state.Pinned.Where(p => !string.Equals(p.Trim(), name.Trim(), StringComparison.OrdinalIgnoreCase)).ToList() }))
                return;
    }

    /// <summary>Сколько закреплённого задания не должно быть в журнале, чтобы считать его ушедшим: одно пустое чтение (телепорт,
    /// загрузка, перезаход) не в счёт.</summary>
    public static readonly TimeSpan PinGone = TimeSpan.FromSeconds(5);

    private readonly object _watchLock = new();
    // Закреплённые названия, которые были в журнале, и с какого момента их там нет
    private readonly Dictionary<string, DateTime?> _pinWatch = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Сторож закреплений по журналу — одно место для любой сдачи (мозг заданий, «Следовать», руками агента или страницы, засчитала
    /// игра): закреплённое задание было в журнале, а теперь задания с этим названием там нет <see cref="PinGone"/> — закрепление снято.
    /// Пока в журнале есть задание с этим названием (обёртка и её подзадание, два одноимённых), закрепление держится. Зовёт вкладка на
    /// каждом снимке; журнал не прочитан (null) — ничего не решает.
    /// </summary>
    public void WatchJournal(IReadOnlyList<QuestInfo>? journal, DateTime now)
    {
        if (journal is null)
            return;
        var pinned = State.Pinned.Select(p => p.Trim()).Where(p => p.Length > 0).ToList();
        lock (_watchLock)
        {
            foreach (var old in _pinWatch.Keys.Where(k => !pinned.Contains(k, StringComparer.OrdinalIgnoreCase)).ToList())
                _pinWatch.Remove(old);
            foreach (var pin in pinned)
            {
                if (InJournal(journal, pin))
                    _pinWatch[pin] = null;
                else if (_pinWatch.TryGetValue(pin, out var goneAt))
                {
                    if (goneAt is null)
                        _pinWatch[pin] = now;
                    else if (now - goneAt >= PinGone)
                    {
                        _pinWatch.Remove(pin);
                        Unpin(pin);
                    }
                }
            }
        }
    }

    /// <summary>В журнале есть задание с этим названием (без учёта регистра и пробелов по краям).</summary>
    public static bool InJournal(IEnumerable<QuestInfo> journal, string name)
        => journal.Any(q => string.Equals(q.Name.Trim(), name.Trim(), StringComparison.OrdinalIgnoreCase));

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
/// Команда игрока заданию: <see cref="Do"/> — now | skip | pin | never | force | order | stones | chase; <see cref="Id"/> — номер задания,
/// <see cref="Name"/> — название (пусто — нет); <see cref="Order"/> — у order: закреплённые по порядку от верха до перенесённого (пусто —
/// сбросить порядок), у stones — камни души в награде по важности (пусто — не брать камни); <see cref="Meters"/> — у chase: предел
/// погони за мобом задания (0 — без предела). Разбор запроса — <c>Control.QuestCommand</c>.
/// </summary>
public sealed record QuestRuleCommand(string Do, bool On, int? Id, string Name, IReadOnlyList<string>? Order = null, int Meters = 0);

/// <summary>Что сделала команда: текст для лога и ответа, менялись ли настройки персонажа (тогда их надо сохранить и отдать боту).</summary>
public sealed record QuestRuleResult(string Text, bool SettingsChanged);

/// <summary>
/// Правила игрока для заданий — одни на бот, страницу и агента: «пройти сейчас», «закрепить первым», «пропустить сейчас», «не брать
/// никогда», «всё равно брать». «Не брать» и «всё равно брать» лежат в настройках персонажа (<see cref="QuestSettings"/>),
/// «сейчас», «пропустить» и закреплённые — в <see cref="QuestOrders"/> (до сдачи задания или перезапуска окна). Правило по названию (два задания с одним
/// названием — одно правило); действует и на подзадания (проверка родителей).
/// </summary>
public static class QuestRules
{
    private const int ParentDepth = 8;

    /// <summary>
    /// Проверить и применить команду: правка настроек и/или команд запуска. Ошибка (<see cref="ControlException"/>) — ничего не
    /// изменилось. Правило «побеждает последняя»: «не брать» убирает задание из закреплённых, «всё равно брать» и «сейчас»;
    /// «закрепить», «сейчас», «всё равно брать» — из «не брать» и «пропустить»; «пропустить» снимает «сейчас». «Порядок» — список
    /// встаёт первым (каждое из него — как «закрепить»), прежние закреплённые не из списка остаются после него в прежнем порядке: их
    /// может не быть на странице (отложены, нет в журнале, личные у участника группы). Пустой список — снять все.
    /// </summary>
    /// <param name="find">Задание по номеру: из журнала или «Доступных»; нет — null.</param>
    public static QuestRuleResult Apply(QuestRuleCommand command, QuestSettings settings, QuestOrders orders, Func<int, QuestInfo?> find)
    {
        var (what, on, id, name) = (command.Do, command.On, command.Id, command.Name);
        if (what is "stones" or "chase")
            return Fight(command, settings);

        var quest = id is { } known ? find(known) : null;
        // «Сейчас» и «пропустить» — по номеру; остальные — по названию (номер даёт только название)
        if (what is "now" or "skip")
        {
            if (id is null)
                throw new ControlException("Нужен номер задания (id)");
            if (quest is null)
                throw new ControlException("Задания нет ни в журнале, ни в доступных");
        }
        else if (what != "order" && name.Length == 0)
        {
            if (quest is null)
                throw new ControlException("Задания нет ни в журнале, ни в доступных");
            name = quest.Name.Trim();
            if (name.Length == 0)
                throw new ControlException($"У служебного задания нет названия — постоянное правило поставить нельзя (оно {quest.Id}); можно «сейчас» и «пропустить»");
        }

        var skip = settings.SkipNames.ToList();
        var force = settings.ForceNames.ToList();
        var state = orders.State;
        var pinned = state.Pinned.ToList();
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

            case "order":
                var head = command.Order!;
                var kept = new List<string>();
                if (head.Count > 0)
                    foreach (var pin in pinned)
                        if (!head.Any(n => Same(n, pin)) && !kept.Any(k => Same(k, pin)))
                            kept.Add(pin);
                pinned = head.Concat(kept).ToList();
                foreach (var pin in head)
                    Unskip(pin);
                return Done(head.Count == 0
                    ? "Порядок сброшен — закреплённых нет"
                    : $"Порядок: {string.Join(", ", head.Select((n, i) => $"{i + 1}. {n}"))} — закреплено"
                      + (kept.Count > 0 ? $", дальше прежние закреплённые: {kept.Count}" : ""));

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
            var changed = !skip.SequenceEqual(settings.SkipNames) || !force.SequenceEqual(settings.ForceNames);
            // Бот мог снять «сейчас» или закрепление (сдал задание) между чтением и записью — ничего не меняем, пусть нажмут ещё раз
            if (!orders.TryReplace(state, new QuestOrderState(now, skipNow, state.Serial + (what == "now" ? 1 : 0)) { Pinned = pinned }))
                throw new ControlException("Бот только что изменил команды — нажмите ещё раз");
            // Новое «сейчас» — заново ждём, когда задание появится в журнале (старая отметка от прошлого раза не годится)
            if (what == "now")
                orders.NowSeen = null;
            if (changed)
                (settings.SkipNames, settings.ForceNames) = (skip, force);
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

    /// <summary>
    /// Отрезок для «порядка» после перетаскивания на странице: названия по видимому порядку от первой карточки до перенесённой
    /// включительно, без повторов (несколько шагов одного задания — одно задание). Пустой список — сбросить порядок.
    /// </summary>
    /// <param name="names">Названия карточек по порядку после переноса (пустые — служебные, пропускаются).</param>
    /// <param name="moved">Название перенесённого задания; должно быть в списке.</param>
    public static IReadOnlyList<string> OrderUpTo(IEnumerable<string> names, string? moved)
    {
        var order = new List<string>();
        foreach (var name in names.Select(n => n.Trim()).Where(n => n.Length > 0))
            if (!order.Any(n => n.Equals(name, StringComparison.OrdinalIgnoreCase)))
                order.Add(name);
        if (order.Count == 0)
            return order;
        var at = order.FindIndex(n => n.Equals(moved?.Trim(), StringComparison.OrdinalIgnoreCase));
        if (at < 0)
            throw new ControlException("Не понял команду: moved — название перенесённого задания из names");
        return order.Take(at + 1).ToList();
    }

    private static void Remove(List<string> names, string name) => names.RemoveAll(n => Same(n, name));

    private static bool Same(string a, string b) => string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);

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
            var rank = q.Id == now ? 0 : orders?.State.PinIndex(q.Name) is { } i and >= 0 ? i + 1 : (int?)null;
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
}
