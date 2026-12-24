using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Newtonsoft.Json.Linq;
using Notes.Core.World;

namespace Notes.Core.Brain.Quests;

/// <summary>
/// Камень одного цвета по уровням: <see cref="Tids"/> с 1-го уровня, рецепт <see cref="Recipes"/>[i] делает <see cref="Tids"/>[i + 1]
/// из камней <see cref="Tids"/>[i]. Рецепт — по номеру, а не по результату: у камней 4 ур. есть второй рецепт с платой, у алхимиков его нет.
/// </summary>
public sealed record StoneChain(IReadOnlyList<uint> Tids, IReadOnlyList<int> Recipes);

/// <summary>
/// Как добыть камни подготовленного квеста (часть <c>craft</c> каталога): купить 1 ур. в лавках <see cref="Shops"/> (услуга торговли
/// NPC) по <see cref="Price"/> и изготовить старшие у NPC с услугой изготовления <see cref="MakeService"/>: <see cref="Take"/> камней
/// уровнем ниже — один следующего.
/// </summary>
public sealed record StoneCraft(IReadOnlyList<int> Shops, int MakeService, int Take, int Price, IReadOnlyList<StoneChain> Chains)
{
    /// <summary>Цепочка и уровень камня (0 — 1-й); null — камня нет в цепочках.</summary>
    public (StoneChain Chain, int Level)? Find(uint tid)
        => Chains.Select(c => (Chain: c, Level: c.Tids.ToList().IndexOf(tid))).FirstOrDefault(x => x.Level >= 0) is { Chain: not null } found ? found : null;

    public static StoneCraft Parse(JObject o, string key)
    {
        var chains = (o["chains"] as JArray)?.Children<JObject>()
            .Select(c => new StoneChain(c["tids"]?.Values<uint>().ToList() ?? [], c["recipes"]?.Values<int>().ToList() ?? [])).ToList() ?? [];
        var craft = new StoneCraft(o["shops"]?.Values<int>().ToList() ?? [], (int?)o["makeService"] ?? 0, (int?)o["take"] ?? 0, (int?)o["price"] ?? 0, chains);
        if (craft.Shops.Count == 0 || craft.Take < 2 || craft.Price <= 0 || chains.Count == 0)
            throw new FormatException($"{key}: craft — нужны shops, take (от 2), price и chains");
        if (chains.FirstOrDefault(c => c.Tids.Count == 0 || c.Recipes.Count != c.Tids.Count - 1) is { } bad)
            throw new FormatException($"{key}: craft — у цепочки {string.Join(",", bad.Tids)} рецептов должно быть на один меньше, чем камней");
        if (craft.MakeService <= 0 && chains.Any(c => c.Recipes.Count > 0))
            throw new FormatException($"{key}: craft — есть рецепты, нет makeService");
        return craft;
    }
}

/// <summary>Купить <see cref="Count"/> штук <see cref="Tid"/>.</summary>
public sealed record StoneBuy(uint Tid, int Count);

/// <summary>Изготовить <see cref="Count"/> раз по рецепту <see cref="Recipe"/>: из <see cref="From"/> — <see cref="To"/>.</summary>
public sealed record StoneMake(int Recipe, uint From, uint To, int Count);

/// <summary>
/// Что сделать, чтобы в сумке были все предметы варианта: купить (<see cref="Buy"/>, одним разговором), изготовить (<see cref="Make"/>,
/// по порядку — уровни снизу вверх), сколько монет и свободных ячеек нужно до начала. <see cref="Unknown"/> — чего не добыть (нет в
/// цепочках: кладёт игрок).
/// </summary>
public sealed record StonePlan(IReadOnlyList<StoneBuy> Buy, IReadOnlyList<StoneMake> Make, int Coins, int Slots, IReadOnlyList<uint> Unknown)
{
    public bool Ready => Buy.Count == 0 && Make.Count == 0 && Unknown.Count == 0;
    public int BuyCount => Buy.Sum(b => b.Count);
}

