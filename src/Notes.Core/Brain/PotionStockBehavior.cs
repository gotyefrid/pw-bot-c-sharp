using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.Brain.Follow;
using Notes.Core.Logging;
using Notes.Core.Profiles;
using Notes.Core.Settings;
using Notes.Core.Travel;
using Notes.Core.World;

namespace Notes.Core.Brain;

/// <summary>
/// «Держать в сумке» банки HP и MP (<see cref="PotionSettings.KeepHp"/>, <see cref="PotionSettings.KeepMp"/>; считаются банки, которые
/// перс может пить): меньше — докупить до этого числа у торговца не дальше <see cref="SellBehavior.VendorRange"/> (попутно: задания
/// привели к NPC, рядом торговец; поход и разговор — <see cref="NpcDeal"/>). Осталось меньше десятой части — поход к ближайшему
/// торговцу карты (<see cref="BrainContext.Vendors"/>) автопутём. В группе — между общими шагами (в шаге врозь — сразу): в фактах «занят: иду за
/// банками» (<see cref="BrainContext.Errand"/>), группа его ждёт и новый шаг не начинает. Какую — выбранную для питья, если её продают,
/// иначе («Авто») самую сильную по уровню. Сервер продаёт из сумки (<see cref="Capability.RemoteBuy"/>) — лавкой сумки на месте.
/// Напали — разговор бросает, поход продолжит после боя. Не вышло (нет денег, торговца, не дойти) — в лог и Telegram, снова не раньше
/// <see cref="FailPause"/>. Цену банки не читаем: торговец отказал — просим вдвое меньше (до 1); и 1 не продал (денег или места мало) —
/// запоминаем деньги и свободные ячейки и не идём снова, пока их не стало больше; Telegram — раз на такой отказ.
/// </summary>
public sealed class PotionStockBehavior : IBehavior, IMultiStepBehavior
{
    /// <summary>Что видит группа, пока перс ходит за банками.</summary>
    public const string Errand = "занят: иду за банками";
    private static readonly TimeSpan FailPause = TimeSpan.FromMinutes(10);
    // Лавку сумки открывает ответ сервера, в снимке не видно — ждём столько
    private static readonly TimeSpan OpenWait = TimeSpan.FromSeconds(1);
    // Поход к торговцу — до стольких метров от его места: дальше его видно в снимке, подойдёт сделка
    private const float TripTolerance = 10f;

    private enum Stage { Idle, Opening, Buying, Closing }

    private Stage _stage;
    private DateTime _at;
    private NpcDeal? _deal;
    private IReadOnlyList<(uint Tid, int Index, int Count)> _buying = [];
    private Vendor? _trip;
    private DateTime _retryAt;
    // Сколько просить за раз (торговец отказал — вдвое меньше) и сколько просили в последний раз
    private int _cap = int.MaxValue;
    private int _asked;
    // Не продал и 1: деньги и свободные ячейки тогда; пока не выросли — не идём; сказали ли в Telegram
    private (int Money, int Free)? _broke;
    private bool _told;
    // Банки, нужные заданиям очереди: в «держать» не входят
    private static readonly TimeSpan ReserveEvery = TimeSpan.FromSeconds(3);
    private DateTime _reserveAt;
    private IReadOnlyDictionary<uint, int>? _reserve;

    public string Name => "банки";
    public string? InMiddle => _stage != Stage.Idle || _deal is not null ? "покупаю банки" : null;
    public string? Status { get; private set; }

    /// <summary>Чего не хватает: вид банки, сколько докупить, срочно ли (меньше десятой части).</summary>
    public readonly record struct Need(PotionKind Kind, int Count, bool Urgent);

    /// <summary>Сколько банок этого вида в сумке перс может пить (по уровню).</summary>
    /// <param name="reserve">Сколько каких нужно заданиям: их не считаем.</param>
    public static int Have(WorldState w, PotionKind kind, IReadOnlyDictionary<uint, int>? reserve = null)
        => w.Inventory.Where(i => PotionPolicy.Fits(i, kind) && i.Potion!.RequiredLevel <= w.Host.Level).GroupBy(i => i.Tid)
            .Sum(g => Math.Max(0, g.Sum(i => i.Count) - (reserve is not null && reserve.TryGetValue(g.Key, out var need) ? need : 0)));

