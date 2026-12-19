using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using Notes.Core.Actions;
using Notes.Core.Brain.Follow;
using Notes.Core.World;

namespace Notes.Core.Session;

/// <summary>Чем кончилась сделка у торговца: удалась ли, итог одной строкой и шаги по порядку.</summary>
public sealed record ShopDealResult(bool Ok, string Text, IReadOnlyList<string> Steps)
{
    /// <summary>Что из товара лучше надетого (у <see cref="ShopDeal.Upgrade"/>); у покупки и продажи — пусто.</summary>
    public IReadOnlyList<GearOffer> Offers { get; init; } = [];
}

/// <summary>
/// Купить и продать у NPC-торговца рядом, заменить надетое лучшим из его лавки — для агента и Probe. Разговор: «привет» (лавку
/// открывать не нужно, сервер принимает покупку и продажу в разговоре), окно NPC открылось (не читается — через
/// <see cref="NpcDeal.DialogWait"/>; не открылось — «привет» ещё раз) — пакет, в конце окно NPC закрыть. <paramref name="act"/> — одно действие с проверкой по снимкам, <paramref name="now"/> — свежий снимок,
/// <paramref name="catalog"/> — справочник для сравнения с надетым и защиты ценного от продажи.
/// </summary>
public sealed class ShopDeal(Func<GameAction, AgentResult> act, Func<WorldState> now, ShopReader shops, GearCatalog catalog)
{
    /// <summary>Говорить с NPC — не дальше, м (сервер отвечает «Слишком далеко»).</summary>
    public const float TalkDistance = 5f;

    /// <summary>Цену покупки сервер берёт чуть больше показанной (налог: 160 → 170) — денег с запасом.</summary>
    public const double PriceMargin = 1.1;

    // Окно NPC после «привет» — ждать столько (как у телепорта агента)
    private static readonly TimeSpan WindowWait = TimeSpan.FromSeconds(2);

    /// <summary>Товары торговца с ценами (см. <see cref="ShopReader.WithPrices"/>); не торговец — пусто.</summary>
    public IReadOnlyList<ShopGood> Goods(NpcInfo npc, WorldState world)
        => npc.Shop is { } goods ? shops.WithPrices(goods, world.Host.Address) : [];

    /// <summary>Товары торговца с ценами и оценкой оружия и брони против надетого.</summary>
    public IReadOnlyList<GearOffer> Offers(NpcInfo npc, WorldState world)
        => npc.Shop is { } goods ? GearCompare.Offers(shops.WithPrices(goods, world.Host.Address), world, catalog) : [];

    /// <summary>Купить <paramref name="count"/> штук товара <paramref name="tid"/> у торговца рядом.</summary>
    public ShopDealResult Buy(NpcInfo npc, uint tid, int count)
    {
        var steps = new List<string>();
        if (Problem(npc) is { } problem)
            return new ShopDealResult(false, problem, steps);
        if (npc.Shop!.FirstOrDefault(g => g.Tid == tid) is not { } good)
            return new ShopDealResult(false, $"{npc.Name} не продаёт tid {tid}", steps);
        if (count <= 0)
            return new ShopDealResult(false, "сколько — не меньше 1", steps);

        return Talk(npc, steps, () =>
        {
            var before = now().Host.Money;
            var bought = act(new NpcBuyAction([(tid, good.Index, count)], $"{count} × {good.Name ?? tid.ToString()}"));
            steps.Add(bought.Text);
            var after = now().Host.Money;
            return new ShopDealResult(bought.Ok, bought.Ok
                ? $"куплено {count} × «{good.Name}», деньги {before} → {after}"
                : $"не купилось: {bought.Text} — хватает ли денег ({before}) и места в сумке?", steps);
        });
    }

    /// <summary>Продать торговцу рядом из сумки: ячейка — сколько штук. Ценное и снятое ботом не продаёт (<see cref="GearCompare.Keep"/>).</summary>
    public ShopDealResult Sell(NpcInfo npc, IReadOnlyList<(InventoryItem Item, int Count)> items)
    {
        var steps = new List<string>();
        if (Problem(npc) is { } problem)
            return new ShopDealResult(false, problem, steps);
        if (items.Count == 0)
            return new ShopDealResult(false, "нечего продавать", steps);
        if (items.Select(i => GearCompare.Keep(i.Item, catalog) is { } why ? $"«{i.Item.Name ?? i.Item.Tid.ToString()}» — {why}" : null)
                .FirstOrDefault(t => t is not null) is { } kept)
            return new ShopDealResult(false, $"не продаю {kept}", steps);

        return Talk(npc, steps, () =>
        {
            var before = now().Host.Money;
            var sold = act(new NpcSellAction(items, i => GearCompare.Keep(i, catalog)));
            steps.Add(sold.Text);
            var after = now().Host.Money;
            var what = string.Join(", ", items.Select(i => $"{i.Count} × «{i.Item.Name ?? i.Item.Tid.ToString()}»"));
            return new ShopDealResult(sold.Ok, sold.Ok ? $"продано {what}, деньги {before} → {after}" : $"не продалось: {sold.Text}", steps);
        });
    }

