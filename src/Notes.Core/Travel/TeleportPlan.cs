using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Notes.Core.Brain;
using Notes.Core.World;

namespace Notes.Core.Travel;

/// <summary>Мастер телепортации, к которому можно подойти: его вид (tid), название, где стоит и куда ведёт.</summary>
public sealed record TeleportMaster(int Tid, string Name, Position At, IReadOnlyList<TeleportPoint> Points);

/// <summary>
/// Телепорт по дороге: к какому мастеру идти, куда просить, во сколько секунд обойдётся весь путь и почему. <paramref name="Then"/> —
/// пересадка: от точки дойти до тамошнего мастера и просить у него эту (решается заново уже на месте); null — от точки своим ходом.
/// </summary>
public sealed record TeleportChoice(TeleportMaster Master, TeleportPoint Point, float Seconds, float Walk, string Why, TeleportPoint? Then = null);

/// <summary>Чем перенестись по дороге к дальней цели, не ища мастера.</summary>
public enum JumpKind
{
    /// <summary>Скилл «Городской портал»: бесплатный, раз в час.</summary>
    Skill,
    /// <summary>Предмет «Портал в город»: туда же, тратится.</summary>
    Scroll,
    /// <summary>Руна переноса: к любой открытой точке телепорта, тратится (кроме бесконечной).</summary>
    Rune,
}

/// <summary>Готовый перенос: чем, куда попадём и на сколько секунд он должен быть быстрее обычного пути; у руны — номер точки.</summary>
public sealed record JumpWay(JumpKind Kind, string Title, Position At, float MinGain, int Point = 0);

/// <summary>Перенос выгоден: секунды с ним и без него (своим ходом или через мастера).</summary>
public sealed record JumpChoice(JumpWay Way, float Seconds, float Usual);