    /// <summary>Чего не хватает до «держать»; банки этого вида не пьём или «держать» 0 — не покупаем.</summary>
    public static IReadOnlyList<Need> Needs(WorldState w, PotionSettings p, IReadOnlyDictionary<uint, int>? reserve = null)
    {
        var needs = new List<Need>();
        foreach (var (kind, use, keep) in new[] { (PotionKind.Hp, p.UseHp, p.KeepHp), (PotionKind.Mp, p.UseMp, p.KeepMp) })
        {
            var have = Have(w, kind, reserve);
            if (use && keep > 0 && have < keep)
                needs.Add(new Need(kind, keep - have, have * 10 < keep));
        }
        return needs;
    }

    /// <summary>Какую банку купить из <paramref name="goods"/>: выбранную (<paramref name="chosen"/>), если продают, иначе самую сильную по уровню.</summary>
    public static ShopGood? Pick(IEnumerable<ShopGood> goods, PotionKind kind, string chosen, int level)
    {
        var fit = goods.Where(g => g.Potion is { } p && Amount(p, kind) > 0 && p.RequiredLevel <= level).ToList();
        return fit.FirstOrDefault(g => chosen.Length > 0 && string.Equals(g.Name?.Trim(), chosen, StringComparison.OrdinalIgnoreCase))
            ?? fit.OrderByDescending(g => Amount(g.Potion!, kind)).FirstOrDefault();
    }

    public bool Tick(BrainContext c)
    {
        Status = null;
        var w = c.World;
        var attacked = c.Aggressor is not null;

        if (_deal is not null)
            return attacked ? Drop(c) : Deal(c);
        if (_stage != Stage.Idle)
            return Bag(c, attacked);

        // Запас заданий — раз в ReserveEvery и только когда журнал уже в снимке: ради банок его не читаем
        if (c.Now - _reserveAt >= ReserveEvery)
            (_reserveAt, _reserve) = (c.Now, w.Quests is null ? null : c.Reserve(i => i.Potion is not null));
        var needs = Needs(w, c.Settings.Potions, _reserve);
        if (needs.Count == 0 || c.Now < _retryAt)
        {
            Done(c);
            return false;
        }
        // Окно мастера и портал по дороге к торговцу — часть нашего же похода, а не чужое дело
        if (attacked || c.Fight.Busy || !(_trip is not null && c.Teleport.Riding(c)) && (w.NpcDialogOpen == true || c.InMiddle is not null))
            return false;
        if (_broke is { } broke)
        {
            if ((w.Host.Money ?? 0) <= broke.Money && Free(w) <= broke.Free)
            {
                Done(c);
                return false;
            }
            (_broke, _cap) = (null, int.MaxValue);
        }

        if (w.Host.Money is 0)
            return Failed(c, "нет денег");

        // Попутно: торговец с нашими банками рядом
        foreach (var vendor in w.Npcs.Where(n => n.Kind == NpcKind.Npc && n.Shop is not null && n.Offset.Direct <= SellBehavior.VendorRange)
                     .OrderBy(n => n.Offset.Direct))
            if (Lines(c, vendor.Shop!, needs) is { Count: > 0 } lines)
                return Buy(c, vendor, lines);

        var vendors = c.Vendors?.Invoke(w) ?? [];
        if (c.Runner.Capabilities.Has(Capability.RemoteBuy)
            && vendors.Select(v => Lines(c, v.Goods, needs)).FirstOrDefault(l => l.Count > 0) is { } bag)
            return OpenBag(c, bag);

        // Срочно: к ближайшему торговцу карты; в группе — когда общий шаг кончится (до того группа знает, что мы уйдём)
        var urgent = needs.Where(n => n.Urgent).ToList();
        if (urgent.Count == 0)
        {
            Done(c);
            return false;
        }
        // Сначала сказать группе (её табло увидит на этом ходу), уходить — со следующего, если общего шага нет
        if (c.Errand is null || c.InTeamStep)
        {
            if (c.InTeamStep)
                c.Say("potions-wait", $"Банок мало ({Text(w, urgent)}) — пойду к торговцу, когда группа закончит шаг", LogLevel.Info, 600);
            c.Errand = Errand;
            return false;
        }
        var here = w.Host.Position;
        _trip ??= vendors.Where(v => Lines(c, v.Goods, urgent).Count > 0).OrderBy(v => v.At.HorizontalDistanceTo(here)).FirstOrDefault()
            is { } found ? Start(c, found, urgent) : null;
        if (_trip is not { } trip)
            return Failed(c, "не знаю торговца с подходящими банками");
        if (trip.At.HorizontalDistanceTo(here) <= TripTolerance)
            return Failed(c, $"торговца {trip.Name} нет на месте");
        Status = $"банки: иду к торговцу {trip.Name}";
        return DriveWalk.To(c, trip.At, new DriveOptions { Tolerance = TripTolerance, What = $"торговцу {trip.Name}" });
    }