    /// <summary>
    /// Заменить надетое лучшим из лавки (<see cref="GearCompare"/>): на каждое место — лучшее из того, что лучше надетого, по
    /// карману и не дороже <paramref name="maxPrice"/>; <paramref name="buy"/> false — только показать, что купил бы.
    /// Купленное сразу надевается; снятое остаётся в сумке и больше не продаётся (<see cref="GearCatalog.TakenOff"/>).
    /// </summary>
    public ShopDealResult Upgrade(NpcInfo npc, bool buy, int? maxPrice = null)
    {
        var steps = new List<string>();
        if (npc.Shop is not { Count: > 0 })
            return new ShopDealResult(false, $"{npc.Name} не торгует", steps);
        var world = now();
        var offers = Offers(npc, world);
        var money = (int)((world.Host.Money ?? 0) / PriceMargin);
        // На каждое место — лучшее; всё вместе — по карману (места по порядку, что не влезло — пропустить)
        var best = new List<GearOffer>();
        var left = money;
        foreach (var offer in GearCompare.Best(offers.Where(o => maxPrice is not { } max || o.Good.Price <= max), money))
        {
            if (offer.Good.Price is not { } price || price > left)
                continue;
            best.Add(offer);
            left -= price;
        }
        if (best.Count == 0)
            return new ShopDealResult(true, "лучше надетого (по карману) у " + npc.Name + " ничего нет", steps) { Offers = offers };
        var plan = string.Join("; ", best.Select(o => $"«{o.Good.Name}» за {o.Good.Price} — {o.Why}"));
        if (!buy)
            return new ShopDealResult(true, "купил бы: " + plan, steps) { Offers = offers };
        if (Problem(npc) is { } problem)
            return new ShopDealResult(false, problem, steps) { Offers = offers };

        var done = new List<string>();
        var failed = new List<string>();
        var result = Talk(npc, steps, () =>
        {
            foreach (var offer in best)
            {
                var good = offer.Good;
                var bag = now().Inventory.Select(i => i.Slot).ToHashSet();
                var bought = act(new NpcBuyAction([(good.Tid, good.Index, 1)], $"«{good.Name}»"));
                steps.Add(bought.Text);
                if (!bought.Ok)
                {
                    failed.Add($"«{good.Name}» не купилось ({bought.Text})");
                    continue;
                }
                // Купленное — новая ячейка с этим tid (такое же могло уже лежать в сумке)
                var item = now().Inventory.Where(i => i.Tid == good.Tid).OrderBy(i => bag.Contains(i.Slot) ? 1 : 0).FirstOrDefault();
                if (item is null)
                {
                    failed.Add($"«{good.Name}» куплено, но в сумке не нашлось");
                    continue;
                }
                var worn = act(new EquipItemAction(item, offer.Gear.EquipSlot));
                steps.Add(worn.Text);
                if (worn.Ok && offer.Current is { } off)
                    catalog.TakenOff.Add(off.Tid);
                if (worn.Ok)
                    done.Add($"«{good.Name}» за {good.Price} надето ({offer.Why})");
                else
                    failed.Add($"«{good.Name}» куплено, но не наделось ({worn.Text})");
            }
            return new ShopDealResult(failed.Count == 0, "", steps);
        });
        var text = string.Join("; ", done.Concat(failed));
        return new ShopDealResult(result.Ok, $"{text}; деньги {world.Host.Money} → {now().Host.Money}", steps) { Offers = offers };
    }

    // Почему у этого NPC не поторговать
    private static string? Problem(NpcInfo npc)
    {
        if (npc.Shop is not { Count: > 0 })
            return $"{npc.Name} не торгует";
        if (npc.Offset.Direct > TalkDistance)
            return $"{npc.Name} в {npc.Offset.Direct:0.0} м — сначала подойти (approach), говорить можно с {TalkDistance:0} м";
        return null;
    }

    // «Привет» торговцу, сделка, окно NPC закрыть в любом случае
    private ShopDealResult Talk(NpcInfo npc, List<string> steps, Func<ShopDealResult> deal)
    {
        // Просьба до ответа сервера на «привет» — «Служба недоступна»: ждём окно, не открылось (после перезахода ответ запаздывает) —
        // «привет» ещё раз
        for (var attempt = 1; ; attempt++)
        {
            var hello = act(new NpcHelloAction(npc.Wid));
            steps.Add(hello.Text);
            if (!hello.Ok)
                return new ShopDealResult(false, $"не заговорил с {npc.Name}: {hello.Text}", steps);
            var clock = Stopwatch.StartNew();
            bool? open;
            do
            {
                Thread.Sleep(100);
                open = now().NpcDialogOpen;
            }
            while (open == false && clock.Elapsed < WindowWait);
            if (clock.Elapsed < NpcDeal.DialogWait)
                Thread.Sleep(NpcDeal.DialogWait - clock.Elapsed);
            if (open != false)
                break;
            steps.Add($"окно {npc.Name} не открылось");
            if (attempt >= NpcDeal.HelloTries)
                return new ShopDealResult(false, $"окно {npc.Name} не открылось ({NpcDeal.HelloTries} раза) — сервер не ответил на «привет»", steps);
        }
        try
        {
            return deal();
        }
        finally
        {
            steps.Add(act(new NpcDialogCloseAction()).Text);
        }
    }
}
