using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.World;

namespace Notes.Core.Actions;

/// <summary>
/// Чем и когда кормить пета. Перенос исправленной логики старого бота (Action.FeedPet, 69df3b4):
/// <list type="bullet">
/// <item>отказ ≠ «не ест»: сытость обновляется не сразу, а перезарядку корма прочитать нельзя (перс+0xBF4 всегда 0),
/// поэтому повтор через пару секунд получает отказ сервера;</item>
/// <item>корм, который пет хоть раз съел, никогда не считается несъедобным;</item>
/// <item>«не ест» — только после 2 отказов подряд у корма, который ни разу не был съеден;</item>
/// <item>пауза 30 с после удачного кормления и 10 с после отказа;</item>
/// <item>сменился пет — всё забыть. Ключ пета — клетка: WID меняется при каждом призыве.</item>
/// </list>
/// </summary>
public sealed class PetFeeding(TimeSpan? pauseAfterSuccess = null, TimeSpan? pauseAfterRefusal = null, int refusalsToGiveUp = 2)
{
    private readonly TimeSpan _pauseAfterSuccess = pauseAfterSuccess ?? TimeSpan.FromSeconds(30);
    private readonly TimeSpan _pauseAfterRefusal = pauseAfterRefusal ?? TimeSpan.FromSeconds(10);
    private readonly HashSet<uint> _eaten = [];
    private readonly HashSet<uint> _notEaten = [];
    private readonly Dictionary<uint, int> _refusals = [];
    private DateTime _nextAttempt = DateTime.MinValue;
    private int? _cage;

    /// <summary>Корм, который этот пет не ест (для лога/окна).</summary>
    public IReadOnlyCollection<uint> NotEaten => _notEaten;

    /// <summary>
    /// Корм, которым кормить сейчас, или null (причина в <paramref name="why"/>; пустая — кормить не нужно).
    /// Выбранный (<paramref name="chosen"/> — название, пусто — любой), если он в сумке и пет его ест; иначе — самый малый по
    /// верности из тех, что пет ест или ещё не пробовал, а в <paramref name="why"/> — почему не выбранный.
    /// </summary>
    public InventoryItem? Choose(WorldState world, string chosen, out string why)
    {
        why = "";
        var pet = world.Pet;
        if (pet is not { IsSummoned: true } || pet.InCage(pet.ActiveCage!.Value) is not { IsHungry: true })
            return null;

        Remember(pet.ActiveCage.Value);
        if (world.Host.PetFoodCooldownMs > 0)
        {
            why = $"корм на перезарядке ещё {world.Host.PetFoodCooldownMs / 1000.0:0} с";
            return null;
        }

        if (world.Time < _nextAttempt)
        {
            why = $"пауза после кормления ещё {(_nextAttempt - world.Time).TotalSeconds:0} с";
            return null;
        }

        var edible = world.Inventory
            .Where(i => i.IsPetFood && i.Count > 0 && !_notEaten.Contains(i.Tid))
            .OrderBy(i => i.FoodLoyalty)
            .ToList();
        if (edible.Count == 0)
        {
            why = _notEaten.Count > 0 ? "нет корма, который ест пет" : "нет корма в сумке";
            return null;
        }

        if (chosen.Length == 0)
            return edible[0];
        if (edible.FirstOrDefault(i => IsNamed(i, chosen)) is { } food)
            return food;

        why = world.Inventory.Any(i => i.IsPetFood && i.Count > 0 && IsNamed(i, chosen)) ? $"пет не ест «{chosen}»" : $"корма «{chosen}» нет в сумке";
        return edible[0];
    }

    private static bool IsNamed(InventoryItem item, string name) => string.Equals(item.Name?.Trim(), name, StringComparison.OrdinalIgnoreCase);

    /// <summary>Итог кормления (по <see cref="UseItemAction"/>): съел — стопка уменьшилась, иначе отказ.</summary>
    public string Report(uint tid, bool eaten, DateTime time)
    {
        if (eaten)
        {
            _eaten.Add(tid);
            _refusals.Remove(tid);
            _nextAttempt = time + _pauseAfterSuccess;
            return $"пет съел корм {tid}";
        }

        _nextAttempt = time + _pauseAfterRefusal;
        if (_eaten.Contains(tid))
            return $"корм {tid} сейчас не принят (перезарядка?), позже ещё раз";

        _refusals.TryGetValue(tid, out var refusals);
        _refusals[tid] = ++refusals;
        if (refusals < refusalsToGiveUp)
            return $"корм {tid} не принят, позже ещё раз";

        _notEaten.Add(tid);
        return $"пет не ест корм {tid} — берём другой";
    }

    // У другого пета свой вкус — всё забываем
    private void Remember(int cage)
    {
        var changed = _cage is not null && _cage != cage;
        _cage = cage;
        if (!changed)
            return;

        _eaten.Clear();
        _notEaten.Clear();
        _refusals.Clear();
        _nextAttempt = DateTime.MinValue;
    }
}
