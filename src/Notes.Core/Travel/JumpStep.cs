using System;
using Notes.Core.World;

namespace Notes.Core.Travel;

/// <summary>
/// Шаг водителя «переход» (<see cref="NavLinkKind"/>): что послать игре, пока перс прыгает или сходит с края. Чистая логика: шаг
/// раз в 0,1 с, время — только из <c>now</c>; команду отдаёт только при смене.
/// <para>
/// Прыжок: нажать; оторвался (счётчик прыжков 1) — бег к месту (вместе с прыжком игра бег не берёт); не оторвался за 0,6 с — ещё
/// раз, после двух — не вышло. Двойной — второе нажатие при скорости вверх <see cref="JumpArc.SecondAt"/>. Над местом ближе 0,8 м —
/// «стоять» (у двойного — после второго нажатия): бег в точку в воздухе её пролетает, «стоять» гасит бег — перс падает отвесно. Сел —
/// счётчик 0 и опора под ногами; больше 6 с — конец. Подход под углом больше 45° — перед нажатием «стоять» (иначе первые 0,1–0,2 с
/// перс летит по старому направлению).
/// </para>
/// <para>
/// Спуск прыжком (<see cref="NavLinkKind.DescentJump"/>): как прыжок, но над местом «стоять» не даётся — перс летит и бежит к месту, сел —
/// конец (ход вперёд не теряется).
/// </para>
/// <para>
/// Спуск: бег к месту, над ним — «стоять», сел — опора под ногами и высота не меняется 2 шага; предел — бег, падение и 3 с. Бежит к
/// краю и не сдвинулся с места за <see cref="BlockedWait"/> — упёрся (забор, откат сервера): конец сразу, не ждать предел.
/// </para>
/// </summary>
public sealed class JumpStep
{
    public static readonly TimeSpan TakeoffWait = TimeSpan.FromSeconds(0.6), MaxAir = TimeSpan.FromSeconds(6);
    public const int Presses = 2;

    /// <summary>Над местом ближе этого по горизонтали — «стоять», м: за 0,1 с хода перс пролетает ~0,5 м.</summary>
    public const float StopWithin = 0.8f;

    // Спуск: сверх бега и падения ждать столько, с
    private const float FallSpare = 3f;
    // Бежит к краю и стоит (сдвиг меньше BlockedMove за BlockedWait): упёрся. Бег — 5 м/с, за секунду метры, а не дециметры
    private const float BlockedMove = 0.3f;
    public static readonly TimeSpan BlockedWait = TimeSpan.FromSeconds(1);
    // Сел: ноги выше опоры не больше OnSupport; спуск — высота за шаг меняется меньше Still StillTicks шагов подряд, м
    private const float OnSupport = 0.2f, Still = 0.05f;
    private const int StillTicks = 2;

    private readonly TimeSpan _limit;
    private bool _turn, _air, _second, _stopped, _ran;
    private int _presses, _still;
    private DateTime _pressedAt;
    private Position _last, _anchor;
    private DateTime _anchorAt;

    /// <param name="turn">Подошёл под углом к переходу — «стоять» перед нажатием.</param>
    /// <param name="run">Бег перса, м/с: предел времени спуска.</param>
    /// <param name="arc">Дуга прыжка карты (падение спуска); null — обычная.</param>
    public JumpStep(NavLinkKind kind, Position from, Position to, DateTime now, bool turn = false, float run = NavCosts.RunSpeed,
        JumpArc? arc = null)
    {
        (Kind, From, To, Since, _turn) = (kind, from, to, now, turn && kind != NavLinkKind.Descent);
        _limit = kind == NavLinkKind.Descent
            ? TimeSpan.FromSeconds(from.HorizontalDistanceTo(to) / run + (arc ?? JumpArc.Normal).FallTime(from.Height - to.Height) + FallSpare)
            : MaxAir;
    }

    public NavLinkKind Kind { get; }
    public Position From { get; }
    public Position To { get; }
    public DateTime Since { get; }

    /// <summary>Переход кончился: сел или не вышло (где перс — решает водитель).</summary>
    public bool Done { get; private set; }

    /// <summary>Прыжок не оторвался после <see cref="Presses"/> нажатий.</summary>
    public bool NoTakeoff { get; private set; }

    /// <summary>Спуск: перс бежал к краю и упёрся — не сдвинулся за <see cref="BlockedWait"/>.</summary>
    public bool Blocked { get; private set; }

    /// <summary>Шаг: перс сейчас в <paramref name="host"/>; команда игре (null — старая в силе).</summary>
    public DriveCommand? Tick(DateTime now, DriveHost host, Land land)
    {
        if (Done)
            return null;
        var at = host.At;
        if (now - Since >= _limit)
        {
            Done = true;
            return null;
        }
        return Kind == NavLinkKind.Descent ? Descend(now, at, land) : Jump(now, host, land);
    }

    private DriveCommand? Jump(DateTime now, DriveHost host, Land land)
    {
        var at = host.At;
        if (_turn)
        {
            _turn = false;
            return Stand(at);
        }
        if (!_air)
        {
            if (host.Jumps >= 1)
            {
                _air = true;
                return new DriveCommand(DriveMove.Run, To);
            }
            if (_presses > 0 && now - _pressedAt < TakeoffWait)
                return null;
            if (_presses == Presses)
            {
                (Done, NoTakeoff) = (true, true);
                return null;
            }
            (_presses, _pressedAt) = (_presses + 1, now);
            return new DriveCommand(DriveMove.Jump, at);
        }
        if (host.Jumps == 0 && OnFloor(at, land))
        {
            Done = true;
            return null;
        }
        if (JumpArc.Twice(Kind) && !_second && host.Jumps == 1 && host.RiseSpeed <= JumpArc.SecondAt)
        {
            _second = true;
            return new DriveCommand(DriveMove.Jump, at);
        }
        // Второе нажатие (если нужно) уже дано: его высота нужна до самого места
        if (!_stopped && Kind != NavLinkKind.DescentJump && (!JumpArc.Twice(Kind) || _second) && at.HorizontalDistanceTo(To) <= StopWithin)
        {
            _stopped = true;
            return Stand(at);
        }
        return null;
    }

    private DriveCommand? Descend(DateTime now, Position at, Land land)
    {
        if (!_stopped)
        {
            if (at.HorizontalDistanceTo(To) <= StopWithin)
            {
                (_stopped, _last) = (true, at);
                return Stand(at);
            }
            if (_ran)
            {
                if (at.DistanceTo(_anchor) >= BlockedMove)
                    (_anchor, _anchorAt) = (at, now);
                else if (now - _anchorAt >= BlockedWait)
                    (Done, Blocked) = (true, true);
                return null;
            }
            (_ran, _anchor, _anchorAt) = (true, at, now);
            return new DriveCommand(DriveMove.Run, To);
        }
        _still = Math.Abs(at.Height - _last.Height) < Still ? _still + 1 : 0;
        _last = at;
        if (_still >= StillTicks && OnFloor(at, land))
            Done = true;
        return null;
    }

    private static bool OnFloor(Position at, Land land)
        => land.Support(at.X, at.Y, at.Height) is { } floor && at.Height - floor.Height <= OnSupport;

    private static DriveCommand Stand(Position at) => new(DriveMove.Stand, at);
}
