using System;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.Logging;
using Notes.Core.Travel;

namespace Notes.Core.Brain.Follow;

/// <summary>
/// «Следовать», полёт: главный взлетел — взлетаем сразу (если включено «летать»), главный на земле, а мы рядом в воздухе —
/// садимся. Стоит в начале режима, раньше боя и ассиста: взлёт не ждёт, пока освободится ход. Главный снова сел на полётник,
/// пока мы падаем после «сесть» (посадка ждёт земли), — посадку бросаем и жмём «Полёт» в падении, как игрок. Упали в воду, а
/// главный летит, — взлетаем водителем (<see cref="DriveAction"/> «взлететь здесь»: он всплывает и жмёт «Полёт»; из-под воды
/// «Полёт» не работает): пока взлетаем, ход наш, бой под воду не тянет. Не взлетели из воды — пробуем снова через
/// <see cref="WaterRetry"/>, бота не останавливаем. Остальное время ход не занимает.
/// </summary>
public sealed class FollowFlightBehavior(LeaderBoard board) : IBehavior
{
    // В воздухе над землёй главного садиться — когда по горизонтали ближе этого (сверх дистанции следования)
    private const float LandMargin = 5f;

    private static readonly TimeSpan WaterRetry = TimeSpan.FromSeconds(10);

    // Взлёт из воды — над поверхностью на столько: висеть, а не нырять обратно к точке под водой, м
    private const float AboveWater = 2f;

    private DateTime _waterRetryAt;

    public string Name => "полёт за главным";
    public string? Status { get; private set; }

    public bool Tick(BrainContext c)
    {
        Status = null;
        var s = c.Settings.Follow;
        if (Leader.Of(c, board) is not { } leader)
        {
            Forget(c);
            return false;
        }

        var name = leader.Host.Name;
        var me = c.World.Host;
        var leaderFlies = leader.Host.Flying == true;
        var takeOff = s.Fly && leaderFlies && me.Flying == false && c.World.HasFlyer != false;

        if (takeOff && me.InWater == true)
            return OutOfWater(c, name);
        Forget(c);

        if (takeOff)
        {
            // Падаем после «сесть» — посадка больше не нужна
            foreach (var landing in c.Runner.Pending.OfType<FlyAction>().Where(f => !f.Up).ToList())
                c.Forget(landing);
            Status = $"{name} взлетел — взлетаю";
            c.Send(new FlyAction(up: true));
            return false;
        }

        if (me.Flying == true && (!leaderFlies || !s.Fly) && me.Position.HorizontalDistanceTo(leader.Host.Position) <= s.Distance + LandMargin)
        {
            Status = $"{name} на земле — сажусь";
            c.Send(new FlyAction(up: false));
        }

        return false;
    }

    // Главный летит, а мы в воде: взлететь здесь — водитель всплывёт и нажмёт «Полёт»
    private bool OutOfWater(BrainContext c, string leader)
    {
        if (c.Now < _waterRetryAt)
        {
            Status = $"{leader} летит, а я в воде — взлететь не вышло, попробую снова";
            return false;
        }

        Status = $"{leader} летит — выбираюсь из воды";
        if (c.Mine.OfType<DriveAction>().Any())
            return true;
        var here = c.World.Host.Position;
        var surface = c.Land?.WaterSurface(here.X, here.Y) ?? here.Height;
        var up = here with { Height = Math.Max(here.Height, surface + AboveWater) };
        c.Send(new DriveAction(up, new DriveOptions { Air = new AirCosts(), Costs = DriveWalk.Costs(c) }));
        return true;
    }

    // Взлёт из воды больше не нужен (главный сел, мы уже в воздухе)
    private static void Forget(BrainContext c)
    {
        foreach (var drive in c.Mine.OfType<DriveAction>().ToList())
            c.Forget(drive);
    }

    public void OnOutcome(BrainContext c, ActionOutcome outcome)
    {
        if (outcome.Action is not DriveAction || outcome.Status is ActionStatus.Confirmed or ActionStatus.Cancelled)
            return;
        c.Log.Warning($"Полёт за главным: не взлетел из воды ({outcome.Details}) — пробую снова через {WaterRetry.TotalSeconds:0} с");
        _waterRetryAt = c.Now + WaterRetry;
    }

    public void Reset()
    {
        _waterRetryAt = default;
        Status = null;
    }
}