/// <summary>
/// Расчёт добычи камней (<see cref="StoneCraft"/>) от того, что лежит в сумке: отдельного состояния нет — после вылета, смерти или
/// «Стоп» бот докупает только разницу. Камни выше нужного уровня не подходят и не разбираются.
/// </summary>
public static class StoneSupply
{
    /// <summary>
    /// План по списку «есть / нужно» (<see cref="PreparedQuests.Items"/>) и сумке <paramref name="bag"/>. Для каждого цвета сверху вниз:
    /// нужный камень есть — готово (и в работу не идёт: его ждёт квест уровнем ниже); нет — нужно <see cref="StoneCraft.Take"/> уровнем ниже минус то, что лежит, и так до 1 ур., его покупаем.
    /// </summary>
    public static StonePlan Plan(StoneCraft craft, IReadOnlyList<PreparedItem> items, IReadOnlyList<InventoryItem> bag)
    {
        var stock = bag.GroupBy(i => i.Tid).ToDictionary(g => g.Key, g => g.Sum(i => i.Count));
        foreach (var item in items.Where(i => stock.ContainsKey(i.Tid)))
            stock[item.Tid] -= Math.Min(stock[item.Tid], item.Need);
        int Have(uint tid) => stock.TryGetValue(tid, out var n) ? n : 0;
        var buy = new Dictionary<uint, int>();
        var makes = new List<(int Level, int Chain, StoneMake Make)>();
        var unknown = new List<uint>();
        foreach (var item in items.Where(i => i.Missing))
        {
            if (craft.Find(item.Tid) is not { } at)
            {
                unknown.Add(item.Tid);
                continue;
            }
            var (chain, top) = at;
            var deficit = item.Need - item.Have;
            for (var level = top; level > 0 && deficit > 0; level--)
            {
                makes.Add((level, craft.Chains.ToList().IndexOf(chain), new StoneMake(chain.Recipes[level - 1], chain.Tids[level - 1], chain.Tids[level], deficit)));
                var below = chain.Tids[level - 1];
                var want = craft.Take * deficit;
                var used = Math.Min(Have(below), want);
                stock[below] = Have(below) - used;
                deficit = want - used;
            }
            if (deficit > 0)
                buy[chain.Tids[0]] = (buy.TryGetValue(chain.Tids[0], out var n) ? n : 0) + deficit;
        }
        var buys = buy.Select(b => new StoneBuy(b.Key, b.Value)).ToList();
        // Уровни снизу вверх, внутри уровня — по порядку цепочек; один рецепт — одной строкой
        var steps = makes.OrderBy(m => m.Level).ThenBy(m => m.Chain).GroupBy(m => m.Make.Recipe)
            .Select(g => g.First().Make with { Count = g.Sum(m => m.Make.Count) }).ToList();
        return new StonePlan(buys, steps, buys.Sum(b => b.Count) * craft.Price, Slots(craft, buys, steps, bag), unknown);
    }

    /// <summary>
    /// Сколько свободных ячеек нужно до начала — проходом по шагам от сумки. Предположение (в игре не
    /// проверено): покупка требует пустую ячейку на каждую строку, даже если камни лягут в готовую стопку; перед каждым изготовленным
    /// камнем нужна пустая ячейка. Стопка — одна ячейка (до 9999).
    /// </summary>
    public static int Slots(StoneCraft craft, IReadOnlyList<StoneBuy> buy, IReadOnlyList<StoneMake> make, IReadOnlyList<InventoryItem> bag)
    {
        var count = bag.GroupBy(i => i.Tid).ToDictionary(g => g.Key, g => g.Sum(i => i.Count));
        // used — сколько ячеек заняли сверх нынешних (минус — освободили); need — сколько свободных нужно до начала
        var (used, need) = (0, buy.Count);
        foreach (var b in buy)
        {
            if (!count.ContainsKey(b.Tid))
                used++;
            count[b.Tid] = (count.TryGetValue(b.Tid, out var n) ? n : 0) + b.Count;
        }
        foreach (var m in make)
            for (var k = 0; k < m.Count; k++)
            {
                need = Math.Max(need, used + 1);
                if ((count[m.From] -= craft.Take) <= 0)
                {
                    count.Remove(m.From);
                    used--;
                }
                if (!count.ContainsKey(m.To))
                {
                    count[m.To] = 0;
                    used++;
                }
                count[m.To]++;
            }
        return need;
    }

    /// <summary>Почему не начинать: «нужно 71 550 монет, есть 40 000», «нужно 7 свободных ячеек, есть 4»; null — хватает.</summary>
    public static string? Short(StonePlan plan, int money, int free)
        => plan.Coins > money ? $"нужно {Coins(plan.Coins)} монет, есть {Coins(money)}"
            : plan.Slots > free ? $"нужно {plan.Slots} {Cells(plan.Slots)}, есть {free}"
            : null;

