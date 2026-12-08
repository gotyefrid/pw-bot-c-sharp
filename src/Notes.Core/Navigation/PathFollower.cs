using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.World;

namespace Notes.Core.Navigation;

/// <summary>Что делать на этом ходу ведения по пути.</summary>
public enum FollowState
{
    /// <summary>Послать команду «напрямик» в <see cref="FollowStep.Point"/> (по земле — бег, в воздухе — полёт).</summary>
    Go,

    /// <summary>Команда уже идёт — ждать.</summary>
    Wait,

    /// <summary>Дошли до цели.</summary>
    Arrived,

    /// <summary>Не дойти: пути нет или застряли — причина в <see cref="FollowStep.Note"/>.</summary>
    Failed,

    /// <summary>
    /// Прыгнуть к <see cref="FollowStep.Point"/> (какой — <see cref="FollowStep.Kind"/>): ведёт <see cref="JumpRun"/>, потом —
    /// <see cref="PathFollower.JumpDone"/>; пока прыгаем, <see cref="PathFollower.Tick"/> не звать.
    /// </summary>
    Jump,
}

/// <summary>Ход ведения: что делать, куда слать, и что сказать в лог (новый путь, застряли; null — нечего).</summary>
public readonly record struct FollowStep(FollowState State, Position? Point = null, string? Note = null, JumpKind Kind = JumpKind.Single)
{
    /// <summary>
    /// <see cref="Note"/> — рядовой новый путь: почти тот же, что остаток старого (по длине и по месту не дальше
    /// <see cref="PathFollower.MinorChange"/>) — писать не важно (в полёте длина просто убывает по ходу).
    /// </summary>
    public bool Minor { get; init; }
}

/// <summary>
/// Ведение по нашему пути (<see cref="PathPlanner"/>): каждый ход говорит, куда послать команду «напрямик», дошли ли, застряли ли.
/// Сам в игру ничего не шлёт — шлёт вызывающий (бот, Probe), поэтому одно ведение на всех и проверяется без игры.
/// <para>
/// Путь пересчитывается от текущего места раз в <see cref="ReplanPeriod"/> (мобы двигаются, видно новых; от нового места прямая
/// часто уже свободна — угол срезается сам), и сразу, если застряли. Новый путь заменяет старый, только если старый стал
/// непроходим (препятствие; в воздухе — и агр) или новый заметно быстрее (<see cref="KeepIfFaster"/>; по земле агр — в цене пути,
/// см. <see cref="PathPlanner.StillGood"/>). Точка пути пройдена — ближе <see cref="Reached"/> (по земле —
/// по горизонтали, в воздухе — в 3D): допуск игры в 2 м здесь не годится, срезает углы о стену. Стоим на месте
/// <see cref="StuckTime"/> — команду ещё раз, потом пересчёт; <see cref="MaxStucks"/> раз подряд — не дойти. Бежит, а к точке команды
/// не ближе <see cref="BounceTime"/> — тоже застрял: клиент пустил сквозь тело, а сервер отбрасывает назад (Камень грёз, 08.12), перс
/// сдвигается туда-сюда, но не продвигается.
/// </para>
/// <para>
/// По земле место, где застряли, запрещается (<see cref="Blocks"/>): впереди по ходу ставится столб, как NPC (<see cref="GroundPillar"/>),
/// и путь пересчитывается в обход — файлы клиента не знают всего, во что упирается перс (растяжка шатра, 08.12). Столбы живут, пока
/// живёт ведение; больше <see cref="MaxBlocks"/> — не дойти: не кружить на месте.
/// </para>
/// <para>
/// По земле полов в одном месте бывает несколько (дорога и мост над ней, земля и плита): точка пути пройдена и цель достигнута,
/// только если перс ещё и на её этаже — ноги не дальше <see cref="FloorGap"/> по высоте от пола точки. Стоим — сдвиг меньше
/// <see cref="StuckMove"/> в 3D: сошёл с плиты вниз на месте — сдвинулся, а не застрял.
/// </para>
/// <para>
/// По земле дальняя цель (дальше <see cref="Horizon"/>) и обход, которого не видит точный поиск (подъём на стену в сотнях метров от
/// ворот), — по грубому пути до самой цели (<see cref="PathPlanner.PlanFar"/>, клетки 4 м, хребты и озёра он видит), а точный путь —
/// этапом: на <see cref="Horizon"/> м по грубому; по мере хода этап сдвигается дальше. Грубая карта места запоминается — пересчёт по
/// ходу дешёвый. В воздухе этап — <see cref="Horizon"/> м по прямой к цели (загорожена — чуть в сторону); так же и по земле, пока
/// место для грубого пути читается или грубого пути нет.
/// </para>
/// </summary>
public sealed class PathFollower
{
    public static readonly TimeSpan ReplanPeriod = TimeSpan.FromSeconds(0.5);

