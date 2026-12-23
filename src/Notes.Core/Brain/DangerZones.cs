using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Settings;
using Notes.Core.World;

namespace Notes.Core.Brain;

/// <summary>
/// Опасные мобы обхода (<see cref="RouteSettings"/>): агрессивный моб от порога уровня или из списка (боссы). Пассивные не
/// опасны — сами не нападают. Зона — шар вокруг моба: агр + запас «Запас от агра» (<see cref="WalkSettings.AggroMargin"/>) — тот же,
/// что обходит наш путь (<see cref="Travel.DriveWorldOf"/>) и что рисует картинка «как видит бот».
/// </summary>
public static class DangerZones
{
    /// <summary>Обход: больше стольких агрессивных мобов, чей агр достаёт до ресурса, или напавших сразу (на перса и пета) — не справиться и с петом.</summary>
    public const int MaxCrowd = 2;

    public static bool IsDangerous(NpcInfo mob, RouteSettings route)
        => mob is { Kind: NpcKind.Mob, IsDead: false, Aggressive: true, AggroRadius: > 0 }
           && ((route.DangerLevel > 0 && mob.Level >= route.DangerLevel) || MobNameFilter.Contains(route.DangerMobs, mob.Name));

    /// <summary>
    /// От этого моба, если напал, уходим и с ним не дерёмся: опасный — или любой живой моб, когда включено «Не драться»
    /// (<see cref="RouteSettings.AvoidFights"/>). Зоны у ресурсов это не меняет — там только опасные.
    /// </summary>
    public static bool Flee(NpcInfo mob, RouteSettings route)
        => route.AvoidFights ? mob is { Kind: NpcKind.Mob, IsDead: false } : IsDangerous(mob, route);

    /// <summary>Точка внутри зоны моба: шар радиусом агр + <paramref name="margin"/>, м.</summary>
    public static bool Inside(NpcInfo mob, Position point, int margin) => mob.Position.DistanceTo(point) < mob.AggroRadius + margin;

    /// <summary>Ближайший опасный моб, в зоне которого точка (запас <paramref name="margin"/>, м); null — точка безопасна.</summary>
    public static NpcInfo? Guard(WorldState world, Position point, RouteSettings route, int margin)
        => Guard(world.Mobs.Where(m => IsDangerous(m, route)), point, margin);

    /// <summary>Ближайший из <paramref name="mobs"/>, в зоне которого точка; null — ни в чьей.</summary>
    public static NpcInfo? Guard(IEnumerable<NpcInfo> mobs, Position point, int margin)
        => mobs.Where(m => Inside(m, point, margin)).OrderBy(m => m.Position.HorizontalDistanceTo(point)).FirstOrDefault();

    /// <summary>Ресурс для задания: моб старше персонажа больше чем на столько уровней — в его зоне не копаем.</summary>
    public const int MaxAbove = 5;

    /// <summary>
    /// Сильные мобы для ресурсов заданий: нападают сами и старше <paramref name="level"/> больше чем на <see cref="MaxAbove"/>.
    /// Агрессивность, радиус или уровень неизвестны — не сильный.
    /// </summary>
    public static List<NpcInfo> Strong(WorldState world, int level)
        => world.Mobs.Where(m => Aggressive(m) && m.Level > level + MaxAbove).ToList();

    /// <summary>Почему задание не копает: причина в логе, состоянии и отсрочке — одна.</summary>
    public const string AtMines = "у ресурсов сильные мобы";

    // Уйти из зоны: на столько дальше её края (моб топчется — не отходить каждый его шаг); дальше WayOutMax не ищем, м
    public const int WayOutSpare = 5;
    private const int WayOutMax = 80, WayOutStep = 4, WayOutTurns = 16;

