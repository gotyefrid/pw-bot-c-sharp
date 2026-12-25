using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using Notes.Core.Control;
using Notes.Core.Settings;
using Notes.Core.World;

namespace Notes.Core.Brain;

/// <summary>
/// Связь бота заданий с окном на этот запуск: просьба положить задание в «не брать» (<see cref="NeverTake"/>). Живёт столько же, сколько
/// вкладка.
/// </summary>
public sealed class QuestOrders
{
    /// <summary>
    /// Бот просит положить задание (по названию) в «не брать» персонажа — NPC не принимает сдачу: окно правит его настройки. null — окна
    /// нет; бот всё равно не трогает задание до конца запуска.
    /// </summary>
    public Action<string>? NeverTake { get; set; }
}

/// <summary>
/// Команда игрока заданию: <see cref="Do"/> — never | stones | chase; <see cref="Id"/> — номер задания,
/// <see cref="Name"/> — название (пусто — нет); <see cref="Order"/> — у stones: камни души в награде по важности (пусто — не брать камни); <see cref="Meters"/> — у chase: предел
/// погони за мобом задания (0 — без предела). Разбор запроса — <c>Control.QuestCommand</c>.
/// </summary>
public sealed record QuestRuleCommand(string Do, bool On, int? Id, string Name, IReadOnlyList<string>? Order = null, int Meters = 0);

/// <summary>Что сделала команда: текст для лога и ответа, менялись ли настройки персонажа (тогда их надо сохранить и отдать боту).</summary>
public sealed record QuestRuleResult(string Text, bool SettingsChanged);

/// <summary>
/// Правила игрока для заданий — одни на бот, страницу и агента: «не брать никогда», камни души, предел погони; лежат в настройках
/// персонажа (<see cref="QuestSettings"/>). Правило по названию (два задания с одним названием — одно правило); действует и на
/// подзадания (проверка родителей). Порядок дел задаёт очередь заданий (<see cref="QuestQueue"/>).
/// </summary>
public static class QuestRules
{
    private const int ParentDepth = 8;

    /// <summary>
    /// Проверить и применить команду (правка настроек персонажа). Ошибка (<see cref="ControlException"/>) — ничего не изменилось.
    /// </summary>
    /// <param name="find">Задание по номеру: из журнала или «Доступных»; нет — null.</param>
    public static QuestRuleResult Apply(QuestRuleCommand command, QuestSettings settings, Func<int, QuestInfo?> find)
    {
        var (what, on, id, name) = (command.Do, command.On, command.Id, command.Name);
        if (what is "stones" or "chase")
            return Fight(command, settings);
        if (what != "never")
            throw new ControlException("Не понял команду");

        // «Не брать» — по названию (номер даёт только название)
        if (name.Length == 0)
        {
            if ((id is { } known ? find(known) : null) is not { } quest)
                throw new ControlException("Задания нет ни в журнале, ни в доступных");
            name = quest.Name.Trim();
            if (name.Length == 0)
                throw new ControlException($"У служебного задания нет названия — постоянное правило поставить нельзя (оно {quest.Id})");
        }

        var skip = settings.SkipNames.ToList();
        Remove(skip, name);
        if (on)
            skip.Add(name);
        var changed = !skip.SequenceEqual(settings.SkipNames);
        if (changed)
            settings.SkipNames = skip;
        return new QuestRuleResult(on ? $"Не брать никогда: «{name}»" : $"Возвращено из «не брать»: «{name}»", changed);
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
    /// План по правилам игрока без памяти бота (отказы, отложенное, «уже дошёл» ему неизвестны): для страницы, когда бот стоит, и для
    /// агента. Доступные — без «не брать» и целей, которые бот не умеет.
    /// </summary>
    public static QuestPlan Plan(WorldState w, IReadOnlyList<QuestInfo> taken, IEnumerable<QuestInfo> offers, Func<int, QuestCard?> card,
        Func<QuestCard, Position, IReadOnlyList<QuestPlace>> places, QuestSettings settings)
    {
        QuestInfo? Parent(int id) => taken.FirstOrDefault(q => q.Id == id);
        return QuestPlanner.Plan(w, taken, offers.Where(q => !Skipped(q, settings, Parent) && CannotDo(q, settings) is null), card, places,
            w.Host.Position, skipped: q => Skipped(q, settings, Parent));
    }

    /// <summary>Причина, когда <see cref="OptionOf"/> нечего выбрать.</summary>
    public const string PlayerChooses = "на выбор — обмен или награда: выберите сами у NPC, взятое бот доделает";

    /// <summary>
    /// Какое подзадание взять у «выполнить одно из»: первое, где есть что делать (убить, дойти, свои подзадания). Остальные — обмен вещей,
    /// ставка, выбор награды: ошибку не вернуть, выбирает игрок — null.
    /// </summary>
    public static QuestInfo? OptionOf(QuestInfo quest)
        => quest.Options.FirstOrDefault(o => o.Goal is QuestGoals.Kill or QuestGoals.Reach or QuestGoals.Parts);

    /// <summary>
    /// Почему бот не берёт это задание, а не его вина, — цель, которую бот не умеет (вопрос, мини-игра, охрана NPC…); null — берёт.
    /// Задание в очереди бот берёт и так (его поставил игрок).
    /// </summary>
    public static string? CannotDo(QuestInfo quest, QuestSettings settings)
        => quest.Goal is QuestGoals.Parts or QuestGoals.Kill or QuestGoals.Collect or QuestGoals.Talk or QuestGoals.Reach or QuestGoals.Instant
            ? null
            : $"цель «{QuestGoals.Text(quest.Goal)}» — бот её пока не делает";
}
