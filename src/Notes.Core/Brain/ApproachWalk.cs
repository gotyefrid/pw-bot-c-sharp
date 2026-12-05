using Notes.Core.Actions;
using Notes.Core.Logging;
using Notes.Core.Navigation;
using Notes.Core.World;

namespace Notes.Core.Brain;

/// <summary>
/// Первая половина любого действия с дальностью — «подойти на дальность»: удар (3 м), скилл и лечение пета (дальность
/// скилла с запасом), подбор и копание (2,5 м), NPC, «следовать». Ведём перса нашим путём (<see cref="SmartWalk"/>: рельеф,
/// склоны, камни, дома, деревья); пешком — в место на дальности от цели (<see cref="Stand"/>), а не к ней самой, в полёте — к цели;
/// цель двигается — путь идёт за ней. В дальности — ходьбу бросаем, дальше поведение шлёт само
/// действие (вторая половина). Перс плывёт — ведём так же (вода для пути — земля). Нашего пути нет (<see cref="BrainContext.Planner"/>), цель дальше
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

    // Дошли до места — ближе этого, м (по земле — по горизонтали): до цели тогда не дальше дальности
    private const float StandTolerance = 0.5f;

    // Цель сдвинулась дальше — место встать считаем заново, м
    private const float StandMoved = 3f;

    // Ход занимали другие дольше этого (бой, пет, банки) — ожидание первого шага считаем заново
    private static readonly System.TimeSpan Paused = System.TimeSpan.FromSeconds(1);

    private readonly SmartWalk _walk = new();
    private System.DateTime _started;
    private System.DateTime _lastStep;
    private Position _stand;
    private Position _standFor;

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
        if (c.Planner is not { } planner || me.HorizontalDistanceTo(target) > MaxRange
            || !planner.Ready(me, target) || c.Now < _offUntil)
            return Stop(c);

        if (!Active)
            c.Log.Info($"Подход к {what} на {reach:0.0} м: иду нашим путём, {me.DistanceTo(target):0.0} м");
        // Ждём первый шаг только своими ходами: пока ход был у боя или пета, путь не мог дать шаг (05.12: после боя на 17 с
        // «путь не считается» сразу — и перс бежал к руде напрямик, игрой, в агр следующего моба)
        if (!Active || c.Now - _lastStep > Paused)
            _started = c.Now;
        _lastStep = c.Now;
        // Путь так и не дал ни шага — не стоим на месте: подходит само действие
        if (!_walk.Moving && c.Now - _started > NoPathLimit)
        {
            c.Say($"approach-slow:{what}", $"Подход к {what}: путь не считается — подходит само действие", LogLevel.Info, 30);
            _offUntil = c.Now + OffFor;
            return Stop(c);
        }
        // Идём не к самой цели, а в место на дальности от неё: наш путь кончается там, и игра там же встаёт. Путь к самой цели
        // кончался бы у цели — игра бежала бы туда и после «дошли», пока перса не остановит следующее действие (05.12: к мобу
        // в 21,6 м — ~13 м лишних, в его агр). Место — пока цель не сдвинулась: иначе путь пересчитывался бы на каждом шаге
        // Пешком — только где можно встать (не вода, не камень, дом или дерево, не круча).
        // В полёте — к самой цели: место на дальности от ресурса висит над самой землёй, а так низко полётник не опускается —
        // перс завис в 1,5 м от места, «застрял» (05.12); к цели — летит в землю и садится рядом
        var flying = w.Host.Flying == true;
        if (!flying && (!Active || _standFor.DistanceTo(target) > StandMoved))
            (_stand, _standFor) = (Stand(me, target, System.Math.Max(0.5f, reach - Margin), (x, y) => planner.Footing(me, target, x, y)), target);
        var step = flying ? _walk.Step(c, target, what, tolerance: System.Math.Max(0.5f, reach - Margin), priority, avoidAggro)
            : _walk.Step(c, _stand, what, tolerance: StandTolerance, priority, avoidAggro, near: target);
        switch (step)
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

    /// <summary>
    /// Где встать пешком, чтобы до <paramref name="target"/> было <paramref name="distance"/> по прямой с высотой: на прямой от цели
    /// к персу, по горизонтали — сколько остаётся за вычетом разницы высот (цель выше на 8 м, дальность 19,5 — встать в 17,8 м
    /// по карте); выше дальности — под целью. Уже ближе — где стоим. С <paramref name="footing"/> — только где можно встать:
    /// там нельзя — ближайшее к прямой место на той же дальности.
    /// </summary>
    /// <param name="footing">Можно ли встать в (x; y): высота земли или null (<see cref="PathPlanner.Footing"/>); null — не проверяем.</param>
    public static Position Stand(Position me, Position target, float distance, System.Func<float, float, float?>? footing = null)
    {
        var flat = Flat(distance, target.Height - me.Height);
        var away = me.HorizontalDistanceTo(target);
        if (away <= flat)
            return me;
        var part = flat / away;
        // Высота — перса: по земле её выбирает земля (и путь, и команда «напрямик» меряют по горизонтали)
        var line = new Position(target.X + (me.X - target.X) * part, me.Height, target.Y + (me.Y - target.Y) * part);
        if (footing is null)
            return line;

        // Встать можно не везде: вода, камень, дом, дерево, крутой склон. Ищем на той же дальности от цели — сначала на прямой к персу,
        // потом всё дальше от неё в обе стороны (ближе к персу — раньше), до четверти круга: дальше — уже за целью, мимо неё
        var toMe = System.Math.Atan2(me.Y - target.Y, me.X - target.X);
        for (var step = 0; step <= 90 / StandStep; step++)
            foreach (var side in step == 0 ? [0] : new[] { 1, -1 })
                if (Foot(target, toMe + side * step * StandStep * System.Math.PI / 180, flat, distance, footing) is { } foot)
                    return foot;
        // Встать негде — как раньше, на прямой: путь подойдёт, как сможет
        return line;
    }

    // Через сколько градусов пробовать места на круге вокруг цели
    private const int StandStep = 15;

    // По горизонтали до цели, чтобы по прямой было distance при разнице высот dh; выше дальности — 0 (под целью)
    private static float Flat(float distance, float dh) => (float)System.Math.Sqrt(System.Math.Max(0f, distance * distance - dh * dh));

    // Место на круге вокруг цели в сторону angle, если там можно встать; радиус — по высоте земли в самом месте (на склоне круг другой)
    private static Position? Foot(Position target, double angle, float flat, float distance, System.Func<float, float, float?> footing)
    {
        float cos = (float)System.Math.Cos(angle), sin = (float)System.Math.Sin(angle);
        if (footing(target.X + flat * cos, target.Y + flat * sin) is not { } ground)
            return null;
        var exact = Flat(distance, target.Height - ground);
        if (System.Math.Abs(exact - flat) > 0.3f)
        {
            if (footing(target.X + exact * cos, target.Y + exact * sin) is not { } there)
                return null;
            (flat, ground) = (exact, there);
        }
        return new Position(target.X + flat * cos, ground, target.Y + flat * sin);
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
