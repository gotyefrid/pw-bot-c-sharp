using Notes.Core.Actions;
using Notes.Core.Logging;
using Notes.Core.Settings;
using Notes.Core.World;

namespace Notes.Core.Brain;

/// <summary>
/// «Дом» фарма мобов: центр фарма — выбранная сохранённая точка, иначе место, где перс стоял при «Старт» (запоминается на первом
/// ходу, в том числе мёртвым, и при первом вопросе; <see cref="Reset"/> забывает) — и радиус фарма от него. Есть только в режиме
/// «Бить мобов»: его ответы (<see cref="Center"/>, <see cref="FarmSpot"/>, <see cref="InArea"/>, <see cref="HostInArea"/>) режим отдаёт тем поведениям, которым
/// «домой» значит «на фарм». В остальных режимах точки старта нет вовсе — спросить её не у кого, куда идти после дела, говорит сам
/// режим (задание, точка маршрута, главный персонаж). Ещё пишет «Центр фарма: …» в лог при старте и когда сменили точку или радиус;
/// стоит в наборе первым, чтобы смотреть на каждом снимке; ход не занимает и в игре ничего не делает.
/// </summary>
public sealed class FarmHome : IBehavior, IDeathBehavior
{
    private Position? _start;
    private string? _text;

    public string Name => "центр фарма";
    public string? Status => null;

    /// <summary>Сохранённая точка, выбранная центром фарма; null — центр там, где стояли при «Старт». Поведения режима берут точку только отсюда.</summary>
    public FarmPoint? SavedPoint(BrainContext c) => c.Settings.Target.SelectedFarmPoint;

    /// <summary>Центр фарма: выбранная сохранённая точка, иначе место старта.</summary>
    public Position? Center(BrainContext c) => SavedPoint(c)?.Position ?? Start(c);

    /// <summary>
    /// Куда лететь на фарм издалека (после смерти, при «Старт»): центр фарма и как там стоять — как стоял перс, когда точку запоминали
    /// (в воздухе — зависнуть, в воде — нырнуть); место старта — на земле.
    /// </summary>
    public Spot? FarmSpot(BrainContext c) => SavedPoint(c) is { } p ? new Spot(p.Position, BrainContext.SpotEnd(p)) : new Spot(Start(c), TripEnd.Ground);

    /// <summary>
    /// Моб или ресурс в радиусе фарма от центра (или радиус не задан). По прямой, с высотой, как предел погони заявок на бой:
    /// моб на скале или в ущелье дальше радиуса не берётся, даже если по карте рядом.
    /// </summary>
    public bool InArea(BrainContext c, Position point)
    {
        var radius = c.Settings.Target.FarmRadius;
        return radius <= 0 || Center(c) is not { } center || point.DistanceTo(center) <= radius;
    }

    /// <summary>
    /// Сам перс стоит в радиусе фарма (или радиус не задан) — по плоскости: перс может висеть над землёй, а центр лежать ниже,
    /// и по высоте «вне радиуса» тут не бывает (возврат в центр иначе гонял бы по кругу).
    /// </summary>
    public bool HostInArea(BrainContext c, Position point)
    {
        var radius = c.Settings.Target.FarmRadius;
        return radius <= 0 || Center(c) is not { } center || point.HorizontalDistanceTo(center) <= radius;
    }

    private Position Start(BrainContext c) => _start ??= c.World.Host.Position;

    public bool Tick(BrainContext c)
    {
        Start(c);
        var text = Text(c);
        if (text != _text)
        {
            _text = text;
            var distance = Center(c) is { } center ? $", до него {c.World.Host.Position.HorizontalDistanceTo(center):0} м" : "";
            c.Log.Info(text + distance);
        }

        return false;
    }

    // Мёртвым тоже: «Старт» над трупом — местом старта станет труп, как и раньше
    public bool TickDead(BrainContext c)
    {
        Start(c);
        return false;
    }

    public void OnOutcome(BrainContext c, ActionOutcome outcome)
    {
    }

    public void Reset() => (_start, _text) = (null, null);

    private string Text(BrainContext c)
    {
        var target = c.Settings.Target;
        var point = SavedPoint(c);
        var where = point is null ? $"точка старта {Start(c)}" : $"«{point.Name}» {point.Position}";
        return target.FarmRadius > 0 ? $"Центр фарма: {where}, радиус {target.FarmRadius} м" : $"Центр фарма: {where}, радиус не ограничен";
    }
}
