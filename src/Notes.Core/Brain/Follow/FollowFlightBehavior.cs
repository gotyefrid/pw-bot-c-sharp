using System;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.Logging;

namespace Notes.Core.Brain.Follow;

/// <summary>
/// «Следовать», полёт: главный взлетел — взлетаем сразу (если включено «летать»), главный на земле, а мы рядом в воздухе —
/// садимся. Стоит в начале режима, раньше боя и ассиста: взлёт не ждёт, пока освободится ход. Главный снова сел на полётник,
/// пока мы падаем после «сесть» (посадка ждёт земли), — посадку бросаем и жмём «Полёт» в падении, как игрок. Упали в воду, а
/// главный летит, — сначала всплываем, потом взлетаем (<see cref="WaterExit"/>; из-под воды «Полёт» не работает): пока
/// всплываем, ход наш, бой под воду не тянет. Не взлетели из воды — пробуем снова через <see cref="WaterRetry"/>, бота не
/// останавливаем. Остальное время ход не занимает.
/// </summary>
public sealed class FollowFlightBehavior(LeaderBoard board) : IBehavior
{
    // В воздухе над землёй главного садиться — когда по горизонтали ближе этого (сверх дистанции следования)
    private const float LandMargin = 5f;

    private static readonly TimeSpan WaterRetry = TimeSpan.FromSeconds(10);

    private readonly WaterExit _water = new();
    private DateTime _waterRetryAt;

    public string Name => "полёт за главным";
    public string? Status { get; private set; }

    public bool Tick(BrainContext c)
    {
        Status = null;
        var s = c.Settings.Follow;
        if (Leader.Of(c, board) is not { } leader)
        {
            _water.Reset();
            return false;
        }

        var name = leader.Host.Name;
        var me = c.World.Host;
        var leaderFlies = leader.Host.Flying == true;
        var takeOff = s.Fly && leaderFlies && me.Flying == false && c.World.HasFlyer != false;

        if (takeOff && me.InWater == true)
            return OutOfWater(c, name);
        _water.Reset();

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

    // Главный летит, а мы в воде: всплыть и взлететь
    private bool OutOfWater(BrainContext c, string leader)
    {
        if (c.Now < _waterRetryAt)
        {
            Status = $"{leader} летит, а я в воде — взлететь не вышло, попробую снова";
            return false;
        }

        switch (_water.Step(c))
        {
            case WaterExitStep.Going:
                Status = $"{leader} летит — {_water.Status ?? "выбираюсь из воды"}";
                return true;
            case WaterExitStep.Failed:
                c.Log.Warning($"Полёт за главным: {_water.Failed} — пробую снова через {WaterRetry.TotalSeconds:0} с");
                _water.Reset();
                _waterRetryAt = c.Now + WaterRetry;
                return false;
            default:
                return false;
        }
    }

    public void OnOutcome(BrainContext c, ActionOutcome outcome) => _water.OnOutcome(c, outcome);

    public void Reset()
    {
        _water.Reset();
        _waterRetryAt = default;
        Status = null;
    }
}