    /// <summary>
    /// Для страницы: что бот сделает, чтобы у вариантов <paramref name="ids"/> квеста были предметы, — «купит и изготовит сам: 2 650
    /// монет, 5 свободных ячеек»; не хватает денег или места — чего (<see cref="Short"/>). null — всё есть, уже отдано или добывать не умеем.
    /// </summary>
    public static string? Text(PreparedQuest quest, IReadOnlyList<int> ids, WorldState w, bool canMake)
    {
        var journal = w.Quests ?? [];
        var taken = PreparedQuests.Taken(quest, journal);
        var items = ids.Where(id => !taken.Contains(id) || PreparedQuests.Asks(quest, id, journal)).SelectMany(id => PreparedQuests.Items(quest, id, w))
            .GroupBy(i => i.Tid).Select(g => g.First() with { Need = g.Sum(i => i.Need) }).ToList();
        if (quest.Craft is not { } craft || items.All(i => !i.Missing) || Plan(craft, items, w.Inventory) is not { Unknown.Count: 0 } plan)
            return null;
        if (plan.Make.Count > 0 && !canMake)
            return "изготовление камней на этом сервере ещё не проверено — положите камни в сумку сами";
        var what = plan.Buy.Count == 0 ? "изготовит" : plan.Make.Count == 0 ? "купит" : "купит и изготовит";
        return Short(plan, w.Host.Money ?? 0, Math.Max(0, w.InventorySlots - w.Inventory.Count))
               ?? $"{what} сам: {(plan.Coins > 0 ? $"{Coins(plan.Coins)} монет, " : "")}{plan.Slots} {Cells(plan.Slots)}";
    }

    public static string Coins(int n) => n.ToString("#,0", new NumberFormatInfo { NumberGroupSeparator = " " });

    private static string Cells(int n) => (n % 10, n % 100) switch
    {
        (1, not 11) => "свободная ячейка",
        (2 or 3 or 4, < 12 or > 14) => "свободные ячейки",
        _ => "свободных ячеек",
    };
}

/// <summary>Куда идти за камнями: торговец (null — покупать нечего) и NPC изготовления (null — изготавливать нечего).</summary>
public sealed record StoneTrip(Vendor? Vendor, ServiceNpc? Maker);

/// <summary>Выбор пары NPC: не ближайший торговец, а самая короткая дорога «я → торговец → алхимик → NPC квеста».</summary>
public static class StoneRoute
{
    /// <param name="vendors">Торговцы с камнями (лавки каталога).</param>
    /// <param name="makers">NPC с услугой изготовления каталога.</param>
    /// <param name="quest">Места NPC квеста (идти к ближнему от алхимика); пусто — не знаем (последний отрезок не считаем).</param>
    /// <param name="absent">Кого не оказалось на месте (tid) — мимо, следующая пара.</param>
    /// <returns>null — нужного NPC нет (все пропали или карта без них).</returns>
    public static StoneTrip? Pick(Position here, IReadOnlyList<Vendor> vendors, IReadOnlyList<ServiceNpc> makers, IReadOnlyList<Position> quest, bool buy, bool make,
        IReadOnlyCollection<int> absent)
    {
        var vs = buy ? vendors.Where(v => !absent.Contains(v.Tid)).Select(v => (Vendor?)v).ToList() : [null];
        var ms = make ? makers.Where(m => !absent.Contains(m.Tid)).Select(m => (ServiceNpc?)m).ToList() : [null];
        return vs.SelectMany(v => ms.Select(m => (Trip: new StoneTrip(v, m), Length: Length(here, quest, v?.At, m?.At))))
            .OrderBy(x => x.Length).Select(x => x.Trip).FirstOrDefault();
    }

    private static float Length(Position here, IReadOnlyList<Position> quest, params Position?[] stops)
    {
        var (at, sum) = (here, 0f);
        foreach (var stop in stops.OfType<Position>())
            (sum, at) = (sum + at.HorizontalDistanceTo(stop), stop);
        return quest.Count == 0 ? sum : sum + quest.Min(at.HorizontalDistanceTo);
    }
}
