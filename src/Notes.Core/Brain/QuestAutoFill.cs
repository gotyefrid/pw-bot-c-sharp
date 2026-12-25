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
    /// <summary>
    /// Какое несданное звено чужого раздела сделал бы этот персонаж ради строки (своей или другого участника группы): у «только это» —
    /// раньше задания, у цепочки — любое; null — никакого. Второе — за него самого (true) или за участника, о котором ничего не знаем
    /// (false): что сдано и какой класс — неизвестно, считаем все звенья.
    /// </summary>
    public Func<QuestQueueRow, bool, QuestSkip?>? Alien { get; init; }
}

/// <summary>
/// Цепочка со звеном чужого раздела: какие звенья ставим отдельными строками (<see cref="Own"/>) и на каком остановились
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

    /// <summary>Проверка игры «можно взять» не вышла (в группе — хоть у одного): собрано по её сохранённому списку, он отстаёт.</summary>
    public bool Stale { get; init; }
}

/// <summary>
/// «Собрать автоматически»: один прогон имеющегося планировщика (взятые и те, что можно взять) — строки в порядке первого появления
/// задания в плане; подзадание — строкой своего задания верхнего уровня; звено цепочки — всей цепочкой, а если в ней есть звено чужого
/// раздела — отдельными строками до него. Не берёт (и взятые тоже): раздел не из <see cref="Sections"/>, «не брать», цель, которую
/// бот не умеет, другую локацию (цель или NPC), место неизвестно, застрявшее окончательно, повторную покупку за деньги, повторяемое,
/// которое отдаёт монеты или вещи и засчитывается само; уже в очереди — мимо, без причины.
/// </summary>
public static class QuestAutoFill
{
    // Разделы окна «Задания», которые ставит автосбор, — как их пишут клиенты: Comeback — «Престиж» и «Основные», PW Classic —
    // «Уважение», «Оснв.» и «Основные». Новый раздел — дописать только здесь: подсказки страницы и MCP берут список отсюда.
    // «Главной линии» здесь нет намеренно: на Comeback 1.3.6 в ней праздничные задания
    private static readonly string[] Sections = ["Престиж", "Уважение", "Основные", "Оснв."];

    /// <summary>Разделы автосбора для подсказок: «Престиж», «Уважение»…</summary>
    public static string SectionsText => string.Join(", ", Sections.Select(s => $"«{s}»"));

    private const string OtherSection = "раздел «", AlienBefore = "раньше другой раздел";

