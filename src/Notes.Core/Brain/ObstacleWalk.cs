using Notes.Core.Actions;
using Notes.Core.Logging;
using Notes.Core.Navigation;
using Notes.Core.World;

namespace Notes.Core.Brain;

/// <summary>
/// Обход до цели (моб, лут, ресурс, пет, NPC): если прямую до неё загораживает камень, дом, дерево или склон круче, чем перс
/// поднимется, ведём перса нашим путём (<see cref="SmartWalk"/>), пока прямая не освободится, — дальше как раньше: скилл
/// «как кнопкой» и подбор «как мышкой» сами добегают по прямой. Прямая свободна, нашего пути нет (<see cref="BrainContext.Planner"/>),
/// место ещё читается, перс в воздухе или в воде, цель дальше <see cref="MaxRange"/> — обход не нужен, всё как раньше.
/// Один на поведение: действия ходьбы — его.
/// </summary>
public sealed class ObstacleWalk
{
    /// <summary>Дальше этого обход не строим: длинные переходы — дело маршрута, м.</summary>
    public const float MaxRange = 200f;

    private readonly SmartWalk _walk = new();

    /// <summary>Идём ли сейчас в обход (для показа).</summary>
    public bool Active => _walk.Active;

    /// <summary>
    /// Ход обхода к <paramref name="target"/>: true — идём в обход (ход занят); false — обход не нужен или закончен (прямая
    /// до цели свободна) — делать как раньше.
    /// </summary>
    /// <param name="priority">Важность шагов: у копания фоновая — бой, если нападут, должен их перебить.</param>
    /// <param name="within">Цель не дальше этого (радиус скилла с запасом) — обходить незачем: скилл бьёт сквозь стены и камни.
    /// 0 — радиуса нет (подбор, копание, удар мечом): обход, пока прямая не откроется.</param>
    public bool Step(BrainContext c, Position target, string what, ActionPriority priority = ActionPriority.Normal, float within = 0)
    {
        var w = c.World;
        var me = w.Host.Position;
        if (within > 0 && me.DistanceTo(target) <= within)
        {
            if (Active)
                c.Log.Debug($"Обход до {what}: в радиусе скилла ({within:0.0} м) — дальше как обычно");
            return Stop(c);
        }

        if (c.Planner is not { } planner || w.Host.Flying != false || w.Host.InWater == true || me.HorizontalDistanceTo(target) > MaxRange
            || !planner.Ready(me, target))
            return Stop(c);

        // Прямая открылась (или была свободна) — дальше как обычно
        if (planner.StillGood(me, [target], PathMode.Ground) is not null)
        {
            if (Active)
                c.Log.Debug($"Обход до {what}: прямая свободна, {me.HorizontalDistanceTo(target):0.0} м — дальше как обычно");
            return Stop(c);
        }

        if (!Active)
            c.Log.Info($"Обход до {what}: прямую загораживает препятствие или крутой склон — иду нашим путём");
        switch (_walk.Step(c, target, what, tolerance: 1f, priority))
        {
            case WalkStep.Walking:
                // Тело занято (каст, копка) — ход всё равно наш: ждём, не жмём скилл в обход препятствия
                return true;
            case WalkStep.Failed:
                c.Say($"obstacle-walk:{what}", $"Обход до {what}: не вышло — иду как обычно", LogLevel.Info, 30);
                return Stop(c);
            default:
                return Stop(c);
        }
    }

    /// <summary>Бросить обход (цель сменилась, бой кончился): своё действие ходьбы забываем.</summary>
    public bool Stop(BrainContext c)
    {
        _walk.Stop(c);
        return false;
    }

    /// <summary>Сброс без контекста (бот остановлен): действия ходьбы исполнитель сбросит сам.</summary>
    public void Reset() => _walk.Reset();
}
