using System;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.Logging;
using Notes.Core.Settings;
using Notes.Core.World;

namespace Notes.Core.Brain;

/// <summary>
/// «Открывать счастливые билеты» (<see cref="LootSettings.OpenTickets"/>): предмет группы <see cref="Group"/> в сумке (карта, билет,
/// мешок, коробка, звезда) — использовать, как правой кнопкой: игра забирает его и даёт случайную награду. По одному; когда на
/// перса не нападают, бой и лут кончились, а тело свободно (копание, каст не обрываем). Подтверждение — стопка уменьшилась.
/// Игра не взяла (мал уровень, нет места под награду) — этот предмет не трогаем 30 с и пишем в лог.
/// </summary>
public sealed class TicketBehavior : IBehavior
{
    /// <summary>Группа лута из профиля (lootGroups) — одна на всех серверах; название хранится в настройках, не переименовывать.</summary>
    public const string Group = "Счастливые билеты";

    // Сразу за удачным — следующий через секунду: клиент успевает обновить сумку
    private static readonly TimeSpan AfterOpen = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan AfterRefusal = TimeSpan.FromSeconds(30);

    private DateTime _next;

    public string Name => "билеты";
    public string? Status { get; private set; }

    public static bool IsTicket(InventoryItem item) => string.Equals(item.Group, Group, StringComparison.OrdinalIgnoreCase) && item.Count > 0;

    public bool Tick(BrainContext c)
    {
        Status = null;
        var w = c.World;
        if (!c.Settings.Loot.OpenTickets || c.Now < _next || c.Fight.Busy || TargetSelector.Aggressor(w) is not null)
            return false;

        var ticket = w.Inventory.Where(IsTicket).OrderBy(i => i.Slot).FirstOrDefault();
        if (ticket is null || c.Runner.BodyBusy(w) is not null)
            return false;

        var action = new UseItemAction(ticket, ItemUse.Ticket);
        if (c.Runner.IsPending(action.Key))
            return false;

        c.Log.Info($"Открываю {Text(ticket)}");
        if (!c.Submit(action))
            return false;

        Status = $"открываю {ticket.Name ?? "билет"}";
        return true;
    }

    public void OnOutcome(BrainContext c, ActionOutcome outcome)
    {
        if (outcome.Action is not UseItemAction { Use: ItemUse.Ticket } open)
            return;

        if (outcome.Status == ActionStatus.Confirmed)
        {
            c.Log.Info($"Открыл «{open.Item.Name ?? $"tid {open.Item.Tid}"}»");
            _next = c.Now + AfterOpen;
            return;
        }

        _next = c.Now + AfterRefusal;
        c.Say($"ticket-refused-{open.Item.Tid}", $"{Text(open.Item)} не открывается ({outcome.Details}) — попробую через 30 с", LogLevel.Warning, 600);
    }

    private static string Text(InventoryItem i) => $"«{i.Name ?? $"tid {i.Tid}"}» ×{i.Count}";

    public void Reset()
    {
        _next = DateTime.MinValue;
        Status = null;
    }
}