/// <summary>
/// Дальний путь — пешком или через мастера телепортации: дойти до мастера, телепорт, от точки — пешком до цели. Время — по прямой ×
/// <see cref="Detour"/> на бег (перс полетит — длинное плечо по прямой на скорости полёта и со взлётом), у телепорта ещё <see cref="Overhead"/>; без телепорта — по оценке водителя, если она есть (пешком или лётом). Телепорт — только если быстрее пешего хотя бы на
/// <see cref="MinGain"/> с: иначе 200 монет и риск отказа не стоят того. Мастера дальше <see cref="MaxToMaster"/> не смотрим.
/// Одна пересадка: от точки первого мастера — к мастеру не дальше <see cref="MaxToMaster"/> от неё и его точкой к цели.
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

    /// <summary>Мастер дальше этого от перса (при пересадке — от точки) — не смотрим, м.</summary>
    public const float MaxToMaster = 600f;

    /// <summary>Точка ближе этого к мастеру — это его же место, не телепорт, м.</summary>
    private const float SamePlace = 50f;

    /// <summary>
    /// Лучший телепорт до цели или null — пешком; <paramref name="why"/> — почему (в лог). <paramref name="money"/> null — денег
    /// не знаем (сервер сам откажет); <paramref name="refused"/> — номера точек (<see cref="TeleportPoint.Id"/>), куда не перенесло;
    /// <paramref name="open"/> — открытые у перса (null — не знаем: пробуем любую); <paramref name="direct"/> — секунды до цели без
    /// телепорта по оценке водителя (пешком или лётом; null — нет: по прямой × <see cref="Detour"/>); <paramref name="flySpeed"/> — скорость
    /// полёта, если перс полетит (плечи длиннее <see cref="FlightChoice.MinDistance"/> — лётом, со взлётом <see cref="FlightChoice.TakeOffSeconds"/>);
    /// null — плечи бегом; <paramref name="flyFrom"/> — «путь более, м»: лётом плечи с дорогой (по прямой × <see cref="Detour"/>) длиннее этого,
    /// короче — как быстрее (<see cref="FlightChoice.Chooses"/>), 0 — все; <paramref name="toMasters"/> — секунды до мастеров (tid) по оценке водителя: у них плечо к мастеру — это
    /// время, а не по прямой (мастер на плато над ущельем: 316 м по прямой — больше 2 км в обход); <paramref name="map"/> — карта перса
    /// (<see cref="MapInfo.Id"/>): точки других карт (Морай, подземелья — координаты там свои) не берём; null — не знаем.
    /// </summary>
    public static TeleportChoice? Choose(Position here, Position goal, IEnumerable<TeleportMaster> masters, int? money, float runSpeed,
        ICollection<int> refused, out string why, IReadOnlyCollection<int>? open = null, float? direct = null, float? flySpeed = null,
        IReadOnlyDictionary<int, float>? toMasters = null, int? map = null, float flyFrom = 0)
    {
        var speed = Math.Max(1f, runSpeed);
        var walk = direct ?? here.HorizontalDistanceTo(goal) * Detour / speed;
        TeleportChoice? best = null;
        var poor = false;
        foreach (var master in masters)
        {
            var toMaster = here.HorizontalDistanceTo(master.At);
            float? known = toMasters is not null && toMasters.TryGetValue(master.Tid, out var s) ? s : null;
            if (toMaster > MaxToMaster)
                continue;
            foreach (var point in master.Points)
            {
                if (!Usable(point, master, refused, open, map))
                    continue;
                if (money is { } have && point.Fee > have)
                {
                    poor = true;
                    continue;
                }
                var start = (known ?? Leg(toMaster, speed, flySpeed, flyFrom)) + Overhead;
                Offer(point, null, start + Leg(point.Position.HorizontalDistanceTo(goal), speed, flySpeed, flyFrom));
                // Пересадка: мастер у точки и его точка ближе к цели
                foreach (var next in masters)
                {
                    var toNext = point.Position.HorizontalDistanceTo(next.At);
                    if (toNext > MaxToMaster || next.At.HorizontalDistanceTo(master.At) < SamePlace)
                        continue;
                    foreach (var then in next.Points)
                    {
                        if (then.Id == point.Id || !Usable(then, next, refused, open, map))
                            continue;
                        if (money is { } coins && point.Fee + then.Fee > coins)
                        {
                            poor = true;
                            continue;
                        }
                        Offer(point, then, start + Leg(toNext, speed, flySpeed, flyFrom) + Overhead
                            + Leg(then.Position.HorizontalDistanceTo(goal), speed, flySpeed, flyFrom));
                    }
                }

                void Offer(TeleportPoint first, TeleportPoint? then, float seconds)
                {
                    if (best is null || seconds < best.Seconds)
                        best = new TeleportChoice(master, first, seconds, walk, "", then);
                }
            }
        }

        if (best is null)
        {
            why = poor ? "пешком: на телепорт рядом не хватает денег" : "пешком: мастеров телепортации рядом нет";
            return null;
        }
        var last = best.Then ?? best.Point;
        var text = string.Format(CultureInfo.GetCultureInfo("ru-RU"),
            "{0} в {1:0} м, точка «{2}» в {3:0} м от цели (цена {4}): ~{5:0} с против ~{6:0} с {8} ({7:0} м)",
            best.Master.Name, here.HorizontalDistanceTo(best.Master.At),
            best.Then is null ? best.Point.Name : $"{best.Point.Name}», оттуда с пересадкой «{best.Then.Name}",
            last.Position.HorizontalDistanceTo(goal), best.Point.Fee + (best.Then?.Fee ?? 0), best.Seconds, walk,
            here.HorizontalDistanceTo(goal), direct is null ? "пешком" : "своим ходом по карте");
        if (best.Seconds > walk - MinGain)
        {
            why = $"пешком: телепорт не быстрее заметно — {text}";
            return null;
        }
        why = $"телепорт: {text}";
        return best with { Why = why };
    }

    // Точка этого мастера открыта, на нашей карте и не у него самого
    private static bool Usable(TeleportPoint point, TeleportMaster of, ICollection<int> refused, IReadOnlyCollection<int>? open, int? map)
        => !refused.Contains(point.Id) && (open is null || open.Contains(point.Id)) && (map is null || point.Map is not { } on || on == map)
            && point.Position.HorizontalDistanceTo(of.At) >= SamePlace;

    /// <summary>
    /// Перенос (<paramref name="ways"/> — готовые сейчас), который быстрее обычного пути (<paramref name="usual"/> с: своим ходом или через
    /// мастера) хотя бы на свой порог; подходят несколько — самый быстрый, поровну — первый в списке. Время: <see cref="Overhead"/>
    /// (подготовка и загрузка) и путь от места прибытия — по прямой своим ходом или через тамошнего мастера, если с ним быстрее на
    /// <see cref="MinGain"/>. null — ни один не стоит того. Остальное — как у <see cref="Choose"/>.
    /// </summary>
    public static JumpChoice? ChooseJump(Position goal, IEnumerable<JumpWay> ways, float usual, IReadOnlyCollection<TeleportMaster> masters,
        int? money, float runSpeed, ICollection<int> refused, IReadOnlyCollection<int>? open = null, float? flySpeed = null, int? map = null, float flyFrom = 0)
    {
        var speed = Math.Max(1f, runSpeed);
        JumpChoice? best = null;
        foreach (var way in ways)
        {
            var own = Leg(way.At.HorizontalDistanceTo(goal), speed, flySpeed, flyFrom);
            var ride = own;
            foreach (var master in masters)
            {
                var toMaster = way.At.HorizontalDistanceTo(master.At);
                if (toMaster > MaxToMaster)
                    continue;
                foreach (var point in master.Points)
                    if (Usable(point, master, refused, open, map) && !(point.Fee > money))
                        ride = Math.Min(ride, Leg(toMaster, speed, flySpeed, flyFrom) + Overhead
                            + Leg(point.Position.HorizontalDistanceTo(goal), speed, flySpeed, flyFrom));
            }
            var seconds = Overhead + (own - ride >= MinGain ? ride : own);
            if (usual - seconds >= way.MinGain && (best is null || seconds < best.Seconds))
                best = new JumpChoice(way, seconds, usual);
        }
        return best;
    }

    /// <summary>Плечо от <paramref name="here"/> до <paramref name="at"/> по прямой, как его считает <see cref="Choose"/>, с.</summary>
    public static float StraightLeg(Position here, Position at, float runSpeed, float? flySpeed, float flyFrom = 0)
        => Leg(here.HorizontalDistanceTo(at), Math.Max(1f, runSpeed), flySpeed, flyFrom);

    // Плечо как его пройдёт бот: длинное лётом (по прямой, со взлётом и посадкой), короткое — бегом с обходами
    private static float Leg(float meters, float runSpeed, float? flySpeed, float flyFrom)
    {
        var (road, air) = (meters * Detour, meters / Math.Max(1f, flySpeed ?? 1f));
        return flySpeed is not null && meters > FlightChoice.MinDistance && FlightChoice.Chooses(road / runSpeed, air, road, flyFrom)
            ? air + FlightChoice.TakeOffSeconds
            : road / runSpeed;
    }
}