    /// <summary>
    /// Куда отойти из зон <paramref name="mobs"/>: ближайшее место вне их всех (с <see cref="WayOutSpare"/>), прямая к которому не
    /// заходит в зону моба, в чьей ещё не стоим. <paramref name="stand"/> — где там встать (null — негде). null — некуда.
    /// </summary>
    public static Position? WayOut(IReadOnlyList<NpcInfo> mobs, Position from, int margin, Func<Position, Position?> stand)
    {
        var others = mobs.Where(m => !Inside(m, from, margin)).ToList();
        for (var far = WayOutStep; far <= WayOutMax; far += WayOutStep)
        {
            // Из мест на этом удалении — самое дальнее от ближнего моба
            var best = Enumerable.Range(0, WayOutTurns).Select(i => 2 * Math.PI * i / WayOutTurns)
                .Select(a => stand(new Position(from.X + far * (float)Math.Cos(a), from.Height, from.Y + far * (float)Math.Sin(a))))
                .OfType<Position>()
                .Where(p => Guard(mobs, p, margin + WayOutSpare) is null && !Crosses(others, from, p, margin))
                .OrderByDescending(p => mobs.Min(m => m.Position.DistanceTo(p) - m.AggroRadius)).Cast<Position?>().FirstOrDefault();
            if (best is not null)
                return best;
        }
        return null;
    }

    private static bool Crosses(List<NpcInfo> mobs, Position from, Position to, int margin)
    {
        var steps = Math.Max(1, (int)Math.Ceiling(from.DistanceTo(to) / PathStep));
        return mobs.Count > 0 && Enumerable.Range(0, steps + 1).Select(i => (float)i / steps).Any(t => Guard(mobs,
            new Position(from.X + (to.X - from.X) * t, from.Height + (to.Height - from.Height) * t, from.Y + (to.Y - from.Y) * t), margin) is not null);
    }

    /// <summary>Нападает сам: живой агрессивный моб с известным радиусом агра — опасный он или нет.</summary>
    public static bool Aggressive(NpcInfo mob) => mob is { Kind: NpcKind.Mob, IsDead: false, Aggressive: true, AggroRadius: > 0 };

    /// <summary>
    /// Агрессивные мобы (любые, не только опасные), в зоне которых (с запасом <paramref name="margin"/>) точка <paramref name="to"/>
    /// или прямая к ней от <paramref name="from"/>; ближние к точке — первыми.
    /// </summary>
    public static List<NpcInfo> AggressiveAround(WorldState world, Position from, Position to, int margin)
    {
        var mobs = world.Mobs.Where(Aggressive).ToList();
        if (mobs.Count == 0)
            return mobs;
        var steps = Math.Max(1, (int)Math.Ceiling(from.DistanceTo(to) / PathStep));
        var found = new HashSet<uint>();
        for (var i = 0; i <= steps; i++)
        {
            var t = (float)i / steps;
            var point = new Position(from.X + (to.X - from.X) * t, from.Height + (to.Height - from.Height) * t, from.Y + (to.Y - from.Y) * t);
            foreach (var m in mobs.Where(m => Inside(m, point, margin)))
                found.Add(m.Wid);
        }

        return mobs.Where(m => found.Contains(m.Wid)).OrderBy(m => m.Position.DistanceTo(to)).ToList();
    }

    // Шаг проверки пути, м: зона — не меньше радиуса агра (метры), проскочить её между шагами нельзя
    private const float PathStep = 1f;

    /// <summary>Первый опасный моб, через зону которого проходит отрезок от <paramref name="from"/> до <paramref name="to"/>; null — путь чист.</summary>
    public static NpcInfo? GuardOnPath(WorldState world, Position from, Position to, RouteSettings route, int margin)
    {
        var steps = Math.Max(1, (int)Math.Ceiling(from.DistanceTo(to) / PathStep));
        for (var i = 0; i <= steps; i++)
        {
            var t = (float)i / steps;
            var point = new Position(from.X + (to.X - from.X) * t, from.Height + (to.Height - from.Height) * t, from.Y + (to.Y - from.Y) * t);
            if (Guard(world, point, route, margin) is { } guard)
                return guard;
        }

        return null;
    }
}
