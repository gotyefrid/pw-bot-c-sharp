using System.Collections.Generic;
using System.Linq;

namespace Notes.Core.World;

/// <summary>Перенос части стопки на стопку того же предмета в сумке: откуда, куда и сколько штук.</summary>
public sealed record StackMerge(InventoryItem From, InventoryItem To, int Count);

/// <summary>
/// Стопки в сумке, которые можно слить: один и тот же предмет (tid) в разных ячейках, и хотя бы одна стопка неполная.
/// Предметы без стопок (максимум 1) и с неизвестным максимумом (0) не трогаем.
/// </summary>
public static class BagStacks
{
    /// <summary>
    /// Следующий перенос: в самую полную из неполных стопок — из самой маленькой другой стопки этого предмета, сколько влезет.
    /// Так стопки сливаются за наименьшее число переносов, а маленькие уходят первыми и освобождают ячейки. null — сливать нечего.
    /// </summary>
    public static StackMerge? Next(IEnumerable<InventoryItem> bag)
    {
        foreach (var group in bag.Where(i => i.MaxCount > 1 && i.Count > 0).GroupBy(i => i.Tid).OrderBy(g => g.Min(i => i.Slot)))
        {
            var items = group.ToList();
            var to = items.Where(i => i.Count < i.MaxCount).OrderByDescending(i => i.Count).ThenBy(i => i.Slot).FirstOrDefault();
            if (to is null)
                continue;

            var from = items.Where(i => i.Slot != to.Slot).OrderBy(i => i.Count).ThenByDescending(i => i.Slot).FirstOrDefault();
            if (from is not null)
                return new StackMerge(from, to, System.Math.Min(from.Count, to.MaxCount - to.Count));
        }

        return null;
    }

    /// <summary>
    /// Все переносы до конца, как если бы каждый удался (план для показа без действий): стопки по каждому предмету сливаются,
    /// пока в нём остаётся больше одной неполной.
    /// </summary>
    public static IReadOnlyList<StackMerge> Plan(IEnumerable<InventoryItem> bag)
    {
        var items = bag.ToList();
        var plan = new List<StackMerge>();
        while (Next(items) is { } merge && plan.Count < 100)
        {
            plan.Add(merge);
            items.Remove(merge.From);
            items.Remove(merge.To);
            items.Add(merge.To with { Count = merge.To.Count + merge.Count });
            if (merge.From.Count > merge.Count)
                items.Add(merge.From with { Count = merge.From.Count - merge.Count });
        }

        return plan;
    }
}
