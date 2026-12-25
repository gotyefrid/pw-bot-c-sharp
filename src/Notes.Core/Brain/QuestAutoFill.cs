using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Brain.Quests;
using Notes.Core.Brain.Team;
using Notes.Core.Control;
using Notes.Core.Settings;
using Notes.Core.World;

namespace Notes.Core.Brain;

/// <summary>Задание, которое автосбор не взял: номер, название и почему — короткой строкой для страницы.</summary>
public sealed record QuestSkip(int Id, string Name, string Why);

/// <summary>Что собрал автосбор: строки по порядку и что пропустил.</summary>
public sealed record QuestFill(IReadOnlyList<QuestQueueRow> Rows, IReadOnlyList<QuestSkip> Skipped)
{
    /// <summary>Строки цепочек, разложенных по одному заданию: дальше в них звено чужой категории (<see cref="QuestCut"/>).</summary>
    public IReadOnlyCollection<int> Split { get; init; } = [];
}

/// <summary>
/// Цепочка со звеном чужой категории: какие звенья ставим отдельными строками (<see cref="Own"/>) и на каком остановились
/// (<see cref="Stop"/>; null — чужое звено раньше самого задания).
/// </summary>
public sealed record QuestCut(IReadOnlyList<int> Own, QuestSkip? Stop);

/// <summary>
/// Откуда автосбор берёт задания и чем отсеивает — одно для бота и кнопки страницы. <see cref="Offers"/> — что можно взять: у бота —
/// кандидаты по уровню после проверки игры, у кнопки — «Доступные» игры (из потока окна игру не зовём); «не брать» в них не выкинуто —
/// причину покажем. <see cref="Chosen"/> — сданные и взятые (выбор на развилках).
/// </summary>
public sealed record GatherFacts(WorldState World, IReadOnlyList<QuestInfo> Taken, IReadOnlyList<QuestInfo> Offers, Func<int, QuestCard?> Card,
    Func<QuestCard, Position, IReadOnlyList<QuestPlace>> Places, QuestSettings Rules, Func<int, QuestWhere?> Where, QuestQueue Queue,
    QuestChains? Chains, ICollection<int> Chosen)
{
    /// <summary>Подготовленные квесты: строка одна на все уровни (<see cref="PreparedQuests.Links"/>).</summary>
    public IReadOnlyList<PreparedQuest> Prepared { get; init; } = [];

    /// <summary>«Дойти до места», где уже побывали (у бота); страница — null.</summary>
    public ICollection<int>? Reached { get; init; }
}

/// <summary>Сбор участника группы: ник, уровень и что собрал бы он один (<see cref="QuestAutoFill.Collect"/>).</summary>
public sealed record MemberFill(string Nick, int Level, QuestFill Fill);

/// <summary>Последний автосбор (для страницы): когда, сколько строк добавил и что не взял.</summary>
public sealed record QuestGather(DateTime At, int Added, IReadOnlyList<QuestSkip> Skipped)
{
    /// <summary>Собрать не вышло (ошибка фонового сбора) — почему; строк он не добавил.</summary>
    public string? Error { get; init; }

    /// <summary>Автосбор группы: чьих сборов не дождался (собрал из тех, что были).</summary>
    public IReadOnlyList<string> Late { get; init; } = [];
}

/// <summary>
/// «Собрать автоматически»: один прогон имеющегося планировщика (взятые и те, что можно взять) — строки в порядке первого появления
/// задания в плане; подзадание — строкой своего задания верхнего уровня; звено цепочки — всей цепочкой, а если в ней есть звено чужой
/// категории — отдельными строками до него. Не берёт (и взятые тоже): категорию не из <see cref="Categories"/>, «не брать», цель, которую
/// бот не умеет, другую локацию (цель или NPC), место неизвестно, застрявшее окончательно, повторную покупку за деньги, повторяемое,
/// которое отдаёт монеты или вещи и засчитывается само; уже в очереди — мимо, без причины.
/// </summary>
public static class QuestAutoFill
{
    // Названия разделов окна «Задания», как их пишут клиенты: Comeback — «Престиж» и «Основные», PW Classic — «Уважение», «Оснв.» и «Основные»
    private static readonly HashSet<string> Categories = ["Престиж", "Уважение", "Основные", "Оснв."];