    /// <summary>Дальше этого путь считается по этапам такой длины, м (по горизонтали; по земле — по грубому пути).</summary>
    public const float Horizon = 200f;

    // До конца этапа по пути осталось меньше этого (а цель дальше) — новый этап, даже если старый путь ещё годится
    private const float StageLeft = Horizon / 2;

    // Этап загорожен (точка в горе, в доме) — пробуем такие повороты от направления на цель, градусы
    private static readonly int[] StageTurns = [0, 20, -20, 45, -45, 70, -70, 90, -90];
    public static readonly TimeSpan StuckTime = TimeSpan.FromSeconds(1.5);
    public const float StuckMove = 0.3f;
    public const int MaxStucks = 4;

    /// <summary>Столько не ближе к точке команды хотя бы на <see cref="StuckMove"/> — застрял, даже если сдвигается (отбрасывает).</summary>
    public static readonly TimeSpan BounceTime = TimeSpan.FromSeconds(2.5);

    /// <summary>Больше стольких запрещённых мест (<see cref="Blocks"/>) — не дойти.</summary>
    public const int MaxBlocks = 8;

    /// <summary>Запрещённое место — столб такого радиуса, м, центр — на столько впереди перса по ходу (<see cref="BlockAhead"/>).</summary>
    public const float BlockRadius = 0.7f;

    /// <summary>
    /// Центр столба — впереди перса на столько, м: перс (радиус пути 0,6) уже в круге столба и может только выйти из него (как от
    /// NPC, в которого упёрся), а вперёд — в обход.
    /// </summary>
    public const float BlockAhead = 1.2f;

    private readonly List<GroundPillar> _blocks = [];

    /// <summary>Запрещённые места: где застряли по земле (для показа и лога).</summary>
    public IReadOnlyList<GroundPillar> Blocks => _blocks;

    /// <summary>Новый путь берём, только если он быстрее остатка старого хотя бы на 10 % (и на полсекунды).</summary>
    public const float KeepIfFaster = 0.9f;

    private readonly PathPlanner _planner;
    private PathMode _mode;
    private PlannedPath? _path;
    private int _next;
    private DateTime _plannedAt = DateTime.MinValue;
    private Position? _sent;
    private Position _lastPlace;
    private DateTime _movedAt;
    // Точка команды, ближе всего к ней (3D) и когда стало ближе: перс сдвигается, а к ней не ближе — отбрасывает
    private Position? _aim;
    private float _closest;
    private DateTime _closerAt;
    private int _stucks;
    // Прыжок к точке с этим номером уже дан (ждём JumpDone); не вышло столько раз — дальше без прыжков
    private int _jumpGiven = -1;
    private int _jumpFails;

    /// <summary>Столько раз прыжок не вышел — путь дальше без прыжков.</summary>
    public const int MaxJumpFails = 2;

    /// <summary>Сели ближе этого к точке прыжка (по горизонтали) — прыжок вышел, м. И на её этаже (<see cref="FloorGap"/>).</summary>
    public const float JumpLanded = 3f;

