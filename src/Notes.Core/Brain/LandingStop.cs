using System;
using Notes.Core.Actions;
using Notes.Core.World;

namespace Notes.Core.Brain;

/// <summary>
/// Остановиться в воздухе, прежде чем слезть с полётника: слезть на ходу — перс по инерции пролетает вперёд и падает дальше, чем
/// выбрали (05.12: сели у края зоны агра Крылатого тигра-оборотня — и упали в неё). Прежняя команда хода в игре живёт, пока её
/// не заменит новая (забыть своё действие — не остановка), поэтому сначала «зависнуть» (<see cref="HoverAction"/>), потом ждём, пока
/// скорость по горизонтали (по месту между снимками) не станет меньше <see cref="StillSpeed"/>; не дольше <see cref="SettleMax"/>.
/// Пока ждём, «зависнуть» держит тело: пет заранее не зовётся летающий (в воздухе он «здешний») — садимся ради наземного.
/// Не поведение, а деталь поведения: команда уходит от его имени.
/// </summary>
public sealed class LandingStop
{
    /// <summary>Медленнее этого по горизонтали, м/с, — стоим (полёт — 5,5 м/с, замер 30.11).</summary>
    public const float StillSpeed = 0.4f;

    /// <summary>Не остановились за столько — садимся всё равно (не висеть).</summary>
    public static readonly TimeSpan SettleMax = TimeSpan.FromSeconds(2);

    // Нас не звали дольше этого — прошлая остановка не в счёт (садились раньше или передумали), начинаем заново
    private static readonly TimeSpan Gap = TimeSpan.FromSeconds(1);

    private DateTime? _since;
    private Position _last;
    private DateTime _lastAt;
    private HoverAction? _stop;

    /// <summary>Шаг остановки перед посадкой. true — стоим (или ждали дольше <see cref="SettleMax"/>): можно садиться; false — тормозим, ход занят.</summary>
    public bool Stopped(BrainContext c)
    {
        var here = c.World.Host.Position;
        if (_since is null || c.Now - _lastAt > Gap)
        {
            (_since, _last, _lastAt) = (c.Now, here, c.Now);
            var stop = new HoverAction(here) { Priority = ActionPriority.Normal };
            _stop = c.Send(stop) is SubmitStatus.Sent or SubmitStatus.AlreadyPending ? stop : null;
            return false;
        }

        var seconds = (c.Now - _lastAt).TotalSeconds;
        var moved = here.HorizontalDistanceTo(_last);
        (_last, _lastAt) = (here, c.Now);
        if (!(seconds > 0 && moved / seconds < StillSpeed) && c.Now - _since < SettleMax)
            return false;

        // Садимся: «зависнуть» больше не нужно — тело свободно для «Полёт» в этом же ходе
        if (_stop is not null)
            c.Forget(_stop);
        Reset();
        return true;
    }

    /// <summary>Передумали садиться (напали — ход бою): «зависнуть» забыть, чтобы не держало тело.</summary>
    public void Cancel(BrainContext c)
    {
        if (_stop is not null)
            c.Forget(_stop);
        Reset();
    }

    public void Reset() => (_since, _stop) = (null, null);
}