    /// <summary>Почему автосбор не берёт задание по категории (у подзадания в карточке — категория верхнего); null — берёт.</summary>
    public static string? CategoryWhy(QuestCard? card)
        => card?.Category?.Name is not { } name ? "категория не прочиталась — добавьте сами"
            : Categories.Contains(name) ? null : $"категория «{name}» — добавьте сами";

    /// <summary>
    /// Собрать по фактам (<see cref="GatherFacts"/>): план по взятым и тем, что можно взять (выдаёт NPC), строки и причины пропуска,
    /// включая «развилка — выбираете вы»: задание из цепочки, в которой ещё не выбрана ветка (ни одна не сдана и не взята).
    /// </summary>
    public static QuestFill Collect(GatherFacts f)
    {
        var w = f.World;
        var offers = f.Offers.Where(q => q.GiverNpc != 0 && f.Taken.All(t => t.Id != q.Id)).GroupBy(q => q.Id).Select(g => g.First()).ToList();
        var plan = QuestPlanner.Plan(w, f.Taken, offers, f.Card, f.Places, w.Host.Position, f.Reached);
        var prepared = PreparedQuests.Links(f.Prepared, f.Taken, w.Host.Level);
        var links = QuestQueue.LinksOf(f.Chains, w.Host.Class, f.Chosen, prepared);
        IReadOnlyList<int> ChainOf(int id) => links(new QuestQueueRow(id, true));
        string Title(int id) => f.Card(id)?.Quest is { } q ? QuestPlanner.Title(q) : $"задание {id}";
        string? Fork(QuestInfo q)
            => f.Chains is { } chains && ChainOf(q.Id).Where(l => !f.Chosen.Contains(l)).Select(l => chains.Choice(l, w.Host.Class, f.Chosen))
                    .FirstOrDefault(b => b is not null) is { } branches
                ? $"развилка — выбираете вы: {string.Join(" или ", branches.Select(Title))}"
                : null;
        // «Одно из»: подходит один вариант — выбирать нечего
        QuestInfo? Option(QuestInfo q) => QuestChoices.Option(q, [], f.Card, w.Host.Class, w.Host.Level);
        string OptionWhy(QuestInfo q) => QuestChoices.Fit(q, f.Card, w.Host.Class, w.Host.Level) is { Count: > 0 } fit
            ? $"развилка — выбираете вы: {string.Join(" или ", fit.Select(QuestPlanner.Title))}" : "ни один вариант не подходит по уровню или классу";
        string? Skip(QuestInfo q) => CategoryWhy(f.Card(q.Id)) ?? Why(q, f.Rules, f.Where(q.Id), f.Queue.Stuck.TryGetValue(q.Id, out var stuck) && stuck.Until is null)
            ?? (f.Taken.Any(t => t.Id == q.Id) ? null
                : f.Chains?.Repurchase(q.Id) == true ? "повторная покупка за деньги"
                : q.Options.Count > 0 && Option(q) is null ? OptionWhy(q)
                // Сделал — игра даёт его снова: автосбор покупал бы по кругу
                : f.Card(q.Id)?.CanRedo == true && f.Card(q.Options.Count > 0 ? Option(q)!.Id : q.Id)?.Gives == true
                    ? "засчитывается само, повторяемое — добавьте сами" : null)
            ?? Fork(q);
        var done = (w.QuestsDone ?? []).Where(d => !d.Failed).Select(d => d.Id).ToHashSet();
        // Строка-цепочка сделала бы и звено чужой категории: ставим только своё — по порядку до первого, которое автосбор не берёт
        QuestCut? Cut(int id, IReadOnlyList<int> chain)
        {
            var todo = chain.Where(l => l != id && !done.Contains(l)).ToList();
            if (todo.All(l => CategoryWhy(f.Card(l)) is null))
                return null;
            string? LinkSkip(int l) => f.Card(l) is { } card ? Skip(card.Quest) : CategoryWhy(null);
            var stop = todo.First(l => LinkSkip(l) is not null);
            var own = chain.TakeWhile(l => l != stop).SkipWhile(l => l != id).Where(l => l == id || todo.Contains(l)).ToList();
            // Чужое стоит раньше самого задания — дальше без него можно не пройти: только само задание
            return own.Count > 0 ? new QuestCut(own, new QuestSkip(stop, Title(stop), LinkSkip(stop)!)) : new QuestCut([id], null);
        }
        var fill = Fill(plan, Skip, ChainOf, f.Queue.State.Rows.SelectMany(links).ToHashSet(), id => f.Taken.FirstOrDefault(t => t.Id == id), Cut);
        // Два уровня подготовленного квеста — не цепочка
        return fill with { Rows = fill.Rows.Select(r => prepared(r.Id) is null ? r : r with { Chain = false }).ToList() };
    }