    /// <summary>
    /// По земле перс на этаже точки, если его ноги и пол точки расходятся по высоте не больше этого, м. Перс опирается на самое
    /// высокое место пола в круге тела: на пандусе 28° он до 0,3 м выше плоскости под центром, а у точки стоит не ровно в ней (до
    /// <see cref="Reached"/> 0,5 м — ещё ±0,27 м по пандусу); уступ до 0,6 м перс берёт шагом — это тот же этаж. Соседний этаж —
    /// не ближе уступа, который шагом не взять (плиты в городе — 1,4 м), а мост — выше роста (1,8 м). 1 м — между ними.
    /// </summary>
    public const float FloorGap = 1f;

    /// <param name="tolerance">До цели ближе — дошли, м (по земле — по горизонтали).</param>
    /// <param name="cruise">Высота перелёта в воздухе (<see cref="AirPathOptions.Cruise"/>); null — не держим.</param>
    public PathFollower(PathPlanner planner, Position goal, PathMode mode, float tolerance = 1f, float? cruise = null)
    {
        Cruise = cruise;
        _planner = planner;
        Goal = goal;
        _mode = mode;
        Tolerance = tolerance;
    }

    public Position Goal { get; }
    public float Tolerance { get; }

    /// <summary>Высота перелёта в воздухе; null — не держим.</summary>
    public float? Cruise { get; }
    public PathMode Mode => _mode;

    /// <summary>Текущий путь (для показа); null — ещё не строили.</summary>
    public PlannedPath? Path => _path;

    /// <summary>Сколько раз пересчитали путь (для лога).</summary>
    public int Replans { get; private set; }

    /// <summary>Номер точки пути, к которой идём сейчас (до неё — пройдено).</summary>
    public int Next => _next;

    /// <summary>Точка пути, к которой идём сейчас.</summary>
    public Position? Target => _path is { Found: true } p && _next < p.Points.Count ? p.Points[_next] : null;

    /// <summary>Точка пройдена ближе этого, м: по земле — 0,5 (по горизонтали, и на её этаже — <see cref="FloorGap"/>), в воздухе — 1.</summary>
    public float Reached => _mode == PathMode.Ground ? 0.5f : 1f;

    /// <summary>Перс сел или взлетел — дальше вести так (путь пересчитается сразу).</summary>
    public void SwitchMode(PathMode mode)
    {
        if (mode == _mode)
            return;
        _mode = mode;
        _plannedAt = DateTime.MinValue;
    }

