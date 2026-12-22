using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.Brain.Follow;
using Notes.Core.Brain.Quests;
using Notes.Core.Logging;
using Notes.Core.Profiles;
using Notes.Core.Settings;
using Notes.Core.World;

namespace Notes.Core.Brain;

/// <summary>
/// «Продавать» (<see cref="LootSettings.SellNames"/>): когда в сумке меньше <see cref="StashBehavior.FreeSlotsLow"/> свободных ячеек
/// (или меньше, чем просят задания под награду, — <see cref="BrainContext.RoomWanted"/>) — продать то, что выбрано (название или
/// группа). Сначала банк: выбранное «Убирать в банк» не продаётся. Никогда не продаёт ценное (цвет, свойства, ячейки, создатель),
/// снятое ботом при замене, оружие и броню, которые не хуже надетого или не сравнить, украшения, банки, корм и предметы, нужные
/// взятым заданиям, — см. <see cref="Why"/>.
/// Где: сервер умеет продавать из сумки (<see cref="Capability.RemoteSell"/>) — лавкой сумки на месте; нет — у торговца не дальше
/// <see cref="VendorRange"/> (поход и разговор — <see cref="NpcDeal"/>); торговца рядом нет — ждёт, пока задания приведут к нему.
/// Напали — бросает (окно закроет), не вышло — с той же сумкой не пробует <see cref="FailPause"/>.
/// </summary>
public sealed class SellBehavior : IBehavior, IMultiStepBehavior
{
    /// <summary>Торговец не дальше стольких метров — идём к нему продать.</summary>
    public const float VendorRange = 60f;
    // Лавку сумки открывает ответ сервера, в снимке не видно — ждём столько
    private static readonly TimeSpan OpenWait = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan FailPause = TimeSpan.FromMinutes(2);

    private enum Stage { Idle, Opening, Selling, Closing }

    private Stage _stage;
    private DateTime _at;
    private NpcDeal? _deal;
    private IReadOnlyList<InventoryItem> _selling = [];
    private DateTime _retryAt;
    private string? _gaveUpOn;

    public string Name => "продажа";
    public string? InMiddle => _stage != Stage.Idle || _deal is not null ? "продаю" : null;
    public string? Status { get; private set; }

    /// <summary>
    /// Почему предмет сумки не продаём; null — можно (если он в списке «Продавать», <see cref="LootFilter.Sells"/>). Ценное и снятое
    /// ботом — <see cref="GearCompare.Keep"/>; оружие и броня — только хуже надетого или такие же; украшения сравнить не умеем.
    /// </summary>
    public static string? Why(InventoryItem item, WorldState w, GearCatalog catalog)
    {
        // Нужно взятому заданию (сдать или принести) — даже если в списке
        if (w.Quests?.FirstOrDefault(q => q.Items.Any(i => i.Tid == item.Tid) || q.Monsters.Any(m => m.DropItem == item.Tid)) is { } quest)
            return $"нужно для задания «{quest.Name}»";
        if (GearCompare.Keep(item, catalog) is { } keep)
            return keep;
        if (catalog.Gear(item.Tid) is { } gear)
        {
            var offer = GearCompare.Judge(new ShopGood(0, null, item.Slot, item.Slot, item.Tid, item.Name) { Gear = gear }, gear, item, w, catalog);
            return offer.Verdict is GearVerdict.Worse or GearVerdict.Same ? null : $"не хуже надетого ({offer.Why})";
        }
        return item.Wearable ? "надевается — с надетым не сравнить" : null;
    }

    /// <summary>Что продать сейчас: в списке «Продавать», продаётся за деньги (цена известна) и не бережём (<see cref="Why"/>).</summary>
    /// <param name="keep">Что не продавать никогда (камни включённых подготовленных квестов).</param>
    public static IReadOnlyList<InventoryItem> Junk(WorldState w, LootSettings loot, GearCatalog catalog, IReadOnlyCollection<uint>? keep = null)
        // shortcut: цена 0 — «не знаем» (PW Classic её не читает) или «даром»: такое не продаём; научить Classic — читать цену
        => w.Inventory.Where(i => i.Price > 0 && LootFilter.Sells(loot, i, keep) && Why(i, w, catalog) is null).OrderBy(i => i.Slot).ToList();