    /// <param name="plan">План без очереди: взятые и доступные (как без правил игрока).</param>
    /// <param name="why">Почему задание не берём (<see cref="Why"/>); null — берём.</param>
    /// <param name="chainOf">Звенья цепочки задания (одно — не в цепочке).</param>
    /// <param name="inQueue">Номера звеньев, уже стоящих в очереди.</param>
    /// <param name="cut">Задание и звенья его цепочки → как разложить цепочку со звеном чужой категории; null — ставить целиком.</param>
    public static QuestFill Fill(QuestPlan plan, Func<QuestInfo, string?> why, Func<int, IReadOnlyList<int>> chainOf, ICollection<int> inQueue,
        Func<int, QuestInfo?> parent, Func<int, IReadOnlyList<int>, QuestCut?>? cut = null)
    {
        var rows = new List<QuestQueueRow>();
        var skipped = new List<QuestSkip>();
        var split = new HashSet<int>();
        var covered = new HashSet<int>(inQueue);
        var seen = new HashSet<int>();
        // Готовые к сдаче взятые — выше прочих: бот сдаёт только из очереди
        foreach (var step in plan.Steps.OrderBy(s => s.Kind == QuestStepKind.TurnIn ? 0 : 1))
        {
            var quest = step.Quest.ParentId != 0 && parent(step.Quest.ParentId) is { } top ? top : step.Quest;
            if (!seen.Add(quest.Id) || covered.Contains(quest.Id))
                continue;
            if (why(quest) is { } reason)
            {
                skipped.Add(new QuestSkip(quest.Id, QuestPlanner.Title(quest), reason));
                continue;
            }
            var links = chainOf(quest.Id);
            if (cut?.Invoke(quest.Id, links) is { } part)
            {
                foreach (var id in part.Own.Where(covered.Add))
                {
                    rows.Add(new QuestQueueRow(id, false));
                    split.Add(id);
                }
                if (part.Stop is { } stop && !covered.Contains(stop.Id) && seen.Add(stop.Id))
                    skipped.Add(stop);
                continue;
            }
            rows.Add(new QuestQueueRow(quest.Id, links.Count > 1));
            covered.UnionWith(links);
        }
        return new QuestFill(rows, skipped) { Split = split };
    }

    /// <summary>
    /// Почему автосбор не берёт задание: «не брать», цель не умеет, другая локация (по всему заданию, с NPC), место неизвестно,
    /// застряло окончательно. null — берёт.
    /// </summary>
    public static string? Why(QuestInfo quest, QuestSettings rules, QuestWhere? where, bool stuckForever)
        => rules.Skips(quest.Name) ? "в «не брать»"
            : QuestRules.CannotDo(quest, rules) is { } cannot ? cannot
            : where?.Elsewhere is { } map ? $"другая локация: {map}"
            : where?.Unknown == true ? "место неизвестно"
            : stuckForever ? "застряло трижды — только по «Повторить»"
            : null;

    /// <summary>
    /// Собрать и дописать в конец очереди: строки, которые очередь не приняла (успели добавить), — мимо. Итог — в
    /// <see cref="QuestQueue.Gathered"/>. Сколько строк добавлено.
    /// </summary>
    public static int Gather(QuestQueue queue, QuestFill fill, Func<QuestQueueRow, IReadOnlyList<int>> links, Func<int, string> title, DateTime now)
    {
        var added = 0;
        queue.Together(() =>
        {
            foreach (var row in fill.Rows)
            {
                try
                {
                    queue.Add(row.Id, row.Chain, links, title);
                    added++;
                }
                catch (ControlException)
                {
                    // Уже в очереди (другая страница добавила) — мимо
                }
            }
        });
        queue.Gathered = new QuestGather(now, added, fill.Skipped);
        return added;
    }