    /// <summary>
    /// Ход ведения: где перс сейчас, когда, шары агра (null — не обходить) и NPC, которых обходить по земле
    /// (<see cref="GroundPillar.FromNpcs"/>; null — не смотрим).
    /// </summary>
    public FollowStep Tick(DateTime now, Position here, IReadOnlyList<AirDanger>? dangers = null, IReadOnlyList<GroundPillar>? npcs = null)
    {
        var given = npcs;
        npcs = WithBlocks(given);
        if (Distance(here, Goal) <= Tolerance && OnGoalFloor(here))
            return new FollowStep(FollowState.Arrived);

        // Стоим ли: с прошлого сдвига меньше StuckMove за StuckTime (в 3D: спуск с плиты или подъём по ступеням на месте — сдвиг)
        if (_sent is null || here.DistanceTo(_lastPlace) > StuckMove)
            (_lastPlace, _movedAt) = (here, now);
        // Счёт застреваний подряд сбрасывает только продвижение к точке: отбрасывает — сдвиг есть, а продвижения нет
        if (_sent is { } aim)
        {
            var left = here.DistanceTo(aim);
            if (_aim != aim || left < _closest - StuckMove)
            {
                if (_aim == aim)
                    _stucks = 0;
                (_aim, _closest, _closerAt) = (aim, left, now);
            }
        }
        var standing = _sent is not null && now - _movedAt >= StuckTime;
        var bounced = !standing && _sent is not null && now - _closerAt >= BounceTime;
        var stuck = standing || bounced;
        string? note = null;
        if (stuck)
        {
            if (++_stucks > MaxStucks)
                return new FollowStep(FollowState.Failed, Note: $"застрял {MaxStucks} раза подряд, до цели {Distance(here, Goal):0.0} м");
            var why = standing
                ? $"стою {StuckTime.TotalSeconds:0.0} с"
                : $"бегу, а к точке не ближе {BounceTime.TotalSeconds:0.0} с (отбрасывает)";
            note = $"{why} — пересчитываю путь";
            if (_mode == PathMode.Ground && Block(here) is { } block)
            {
                if (_blocks.Count >= MaxBlocks)
                    return new FollowStep(FollowState.Failed, Note: $"застрял в {MaxBlocks} местах, до цели {Distance(here, Goal):0.0} м");
                _blocks.Add(block);
                npcs = WithBlocks(given);
                // Путь, который уже считается в фоне, — без этого места: не ждать его
                _planning = null;
                note = $"{why} — место впереди ({block.X:0.0}; {block.Y:0.0}) запрещаю, пересчитываю путь в обход";
            }
            _movedAt = now;
            _aim = null;
            _sent = null;
            _plannedAt = DateTime.MinValue;
        }

        if (stuck)
            _stuckReplan = true;
        // Добежали до места прыжка — прыгаем по этому пути, не пересчитывая: новый путь от этого места выбрал бы разбег рядом,
        // и перс бегал бы между двумя такими местами, не прыгая
        if (!stuck && _path is { Found: true } current && _mode == PathMode.Ground)
        {
            while (_next < current.Points.Count - 1 && At(here, current, _next, Reached))
                _next++;
            if (current.Jumps.ContainsKey(_next - 1) && At(here, current, _next - 1, Reached * 2))
                return Proceed(here, note);
        }
        PlannedPath? fresh = null;
        var minor = false;
        if (Background)
        {
            // Путь считается в фоне (на горах с прыжками — секунды): пока считается, идём по старому — не стоим на каждой точке
            if (_planning is { IsCompleted: true } done)
            {
                _planning = null;
                fresh = done.Status == System.Threading.Tasks.TaskStatus.RanToCompletion ? done.Result : null;
            }
            if (_planning is null && fresh is null && (_path is null || now - _plannedAt >= ReplanPeriod))
            {
                var from = here;
                var widened = Widen(dangers);
                _planning = System.Threading.Tasks.Task.Run(() => PlanStage(from, widened, npcs));
                _plannedAt = now;
            }
            if (fresh is null && _path is null)
                return new FollowStep(FollowState.Wait, Note: note);
        }
        else if (_path is null || now - _plannedAt >= ReplanPeriod)
        {
            fresh = PlanStage(here, Widen(dangers), npcs);
            _plannedAt = now;
        }

        if (fresh is { } path)
        {
            // Новый путь — с запасом к агру, годность старого — без запаса: моб сдвинулся на пару шагов — путь ещё годится
            // (30.11: без запаса путь ложился вплотную к агру, и каждый шаг моба давал новый — перс топтался 7 с)
            var wasStuck = _stuckReplan;
            _stuckReplan = false;
            // Старый путь годится и новый не быстрее заметно — идём старым: у цели соседние клетки сетки меняются от пересчёта
            // к пересчёту, и перс петлял бы между ними (30.11, Probe go в воздухе). Этапы сравниваем вместе с прямой от конца
            // этапа до цели; до конца старого этапа осталось мало — берём новый
            var keep = _path is not null && !wasStuck && !(_jumpFails >= MaxJumpFails && _path.Jumps.Count > 0) && StillGood(here, dangers, npcs) is { } left
                       && !StageEnding(here)
                       && (!path.Found || Estimate(path, path.Seconds) > Estimate(_path, left) * KeepIfFaster - 0.5f);
            if (path.Found && !keep)
            {
                if (note is null)
                {
                    note = _path is null ? $"путь: {path}" : $"новый путь: {path}";
                    minor = _path is not null && Same(path);
                }
                _path = path;
                _next = Background ? Nearest(path, here) : 1;
                Replans++;
            }
            else if (!path.Found && _path is null)
            {
                return new FollowStep(FollowState.Failed, Note: path.ToString());
            }
        }

        var result = Proceed(here, note);
        return minor ? result with { Minor = true } : result;
    }