    /// <summary>Почему автосбор не берёт задание по разделу (у подзадания в карточке — раздел верхнего); null — берёт.</summary>
    public static string? SectionWhy(QuestCard? card)
        => card?.Category?.Name is not { } name ? "раздел не прочитался — добавьте сами"
            : Sections.Contains(name) ? null : $"{OtherSection}{name}» — добавьте сами";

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
        // Круг обменов — часы дороги: ставит игрок. И его звенья отдельными строками не ставим
        var circles = f.Prepared.Where(p => p.Chain is not null).ToList();
        string? Skip(QuestInfo q) => (circles.Any(p => p.Has(q.Id)) ? "долгий круг — добавьте сами" : null) ?? SectionWhy(f.Card(q.Id)) ?? Why(q, f.Rules, f.Where(q.Id), f.Queue.Stuck.TryGetValue(q.Id, out var stuck) && stuck.Until is null)
            ?? (f.Taken.Any(t => t.Id == q.Id) ? null
                : f.Chains?.Repurchase(q.Id) == true ? "повторная покупка за деньги"
                : q.Options.Count > 0 && Option(q) is null ? OptionWhy(q)
                // Сделал — игра даёт его снова: автосбор покупал бы по кругу
                : f.Card(q.Id)?.CanRedo == true && f.Card(q.Options.Count > 0 ? Option(q)!.Id : q.Id)?.Gives == true
                    ? "засчитывается само, повторяемое — добавьте сами" : null)
            ?? Fork(q);
        var listed = (w.QuestsDone ?? []).Where(d => !d.Failed).Select(d => d.Id).ToHashSet();
        // Как у бота: повторяемое, хоть и записано в сданные, он сделал бы снова
        bool Done(int id) => listed.Contains(id) && !QuestQueue.ByJournal(f.Card(id));
        // Строка-цепочка сделала бы и звено чужого раздела: ставим только своё — по порядку до первого, которое автосбор не берёт
        QuestCut? Cut(int id, IReadOnlyList<int> chain)
        {
            var todo = chain.Where(l => l != id && !Done(l)).ToList();
            if (todo.All(l => SectionWhy(f.Card(l)) is null))
                return null;
            string? LinkSkip(int l) => f.Card(l) is { } card ? Skip(card.Quest) : SectionWhy(null);
            var stop = todo.First(l => LinkSkip(l) is not null);
            var own = chain.TakeWhile(l => l != stop).SkipWhile(l => l != id).Where(l => l == id || todo.Contains(l)).ToList();
            // Чужое стоит раньше самого задания — дальше без него можно не пройти: только само задание
            return own.Count > 0 ? new QuestCut(own, new QuestSkip(stop, Title(stop), LinkSkip(stop)!)) : new QuestCut([id], null);
        }
        var queued = f.Queue.State.Rows.SelectMany(links).ToHashSet();
        var open = f.Taken.Concat(f.Offers).Concat(w.AvailableQuests ?? []).Select(q => q.Id).ToHashSet();
        // В группе отставшего дотягивают через предыдущие звенья (QuestQueue.Before): какое из них — чужого раздела. Игра уже даёт задание
        // или класс не тот — предыдущие не нужны, если ни одно из них не взято; чужое звено игрок сам поставил в очередь — согласен
        QuestSkip? Alien(QuestQueueRow row, bool mine)
        {
            if (f.Chains is not { } chains || prepared(row.Id) is not null)
                return null;
            var cls = mine ? w.Host.Class : null;
            var path = row.Chain ? chains.Path(row.Id, cls, f.Chosen).Links : QuestQueue.Before(chains, row.Id, cls, f.Chosen);
            if (mine && !row.Chain && (Done(row.Id) || open.Contains(row.Id) || !chains.CanReach(row.Id, cls, listed))
                && !path.Any(l => l != row.Id && f.Taken.Any(t => t.Id == l)))
                return null;
            return path.Where(l => (!mine || !Done(l)) && (row.Chain || !queued.Contains(l)) && chains.CanReach(l, cls, listed))
                .Select(l => SectionWhy(f.Card(l)) is { } why ? new QuestSkip(l, Title(l), why) : null).FirstOrDefault(s => s is not null);
        }
        var fill = Fill(plan, Skip, ChainOf, queued, id => f.Taken.FirstOrDefault(t => t.Id == id), Cut);
        // Два уровня подготовленного квеста — не цепочка
        return fill with { Rows = fill.Rows.Select(r => prepared(r.Id) is null ? r : r with { Chain = false }).ToList(), Alien = Alien };
    }

    /// <param name="plan">План без очереди: взятые и доступные (как без правил игрока).</param>
    /// <param name="why">Почему задание не берём (<see cref="Why"/>); null — берём.</param>
    /// <param name="chainOf">Звенья цепочки задания (одно — не в цепочке).</param>
    /// <param name="inQueue">Номера звеньев, уже стоящих в очереди.</param>
    /// <param name="cut">Задание и звенья его цепочки → как разложить цепочку со звеном чужого раздела; null — ставить целиком.</param>
    public static QuestFill Fill(QuestPlan plan, Func<QuestInfo, string?> why, Func<int, IReadOnlyList<int>> chainOf, ICollection<int> inQueue,
        Func<int, QuestInfo?> parent, Func<int, IReadOnlyList<int>, QuestCut?>? cut = null)
    {
        var rows = new List<QuestQueueRow>();
        var skipped = new List<QuestSkip>();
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
                rows.AddRange(part.Own.Where(covered.Add).Select(id => new QuestQueueRow(id, false)));
                if (part.Stop is { } stop && !covered.Contains(stop.Id) && seen.Add(stop.Id))
                    skipped.Add(stop);
                continue;
            }
            rows.Add(new QuestQueueRow(quest.Id, links.Count > 1));
            covered.UnionWith(links);
        }
        return new QuestFill(rows, skipped);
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
    /// по «Заданиям группы» (<paramref name="scope"/>: нужна каждому / больше чем половине; «любые» — хоть одному), и до которой
    /// кому-то сначала делать задание чужого раздела (<see cref="QuestFill.Alien"/>). Причины пропуска
    /// участников — тоже (одна у всех — без ников). Подготовленный квест (<paramref name="prepared"/>) — один на все уровни: сливается под
    /// общим номером, а кому он не по уровню, тот помогает и в счёт «нужен каждому» не идёт.
    /// </summary>
    /// <param name="unknown">Участники, чьих сборов нет (не ответил, бот стоит, не подключён): строку, до которой есть чужой раздел, без
    /// них не ставим; в остальном не в счёт.</param>
    public static QuestFill Merge(IReadOnlyList<MemberFill> members, TeamScope scope, Func<int, QuestCard?> card, IReadOnlyList<PreparedQuest>? prepared = null,
        IReadOnlyList<string>? unknown = null)
    {
        PreparedQuest? Ready(int id) => prepared?.FirstOrDefault(q => q.Has(id));
        int Key(int id) => Ready(id)?.Common ?? id;
        var rows = new List<QuestQueueRow>();
        var skipped = new List<QuestSkip>();
        string Title(int id) => card(id)?.Quest is { } q ? QuestPlanner.Title(q) : $"задание {id}";
        // Чужое звено строки у каждого, у кого оно есть; о ком не знаем — по цепочкам любого из собравших
        List<(string Nick, QuestSkip Skip)> Aliens(QuestQueueRow row)
            => members.Select(m => (m.Nick, Skip: m.Fill.Alien?.Invoke(row, true)))
                .Concat((unknown ?? []).Select(n => (Nick: $"{n} (не проверен)", Skip: members.Select(m => m.Fill.Alien?.Invoke(row, false)).FirstOrDefault(s => s is not null))))
                .Where(a => a.Skip is not null).Select(a => (a.Nick, a.Skip!)).ToList();
        foreach (var row in members.SelectMany(m => m.Fill.Rows).GroupBy(r => Key(r.Id)).Select(g => g.First()))
        {
            var need = members.Where(m => m.Fill.Rows.Any(r => Key(r.Id) == Key(row.Id))).Select(m => m.Nick).ToList();
            var of = Ready(row.Id) is { } quest ? members.Count(m => quest.Fits(m.Level) || need.Contains(m.Nick)) : members.Count;
            var young = Ready(row.Id) is null && card(row.Id)?.MinLevel is > 0 and var min ? members.Where(m => m.Level < min).Select(m => m.Nick).ToList() : [];
            if (young.Count > 0)
                skipped.Add(new QuestSkip(row.Id, Title(row.Id), $"мал уровень: {string.Join(", ", young)}"));
            else if (scope == TeamScope.Common ? need.Count < of : scope == TeamScope.Most && need.Count * 2 <= of)
                skipped.Add(new QuestSkip(row.Id, Title(row.Id), $"не общее: нужно {string.Join(", ", need)} ({need.Count} из {of})"));
            else if (Aliens(row with { Chain = false }) is { Count: > 0 } aliens)
                skipped.Add(new QuestSkip(row.Id, Title(row.Id), $"{AlienBefore}: {string.Join("; ", aliens.Select(a => $"{a.Nick} — {a.Skip.Name}, {a.Skip.Why}"))}"));
            else
                // Хоть у одного в цепочке чужой раздел — у всех без цепочки: звенья строки группы общие
                rows.Add(row.Chain && Aliens(row).Count > 0 ? row with { Chain = false } : row);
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

    /// <summary>Итог автосбора одной строкой: сколько добавлено и сколько не взято по каким причинам, другие разделы — вместе в конце.</summary>
    public static string Text(QuestGather gather)
    {
        if (gather.Error is { } error)
            return $"Собрать не вышло: {error}";
        string Key(string why) => why.StartsWith("другая локация") ? "другая локация" : why.StartsWith("развилка") ? "развилка — выбираете вы"
            : why.StartsWith("мал уровень") ? "мал уровень" : why.StartsWith("не общее") ? "не общее" : why.StartsWith("у участников разное") ? "у участников разное"
            : why.StartsWith(AlienBefore) ? AlienBefore : why;
        static IEnumerable<string> Counts(IEnumerable<string> keys) => keys.GroupBy(k => k).Select(g => $"{g.Key} — {g.Count()}");
        var other = gather.Skipped.Where(s => s.Why.StartsWith(OtherSection)).ToList();
        var why = Counts(gather.Skipped.Except(other).Select(s => Key(s.Why))).ToList();
        if (other.Count > 0)
            why.Add($"другие разделы (добавьте сами): {string.Join(", ", Counts(other.Select(s => s.Why.Substring(OtherSection.Length - 1, s.Why.IndexOf('»') - OtherSection.Length + 2))))}");
        return (gather.Added > 0 ? $"Собрано строк: {gather.Added}" : "Собрать нечего")
               + (gather.Stale ? "; игра не ответила, список мог устареть" : "")
               + (why.Count > 0 ? $"; не взяты: {string.Join(", ", why)}" : "")
               + (gather.Late.Count > 0 ? $"; не дождался сборов: {string.Join(", ", gather.Late)}" : "");
    }
}
