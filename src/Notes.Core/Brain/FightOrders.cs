using System.Collections.Generic;
using System.Linq;

namespace Notes.Core.Brain;

/// <summary>
/// Доска заявок на бой (<see cref="FightState.Orders"/>): у каждого просителя своя строка. Чужую не затереть — ставит
/// (<see cref="Ask"/>) и снимает (<see cref="Withdraw"/>) только хозяин. Бой читает доску по важности (<see cref="ByImportance"/>):
/// сначала <see cref="FightRank.Together"/>, потом <see cref="FightRank.Own"/>; при равной — моб, с которым бой уже идёт, затем та,
/// что поставлена раньше. Пустая доска — бой бьёт только напавших. Срока годности у заявок нет: проситель не ходит, пока бой
/// держит ход, и заявка обязана пережить эти снимки.
/// </summary>
public sealed class FightOrders
{
    private readonly List<(FightOrder Order, long Seq)> _items = [];
    private long _seq;

    public bool Any => _items.Count > 0;

    /// <summary>Поставить заявку или заменить прошлую этого хозяина. Тот же моб и важность — место в очереди сохраняется.</summary>
    public void Ask(FightOrder order)
    {
        var at = _items.FindIndex(i => i.Order.Owner == order.Owner);
        if (at < 0)
            _items.Add((order, _seq++));
        else
            _items[at] = (order, _items[at].Order.Wid == order.Wid && _items[at].Order.Rank == order.Rank ? _items[at].Seq : _seq++);
    }

    /// <summary>Снять свою заявку (нет её — ничего).</summary>
    public void Withdraw(IBehavior owner) => _items.RemoveAll(i => i.Order.Owner == owner);

    /// <summary>Своя заявка хозяина; null — не стоит.</summary>
    public FightOrder? Of(IBehavior owner) => _items.FirstOrDefault(i => i.Order.Owner == owner).Order;

    /// <summary>Нет ли чужой заявки важнее, чем <paramref name="rank"/> у <paramref name="owner"/>: нет — его просьба идёт первой.</summary>
    public bool Leads(IBehavior owner, FightRank rank) => _items.All(i => i.Order.Owner == owner || i.Order.Rank <= rank);

    /// <summary>Заявки от самой важной; <paramref name="currentWid"/> — моб, с которым бой уже идёт (при равной важности — он).</summary>
    public IEnumerable<FightOrder> ByImportance(uint currentWid = 0)
        => _items.OrderByDescending(i => i.Order.Rank).ThenBy(i => i.Order.Wid == currentWid && currentWid != 0 ? 0 : 1).ThenBy(i => i.Seq)
            .Select(i => i.Order);

    public void Clear()
    {
        _items.Clear();
        _seq = 0;
    }
}