    // NPC и запрещённые места вместе: столбы пути (без запрещённых — как дали)
    private IReadOnlyList<GroundPillar>? WithBlocks(IReadOnlyList<GroundPillar>? npcs)
        => _blocks.Count == 0 ? npcs : [.. npcs ?? [], .. _blocks];

    // Столб впереди перса — куда он шёл (последняя команда, иначе точка пути); не знаем куда — null
    private GroundPillar? Block(Position here)
    {
        var toward = _sent ?? Target;
        if (toward is not { } t || here.HorizontalDistanceTo(t) < 0.1f)
            return null;
        var d = here.HorizontalDistanceTo(t);
        float dx = (t.X - here.X) / d, dy = (t.Y - here.Y) / d;
        // По высоте — этаж перса: от ног вниз на метр и вверх на 3 (мост над головой и дорога под мостом не запрещаются)
        return new GroundPillar(here.X + dx * BlockAhead, here.Y + dy * BlockAhead, here.Height - 1, BlockRadius, 4);
    }

    /// <summary>Новый путь — почти тот же, что остаток старого, если длиннее или короче не больше чем на столько и ни одной точкой не дальше от него, м.</summary>
    public const float MinorChange = 3f;

    // Новый путь почти совпадает с остатком старого: длина та же (± MinorChange) и все его точки — у остатка. Остаток — от начала нового
    // пути: в фоне тот считается от места полсекунды назад (в полёте это до 4 м)
    private bool Same(PlannedPath fresh)
    {
        var old = new List<Position> { fresh.Points[0] };
        for (var i = _next; i < _path!.Points.Count; i++)
            old.Add(_path.Points[i]);
        var length = 0f;
        for (var i = 1; i < old.Count; i++)
            length += Distance(old[i - 1], old[i]);
        return Math.Abs(fresh.Length - length) <= MinorChange && fresh.Points.All(p => ToLine(p, old) <= MinorChange);
    }

    // До ломаной, м (по земле — по горизонтали)
    private float ToLine(Position p, List<Position> line)
    {
        var best = Distance(p, line[0]);
        for (var i = 1; i < line.Count; i++)
        {
            Position a = line[i - 1], b = line[i];
            float dx = b.X - a.X, dy = b.Y - a.Y, dh = _mode == PathMode.Ground ? 0 : b.Height - a.Height;
            var len2 = dx * dx + dy * dy + dh * dh;
            var t = len2 == 0 ? 0 : Math.Max(0, Math.Min(1, ((p.X - a.X) * dx + (p.Y - a.Y) * dy + (_mode == PathMode.Ground ? 0 : (p.Height - a.Height) * dh)) / len2));
            best = Math.Min(best, Distance(p, new Position(a.X + dx * t, a.Height + (b.Height - a.Height) * t, a.Y + dy * t)));
        }
        return best;
    }

    // Пройденные точки — дальше, и команда к текущей (прыжок — один раз)
    private FollowStep Proceed(Position here, string? note)
    {
        // Пройденные точки — дальше (последнюю — нет: это цель, до неё — Tolerance)
        var points = _path!.Points;
        while (_next < points.Count - 1 && At(here, _path, _next, Reached))
            _next++;
        var target = points[_next];

        // Сюда — прыжком: один раз, дальше ждём JumpDone
        if (_mode == PathMode.Ground && _path.Jumps.TryGetValue(_next - 1, out var twice) && _jumpGiven != _next)
        {
            _jumpGiven = _next;
            _sent = null;
            return new FollowStep(FollowState.Jump, target, note, twice);
        }

        if (_sent is { } sent && Distance(sent, target) < 0.3f)
            return new FollowStep(FollowState.Wait, Note: note);
        _sent = target;
        return new FollowStep(FollowState.Go, target, note);
    }