    public bool Tick(BrainContext c)
    {
        Status = null;
        var w = c.World;
        var attacked = c.Aggressor is not null;

        if (_deal is not null)
            return attacked ? Drop(c) : Deal(c);

        if (_stage != Stage.Idle)
        {
            if (c.Runner.IsPending(ActionSlot.Bank))
            {
                Status = "продажа: жду";
                return true;
            }
            if (attacked && _stage != Stage.Closing)
                return Drop(c);
            return Bag(c);
        }

        if (c.Catalog?.Invoke() is not { } catalog || c.Now < _retryAt || !Short(c) || attacked || c.Fight.Busy || w.NpcDialogOpen == true
            || c.InMiddle is not null || _gaveUpOn == BagPrint(w))
            return false;
        var junk = Junk(w, c.Settings.Loot, catalog, PreparedQuests.Kept(c.Settings.Quests));
        if (junk.Count == 0)
            return false;

        if (c.Runner.Capabilities.Has(Capability.RemoteSell))
        {
            if (c.Runner.BodyBusy(w) is { } busy)
            {
                Status = $"продажа: жду, пока освободится ({busy})";
                return true;
            }
            if (c.Send(new OpenShopAction()) != SubmitStatus.Sent)
                return false;
            (_stage, _at, _selling) = (Stage.Opening, c.Now, junk);
            c.Log.Info($"Продаю из сумки: {Text(junk)}");
            Status = "продажа: открываю лавку";
            return true;
        }

        var vendor = w.Npcs.Where(n => n.Kind == NpcKind.Npc && n.Shop is not null && n.Offset.Direct <= VendorRange)
            .OrderBy(n => n.Offset.Direct).FirstOrDefault();
        if (vendor is null)
        {
            c.Say("sell-no-vendor", $"Сумка почти полна, продать нечем: торговца ближе {VendorRange:0} м нет — продам, когда буду рядом", LogLevel.Info, 600);
            return false;
        }

        _selling = junk;
        _deal = new NpcDeal(vendor.Tid, 0, $"продать торговцу {vendor.Name}",
            () => new NpcSellAction(Lines(c.World, _selling), i => Why(i, c.World, catalog)), Sold,
            $"Продал торговцу {vendor.Name}: {Text(junk)}", "купил вещи");
        c.Log.Info($"Иду продать торговцу {vendor.Name} ({vendor.Offset.Direct:0} м): {Text(junk)}");
        return Deal(c);
    }

    // Сумки мало: свободных меньше порога банка или меньше, чем просят задания; размер сумки не знаем — нет
    private static bool Short(BrainContext c)
    {
        var w = c.World;
        return w.InventorySlots > 0 && w.InventorySlots - w.Inventory.Count < Math.Max(StashBehavior.FreeSlotsLow, c.RoomWanted);
    }

    private bool Deal(BrainContext c)
    {
        switch (_deal!.Tick(c))
        {
            case DealStep.Done:
                _deal = null;
                return true;
            case DealStep.Failed:
                Failed(c, _deal.Failed ?? "не вышло");
                _deal = null;
                return false;
            default:
                Status = $"продажа: {_deal.What}";
                return true;
        }
    }

    // Продажа лавкой сумки: открыть → подождать окно → продать → закрыть
    private bool Bag(BrainContext c)
    {
        switch (_stage)
        {
            case Stage.Opening:
                Status = "продажа: открываю лавку";
                if (c.Now - _at < OpenWait)
                    return true;
                var lines = Lines(c.World, _selling);
                if (lines.Count == 0 || c.Send(new NpcSellAction(lines, i => c.Catalog?.Invoke() is { } catalog ? Why(i, c.World, catalog) : "нет справочника вещей"))
                    != SubmitStatus.Sent)
                {
                    _stage = Stage.Closing;
                    return true;
                }
                _stage = Stage.Selling;
                return true;
            case Stage.Selling:
                // Итог пришёл в OnOutcome (он же ставит Closing)
                Status = "продажа: продаю";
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
        if (outcome.Action is not NpcSellAction || _stage != Stage.Selling)
            return;
        if (outcome.Status == ActionStatus.Confirmed)
            c.Log.Info($"Продал из сумки: {Text(_selling)}");
        else
            Failed(c, $"лавка сумки не купила ({outcome.Details})");
        _stage = Stage.Closing;
    }

    // Напали: бросаем, окно (лавки или NPC) закрываем, продадим, когда опять станет мало места
    private bool Drop(BrainContext c)
    {
        c.Log.Info("Напали — продажу бросаю");
        foreach (var walking in c.Mine.Where(a => a is MoveAction or DriveAction).ToList())
            c.Forget(walking);
        if (_deal is not null && c.World.NpcDialogOpen == true)
            c.Send(new NpcDialogCloseAction());
        _deal = null;
        _stage = _stage == Stage.Idle ? Stage.Idle : Stage.Closing;
        return false;
    }

    // Не вышло: с той же сумкой не пробуем, другая — не раньше FailPause
    private void Failed(BrainContext c, string why)
    {
        c.Say("sell-failed", $"Продать не вышло: {why}", LogLevel.Warning, 600);
        _gaveUpOn = BagPrint(c.World);
        _retryAt = c.Now + FailPause;
    }

    // Проданное ушло из сумки: в тех ячейках их больше нет
    private bool Sold(WorldState w) => !_selling.Any(s => w.Inventory.Any(i => i.Slot == s.Slot && i.Tid == s.Tid));

    // Строки пакета — что из задуманного ещё лежит в сумке, всё количество
    private static IReadOnlyList<(InventoryItem Item, int Count)> Lines(WorldState w, IReadOnlyList<InventoryItem> selling)
        => selling.Select(s => w.Inventory.FirstOrDefault(i => i.Slot == s.Slot && i.Tid == s.Tid)).OfType<InventoryItem>()
            .Select(i => (i, i.Count)).ToList();

    private static string BagPrint(WorldState w) => string.Join(";", w.Inventory.Select(i => $"{i.Slot}:{i.Tid}:{i.Count}"));

    private static string Text(IEnumerable<InventoryItem> items) => string.Join(", ", items.Select(i => $"«{i.Name ?? $"tid {i.Tid}"}» ×{i.Count}"));

    public void Reset()
    {
        _stage = Stage.Idle;
        _deal = null;
        _selling = [];
        _retryAt = DateTime.MinValue;
        _gaveUpOn = null;
        Status = null;
    }
}
