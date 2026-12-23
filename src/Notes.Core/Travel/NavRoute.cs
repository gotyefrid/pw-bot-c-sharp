using System;
using System.Collections.Generic;
using Notes.Core.World;

namespace Notes.Core.Travel;

/// <summary>Сетка у точки: водителю — идти напрямик (нет в складе), подождать (грузится) или искать путь (готово).</summary>
public enum NavPlace
{
    /// <summary>За краем карты.</summary>
    OffMap,

    /// <summary>Часть квадрата не построена (строитель ещё не дошёл) — идти напрямик.</summary>
    NotBuilt,

    /// <summary>Часть в складе есть, грузится в память (или читается Местность) — подождать.</summary>
    Loading,

    Ready,
}

public enum NavRouteStatus
{
    /// <summary>Путь до цели.</summary>
    Found,

    /// <summary>Цель недостижима или далеко от сетки — путь до ближайшего места.</summary>
    Nearest,

    /// <summary>У начала или цели квадрат не построен.</summary>
    NoMesh,

    /// <summary>Сетка у начала или цели грузится; или цель не достигнута, а куски вокруг ещё грузятся.</summary>
    Loading,

    /// <summary>Поиск не уложился в предел — точки до лучшего места, что успел найти.</summary>
    TooLong,

    /// <summary>Начало вне сетки: рядом нет пола (внутри тела, за краем карты).</summary>
    StartOff,

    /// <summary>Цель вне сетки: рядом нет пола. Или цель недостижима, а поиск не прошёл ни одного места.</summary>
    GoalOff,
}

/// <summary>
/// Точка пути: место (высота — пол Местности, ближайший к высоте сетки), вид пола отрезка от неё к следующей (у последней — её
/// пола), высота сетки в этой точке (сетка без уточнения высоты — на холмах врёт; разница — замер ошибки). Вид перехода
/// (<see cref="NavArea.Descent"/>…<see cref="NavArea.SlopeJump"/>) — точка его начала, следующая — место приземления.
/// </summary>
public readonly record struct NavPoint(Position At, NavArea Area, float MeshHeight);

/// <summary>Ответ поиска пути по земле.</summary>
public sealed record NavRoute(NavRouteStatus Status, string Reason, IReadOnlyList<NavPoint> Points)
{
    /// <summary>Длина пути в 3D, м.</summary>
    public float Length { get; init; }

    /// <summary>Оценка времени: бег 5,1 м/с, вплавь 3 м/с, склон ×(1 + (dh/d)²), переход — по <see cref="JumpArc.Time"/>, с.</summary>
    public float Seconds { get; init; }

    /// <summary>
    /// Цена по сетке, как её считает поиск, — в «ровных метрах» (<see cref="NavCosts"/>: вода, полоса у стен, агр, склон): водитель
    /// сравнивает её с ценой остатка старого пути (<see cref="NavMap.RouteCost"/>).
    /// </summary>
    public float Cost { get; init; }

    public TimeSpan SearchTime { get; init; }

    /// <summary>Шагов A* (многоугольников).</summary>
    public int Iterations { get; init; }

    /// <summary>Квадрат, из-за которого нет сетки или ждём; null — не про это.</summary>
    public int? Quad { get; init; }

    /// <summary>Нет сетки: доля частей квадрата <see cref="Quad"/>, что уже в складе (0…1); null — не про это.</summary>
    public float? Built { get; init; }

    /// <summary>Есть по чему идти (хоть до ближайшего места).</summary>
    public bool HasPath => Points.Count > 1;

    /// <summary>
    /// Секунды пути, если он доводит до <paramref name="target"/>: найден или до ближайшего места не дальше <paramref name="reach"/> от
    /// неё (NPC стоит в коробке, ресурс на камне — путь кончается у края, «ближайшее место»); иначе null.
    /// </summary>
    public float? SecondsTo(Position target, float reach)
        => Status == NavRouteStatus.Found
           || Status == NavRouteStatus.Nearest && HasPath && Points[Points.Count - 1].At.DistanceTo(target) <= reach
            ? Seconds
            : null;

    public static NavRoute Fail(NavRouteStatus status, string reason, int? quad = null) => new(status, reason, []) { Quad = quad };
}

/// <summary>NPC — запрет для пути: ноги и тело по модели (0 — неизвестно). Id — свой у каждого (WID).</summary>
/// <param name="Stone">«Камень грез»: его обходит и полёт (<see cref="AirBall"/>), остальных NPC — только путь по земле.</param>
public readonly record struct NavNpc(long Id, Position Feet, float Radius, float Height, bool Stone = false)
{
    /// <summary>
    /// «Камень грез» (номер вида общий у серверов): стоит в городах рядом с мастерами телепорта, в его теле сервер откидывает назад.
    /// Модель — неровная глыба до 1,2 м от ног; радиус — с запасом и не меньше этого и тогда, когда клиент её ещё не загрузил
    /// (до этого тело в памяти — как у человека, 0,4 м). Обход — от 2,35 м до середины, подойти на дальность разговора (3 м) можно.
    /// </summary>
    internal const int DreamStone = 13191;
    internal const float DreamStoneRadius = 1.6f;

    /// <summary>Препятствие по NPC из снимка мира.</summary>
    public static NavNpc Of(NpcInfo n)
        => new(n.Wid, n.Position, n.Tid == DreamStone ? Math.Max(n.Body?.Radius ?? 0, DreamStoneRadius) : n.Body?.Radius ?? 0, n.Body?.Height ?? 0,
            n.Tid == DreamStone);

    // Модель камня — до стольких метров от ног; запас на срезанный поворот: точка обхода считается пройденной за AirDrive.PointReached до неё, м
    private const float DreamStoneHeight = 3.9f, CornerCut = 1f;

    /// <summary>
    /// Камень для полёта — неподвижный шар, как место застревания: ноги перса вне его — тело (полуширина 0,5 м) камня не задевает. Радиус — без запаса от агра (поиск прибавляет запас ко всем шарам). Id отрицательный: не моб.
    /// </summary>
    internal NavMob AirBall(float margin)
    {
        const float half = DreamStoneHeight / 2, side = DreamStoneRadius + 0.5f;
        return new NavMob(-Id, Feet with { Height = Feet.Height + half }, (float)Math.Sqrt(side * side + half * half) + CornerCut - margin, OnGround: false);
    }
}

/// <summary>
/// Моб, нападающий сам: где он и радиус агра, м. Id — свой у каждого (WID). <paramref name="OnGround"/> — ходит только по земле
/// (или среда неизвестна): в полёте над его шаром безопасно, сбоку он может повернуть к нам (<see cref="AirCosts.NearBand"/>).
/// </summary>
public readonly record struct NavMob(long Id, Position At, float AggroRadius, bool OnGround = true);