    /// <summary>Прыжок кончился (сели): рядом с его точкой — дальше по пути; нет — путь заново (после <see cref="MaxJumpFails"/> — без прыжков).</summary>
    /// <returns>Прыжок вышел.</returns>
    public bool JumpDone(DateTime now, Position here)
    {
        // Сели рядом и на этаж точки: на плиту прыгали, а сели у её края внизу — не вышло
        var ok = _path is { Found: true } path && _next < path.Points.Count && At(here, path, _next, JumpLanded);
        if (ok && _next < _path!.Points.Count - 1)
            _next++;
        if (!ok)
        {
            _jumpFails++;
            _plannedAt = DateTime.MinValue;
        }
        _jumpGiven = -1;
        _sent = null;
        _aim = null;
        (_lastPlace, _movedAt) = (here, now);
        return ok;
    }

    /// <summary>
    /// Путь считать в фоне: <see cref="Tick"/> не ждёт расчёта и ведёт по старому пути, новый подхватывает, когда готов (бот, Probe).
    /// false — считать прямо в <see cref="Tick"/> (проверки без игры).
    /// </summary>
    public bool Background { get; init; }

    private System.Threading.Tasks.Task<PlannedPath>? _planning;
    private bool _stuckReplan;

    // Путь посчитан от места, где перс был раньше: к какой точке идти теперь — за ближайшей (с учётом этажа), если мимо неё уже идём
    // к следующей
    private int Nearest(PlannedPath path, Position here)
    {
        var points = path.Points;
        var best = 1;
        for (var i = 1; i < points.Count; i++)
            if (Apart(here, path, i) < Apart(here, path, best))
                best = i;
        if (best < points.Count - 1 && !path.Jumps.ContainsKey(best)
            && Distance(here, points[best + 1]) < Distance(points[best], points[best + 1]))
            best++;
        return best;
    }

    /// <summary>Запас к агру при построении пути (сверх годности старого), м.</summary>
    public const float DangerSlack = 2f;

    private static IReadOnlyList<AirDanger>? Widen(IReadOnlyList<AirDanger>? dangers)
        => dangers?.Select(d => d with { Radius = d.Radius + DangerSlack }).ToList();

    /// <summary>
    /// Путь отсюда так, как его построит ведение (для показа и Probe): до цели, а дальнюю — этапом. <paramref name="dangers"/> — как
    /// у <see cref="Tick"/> (запас к агру добавится сам).
    /// </summary>
    public PlannedPath PlanFrom(Position here, IReadOnlyList<AirDanger>? dangers = null, IReadOnlyList<GroundPillar>? npcs = null)
        => PlanStage(here, Widen(dangers), npcs);

    // Цель рядом, а точный поиск пути к ней не нашёл (обход дальше его прямоугольника) — дальше сразу по грубому пути, не повторяя
    // долгий неудачный поиск на каждом пересчёте
    private bool _detour;

    // Путь до цели или до этапа в Horizon м в её сторону
    private PlannedPath PlanStage(Position here, IReadOnlyList<AirDanger>? dangers, IReadOnlyList<GroundPillar>? npcs)
    {
        var flat = here.HorizontalDistanceTo(Goal);
        if (_mode == PathMode.Ground)
            return PlanGround(here, flat, dangers, npcs);
        if (flat <= Horizon)
            return _planner.Plan(here, Goal, _mode, dangers, Cruise, NoJumps, npcs);
        return StraightStage(here, flat, dangers, npcs);
    }

