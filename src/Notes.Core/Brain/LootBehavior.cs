using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.Logging;
using Notes.Core.Settings;
using Notes.Core.Travel;
using Notes.Core.World;

namespace Notes.Core.Brain;

/// <summary>
/// Лут после убийства (<see cref="FightPhase.Looting"/>): до N раз подобрать ближайший разрешённый фильтром предмет в радиусе
/// от места смерти: водитель подводит на дальность подбора (<see cref="DriveWalk"/>), потом подбор, пауза 0.7–1.3 с. Кончился — ход отдаём (первым решает копание ресурсов).
/// Стоит сразу за боем: моб умер — лут начинается на том же снимке; напали во время лута — бой бросает лут сам.
/// Лут, до которого не дошло (во время лута напал следующий моб — бой бросил лут), не теряется: бой копит места смертей
/// (<see cref="FightState.LootSpots"/>), и на луте смотрим радиус вокруг каждого — у каждого свои N подборов. Список мест
/// очищается, только когда лут кончился сам (всё подобрано, подборы или время вышли), а не брошен боем; место, не облутанное
/// дольше <see cref="RememberFor"/>, тоже забываем.
/// </summary>
public sealed class LootBehavior : IBehavior
{
    /// <summary>Место смерти, где лут не собран, дольше этого не ждёт.</summary>
    public static readonly TimeSpan RememberFor = TimeSpan.FromMinutes(10);

    // Срок лута — на каждое место, но всего не дольше MaxLootLimit
    private static readonly TimeSpan LootLimit = TimeSpan.FromSeconds(40);
    private static readonly TimeSpan MaxLootLimit = TimeSpan.FromMinutes(2);
    // Лут ложится на землю чуть позже, чем моб помечен мёртвым (замер: 0–0,1 с), а смерть бой видит на том же снимке, что и
    // лут: пусто на первом снимке — ещё не «ничего не упало». Ждём ещё снимок-другой, потом уже идём дальше
    private static readonly TimeSpan DropWait = TimeSpan.FromSeconds(0.5);
    // Предметы не поднимаются (сумка полна, а мы этого не видим) — сколько неудач подряд терпим и на сколько бросаем
    // Ближе этого к предмету обход препятствий не нужен — подбираем с места. 3 м — начальная прикидка, проверить в игре

    private const int ItemFailuresToPause = 2;
    private static readonly TimeSpan ItemPause = TimeSpan.FromMinutes(3);
    // Неудачи «подряд» — только если между ними не дольше этого: старая неудача (часы назад) о сумке сейчас ничего не говорит
    private static readonly TimeSpan ItemFailureMemory = TimeSpan.FromMinutes(2);

    private readonly HashSet<uint> _skipped = [];
    // На какое место списан подбор, что идёт сейчас (отменили — вернуть)
    private LootSpot? _picking;

    private int _kill;
    private DateTime _started;
    private int _attempts;
    private DateTime _nextPickup;
    private int _itemFailures;
    private DateTime _lastItemFailure = DateTime.MinValue;
    private DateTime _onlyMoneyUntil = DateTime.MinValue;

    public string Name => "лут";
    public string? Status { get; private set; }