    private Vendor Start(BrainContext c, Vendor vendor, IReadOnlyList<Need> urgent)
    {
        c.Log.Info($"Банок мало ({Text(c.World, urgent)}) — иду к торговцу {vendor.Name} ({vendor.At.HorizontalDistanceTo(c.World.Host.Position):0} м)");
        return vendor;
    }

    // Строки покупки у торговца с этими товарами: по банке на каждый вид, которого не хватает (не больше, чем просим за раз)
    private List<(uint Tid, int Index, int Count)> Lines(BrainContext c, IReadOnlyList<ShopGood> goods, IEnumerable<Need> needs)
    {
        var p = c.Settings.Potions;
        var lines = new List<(uint Tid, int Index, int Count)>();
        foreach (var need in needs)
            if (Pick(goods, need.Kind, need.Kind == PotionKind.Hp ? p.HpPotion : p.MpPotion, c.World.Host.Level) is { } good
                && lines.All(l => l.Tid != good.Tid))
                lines.Add((good.Tid, good.Index, Math.Min(need.Count, _cap)));
        return lines;
    }

    private bool Buy(BrainContext c, NpcInfo vendor, List<(uint Tid, int Index, int Count)> lines)
    {
        var had = lines.ToDictionary(l => l.Tid, l => Count(c.World, l.Tid));
        var text = Text(lines, vendor.Shop!);
        // shortcut: цену банки не читаем (её место в записи не сверено) — просим всё, отказал — вдвое меньше (Refused); прочитать цену — просить по деньгам
        _asked = lines.Max(l => l.Count);
        _deal = new NpcDeal(vendor.Tid, 0, $"купить банки у {vendor.Name}", () => new NpcBuyAction(lines, text),
            w => had.All(h => Count(w, h.Key) > h.Value), $"Купил у торговца {vendor.Name}: {text}", "продал банки", tries: 1);
        c.Log.Info($"Иду купить банки у торговца {vendor.Name} ({vendor.Offset.Direct:0} м): {text}");
        return Deal(c);
    }

    private bool Deal(BrainContext c)
    {
        switch (_deal!.Tick(c))
        {
            case DealStep.Done:
                // Купили — дальше снова просим сколько нужно (отказ опять урежет)
                (_deal, _told, _cap) = (null, false, int.MaxValue);
                Done(c);
                return true;
            case DealStep.Failed:
                var (why, refused) = (_deal.Failed ?? "не вышло", _deal.Refusals > 0);
                _deal = null;
                return refused ? Refused(c, why) : Failed(c, why);
            default:
                Status = $"банки: {_deal.What}";
                return true;
        }
    }

    private bool OpenBag(BrainContext c, IReadOnlyList<(uint Tid, int Index, int Count)> lines)
    {
        if (c.Runner.BodyBusy(c.World) is not null || c.Send(new OpenShopAction()) != SubmitStatus.Sent)
            return false;
        (_stage, _at, _buying, _asked) = (Stage.Opening, c.Now, lines, lines.Max(l => l.Count));
        c.Log.Info($"Покупаю банки из сумки: {string.Join(", ", lines.Select(l => $"{l.Count}×{l.Tid}"))}");
        Status = "банки: открываю лавку";
        return true;
    }

