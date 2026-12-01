using System;
using Notes.Core.World;

namespace Notes.Core.Navigation;

/// <summary>Что послать в игру на этом ходу прыжка.</summary>
public enum JumpCommand
{
    /// <summary>Ничего — ждём.</summary>
    None,

    /// <summary>Прыжок («Пробел»).</summary>
    Jump,

    /// <summary>Бег напрямик в точку приземления.</summary>
    Run,

    /// <summary>Прыжок кончился (сели или не вышло) — дальше <see cref="PathFollower.JumpDone"/>.</summary>
    Done,
}

/// <summary>
/// Прыжок по пути, как проверено 01.12 (Probe go --jump): прыжок с места; оторвались (счётчик прыжков 1) — бег к точке приземления
/// (вместе с бегом игра прыжок не берёт); двойной — второй прыжок, когда скорость вверх упала до <see cref="JumpArc.SecondAt"/>;
/// сели (счётчик 0) — конец. Не оторвались за <see cref="TakeoffWait"/> — прыжок ещё раз, потом конец.
/// Сам в игру не шлёт: говорит, что послать (бот, Probe).
/// </summary>
public sealed class JumpRun(Position landing, bool twice)
{
    public static readonly TimeSpan TakeoffWait = TimeSpan.FromSeconds(0.6);
    public static readonly TimeSpan MaxAir = TimeSpan.FromSeconds(6);
    private const int Takeoffs = 2;

    private DateTime _jumpedAt = DateTime.MinValue;
    private int _takeoffs;
    private bool _air;
    private bool _second;

    public Position Landing { get; } = landing;
    public bool Twice { get; } = twice;

    /// <param name="jumps">Счётчик прыжков перса (0 — на земле); null — не знаем: прыжок не ведём.</param>
    /// <param name="speed">Скорость вверх, м/с.</param>
    public JumpCommand Tick(DateTime now, int? jumps, float? speed)
    {
        if (jumps is not { } count)
            return JumpCommand.Done;
        if (!_air)
        {
            if (count >= 1)
            {
                _air = true;
                return JumpCommand.Run;
            }
            if (_takeoffs == 0 || now - _jumpedAt >= TakeoffWait)
            {
                if (_takeoffs++ >= Takeoffs)
                    return JumpCommand.Done;
                _jumpedAt = now;
                return JumpCommand.Jump;
            }
            return JumpCommand.None;
        }
        if (count == 0 || now - _jumpedAt >= MaxAir)
            return JumpCommand.Done;
        if (Twice && !_second && count == 1 && speed <= JumpArc.SecondAt)
        {
            _second = true;
            return JumpCommand.Jump;
        }
        return JumpCommand.None;
    }
}