    public bool Tick(BrainContext c)
    {
        var fight = c.Fight;
        if (fight.Phase != FightPhase.Looting)
            return false;

        // Новое убийство — лут с нуля (лут ищем вокруг мест смерти, а к ним не ходим: подбор сам подводит)
        var spots = fight.LootSpots;
        if (_kill != fight.Kill)
        {
            _kill = fight.Kill;
            _started = c.Now;
            _attempts = 0;
            _skipped.Clear();
            _nextPickup = DateTime.MinValue;
            spots.RemoveAll(p => c.Now - p.Time > RememberFor);
        }

        var w = c.World;
        var loot = c.Settings.Loot;
        if (!loot.Enabled)
            return Done(c);

        var limit = TimeSpan.FromTicks(LootLimit.Ticks * Math.Max(1, spots.Count));
        if (c.Now - _started > (limit < MaxLootLimit ? limit : MaxLootLimit))
        {
            c.Log.Warning("Лут занял слишком долго — дальше");
            return Done(c);
        }

        // Подбор занимает тело: ждём прошлый подбор, бег, каст (скилл, заказанный ещё по живому, кастуется после смерти;
        // клиент 1.4.6 при касте молча отбрасывает подбор). Ждём здесь, а не отправляем «в занято», — иначе считали бы попытки.
        // Свой подход к предмету не ждём: его ведёт и бросает _walk
        if (!_walk.Active && c.Runner.BodyBusy(w) is { } busy)
        {
            Status = $"лут: жду — {busy}";
            return true;
        }

        // У каждого места свои подборы: вышли везде — лут кончен
        var open = spots.Where(s => s.Picks < loot.Attempts).ToList();
        if (open.Count == 0)
        {
            c.Log.Info($"Лут: {_attempts} из {loot.Attempts * spots.Count}{Places(spots)}");
            return Done(c);
        }

        if (c.Now < _nextPickup)
        {
            Status = "лут: пауза";
            return true;
        }

        // Убрали вещи в банк после начала паузы — место в сумке есть, предметы снова берём
        if (_onlyMoneyUntil > c.Now && c.StashedAt is { } stashed && stashed > _onlyMoneyUntil - ItemPause)
        {
            _onlyMoneyUntil = DateTime.MinValue;
            c.Log.Info("Убрал вещи в банк — снова подбираю предметы");
        }
        var onlyMoney = c.Now < _onlyMoneyUntil;
        if (w.BagFull)
            c.Say("bag-full", "Сумка полна — подбираю только монеты и то, что ляжет в начатые стопки", LogLevel.Warning, 300);

        var item = w.GroundItems
            .Where(i => SpotOf(open, i, loot.Radius) is not null && !_skipped.Contains(i.Id) && LootFilter.Allows(loot, i))
            .Where(i => w.FitsInBag(i) && (!onlyMoney || i.Kind == GroundItemKind.Money))
            .OrderBy(i => i.Offset.Direct)
            .FirstOrDefault();
        if (item is null)
        {
            if (_attempts == 0 && c.Now - _started < DropWait)
            {
                Status = "лут: жду, пока упадёт";
                return true;
            }

            if (_attempts > 0)
                c.Log.Info($"Лут: подобрано {_attempts}, больше нечего{Places(spots)}");
            return Done(c);
        }

        // Сначала подходим водителем на дальность подбора, потом подбор
        if (_walk.Approach(c, item.Position, item.Name, Reach.Pickup) == DriveStatus.Walking)
        {
            Status = $"лут: иду к {item.Name}";
            return true;
        }

        _attempts++;
        _picking = SpotOf(open, item, loot.Radius)!;
        _picking.Picks++;
        Status = $"лут: {item.Name} ({_attempts}/{loot.Attempts * spots.Count})";
        return c.Submit(new PickupAction(item));
    }

    public void OnOutcome(BrainContext c, ActionOutcome outcome)
    {
        _walk.OnOutcome(c, outcome);
        if (outcome.Action is not PickupAction pickup)
            return;

        // Подбор отменило более важное (лечение пета) — не неудача: попытку возвращаем, предмет поднимем следом
        if (outcome.Status == ActionStatus.Cancelled)
        {
            _attempts = Math.Max(0, _attempts - 1);
            if (_picking is { } spot)
                spot.Picks = Math.Max(0, spot.Picks - 1);
            return;
        }

        if (outcome.Status != ActionStatus.Confirmed)
            _skipped.Add(pickup.Item.Id);

        // Монеты идут в кошелёк — по ним о сумке не судим
        if (pickup.Item.Kind != GroundItemKind.Money && outcome.Status != ActionStatus.Failed)
        {
            if (outcome.Status == ActionStatus.Confirmed || c.Now - _lastItemFailure > ItemFailureMemory)
                _itemFailures = 0;
            if (outcome.Status != ActionStatus.Confirmed)
            {
                _itemFailures++;
                _lastItemFailure = c.Now;
            }
            if (_itemFailures >= ItemFailuresToPause)
            {
                _itemFailures = 0;
                _onlyMoneyUntil = c.Now + ItemPause;
                c.Log.Warning($"Предметы {ItemFailuresToPause} раза подряд не поднялись (сумка полна?) — {ItemPause.TotalMinutes:0} мин подбираю только монеты");
            }
        }
        _nextPickup = c.Now + TimeSpan.FromMilliseconds(c.Random.Next(700, 1300));
    }

    // Ближайшее к предмету место, в радиус которого он попадает; null — ни в одно
    private static LootSpot? SpotOf(IEnumerable<LootSpot> spots, GroundItem item, float radius)
        => spots.Where(s => item.Position.HorizontalDistanceTo(s.At) <= radius)
            .OrderBy(s => item.Position.HorizontalDistanceTo(s.At))
            .FirstOrDefault();

    private static string Places(List<LootSpot> spots) => spots.Count > 1 ? $" (мест смерти: {spots.Count})" : "";

    // Лут кончился сам (не брошен боем): места облутаны — забываем. Цель не выбираем сразу — ход отдаём, на следующем шаге
    // первым решает копание ресурсов
    private bool Done(BrainContext c)
    {
        c.Fight.LootSpots.Clear();
        _picking = null;
        c.Fight.Abort();
        return false;
    }

    private readonly DriveWalk _walk = new();

    public void Reset()
    {
        _walk.Reset();
        _skipped.Clear();
        _picking = null;
        _itemFailures = 0;
        _lastItemFailure = DateTime.MinValue;
        _onlyMoneyUntil = DateTime.MinValue;
        Status = null;
    }
}
