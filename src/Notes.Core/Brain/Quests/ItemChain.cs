using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using Notes.Core.World;

namespace Notes.Core.Brain.Quests;

/// <summary>Часть круга <see cref="ItemChain"/> — для группы: начинают вместе, тома каждый носит сам, награду сдают вместе.</summary>
public enum ItemChainStage
{
    /// <summary>Начало: знак, предмет круга, первый том.</summary>
    Start,
    /// <summary>Тома: у каждого свой.</summary>
    Tomes,
    /// <summary>Финальный предмет на руках (или награда уже взята в журнал).</summary>
    Final,
}

/// <summary>
/// Где персонаж в круге: часть, задание, которое делать сейчас, предмет, который за него отдают (0 — ничего), номер тома (0 — не том).
/// </summary>
public sealed record ItemChainAt(ItemChainStage Stage, int Quest, uint Item, int Tome)
{
    /// <summary>Награда взята в журнал — осталось сдать.</summary>
    public bool Taken { get; init; }
}

/// <summary>
/// Круг обменов: задания связаны не «следующим заданием», а предметом в сумке заданий — отдал том N, случайно получил один из следующих.
/// Поэтому где персонаж, решает сумка, а не память бота: перезапуск, вылет и сдача руками ничего не ломают.
/// </summary>
public sealed record ItemChain
{
    /// <summary>Знак: выдаётся один раз в жизни (задание, предмет), за награду возвращается.</summary>
    public (int Quest, uint Item) Token { get; init; }

    /// <summary>Начало круга, раз в день: знак → <see cref="Swap"/>.</summary>
    public int Open { get; init; }

    /// <summary>Первый обмен: предмет круга → том 1.</summary>
    public (int Quest, uint Item) Swap { get; init; }

    /// <summary>Том 1; у тома N задание и предмет — на N − 1 больше.</summary>
    public (int Quest, uint Item) First { get; init; }

    public int Count { get; init; }

    /// <summary>С какого тома какие доли, %: первая — следующий том, вторая — через один…</summary>
    public IReadOnlyList<(int From, IReadOnlyList<int> Percents)> Odds { get; init; } = [];

    /// <summary>Финальные предметы: какой выпал, такое по счёту задание награды.</summary>
    public IReadOnlyList<uint> Prizes { get; init; } = [];

    /// <summary>С какого уровня какие награды (номер первой).</summary>
    public IReadOnlyList<(int Level, int Quest)> Finals { get; init; } = [];

    /// <summary>Выше этого уровня награды нет: круг не начинаем.</summary>
    public int MaxLevel { get; init; }

    public int MinLevel => Finals[0].Level;

    public IReadOnlyList<int> Ids => _ids ??= new[] { Token.Quest, Open, Swap.Quest }.Concat(Enumerable.Range(First.Quest, Count))
        .Concat(Finals.SelectMany(f => Enumerable.Range(f.Quest, Prizes.Count))).ToList();
    private IReadOnlyList<int>? _ids;

    public int TomeQuest(int tome) => First.Quest + tome - 1;

    /// <summary>Первое задание награды для уровня.</summary>
    public int FinalOf(int level) => Finals.Where(f => f.Level <= level).Select(f => f.Quest).DefaultIfEmpty(Finals[0].Quest).Last();

    public bool IsFinal(int quest) => Finals.Any(f => quest >= f.Quest && quest < f.Quest + Prizes.Count);

    /// <summary>
    /// Где персонаж; null — сумка заданий или журнал не прочитаны (вход, загрузка карты): не «ничего нет».
    /// </summary>
    public ItemChainAt? At(IReadOnlyList<InventoryItem>? bag, IReadOnlyList<QuestInfo>? journal, int level)
    {
        if (bag is null || journal is null)
            return null;
        if (journal.FirstOrDefault(q => IsFinal(q.Id)) is { } taken)
            return new ItemChainAt(ItemChainStage.Final, taken.Id, 0, 0) { Taken = true };
        var have = bag.Where(i => i.Count > 0).Select(i => i.Tid).ToHashSet();
        for (var i = 0; i < Prizes.Count; i++)
            if (have.Contains(Prizes[i]))
                return new ItemChainAt(ItemChainStage.Final, FinalOf(level) + i, Prizes[i], 0);
        for (var n = Count; n > 0; n--)
            if (have.Contains(First.Item + (uint)n - 1))
                return new ItemChainAt(ItemChainStage.Tomes, TomeQuest(n), First.Item + (uint)n - 1, n);
        return have.Contains(Swap.Item) ? new ItemChainAt(ItemChainStage.Start, Swap.Quest, Swap.Item, 0)
            : have.Contains(Token.Item) ? new ItemChainAt(ItemChainStage.Start, Open, Token.Item, 0)
            : new ItemChainAt(ItemChainStage.Start, Token.Quest, 0, 0);
    }

    /// <summary>
    /// Обмен <paramref name="from"/> прошёл: прежнего предмета нет, а другой предмет круга появился. Одного исчезновения мало — сумка
    /// могла прочитаться не вся.
    /// </summary>
    public bool Passed(ItemChainAt from, IReadOnlyList<InventoryItem>? bag, IReadOnlyList<QuestInfo>? journal, int level)
        => At(bag, journal, level) is { } now && now.Item != from.Item && now.Item != 0 && bag!.All(i => i.Tid != from.Item);

