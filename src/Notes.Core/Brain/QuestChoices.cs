using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.World;

namespace Notes.Core.Brain;

/// <summary>
/// Выбор персонажа <paramref name="Nick"/> на звене <paramref name="Quest"/> очереди: ветка развилки после него или вариант самого
/// задания «выполнить одно из» (<see cref="Part"/>). <paramref name="Id"/> — что выбрано; 0 — ещё не выбрано.
/// </summary>
public sealed record QuestPick(string Nick, int Quest, int Id)
{
    /// <summary>Из чего выбирают (вместе с выбранным).</summary>
    public IReadOnlyList<int> Options { get; init; } = [];

    /// <summary>Вариант «одно из»: его выдаёт само задание, отдельным звеном цепочки он не бывает.</summary>
    public bool Part { get; init; }

    /// <summary>Выбирают награду задания <see cref="Quest"/>: <see cref="Options"/> и <see cref="Id"/> — номера предметов.</summary>
    public bool Reward { get; init; }

    // Равенство — по самому выбору: список вариантов после чтения файла — другой объект
    public bool Equals(QuestPick? other) => other is not null && (Nick, Quest, Id) == (other.Nick, other.Quest, other.Id);

    public override int GetHashCode() => (Nick, Quest, Id).GetHashCode();
}

/// <summary>
/// Выбор игрока в очереди — одно правило для развилки цепочки и для «выполнить одно из»: бот, страница и команда спрашивают здесь.
/// Взятое у NPC вручную — тоже выбор, и он важнее нажатого на странице.
/// </summary>
public static class QuestChoices
{
    /// <summary>Выборы <paramref name="nick"/>, которые действуют: ни один из вариантов ещё не взят и не сдан (<paramref name="have"/>).</summary>
    public static IReadOnlyList<QuestPick> Made(IReadOnlyList<QuestPick> picks, string nick, ICollection<int> have)
        => picks.Where(p => string.Equals(p.Nick, nick, StringComparison.OrdinalIgnoreCase) && !p.Options.Any(have.Contains) && !(p.Part && have.Contains(p.Quest))).ToList();

    /// <summary>Сданные и взятые (<paramref name="have"/>) вместе с выбранными ветками — по ним считаются цепочки.</summary>
    public static HashSet<int> Chosen(IReadOnlyList<QuestPick> picks, string nick, ICollection<int> have)
        => new(have.Concat(Made(picks, nick, have).Where(p => !p.Part).Select(p => p.Id)));

    /// <summary>Варианты «одно из», которые персонажу подходят (класс, уровень). Пол не смотрим: ни у одного варианта его в игре нет.</summary>
    public static IReadOnlyList<QuestInfo> Fit(QuestInfo quest, Func<int, QuestCard?> card, int? cls, int level)
        => quest.Options.Where(o => Unfit(card(o.Id), cls, level) is null).ToList();

    /// <summary>Почему вариант персонажу не подходит; подходит (или карточки нет) — null.</summary>
    public static string? Unfit(QuestCard? card, int? cls, int level)
        => card is null ? null
            : card.Classes is { Count: > 0 } classes && cls is { } mine && !classes.Contains(mine) ? "не для этого класса"
            : card.MinLevel is { } min && min > level ? $"с {min} уровня"
            : card.MaxLevel is > 0 and var max && max < level ? $"до {max} уровня" : null;

    /// <summary>Ни один вариант «одно из» не подходит — почему каждый; есть подходящий или это не «одно из» — null.</summary>
    public static string? NoneFits(QuestInfo quest, Func<int, QuestCard?> card, int? cls, int level)
        => quest.Options.Count == 0 || Fit(quest, card, cls, level).Count > 0 ? null
            : $"ни один вариант не подходит: {string.Join(", ", quest.Options.Select(o => $"{QuestPlanner.Title(o)} — {Unfit(card(o.Id), cls, level)}"))}";

    /// <summary>Какой вариант брать: выбранный игроком или единственный подходящий; null — ждём выбора (или не подходит ни один).</summary>
    public static QuestInfo? Option(QuestInfo quest, IReadOnlyList<QuestPick> made, Func<int, QuestCard?> card, int? cls, int level)
    {
        var fit = Fit(quest, card, cls, level);
        return fit.FirstOrDefault(o => made.Any(p => p.Quest == quest.Id && p.Id == o.Id)) ?? (fit.Count == 1 ? fit[0] : null);
    }

    /// <summary>
    /// Что выбирать персонажу в строке <paramref name="row"/>: уже выбранное, пока оно не взято (можно передумать), и первый несделанный
    /// выбор (<see cref="QuestPick.Id"/> — 0). <paramref name="have"/> — сданные и взятые.
    /// </summary>
    public static IReadOnlyList<QuestPick> Of(string nick, QuestQueueRow row, QuestChains? chains, int? cls, int level, ICollection<int> have,
        IReadOnlyList<QuestPick> picks, Func<int, QuestCard?> card)
    {
        var made = Made(picks, nick, have);
        var path = row.Chain ? chains?.Path(row.Id, cls, Chosen(picks, nick, have)) : null;
        var links = path?.Links ?? [row.Id];
        var list = made.Where(p => links.Contains(p.Quest)).ToList();
        foreach (var id in links.Where(l => !have.Contains(l)))
        {
            // Чужое звено (не его класс): ни выбора на нём, ни развилки за ним
            if (chains?.CanReach(id, cls, have) == false)
                return list;
            if (list.Any(p => p.Quest == id) || card(id)?.Quest is not { Options.Count: > 0 } quest || Fit(quest, card, cls, level) is not { Count: > 1 } fit)
                continue;
            list.Add(new QuestPick(nick, id, 0) { Part = true, Options = fit.Select(o => o.Id).ToList() });
            return list;
        }
        if (path is { End: QuestChainEnd.Fork })
            list.Add(new QuestPick(nick, links[links.Count - 1], 0) { Options = path.Branches });
        return list;
    }

    /// <summary>Какое задание ставить в очередь и о каком спрашивать игру: у варианта «одно из» — его родитель, у прочих — само.</summary>
    public static int Owner(int id, Func<int, QuestCard?> card)
        => card(id)?.Quest.ParentId is { } parent and not 0 && card(parent)?.Quest.Options.Any(o => o.Id == id) == true ? parent : id;
}