    /// <summary>
    /// Автосбор группы: сборы участников (<paramref name="members"/>, в порядке группы) — в одну очередь. Строки — в порядке первого
    /// появления у участников; не берётся строка, где кому-то мал уровень (младшему оно скоро понадобится — растим младших), и не общая
    /// по «Заданиям группы» (<paramref name="scope"/>: нужна каждому / больше чем половине; «любые» — хоть одному). Причины пропуска
    /// участников — тоже (одна у всех — без ников). Подготовленный квест (<paramref name="prepared"/>) — один на все уровни: сливается под
    /// общим номером, а кому он не по уровню, тот помогает и в счёт «нужен каждому» не идёт.
    /// </summary>
    public static QuestFill Merge(IReadOnlyList<MemberFill> members, TeamScope scope, Func<int, QuestCard?> card, IReadOnlyList<PreparedQuest>? prepared = null)
    {
        PreparedQuest? Ready(int id) => prepared?.FirstOrDefault(q => q.VariantOf(id) is not null);
        int Key(int id) => Ready(id)?.Common ?? id;
        var rows = new List<QuestQueueRow>();
        var skipped = new List<QuestSkip>();
        string Title(int id) => card(id)?.Quest is { } q ? QuestPlanner.Title(q) : $"задание {id}";
        foreach (var row in members.SelectMany(m => m.Fill.Rows).GroupBy(r => Key(r.Id)).Select(g => g.First()))
        {
            var need = members.Where(m => m.Fill.Rows.Any(r => Key(r.Id) == Key(row.Id))).Select(m => m.Nick).ToList();
            var of = Ready(row.Id) is { } quest ? members.Count(m => quest.VariantAt(m.Level) is not null || need.Contains(m.Nick)) : members.Count;
            var young = Ready(row.Id) is null && card(row.Id)?.MinLevel is > 0 and var min ? members.Where(m => m.Level < min).Select(m => m.Nick).ToList() : [];
            if (young.Count > 0)
                skipped.Add(new QuestSkip(row.Id, Title(row.Id), $"мал уровень: {string.Join(", ", young)}"));
            else if (scope == TeamScope.Common ? need.Count < of : scope == TeamScope.Most && need.Count * 2 <= of)
                skipped.Add(new QuestSkip(row.Id, Title(row.Id), $"не общее: нужно {string.Join(", ", need)} ({need.Count} из {of})"));
            else
                // Хоть у одного дальше чужая категория — у всех без цепочки: звенья строки группы общие
                rows.Add(members.Any(m => m.Fill.Split.Contains(row.Id)) ? row with { Chain = false } : row);
        }
        var taken = rows.Select(r => r.Id).Concat(skipped.Select(s => s.Id)).Select(Key).ToHashSet();
        foreach (var same in members.SelectMany(m => m.Fill.Skipped.Select(s => (m.Nick, Skip: s))).Where(x => !taken.Contains(Key(x.Skip.Id))).GroupBy(x => Key(x.Skip.Id)))
        {
            var list = same.ToList();
            var why = list.Select(x => x.Skip.Why).Distinct().Count() == 1 ? list[0].Skip.Why : "у участников разное: " + string.Join("; ", list.Select(x => $"{x.Nick} — {x.Skip.Why}"));
            skipped.Add(list[0].Skip with { Why = why });
        }
        return new QuestFill(rows, skipped);
    }

    /// <summary>Итог автосбора одной строкой: сколько добавлено и сколько не взято по каким причинам.</summary>
    public static string Text(QuestGather gather)
    {
        if (gather.Error is { } error)
            return $"Собрать не вышло: {error}";
        string Key(string why) => why.StartsWith("другая локация") ? "другая локация" : why.StartsWith("развилка") ? "развилка — выбираете вы"
            : why.StartsWith("мал уровень") ? "мал уровень" : why.StartsWith("не общее") ? "не общее" : why.StartsWith("у участников разное") ? "у участников разное" : why;
        var why = gather.Skipped.GroupBy(s => Key(s.Why))
            .Select(g => $"{g.Key} — {g.Count()}").ToList();
        return (gather.Added > 0 ? $"Собрано строк: {gather.Added}" : "Собрать нечего")
               + (why.Count > 0 ? $"; не взяты: {string.Join(", ", why)}" : "")
               + (gather.Late.Count > 0 ? $"; не дождался сборов: {string.Join(", ", gather.Late)}" : "");
    }
}