    /// <summary>
    /// По земле. Цель ближе <see cref="Horizon"/> — точный путь прямо к ней (как всегда); не нашёлся (обход — подъём на стену в сотнях
    /// метров, а точный поиск смотрит прямоугольник вокруг начала и цели) — по грубому пути (<see cref="PathPlanner.PlanFar"/>). Цель
    /// дальше — сразу по грубому: этап — <see cref="Horizon"/> м по нему, а не по прямой к цели (там бывает хребет или озеро). Грубого
    /// пути нет (подняться можно только прыжком — грубая карта прыжков не знает) — как раньше: этап по прямой; не вышло и так —
    /// причина от грубого пути (где он оборвался).
    /// </summary>
    private PlannedPath PlanGround(Position here, float flat, IReadOnlyList<AirDanger>? dangers, IReadOnlyList<GroundPillar>? npcs)
    {
        PlannedPath? direct = null;
        if (flat <= Horizon && !_detour)
        {
            direct = _planner.Plan(here, Goal, _mode, dangers, Cruise, NoJumps, npcs);
            if (direct.Found)
                return direct;
        }
        // Место для грубого пути до дальней цели ещё читается (впервые — до минуты): пока — этапом по прямой, чтобы не стоять (без фона,
        // в проверках, — ждём чтения здесь же)
        else if (flat > Horizon && Background && !_planner.ReadyFar(here, Goal)
                 && StraightStage(here, flat, dangers, npcs) is { Found: true } meanwhile)
        {
            return meanwhile;
        }
        var far = _planner.PlanFar(here, Goal, dangers, NoJumps, npcs, Horizon);
        if (far.Found)
        {
            _detour |= direct is not null;
            return far;
        }
        if (direct is not null)
            return far.Problem is { } why && why.StartsWith("к цели не подойти", StringComparison.Ordinal) ? far : direct with { Problem = $"{direct.Problem}; грубый путь: {far.Problem}" };
        if (flat <= Horizon)
            return _planner.Plan(here, Goal, _mode, dangers, Cruise, NoJumps, npcs) is { Found: true } near ? near : far;
        return StraightStage(here, flat, dangers, npcs) is { Found: true } straight ? straight : far;
    }

    // Этап по прямой к цели: Horizon м в её сторону (загорожена — чуть в сторону)
    private PlannedPath StraightStage(Position here, float flat, IReadOnlyList<AirDanger>? dangers, IReadOnlyList<GroundPillar>? npcs)
    {

        var dx = (Goal.X - here.X) / flat;
        var dy = (Goal.Y - here.Y) / flat;
        PlannedPath? first = null;
        foreach (var turn in StageTurns)
        {
            var a = turn * Math.PI / 180;
            float cx = (float)(dx * Math.Cos(a) - dy * Math.Sin(a)), cy = (float)(dx * Math.Sin(a) + dy * Math.Cos(a));
            // Высота этапа: по земле — пол у рельефа; в воздухе — своя (есть высота перелёта — она), но не ниже 10 м над землёй и не выше
            // потолка
            float sx = here.X + cx * Horizon, sy = here.Y + cy * Horizon;
            var level = new Position(sx, here.Height, sy);
            var ground = _planner.SpaceAround(here, level).Ground(sx, sy);
            var air = Cruise is { } cruise ? Math.Max(cruise, here.Height) : here.Height;
            if (ground is { } under)
                air = Math.Max(air, under + 10);
            air = Math.Min(air, Math.Max(_planner.Air.Ceiling ?? air, here.Height));
            var height = air;
            // По земле — пол у рельефа там, как его возьмёт путь: плита на рельефе — её верх, вода — поверхность; без моделей — рельеф
            if (_mode == PathMode.Ground)
                height = ground is { } bottom && _planner.FloorOf(here, level, new Position(sx, bottom, sy)) is { } floor
                    ? floor.Height
                    : ground ?? here.Height;
            var stage = new Position(sx, height, sy);
            var path = _planner.Plan(here, stage, _mode, dangers, Cruise, NoJumps, npcs);
            if (path.Found)
                return path;
            first ??= path;
        }
        return first!;
    }

    private bool NoJumps => !Jumps || _jumpFails >= MaxJumpFails;

    /// <summary>Можно прыгать (настройка игрока); false — путь без прыжков.</summary>
    public bool Jumps { get; set; } = true;

    // Секунды пути плюс остаток от его конца до цели: по грубому пути (этап дальнего пути), иначе — по прямой
    private float Estimate(PlannedPath path, float seconds)
    {
        if (path.Rest is { } rest)
            return seconds + rest;
        var end = path.Points[path.Points.Count - 1];
        var speed = _mode == PathMode.Ground ? _planner.Run : _planner.Fly;
        return seconds + Distance(end, Goal) / speed;
    }

