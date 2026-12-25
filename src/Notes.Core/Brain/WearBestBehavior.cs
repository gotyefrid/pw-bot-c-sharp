using System.Collections.Generic;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.Logging;
using Notes.Core.Profiles;
using Notes.Core.World;

namespace Notes.Core.Brain;

/// <summary>Что надеть: вещь из сумки, на какое место, что там было (null — пусто) и почему.</summary>
public sealed record WearPick(InventoryItem Item, int Slot, InventoryItem? Worn, string Why);

/// <summary>
/// «Надеть лучшее» — чистое решение. Оружие, броня и украшения на занятые места из сумки (<see cref="GearCompare.Bag"/>) — только
/// «лучше» надетого по всему, что важно классу, и «надеть можно» (класс, уровень, характеристики); «спорно» и «не сравнить» не трогаем.
/// Оружие — только того же подтипа, что надето (лук на лук: у арбалета другие снаряды, у меча — другие скиллы); места пустое — любое.
/// Ценную надетую вещь меняем тоже только на «лучше» — другого здесь и нет. Кольцо при двух надетых меняет более слабое. Украшение,
/// у которого есть пустое место, — туда и только «своё» по оценке наград (<see cref="QuestRewards.Own"/>). Вещь, которая
/// привязывается при надевании, сам не надевает (решение владельца): пропускает со строкой в лог.
/// </summary>
public static class WearBest
{
    /// <param name="skipped">Сюда — вещи, которые можно надеть, но не надеваем (спорно, не сравнить), с причиной — для лога.</param>
    public static WearPick? Pick(WorldState w, GearCatalog catalog, RewardGearData data, ICollection<(InventoryItem Item, string Why)>? skipped = null)
    {
        if (w.Host.Class is not { } cls)
            return null;
        var offers = GearCompare.Bag(w, catalog);
        const string Binds = "привязывается при надевании — надевайте сами";
        if (skipped is not null)
            foreach (var o in offers.Where(o => o.Gear.BindsOnEquip && o.Better && SameKind(o, catalog)))
                skipped.Add((o.Item!, Binds));
        offers = offers.Where(o => !o.Gear.BindsOnEquip).ToList();
        if (skipped is not null)
            foreach (var o in offers.Where(o => o.CannotWear is null && o.Verdict is GearVerdict.Contested or GearVerdict.Unknown))
                skipped.Add((o.Item!, $"{GearCompare.Word(o.Verdict)}: {o.Why}"));
        if (offers.Where(o => o.Better && SameKind(o, catalog)).OrderByDescending(o => o.Main).FirstOrDefault() is { } best)
            return new WearPick(best.Item!, best.Slot, best.Current, best.Why);

        var wearable = catalog.Wearable ?? catalog.Gear;
        foreach (var item in w.Inventory.OrderBy(i => i.Slot))
        {
            if (wearable(item.Tid) is not { Kind: GearKind.Decoration, EquipSlots: > 0 } gear || GearCompare.CannotWear(gear, w.Host) is not null
                || QuestRewards.Own(gear, cls, data) is not { } why)
                continue;
            // Все места заняты — такое украшение уже сравнили с надетым выше
            for (var slot = 0; slot < 32; slot++)
            {
                if ((gear.EquipSlots & (1u << slot)) == 0 || w.Equipment.Any(e => e.Slot == slot))
                    continue;
                if (!gear.BindsOnEquip)
                    return new WearPick(item, slot, null, $"место пустое, {why}");
                skipped?.Add((item, Binds));
                break;
            }
        }
        return null;
    }

    // Оружие — того же подтипа, что надето (подтип не знаем — не меняем); броня и пустое место — как есть
    private static bool SameKind(GearOffer o, GearCatalog catalog)
        => o.Gear.Kind != GearKind.Weapon || o.Current is not { } worn
           || o.Gear.SubType != 0 && catalog.Gear(worn.Tid)?.SubType == o.Gear.SubType;
}

/// <summary>
/// «Надевать лучшее» (<see cref="Settings.LootSettings.WearBetter"/>): сумка или надетое изменились — что надеть (<see cref="WearBest"/>),
/// одну вещь за раз; вне боя, без напавших и не посреди другого дела (банк, продажа, разговор с NPC). Снятую вещь помечаем
/// (<see cref="GearCatalog.TakenOff"/>): продажа её не тронет. Не наделось — с той же сумкой эту вещь больше не пробуем.
/// </summary>
public sealed class WearBestBehavior : IBehavior
{
    // Сумка и надетое, на которых уже решили: те же — не считаем заново
    private string? _seen;
    // Вещи, которые не надеваем, — про них в лог один раз
    private readonly HashSet<uint> _told = [];
    // Не наделась (tid) — с этой сумкой не пробуем
    private readonly HashSet<uint> _failed = [];
    private WearPick? _wearing;

    public string Name => "надеть лучшее";
    public string? Status { get; private set; }

    public bool Tick(BrainContext c)
    {
        Status = null;
        var w = c.World;
        if (!c.Settings.Loot.WearBetter || c.Catalog?.Invoke() is not { } catalog || c.Runner.IsPending(ActionSlot.Item)
            || c.Aggressor is not null || c.Fight.Busy || c.InMiddle is not null || w.NpcDialogOpen == true || c.Runner.BodyBusy(w) is not null)
            return false;
        var print = Print(w);
        if (print == _seen)
            return false;

        var skipped = new List<(InventoryItem Item, string Why)>();
        // Надетую вещь задание не увидит
        var keep = c.Keep(_ => true);
        var pick = WearBest.Pick(w with { Inventory = w.Inventory.Where(i => !_failed.Contains(i.Tid) && !keep.Contains(i.Tid)).ToList() }, catalog, c.RewardGear, skipped);
        foreach (var (item, why) in skipped.Where(s => _told.Add(s.Item.Tid)))
            c.Log.Info($"Не надеваю «{item.Name ?? $"tid {item.Tid}"}» — {why}");
        if (pick is null)
        {
            _seen = print;
            return false;
        }

        if (c.Send(new EquipItemAction(pick.Item, pick.Slot)) != SubmitStatus.Sent)
            return false;
        _wearing = pick;
        Status = $"надеваю «{pick.Item.Name}»";
        return true;
    }

    public void OnOutcome(BrainContext c, ActionOutcome outcome)
    {
        if (outcome.Action is not EquipItemAction || _wearing is not { } pick)
            return;
        _wearing = null;
        var name = pick.Item.Name ?? $"tid {pick.Item.Tid}";
        if (outcome.Status != ActionStatus.Confirmed)
        {
            c.Log.Warning($"Не надел «{name}» ({outcome.Details}) — больше не пробую");
            _failed.Add(pick.Item.Tid);
            return;
        }
        if (pick.Worn is { } worn && c.Catalog?.Invoke() is { } catalog)
            catalog.TakenOff.Add(worn.Tid);
        c.Log.Info($"Надел «{name}»{(pick.Worn is { } old ? $" вместо «{old.Name}»" : "")}: {pick.Why}");
    }

    // Что лежит и что надето: изменилось — решаем снова
    private static string Print(WorldState w)
        => string.Join(";", w.Inventory.Select(i => $"{i.Slot}:{i.Tid}")) + "|" + string.Join(";", w.Equipment.Select(i => $"{i.Slot}:{i.Tid}:{i.Durability}"))
           + "|" + w.Host.Level;

    public void Reset()
    {
        _seen = null;
        _told.Clear();
        _failed.Clear();
        _wearing = null;
        Status = null;
    }
}
