using Notes.Core.Actions;
using Notes.Core.Logging;
using Notes.Core.Navigation;
using Notes.Core.World;

namespace Notes.Core.Brain;

/// <summary>
/// Первая половина любого действия с дальностью — «подойти на дальность»: удар (3 м), скилл и лечение пета (дальность
/// скилла с запасом), подбор и копание (2,5 м), NPC, «следовать». Ведём перса нашим путём (<see cref="SmartWalk"/>: рельеф,
/// склоны, камни, дома, деревья); цель двигается — путь идёт за ней. В дальности — ходьбу бросаем, дальше поведение шлёт само
/// действие (вторая половина). Нашего пути нет (<see cref="BrainContext.Planner"/>), перс в воде, цель дальше
/// <see cref="MaxRange"/> или путь не нашёлся — подход отдаём действию, как раньше. Один на поведение: действия ходьбы — его.
/// </summary>
public sealed class ApproachWalk
{
    /// <summary>Дальше этого не ведём: длинные переходы — дело маршрута, м.</summary>
    public const float MaxRange = 200f;

    /// <summary>Подбор и копание: подходим на столько (игра копает с 2,9 м — замер), м.</summary>
    public const float PickupReach = 2.5f;

    /// <summary>Обычный удар: подбегаем на столько (игра бьёт с 3,7 м без оружия — замер), м.</summary>
    public const float MeleeReach = 3f;

    // Насколько ближе дальности ведём: дошли — уже точно в ней, даже если цель чуть сдвинулась
    private const float Margin = 0.5f;

    // Пешком высоту не набрать: цель над или под нами, а по горизонтали ближе этого — подошли, как могли
    private const float UnderTarget = 1f;

    // Сколько ждать первый шаг пути
    private static readonly System.TimeSpan NoPathLimit = System.TimeSpan.FromSeconds(2);

    private readonly SmartWalk _walk = new();
    private System.DateTime _started;

    // Наш путь не вышел — столько подходит само действие, не перебиваем его новыми попытками
    private static readonly System.TimeSpan OffFor = System.TimeSpan.FromSeconds(5);
    private System.DateTime _offUntil;

    /// <summary>Идём ли сейчас нашим путём (для показа).</summary>
    public bool Active => _walk.Active;

    /// <summary>
    /// Ход подхода к <paramref name="target"/> на <paramref name="reach"/>: true — идём (ход занят); false — уже в дальности
    /// или подход берёт на себя само действие — делать действие.
    /// </summary>
    /// <param name="reach">Дальность действия, м (по прямой, с высотой); 0 и меньше — подходить не нужно.</param>
    /// <param name="priority">Важность шагов: у копания фоновая — бой, если нападут, должен их перебить.</param>
    /// <param name="avoidAggro">Обходить агр мобов по дороге (к ресурсу); к мобу, которого бьём, — нет.</param>
    public bool Step(BrainContext c, Position target, string what, float reach, ActionPriority priority = ActionPriority.Normal,
        bool avoidAggro = false)
    {
        var w = c.World;
        var me = w.Host.Position;
        if (reach <= 0 || InReach(w, target, reach))
        {
            if (Active)
                c.Log.Debug($"Подход к {what}: в дальности {reach:0.0} м — действую");
            return Stop(c);
        }

        // Место ещё читается (секунды) — не ждём: подходит само действие
        if (c.Planner is not { } planner || w.Host.InWater == true || me.HorizontalDistanceTo(target) > MaxRange
            || !planner.Ready(me, target) || c.Now < _offUntil)
            return Stop(c);

        if (!Active)
        {
            _started = c.Now;
            c.Log.Info($"Подход к {what} на {reach:0.0} м: иду нашим путём, {me.DistanceTo(target):0.0} м");
        }
        // Путь так и не дал ни шага — не стоим на месте: подходит само действие
        if (!_walk.Moving && c.Now - _started > NoPathLimit)
        {
            c.Say($"approach-slow:{what}", $"Подход к {what}: путь не считается — подходит само действие", LogLevel.Info, 30);
            _offUntil = c.Now + OffFor;
            return Stop(c);
        }
        switch (_walk.Step(c, target, what, tolerance: System.Math.Max(0.5f, reach - Margin), priority, avoidAggro))
        {
            case WalkStep.Walking:
                return true;
            case WalkStep.Failed:
                c.Say($"approach:{what}", $"Подход к {what}: нашим путём не вышло — подходит само действие", LogLevel.Info, 30);
                _offUntil = c.Now + OffFor;
                return Stop(c);
            default:
                // Дошли (по горизонтали), а по прямой ещё далеко — цель выше или ниже: действию виднее
                return Stop(c);
        }
    }

    /// <summary>В дальности: по прямой с высотой; пешком под (над) целью — по горизонтали вплотную.</summary>
    public static bool InReach(WorldState w, Position target, float reach)
    {
        var me = w.Host.Position;
        return me.DistanceTo(target) <= reach
               || w.Host.Flying == false && w.Host.InWater != true && me.HorizontalDistanceTo(target) <= UnderTarget;
    }

    /// <summary>Бросить подход (цель сменилась, бой кончился): своё действие ходьбы забываем.</summary>
    public bool Stop(BrainContext c)
    {
        _walk.Stop(c);
        return false;
    }

    /// <summary>Сброс без контекста (бот остановлен): действия ходьбы исполнитель сбросит сам.</summary>
    public void Reset()
    {
        _walk.Reset();
        _offUntil = default;
    }
}
