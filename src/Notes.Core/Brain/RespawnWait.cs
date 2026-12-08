using System;
using System.Linq;
using Notes.Core.Logging;
using Notes.Core.Resources;
using Notes.Core.Settings;
using Notes.Core.World;

namespace Notes.Core.Brain;

/// <summary>
/// Ждать у точки маршрута ресурс, который вот-вот появится, а не уходить к следующей: круг маршрута — те же ~10 мин, ушли за
/// секунды до появления — ресурс потерян на целый круг (05.12: выкопали в 15:20:56, на следующем круге в 15:30:44 «вся видна,
/// нужного нет» — не хватило ~12 с). Ждём, только если точно знаем, когда ресурс здесь пропал (<see cref="BrainContext.GoneResources"/>:
/// выкопали мы или пропал у нас на глазах), с тех пор прошло меньше <see cref="Respawn"/> и до появления не больше настройки
/// <see cref="RouteSettings.RespawnWaitSeconds"/>. Ждём не дольше <see cref="Limit"/>; у одной точки — раз за проход. Не поведение, а деталь обхода (<see cref="RouteBehavior"/>).
/// </summary>
public sealed class RespawnWait
{
    /// <summary>
    /// Ресурс появляется снова через столько после копки — по верхней границе: в журнале бота «появился снова через» чаще
    /// всего 10,2–10,3 мин (от пропажи до того, как бот снова его увидел), владелец выбрал 10,3. С ровными 10 мин бот прилетал
    /// на 10:05, считал, что ресурс уже должен стоять, и не ждал, хотя тот появлялся секунд через 10.
    /// </summary>
    public static readonly TimeSpan Respawn = TimeSpan.FromMinutes(10.3);

    /// <summary>Запас на разброс появления: ждём не дольше настройки и ещё столько.</summary>
    public static readonly TimeSpan Spread = TimeSpan.FromSeconds(15);

    private GoneResource? _for;
    private DateTime _since;
    // У этой точки на этом проходе уже ждали — второй раз не ждём
    private bool _done;

    /// <summary>Ждём сейчас.</summary>
    public bool Active => _for is not null;

    /// <summary>Ждали дольше <see cref="Limit"/>.</summary>
    public bool Expired(BrainContext c) => Active && c.Now - _since >= Limit(c);

    /// <summary>Ждём не дольше этого от начала ожидания: настройка и запас <see cref="Spread"/>.</summary>
    public static TimeSpan Limit(BrainContext c) => Ahead(c) + Spread;

    // До появления не больше этого — ждём у точки (настройка на вкладке «Ресы»)
    private static TimeSpan Ahead(BrainContext c) => TimeSpan.FromSeconds(c.Settings.Route.RespawnWaitSeconds);

    /// <summary>
    /// Чего ждать у точки: пропавший у нас на глазах нужный ей ресурс, до появления которого не больше настройки; из
    /// нескольких — кто появится первым. null — ждать нечего (не знаем, когда пропал, или до появления ещё долго).
    /// </summary>
    public static GoneResource? Soon(BrainContext c, RoutePoint point)
        => Ahead(c) <= TimeSpan.Zero ? null : c.GoneResources?.GoneNear(point.Position, point.Radius)
            .Where(g => point.Wants(g.Name) && c.Now >= g.Time && c.Now - g.Time < Respawn && g.Time + Respawn - c.Now <= Ahead(c))
            .OrderBy(g => g.Time)
            .FirstOrDefault();

    /// <summary>Начать ждать у точки, если есть чего и у неё на этом проходе ещё не ждали (одна строка в лог). true — ждём.</summary>
    /// <param name="index">Номер точки (с 0) — для лога.</param>
    public bool Start(BrainContext c, RoutePoint point, int index)
    {
        if (Active)
            return true;
        if (_done || Soon(c, point) is not { } gone)
            return false;

        (_for, _since) = (gone, c.Now);
        var who = gone.Who switch
        {
            "мы" => "выкопали мы",
            "другой" => "выкопал кто-то другой",
            _ => "пропал у меня на глазах",
        };
        c.Log.Info($"Точка {index + 1}: {gone.Name} {who} {Ago(c.Now - gone.Time)} назад — жду появления ~{Left(c).TotalSeconds:0} с");
        return true;
    }

    /// <summary>Ресурс появился: ждать больше нечего (одна строка в лог).</summary>
    public void Appeared(BrainContext c, int index, string name)
    {
        c.Log.Info($"Точка {index + 1}: {name} появился (ждал {(c.Now - _since).TotalSeconds:0} с) — копаю");
        End();
    }

    /// <summary>Не дождались: почему уходим — для строки «Точка N — …; дальше …».</summary>
    public string GiveUp(BrainContext c)
    {
        var why = $"{_for?.Name} не появился за {Limit(c).TotalSeconds:0} с";
        End();
        return why;
    }

    /// <summary>Для окна: «жду Алмазный карьер у точки 1/12, ~12 с».</summary>
    public string Status(BrainContext c, int index, int count)
    {
        var left = Left(c);
        return $"жду {_for?.Name} у точки {index + 1}/{count}" + (left > TimeSpan.Zero ? $", ~{Math.Ceiling(left.TotalSeconds):0} с" : "");
    }

    /// <summary>Другая точка или новый проход: забыть всё.</summary>
    public void Reset() => (_for, _done) = (null, false);

    private void End() => (_for, _done) = (null, true);

    // Сколько до ожидаемого появления
    private TimeSpan Left(BrainContext c) => _for is { } gone ? gone.Time + Respawn - c.Now : TimeSpan.Zero;

    // «9 мин 48 с»
    private static string Ago(TimeSpan t) => t.TotalMinutes >= 1 ? $"{(int)t.TotalMinutes} мин {t.Seconds} с" : $"{t.Seconds} с";
}