    // Покупка лавкой сумки: открыть → подождать окно → купить → закрыть
    private bool Bag(BrainContext c, bool attacked)
    {
        if (c.Runner.IsPending(ActionSlot.Bank))
        {
            Status = "банки: жду";
            return true;
        }
        if (attacked && _stage == Stage.Opening)
            _stage = Stage.Closing;
        switch (_stage)
        {
            case Stage.Opening:
                Status = "банки: открываю лавку";
                if (c.Now - _at < OpenWait)
                    return true;
                _stage = c.Send(new NpcBuyAction(_buying)) == SubmitStatus.Sent ? Stage.Buying : Stage.Closing;
                return true;
            case Stage.Buying:
                // Итог придёт в OnOutcome (он же ставит Closing)
                Status = "банки: покупаю";
                return true;
            default:
                if (c.Runner.BodyBusy(c.World) is not null || c.Send(new ShopDialogCloseAction()) != SubmitStatus.Sent)
                    return true;
                _stage = Stage.Idle;
                return true;
        }
    }

    public void OnOutcome(BrainContext c, ActionOutcome outcome)
    {
        if (outcome.Action is NpcBuyAction && _stage == Stage.Buying)
        {
            if (outcome.Status == ActionStatus.Confirmed)
                c.Log.Info("Купил банки из сумки");
            else
                Refused(c, $"лавка сумки не продала ({outcome.Details})");
            _stage = Stage.Closing;
        }
        // Водитель не довёл до торговца
        if (c.Flight.GaveUp(outcome) is { } drive && _trip is { } trip && drive.Goal == trip.At)
            Failed(c, $"не дойти до торговца {trip.Name} ({outcome.Details})");
    }

    // Напали: разговор бросаем, окно закрываем; купим, когда бой кончится
    private bool Drop(BrainContext c)
    {
        c.Log.Info("Напали — покупку банок бросаю");
        DriveWalk.Forget(c);
        if (c.World.NpcDialogOpen == true)
            c.Send(new NpcDialogCloseAction());
        _deal = null;
        return false;
    }

    // Не продал: просим вдвое меньше; не продал и 1 — денег или места мало: ждём, пока их станет больше
    private bool Refused(BrainContext c, string why)
    {
        if (_asked > 1)
        {
            _cap = Math.Max(1, _asked / 2);
            c.Log.Info($"{why} — попробую купить меньше: {_cap} шт.");
            return false;
        }
        var w = c.World;
        _broke = (w.Host.Money ?? 0, Free(w));
        if (_told)
        {
            c.Log.Warning($"Банки купить не вышло: {why} — снова, когда станет больше денег или места в сумке");
            _retryAt = c.Now + FailPause;
            Done(c);
            return false;
        }
        _told = true;
        return Failed(c, $"{why} — не хватает денег или места в сумке; снова — когда их станет больше");
    }

    // Не вышло: в лог и Telegram, снова не раньше FailPause; группа больше не ждёт
    private bool Failed(BrainContext c, string why)
    {
        c.Alarm("potions", $"Банки купить не вышло: {why}");
        _retryAt = c.Now + FailPause;
        Done(c);
        return false;
    }

    // Купили или больше не нужно: поход кончен, группа нас не ждёт
    private void Done(BrainContext c)
    {
        _trip = null;
        c.Errand = null;
    }

    private static int Free(WorldState w) => Math.Max(0, w.InventorySlots - w.Inventory.Count);

    private static int Count(WorldState w, uint tid) => w.Inventory.Where(i => i.Tid == tid).Sum(i => i.Count);

    private static int Amount(PotionInfo p, PotionKind kind) => kind == PotionKind.Hp ? p.Hp : p.Mp;

    private static string Text(WorldState w, IEnumerable<Need> needs)
        => string.Join(", ", needs.Select(n => $"{n.Kind}: {Have(w, n.Kind)}"));

    private static string Text(IEnumerable<(uint Tid, int Index, int Count)> lines, IReadOnlyList<ShopGood> goods)
        => string.Join(", ", lines.Select(l => $"«{goods.FirstOrDefault(g => g.Tid == l.Tid)?.Name ?? $"tid {l.Tid}"}» ×{l.Count}"));

    public void Reset()
    {
        (_stage, _deal, _buying, _trip, _retryAt) = (Stage.Idle, null, [], null, DateTime.MinValue);
        (_cap, _asked, _broke, _told) = (int.MaxValue, 0, null, false);
        Status = null;
    }
}