    // Идём по этапу (не до самой цели), и до его конца по пути осталось меньше StageLeft
    private bool StageEnding(Position here)
    {
        if (_path is not { Found: true } path)
            return false;
        var points = path.Points;
        var end = points[points.Count - 1];
        if (Distance(end, Goal) <= Tolerance)
            return false;
        var left = _next < points.Count ? Distance(here, points[_next]) : Distance(here, end);
        for (var i = _next + 1; i < points.Count; i++)
            left += Distance(points[i - 1], points[i]);
        return left < StageLeft;
    }

    private float Distance(Position a, Position b) => _mode == PathMode.Ground ? a.HorizontalDistanceTo(b) : a.DistanceTo(b);

    // Перс у точки пути с номером i: ближе radius (по земле — по горизонтали) и на её этаже
    private bool At(Position here, PlannedPath path, int i, float radius)
        => Distance(here, path.Points[i]) <= radius && OnFloor(here, path, i);

    // По земле ноги перса на этаже точки i (у конца пути, если он — цель, — на полу цели); на воде, в воздухе — всегда
    private bool OnFloor(Position here, PlannedPath path, int i)
    {
        if (_mode != PathMode.Ground || path.Mode != PathMode.Ground || path.Wet is { } wet && i < wet.Count && wet[i])
            return true;
        if (i == path.Points.Count - 1 && path.Points[i].HorizontalDistanceTo(Goal) < 0.01f)
            return OnGoalFloor(here);
        return Math.Abs(here.Height - path.Points[i].Height) <= FloorGap;
    }

    // Для выбора ближайшей точки: по земле на чужом этаже — дальше на 10 м за каждый метр сверх FloorGap
    private float Apart(Position here, PlannedPath path, int i)
    {
        var d = Distance(here, path.Points[i]);
        if (_mode != PathMode.Ground || OnFloor(here, path, i))
            return d;
        return d + 10 * (Math.Abs(here.Height - path.Points[i].Height) - FloorGap);
    }

    // Пол цели: считается один раз, когда перс у цели по горизонтали (место вокруг уже прочитано); null — не знаем
    private Floor? _goalFloor;
    private bool _goalFloorKnown;

    /// <summary>
    /// По земле перс на этаже цели: ноги не дальше от её пола (<see cref="PathPlanner.FloorOf"/>), чем <see cref="FloorGap"/>, а при
    /// большом <see cref="Tolerance"/> (стрелять издали) — чем Tolerance: допуск — цилиндр, не ниже этажа. Цель на воде (плывём на
    /// любой глубине) или пола не знаем — как раньше, по горизонтали; в воздухе — всегда (там расстояние в 3D).
    /// </summary>
    private bool OnGoalFloor(Position here)
    {
        if (_mode != PathMode.Ground)
            return true;
        if (!_goalFloorKnown)
        {
            _goalFloor = _planner.FloorOf(here, Goal, Goal);
            _goalFloorKnown = true;
        }
        return _goalFloor is not { } floor || floor.Kind == FloorKind.Water
               || Math.Abs(here.Height - floor.Height) <= Math.Max(FloorGap, Tolerance);
    }

    // Секунды по остатку текущего пути отсюда; null — остаток не годится (агр, препятствие) или пути нет
    private float? StillGood(Position here, IReadOnlyList<AirDanger>? dangers, IReadOnlyList<GroundPillar>? npcs)
    {
        if (_path is not { Found: true } path || _next >= path.Points.Count)
            return null;
        var rest = new List<Position>();
        Dictionary<int, JumpKind>? jumps = null;
        for (var i = _next; i < path.Points.Count; i++)
        {
            if (path.Jumps.TryGetValue(i - 1, out var twice))
                (jumps ??= [])[rest.Count] = twice;
            rest.Add(path.Points[i]);
        }
        return _planner.StillGood(here, rest, _mode, dangers, jumps, npcs);
    }
}