    /// <summary>Какие тома выпадают за том <paramref name="tome"/> и с какой долей, %; у последнего — пусто (финальный предмет).</summary>
    public IReadOnlyList<(int Tome, int Percent)> Next(int tome)
        => tome >= Count ? [] : Odds.Last(o => o.From <= tome).Percents.Select((p, i) => (tome + 1 + i, p)).ToList();

    /// <summary>Сколько томов осталось отдать, считая <paramref name="tome"/> и последний: меньше всего, больше всего, в среднем.</summary>
    public (int Min, int Max, double Usual) Left(int tome)
    {
        var left = new (int Min, int Max, double Usual)[Count + 1];
        for (var n = Count; n >= tome; n--)
        {
            var next = Next(n);
            left[n] = next.Count == 0 ? (1, 1, 1)
                : (1 + next.Min(x => left[x.Tome].Min), 1 + next.Max(x => left[x.Tome].Max), 1 + next.Sum(x => x.Percent / 100.0 * left[x.Tome].Usual));
        }
        return left[tome];
    }

    /// <summary>
    /// Группа: можно ли делать своё сейчас или ждать остальных. <paramref name="round"/> — сколько наград сдал в этот запуск: кто сдал
    /// больше, тот уже на новом круге, его не ждём.
    /// Начало — сразу; с томом 1 ждём тех, кто ещё начинает (дальше — свой круг, не ждём никого); финал — пока он не у всех.
    /// </summary>
    public static bool Go(ItemChainAt at, int round, IEnumerable<(ItemChainStage Stage, int Round)> mates)
        => at.Stage switch
        {
            ItemChainStage.Final => mates.All(m => m.Stage == ItemChainStage.Final || m.Round > round),
            ItemChainStage.Tomes => at.Tome > 1 || mates.All(m => m.Stage != ItemChainStage.Start || m.Round > round),
            _ => true,
        };

    /// <summary>
    /// Награда на выбор (сдача с окном выбора): по предмету, которым варианты отличаются, — чей номер потом и выбирают; выбирать не из
    /// чего — пусто. Награда, которую выдают сразу при взятии, — случайная, а не на выбор.
    /// </summary>
    public IReadOnlyList<uint> RewardOptions(int level, Func<int, QuestCard?> card)
    {
        if (card(FinalOf(level)) is not { NoTurnIn: false, Quest.RewardChoices: { Count: > 1 } choices })
            return [];
        var own = choices.Select(c => c.Select(r => r.Tid).FirstOrDefault(t => choices.Count(o => o.Any(r => r.Tid == t)) == 1)).ToList();
        return own.All(t => t != 0) ? own : [];
    }

    /// <summary>Выбор награды в строке очереди: сделанный или ещё нет (<see cref="QuestPick.Id"/> — 0); выбирать нечего — null.</summary>
    public QuestPick? RewardPick(string nick, int level, IReadOnlyList<QuestPick> picks, Func<int, QuestCard?> card)
    {
        var options = RewardOptions(level, card).Select(t => (int)t).ToList();
        if (options.Count == 0)
            return null;
        var quest = FinalOf(level);
        return picks.FirstOrDefault(p => p.Reward && p.Quest == quest && options.Contains(p.Id) && string.Equals(p.Nick, nick, StringComparison.OrdinalIgnoreCase))
            is { } made ? made with { Options = options } : new QuestPick(nick, quest, 0) { Options = options, Part = true, Reward = true };
    }

    public static ItemChain Parse(JObject o, string key)
    {
        (int, uint) Pair(string name) => o[name]?.Values<int>().ToList() is { Count: 2 } p ? (p[0], (uint)p[1])
            : throw new FormatException($"{key}: chain.{name} — [задание, предмет]");
        IReadOnlyList<(int, T)> Steps<T>(string name, Func<JToken, T> read)
            => (o[name] as JObject)?.Properties().Select(p => (int.Parse(p.Name), read(p.Value))).OrderBy(p => p.Item1).ToList() is { Count: > 0 } list ? list
                : throw new FormatException($"{key}: нет chain.{name}");
        var chain = new ItemChain
        {
            Token = Pair("token"), Swap = Pair("swap"), First = Pair("first"), Open = (int)o["open"]!, Count = (int)o["count"]!, MaxLevel = (int)o["maxLevel"]!,
            Odds = Steps("odds", t => (IReadOnlyList<int>)t.Values<int>().ToList()), Finals = Steps("finals", t => (int)t),
            Prizes = o["prizes"]?.Values<uint>().ToList() is { Count: > 0 } prizes ? prizes : throw new FormatException($"{key}: нет chain.prizes"),
        };
        for (var n = 1; n < chain.Count; n++)
            if (chain.Odds[0].From != 1 || chain.Next(n) is var next && (next.Sum(x => x.Percent) != 100 || next.Any(x => x.Tome > chain.Count)))
                throw new FormatException($"{key}: доли за том {n} — не 100 % или дальше последнего тома");
        return chain;
    }
}
