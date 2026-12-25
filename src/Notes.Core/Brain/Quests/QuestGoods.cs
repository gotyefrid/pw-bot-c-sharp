using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.World;

namespace Notes.Core.Brain.Quests;

/// <summary>
/// Предметы заданий, которые продают NPC: что бот покупает сам и что советует купить игроку. Сам — только за монеты и только если всё
/// нужное заданию число этого предмета дешевле <see cref="Limit"/>; дорогое, за вклад и репутацию, без известной цены — нет.
/// </summary>
/// <param name="vendors">Торговцы карты с товарами (<see cref="BrainContext.Vendors"/>).</param>
/// <param name="paid">Сколько сервер взял за штуку на деле (tid → монеты): дороже расчёта — считаем по этой цене.</param>
public sealed class QuestGoods(IReadOnlyList<Vendor> vendors, IReadOnlyDictionary<uint, int>? paid = null)
{
    /// <summary>Столько монет и больше за один предмет задания бот сам не тратит.</summary>
    public const int Limit = 10_000;

    public static readonly QuestGoods None = new([]);

    // Предмет → кто продаёт; первым — кто берёт одни монеты
    private readonly ILookup<uint, (Vendor Vendor, ShopGood Good)> _sellers = vendors
        .SelectMany(v => v.Goods.GroupBy(g => g.Tid).Select(g => (Vendor: v, Good: g.OrderBy(x => x.NeedsMore).First())))
        .OrderBy(x => x.Good.NeedsMore).ToLookup(x => x.Good.Tid);

    /// <summary>Торговцы не прочитаны.</summary>
    public bool Empty => vendors.Count == 0;

    /// <summary>У кого бот купит предмет сам, если заданию его нужно <paramref name="need"/>; пусто — не купит.</summary>
    public IReadOnlyList<Vendor> Sellers(uint tid, int need)
        => _sellers[tid].Where(s => !s.Good.NeedsMore && Price(s.Good) is > 0 and var cost && (long)cost * need < Limit).Select(s => s.Vendor).ToList();

    public bool Buys(uint tid, int need) => Sellers(tid, need).Count > 0;

    /// <summary>
    /// Что и у кого купить одним разговором: торговец, у которого есть больше всего из <paramref name="missing"/> (равные — ближе к
    /// <paramref name="near"/>), и только то, что есть у него; за остальным — следующий поход. null — никого, кроме <paramref name="absent"/>.
    /// </summary>
    public (Vendor Vendor, IReadOnlyList<StoneBuy> Buy, int Coins)? Pick(IReadOnlyList<(uint Tid, int Need, int Lack)> missing, Position near, Func<Vendor, bool> absent)
    {
        var best = missing.SelectMany(m => Sellers(m.Tid, m.Need).Select(v => (Vendor: v, Item: m))).Where(x => !absent(x.Vendor))
            .GroupBy(x => x.Vendor).OrderByDescending(g => g.Count()).ThenBy(g => g.Key.At.HorizontalDistanceTo(near)).FirstOrDefault();
        return best is null ? null
            : (best.Key, best.Select(x => new StoneBuy(x.Item.Tid, x.Item.Lack)).ToList(), best.Sum(x => x.Item.Lack * CostOf(best.Key, x.Item.Tid)));
    }

    /// <summary>Цена предмета у торговца: расчётная или та, что взял сервер, если она больше.</summary>
    public int CostOf(Vendor vendor, uint tid) => Price(vendor.Goods.First(g => g.Tid == tid && !g.NeedsMore))!.Value;

    /// <summary>Бот его уже покупал и видел, сколько взял сервер.</summary>
    public bool Known(uint tid) => paid?.ContainsKey(tid) == true;

    private int? Price(ShopGood good) => good.Cost is { } cost ? paid is not null && paid.TryGetValue(good.Tid, out var real) ? Math.Max(cost, real) : cost : null;

    /// <summary>Совет игроку: «нужно купить «Книга песен» за 10 500 монет, продаёт Торговец (530, 640)»; null — NPC не продают.</summary>
    public string? Advice(uint tid, int lack, string name)
    {
        if (!_sellers.Contains(tid))
            return null;
        var (vendor, good) = _sellers[tid].First();
        var (x, y) = (MapCoords.From(vendor.At).X, MapCoords.From(vendor.At).Y);
        return $"нужно купить {name}{(lack > 1 ? $" ×{lack}" : "")}"
               + (Price(good) is > 0 and var cost ? $" за {StoneSupply.Coins((int)Math.Min(int.MaxValue, (long)cost * lack))} монет{(cost > good.Cost ? $" (сервер берёт за штуку {StoneSupply.Coins(cost)})" : "")}" : "")
               + (good.NeedsMore ? " (и нужен вклад или репутация)" : "") + $", продаёт {vendor.Name ?? $"NPC {vendor.Tid}"} ({x:0}, {y:0})";
    }

    /// <summary>Сколько возьмёт сервер за вещь ценой <paramref name="price"/> в справочнике: +5 %, вверх до 10 монет (от 100) или до 100 (от 1000).</summary>
    public static int Charge(int price)
    {
        var sum = (int)Math.Min(int.MaxValue - 100, price * 1.05 + 0.5);
        var step = sum < 100 ? 1 : sum < 1000 ? 10 : 100;
        return Math.Max(1, (sum + step - 1) / step * step);
    }
}
