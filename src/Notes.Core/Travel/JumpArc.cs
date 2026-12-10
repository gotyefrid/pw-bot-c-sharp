using System;

namespace Notes.Core.Travel;

/// <summary>
/// Прыжок и падение перса — одно место для поиска переходов, цены пути и водителя. Замер в игре: вверх 10 м/с, вниз ускорение
/// 10 м/с²; одинарный — +5 м через 1 с, земля через ~2 с; второй прыжок снова даёт 10 м/с вверх; вперёд — бег (после отрыва);
/// «стоять» в воздухе — падает отвесно. Высоты — над точкой отрыва, м; время — от нажатия, с.
/// <para>
/// Ускорение вниз — свойство карты: на картах с ограничением прыжка (подземелья, <see cref="GameFiles.JumpLimits"/>) — в 4 раза
/// больше (<see cref="Limited"/>): одинарный +1,25 м за 0,5 с в воздухе, двойной ~+2,3; спуск падает быстрее.
/// </para>
/// </summary>
public sealed class JumpArc
{
    /// <summary>Обычная карта: ускорение вниз 10 м/с².</summary>
    public static JumpArc Normal { get; } = new(10f);

    /// <summary>Карта с ограничением прыжка: ускорение вниз ×4.</summary>
    public static JumpArc Limited { get; } = new(40f);

    /// <summary>Дуга карты по флагу «ограничить прыжок».</summary>
    public static JumpArc For(bool limited) => limited ? Limited : Normal;

    private JumpArc(float gravity) => (Gravity, SecondTime) = (gravity, (Speed - SecondAt) / gravity);

    /// <summary>Скорость вверх после нажатия, м/с.</summary>
    public const float Speed = 10f;

    /// <summary>Ускорение вниз, м/с².</summary>
    public float Gravity { get; }

    /// <summary>Ограничен ли прыжок на карте этой дуги.</summary>
    public bool IsLimited => this == Limited;

    /// <summary>Двойной: второе нажатие, когда скорость вверх упала до этого, м/с (раньше набирает высоту — до стены уступа).</summary>
    public const float SecondAt = 4f;

    /// <summary>Через столько после первого нажатия — второе, с.</summary>
    public float SecondTime { get; }

    /// <summary>Запас до вершины дуги на модель: место приземления выше вершины без него — не берём, м (на край у вершины в игре не долетает).</summary>
    public const float RiseMargin = 0.5f;

    /// <summary>
    /// Надбавки к времени перехода, с: любой переход, второе нажатие, на модель — за метр выше <see cref="ModelFree"/>. У прыжка по
    /// склону своей надбавки нет: с ней прыжок вверх не находился и там, где в игре быстрее бега (склон 45°: бегом 3,8 с, с прыжком 2,9).
    /// </summary>
    public const float LinkExtra = 0.3f, SecondExtra = 0.5f, ModelExtra = 0.5f;

    /// <summary>Прыжок на модель до этой высоты — без надбавки за высоту (иначе путь лезет по крышам), м.</summary>
    public const float ModelFree = 2f;

    /// <summary>Двойной ли: второе нажатие (у спуска дуги нет — он падение, <see cref="FallTime"/>).</summary>
    public static bool Twice(NavLinkKind kind) => kind == NavLinkKind.Jump2;

    /// <summary>Высота через <paramref name="t"/> с после нажатия.</summary>
    public float Height(float t, NavLinkKind kind)
    {
        if (!Twice(kind) || t <= SecondTime)
            return Rise(t);
        return Rise(SecondTime) + Rise(t - SecondTime);
    }

    /// <summary>Вершина дуги, м: одинарный 5, двойной 9,2 (на ограниченной карте 1,25 и 2,3).</summary>
    public float Peak(NavLinkKind kind) => (Twice(kind) ? Rise(SecondTime) : 0) + Speed * Speed / (2 * Gravity);

