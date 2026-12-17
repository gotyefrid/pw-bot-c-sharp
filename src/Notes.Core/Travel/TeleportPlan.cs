using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Notes.Core.Brain;
using Notes.Core.World;

namespace Notes.Core.Travel;

/// <summary>Мастер телепортации, к которому можно подойти: его вид (tid), название, где стоит и куда ведёт.</summary>
public sealed record TeleportMaster(int Tid, string Name, Position At, IReadOnlyList<TeleportPoint> Points);

/// <summary>Телепорт по дороге: к какому мастеру идти, куда просить, во сколько секунд обойдётся весь путь и почему.</summary>
public sealed record TeleportChoice(TeleportMaster Master, TeleportPoint Point, float Seconds, float Walk, string Why);

/// <summary>
/// Дальний путь — пешком или через мастера телепортации: дойти до мастера, телепорт, от точки — пешком до цели. Время — по прямой ×
/// <see cref="Detour"/> на бег (перс полетит — длинное плечо по прямой на скорости полёта и со взлётом), у телепорта ещё <see cref="Overhead"/>; без телепорта — по оценке водителя, если она есть (пешком или лётом). Телепорт — только если быстрее пешего хотя бы на
/// <see cref="MinGain"/> с: иначе 200 монет и риск отказа не стоят того. Мастера дальше <see cref="MaxToMaster"/> не смотрим.
/// <para>
/// Какие точки игрок уже открыл, бот не знает (у сервера список свой): точка, куда мастер не перенёс, —
/// <paramref name="refused"/> у <see cref="Choose"/>, её больше не предлагаем, идём пешком.
/// </para>
/// </summary>
public static class TeleportPlan
{
    /// <summary>Путь по земле длиннее прямой во столько раз (город, горы, обходы).</summary>
    public const float Detour = 1.4f;

    /// <summary>Разговор с мастером, телепорт и загрузка места, с.</summary>
    public const float Overhead = 15f;

    /// <summary>Телепорт быстрее пешего хотя бы на столько, с.</summary>
    public const float MinGain = 30f;

    /// <summary>Мастер дальше этого от перса — не смотрим, м.</summary>
    public const float MaxToMaster = 600f;

    /// <summary>Точка ближе этого к мастеру — это его же место, не телепорт, м.</summary>
    private const float SamePlace = 50f;

    /// <summary>
    /// Лучший телепорт до цели или null — пешком; <paramref name="why"/> — почему (в лог). <paramref name="money"/> null — денег
    /// не знаем (сервер сам откажет); <paramref name="refused"/> — номера точек (<see cref="TeleportPoint.Id"/>), куда не перенесло;
    /// <paramref name="open"/> — открытые у перса (null — не знаем: пробуем любую); <paramref name="direct"/> — секунды до цели без
    /// телепорта по оценке водителя (пешком или лётом; null — нет: по прямой × <see cref="Detour"/>); <paramref name="flySpeed"/> — скорость
    /// полёта, если перс полетит (плечи длиннее <see cref="FlightChoice.MinDistance"/> — лётом, со взлётом <see cref="FlightChoice.TakeOffSeconds"/>);
    /// null — плечи бегом.
    /// </summary>
    public static TeleportChoice? Choose(Position here, Position goal, IEnumerable<TeleportMaster> masters, int? money, float runSpeed,
        ICollection<int> refused, out string why, IReadOnlyCollection<int>? open = null, float? direct = null, float? flySpeed = null)
    {
        var speed = Math.Max(1f, runSpeed);
        var walk = direct ?? here.HorizontalDistanceTo(goal) * Detour / speed;
        TeleportChoice? best = null;
        var poor = false;
        foreach (var master in masters)
        {
            var toMaster = here.HorizontalDistanceTo(master.At);
            if (toMaster > MaxToMaster)
                continue;
            foreach (var point in master.Points)
            {
                if (refused.Contains(point.Id) || open is not null && !open.Contains(point.Id)
                    || point.Position.HorizontalDistanceTo(master.At) < SamePlace)
                    continue;
                if (money is { } have && point.Fee > have)
                {
                    poor = true;
                    continue;
                }
                var seconds = Leg(toMaster, speed, flySpeed) + Leg(point.Position.HorizontalDistanceTo(goal), speed, flySpeed) + Overhead;
                if (best is null || seconds < best.Seconds)
                    best = new TeleportChoice(master, point, seconds, walk, "");
            }
        }

        if (best is null)
        {
            why = poor ? "пешком: на телепорт рядом не хватает денег" : "пешком: мастеров телепортации рядом нет";
            return null;
        }
        var text = string.Format(CultureInfo.GetCultureInfo("ru-RU"),
            "{0} в {1:0} м, точка «{2}» в {3:0} м от цели (цена {4}): ~{5:0} с против ~{6:0} с {8} ({7:0} м)",
            best.Master.Name, here.HorizontalDistanceTo(best.Master.At), best.Point.Name, best.Point.Position.HorizontalDistanceTo(goal),
            best.Point.Fee, best.Seconds, walk, here.HorizontalDistanceTo(goal), direct is null ? "пешком" : "своим ходом по карте");
        if (best.Seconds > walk - MinGain)
        {
            why = $"пешком: телепорт не быстрее заметно — {text}";
            return null;
        }
        why = $"телепорт: {text}";
        return best with { Why = why };
    }

    // Плечо как его пройдёт бот: длинное лётом (по прямой, со взлётом и посадкой), короткое — бегом с обходами
    private static float Leg(float meters, float runSpeed, float? flySpeed)
        => flySpeed is { } fly && meters > FlightChoice.MinDistance
            ? meters / Math.Max(1f, fly) + FlightChoice.TakeOffSeconds
            : meters * Detour / runSpeed;
}