    /// <summary>
    /// Предел подъёма места приземления, м: на модель — вершина без запаса (одинарный 4,5, двойной 8,7); на рельеф
    /// (<paramref name="ground"/>) — вершина (5; 9,2): края модели нет — стену рельефа дуга проходит подъёмом вдоль неё, на склон
    /// ноги садятся у самой вершины (замер на склоне 45°: вершина +5,0, сел на +4,6…4,7 через 1,3 с; уступ владельца: двойной, пик
    /// +9,5 при расчётной 9,2 — второе нажатие водитель даёт по снимку раз в 0,1 с, уже после <see cref="SecondAt"/>). Не долетел —
    /// промах водителя.
    /// </summary>
    public float MaxRise(NavLinkKind kind, bool ground = false) => Peak(kind) - (ground ? 0 : RiseMargin);

    /// <summary>Скорость вверх через <paramref name="t"/> с после нажатия, м/с (минус — падает).</summary>
    public float RiseSpeed(float t, NavLinkKind kind)
        => Speed - Gravity * (Twice(kind) && t > SecondTime ? t - SecondTime : t);

    /// <summary>Когда дуга на спуске опустится до высоты <paramref name="dh"/> (минус — ниже отрыва), с; выше вершины — null.</summary>
    public float? LandTime(float dh, NavLinkKind kind)
    {
        var start = Twice(kind) ? SecondTime : 0;
        var d = Speed * Speed - 2 * Gravity * (dh - Height(start, kind));
        return d < 0 ? null : start + (Speed + (float)Math.Sqrt(d)) / Gravity;
    }

    /// <summary>Отвесное падение с высоты <paramref name="h"/>, с.</summary>
    public float FallTime(float h) => h <= 0 ? 0 : (float)Math.Sqrt(2 * h / Gravity);

    /// <summary>
    /// Спуск: бег от начала перехода до обрыва (сетка отступает от края на ~1 м) и пока водитель узнает посадку (опора и высота два
    /// шага), с.
    /// </summary>
    public const float EdgeTime = 0.6f;

    /// <summary>
    /// Время перехода без надбавок, с: прыжок — пока дуга не опустится на место (не меньше бега по горизонтали). Спуск — бег с края:
    /// сорвавшись, перс падает и летит вперёд с бегом (над местом водитель даёт «стоять» — дальше отвесно), время — бег до места, но
    /// не меньше <see cref="EdgeTime"/> и падения (замер 1.3.6 и PWC: плита −1,4 м на 7 м — 1,5 с, −8,5 м на 6 м — 2,3 с, крыша −13 м
    /// на 10 м — 2,6 с). Прыжок на склон в гору
    /// выше вершины меньше чем на ступеньку (ноги встретили склон у вершины, место — на рельефе под ними) — как до вершины; выше —
    /// бесконечность.
    /// </summary>
    public float Time(NavLinkKind kind, float flat, float dh, float run)
    {
        if (kind == NavLinkKind.Descent)
            return Math.Max(flat / run, EdgeTime + FallTime(-dh));
        var peak = Peak(kind);
        var rise = dh > peak && dh <= peak + HostBody.StepHeight ? peak : dh;
        return LandTime(rise, kind) is { } t ? Math.Max(t, flat / run) : float.PositiveInfinity;
    }

    /// <summary>Надбавки к времени перехода, с (без них путь прыгает там, где можно пройти): <see cref="LinkExtra"/> и по виду.</summary>
    public static float Extra(NavLinkKind kind, NavLinkFlags flags, float dh)
    {
        var extra = LinkExtra;
        if (kind == NavLinkKind.Jump2)
            extra += SecondExtra;
        if (kind != NavLinkKind.Descent && (flags & NavLinkFlags.OntoModel) != 0 && dh > ModelFree)
            extra += ModelExtra * (dh - ModelFree);
        return extra;
    }

    /// <summary>
    /// Цена перехода в «ровных» метрах (<see cref="NavCosts"/>): (время + надбавки) × бег, но не меньше длины в 3D — оценка остатка
    /// A* — расстояние (спуск 30 м за 2,5 с иначе стоил бы меньше своей длины).
    /// </summary>
    public float Cost(NavLinkKind kind, NavLinkFlags flags, float dx, float dh, float dy, float run)
    {
        var flat = (float)Math.Sqrt(dx * dx + dy * dy);
        var full = (float)Math.Sqrt(flat * flat + dh * dh);
        return Math.Max(full, (Time(kind, flat, dh, run) + Extra(kind, flags, dh)) * run);
    }

    private float Rise(float t) => Speed * t - Gravity * t * t / 2;
}
