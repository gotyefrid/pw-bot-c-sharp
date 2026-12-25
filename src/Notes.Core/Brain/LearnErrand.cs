using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.Brain.Follow;
using Notes.Core.Brain.Team;
using Notes.Core.Logging;
using Notes.Core.Travel;
using Notes.Core.World;

namespace Notes.Core.Brain;

/// <summary>
/// Поход к учителю скиллов — часть развития (<see cref="DevelopBehavior"/>), где сервер без учителя не учит: выбрать учителя, дойти
/// (дорога и другие карты — автопуть), в одном разговоре выучить подряд всё, на что хватает, закрыть окно. Остались скиллы, которым учит
/// другой (дрессировщик), — к нему в том же походе. Что учить следующим, говорит развитие (<c>next</c>).
/// <para>Учитель — тот, кто учит большему числу готовых скиллов; из равных — на этой карте и быстрейший по времени пути.</para>
/// <para>Рядом с учителем нет ответа — это лаг: здороваемся снова до <see cref="SilentLimit"/>, потом пауза <see cref="SilentPause"/>;
/// учителя не бросаем. До места не дойти или там никого — другое место. Скилл не дался после повторов разговора — отказ
/// (<c>refused</c>), учим остальные; отказы подряд (<see cref="RefusedInRow"/>) — поход кончен. Дверь на карту учителя не пускает
/// (<see cref="DoorWait"/>) — на эту карту в этом походе больше не ходим. Погиб <see cref="MaxDeaths"/> раза — поход кончен.</para>
/// <para>Итог похода — один из двух. <see cref="Result"/>: ступень закрыта (выучил; не дойти; отказы; смерти). Без него поход просто
/// прекращён (<see cref="Leave"/>), учёба остаётся наступившей: по дороге кончились деньги или дух, учитель молчит, взяли в группу.
/// Походов, где ничего не выучил (деньги, молчание), на ступень — не больше <see cref="MaxEmpty"/>; после денег снова выходит только с
/// запасом на дорогу (<see cref="RoadMoney"/>).</para>
/// <para>У режима есть «дом» (<paramref name="home"/>, «Бить мобов») — ходим только по своей карте и возвращаемся сами: дороги домой с
/// другой карты у режима нет.</para>
/// <para>В группе (<see cref="City"/>) идём вместе со всеми: учителя — только из города группы; здесь больше учить некому — ждём
/// (<see cref="Waiting"/>), следующий город или конец (<see cref="Conclude"/>) скажет табло.</para>
/// </summary>
public sealed class LearnErrand(Func<BrainContext, Spot?>? home)
{
    // Поход — до стольких метров от места учителя: дальше его видно в снимке, подойдёт разговор
    private const float TripTolerance = 10f;
    // На месте, а учителя не видно: снимок после телепорта наполняется не сразу
    private static readonly TimeSpan GoneWait = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan TalkPause = TimeSpan.FromSeconds(5);
    /// <summary>Учитель рядом молчит — здороваемся столько же, сколько с молчащим мастером телепортации.</summary>
    public static readonly TimeSpan SilentLimit = DriveAction.DefaultTimeout;
    public static readonly TimeSpan SilentPause = TimeSpan.FromMinutes(10);
    // Окно закрывается не сразу, а задания при открытом решили бы, что делать нечего
    private static readonly TimeSpan CloseWait = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan CloseAgain = TimeSpan.FromSeconds(1);
    /// <summary>В группе ждут все — молчащего учителя терпим меньше.</summary>
    public static readonly TimeSpan GroupSilentLimit = TimeSpan.FromMinutes(5);
    public const int RefusedInRow = 3;
    public const int MaxDeaths = 3;
    /// <summary>Столько походов на ступень могут кончиться ничем: дальше — до следующей.</summary>
    public const int MaxEmpty = 2;
    // Перс у двери, а карта всё та же: столько своих ходов — не пускает (бой и лечение у двери не в счёт)
    public static readonly TimeSpan DoorWait = TimeSpan.FromSeconds(20);
    private const float DoorNear = 10f;
    private static readonly TimeSpan LongestTurn = TimeSpan.FromSeconds(1);

    private SkillTeacher? _teacher;
    private (int Map, Position At) _place;
    private readonly HashSet<(int Tid, int Map, Position At)> _missed = [];
    // Карты, куда дверь не пустила или до неё не дойти
    private readonly HashSet<int> _shut = [];
    private Position _door;
    private TimeSpan _atDoor;
    private DateTime _doorTick;
    private string? _missedWhy;
    private NpcDeal? _deal;
    private DevelopBehavior.SkillStep? _step;
    // «Что учить дальше» этого хода: разговор живёт много ходов, а считать надо по свежему снимку — иначе просил бы выученное снова
    private Func<IReadOnlyCollection<int>, DevelopBehavior.SkillStep?> _next = _ => null;
    private bool _started, _back;
    private Trip? _trip;
    private DateTime? _silentSince, _goneSince;
    private DateTime _pauseUntil, _closeUntil, _closeAt;
    private int _learned, _spirit, _money, _refusedRow, _deaths, _empty, _leftWith;

    /// <summary>Поход начат и не кончен (и закрыть окно, и дорога домой).</summary>
    public bool Active => _started || _back || Talking;

    /// <summary>Идёт к учителю или учится: поход ещё можно прервать (<see cref="Interrupt"/>).</summary>
    public bool Going => _started;

    /// <summary>Идёт разговор с учителем или закрывается его окно: не перебивать.</summary>
    public bool Talking => _deal is not null || _closeUntil != default;

    /// <summary>Чем кончился поход, если ступень на этом закрыта; null — ещё идёт или прекращён. Читает развитие и забывает (<see cref="Forget"/>).</summary>
    public string? Result { get; private set; }

    /// <summary>Поход кончился не так, как надо (для цвета строки в окне).</summary>
    public bool Problem { get; private set; }

    /// <summary>Молчащий учитель: до этого времени новый поход не начинаем.</summary>
    public DateTime RetryAt { get; private set; }

    /// <summary>
    /// Сколько денег сверх цены и запаса игрока взять в следующий поход: вдвое больше, чем в прошлый раз ушло по дороге (банки, ремонт,
    /// телепорт), — иначе ходил бы по кругу. 0 — прошлый не сорвался.
    /// </summary>
    public int RoadMoney { get; private set; }

    public string? Status { get; private set; }

    /// <summary>Город группы (карта, место): учителя — только оттуда. null — один, учителя любые.</summary>
    public Func<int, Position, bool>? City { get; set; }

    /// <summary>В группе: в этом городе учить больше некому, а в другом есть кому.</summary>
    public bool Waiting { get; private set; }

    /// <summary>Сколько выучил в этом (или последнем) походе.</summary>
    public int Learned => _learned;

    /// <summary>Ступень закрыта: итог прочитан, пустые походы — с нуля.</summary>
    public void Forget() => (Result, _empty, RoadMoney) = (null, 0, 0);

    /// <summary>Ход похода. true — занят.</summary>
    /// <param name="next">Какой скилл учить следующим из тех, которым учит этот учитель; null — нечего или не хватает.</param>
    /// <param name="ready">Скиллы, которые можно выучить сейчас и на которые хватает.</param>
    /// <param name="refused">Скилл не дался — до нового уровня не пробовать.</param>
    public bool Tick(BrainContext c, IReadOnlyList<SkillTeacher> teachers, Func<IReadOnlyCollection<int>, DevelopBehavior.SkillStep?> next,
        Func<IReadOnlyCollection<int>> ready, Action<int> refused)
    {
        (Status, Waiting) = (null, false);
        _next = next;
        var w = c.World;
        var attacked = c.Aggressor is not null;
        if (_deal is not null)
            return attacked ? Drop(c) : Deal(c, refused);
        if (_closeUntil != default)
        {
            // Мастер телепортации по дороге — уже другое окно
            if (w.NpcDialogOpen == true && c.Now < _closeUntil && !attacked && !c.Teleport.Riding(c))
            {
                if (c.Now - _closeAt >= CloseAgain && c.Send(new NpcDialogCloseAction()) == SubmitStatus.Sent)
                    _closeAt = c.Now;
                Status = "скиллы: закрываю окно учителя";
                return true;
            }
            _closeUntil = default;
            // Поход кончен, оставалось закрыть окно; новый начнёт развитие, когда наступит учёба
            if (!_started && !_back)
                return false;
        }
        if (_back)
            return Back(c);
        if (attacked || c.Fight.Busy)
            return false;
        // Окно мастера, к которому привёл автопуть, — своё; чужое дело — подождём
        if (!c.Teleport.Riding(c) && (w.NpcDialogOpen == true || c.InMiddle is not null))
            return false;
        if (c.Now < _pauseUntil)
        {
            Status = $"скиллы: {_teacher?.Name} не отвечает, заговорю снова";
            return true;
        }

        if (!_started)
        {
            (_started, _learned, _spirit, _money, _refusedRow, _deaths, _silentSince, _missedWhy) = (true, 0, 0, 0, 0, 0, null, null);
            (_door, _atDoor, _leftWith) = (default, default, w.Host.Money ?? 0);
            _missed.Clear();
            _shut.Clear();
        }
        if (_deaths >= MaxDeaths)
            return Finish(c, $"погиб {_deaths} раза по дороге к учителю{(_learned > 0 ? $", выучил {_learned}" : "")}", problem: true);
        if (_teacher is null && Choose(c, teachers, ready()) is { } why)
        {
            // Ничего не выучил и нечего. Сервер отказал — ступень закрыта: на новом уровне отказ забудется, и пошёл бы снова
            if (why.Length == 0 && _learned == 0 && _refusedRow > 0)
                return Finish(c, "учитель отказал, на остальное не хватает или нечего", problem: true);
            // Деньги или дух ушли по дороге: закрыть ступень или копить дальше — решит развитие
            if (why.Length == 0 && _learned == 0)
            {
                if (++_empty >= MaxEmpty)
                    return Finish(c, "и второй раз не хватило денег или духа, когда дошёл до учителя", problem: true);
                RoadMoney = 2 * Math.Max(0, _leftWith - (w.Host.Money ?? 0));
                c.Log.Info("Скиллы: учить сейчас не на что или нечего — поход прекращаю");
                DriveWalk.Forget(c);
                Leave();
                return true;
            }
            return Finish(c, why.Length > 0 ? why : $"выучил {_learned}", problem: why.Length > 0 && _learned == 0);
        }
        if (_teacher is not { } teacher)
        {
            Waiting = true;
            return false;
        }

        if (w.Npcs.Any(n => n.Kind == NpcKind.Npc && n.Tid == teacher.Tid && n.Offset.Direct <= SellBehavior.VendorRange))
        {
            _goneSince = null;
            // Пришли раньше, чем автопуть договорил с мастером: его окно закрыть, иначе попросим не того
            c.Teleport.Cancel(c, $"{teacher.Name} уже рядом", "говорю с ним");
            if (w.NpcDialogOpen == true)
            {
                Status = "скиллы: закрывается окно мастера телепортации";
                return true;
            }
            if (_next(teacher.Skills) is not { Saving: null } step)
            {
                // Этот больше ничему не научит — может, другой
                _teacher = null;
                return true;
            }
            _step = step;
            var ask = Ask(step);
            _deal = new NpcDeal(teacher.Tid, step.Goal.Id, ask.What, ask.Request, ask.Done, ask.DoneLog, "выучил скилл", next: _ => Next());
            return Deal(c, refused);
        }
        if (Here(w) == _place.Map && _place.At.HorizontalDistanceTo(w.Host.Position) <= TripTolerance)
        {
            Status = $"скиллы: ищу {teacher.Name}";
            if (c.Now - (_goneSince ??= c.Now) >= GoneWait)
                Miss(c, "на месте нет");
            return true;
        }
        _goneSince = null;
        if (DoorShut(c))
            return true;
        Status = $"скиллы: иду к {teacher.Name}";
        return DriveWalk.To(c, _place.At, new DriveOptions { Tolerance = TripTolerance, What = teacher.Name, Map = _place.Map });
    }

    /// <summary>На какой карте перс: не прочитана — основной мир.</summary>
    public static int Here(WorldState w) => w.Map?.Id ?? GameFiles.GameMaps.WorldId;

    // Дверь на пути к карте учителя
    private GameFiles.MapTransfer? Door(BrainContext c)
        => _teacher is null || Here(c.World) == _place.Map ? null
            : c.MapWay.Maps.Door(Here(c.World), _place.Map, c.World.Host.Position, c.World.Host.Level);

    // Стоим у двери, а карта не меняется: в ящике игра переносит сразу, значит, не пускает
    private bool DoorShut(BrainContext c)
    {
        if (Door(c) is not { } door || door.Center.HorizontalDistanceTo(c.World.Host.Position) > DoorNear)
            return false;
        if (_door != door.Center)
            (_door, _atDoor, _doorTick) = (door.Center, default, c.Now);
        var turn = c.Now - _doorTick;
        (_atDoor, _doorTick) = (_atDoor + (turn < LongestTurn ? turn : LongestTurn), c.Now);
        if (_atDoor < DoorWait)
            return false;
        Shut(c, "не пускает");
        return true;
    }

    // На карту учителя не попасть: все учителя на ней — мимо
    private void Shut(BrainContext c, string why)
    {
        _shut.Add(_place.Map);
        Miss(c, $"вход в «{c.MapWay.Maps.Name(_place.Map) ?? $"карта №{_place.Map}"}» {why}");
        _door = default;
    }

    /// <summary>У кого можно учиться сейчас: учителя, до мест которых есть дорога; в походе — без мест, где не вышло.</summary>
    public IReadOnlyList<LearnPlace> Places(BrainContext c, IReadOnlyList<SkillTeacher> teachers, IReadOnlyCollection<int> ready)
        => teachers.SelectMany(t => t.Places.Select(p => (Teacher: t, Place: p)))
            .Where(x => !_started || !_missed.Contains((x.Teacher.Tid, x.Place.Map, x.Place.At)) && !_shut.Contains(x.Place.Map))
            .Select(x => new LearnPlace(x.Teacher.Name, x.Place.Map, x.Place.At, ready.Count(x.Teacher.Skills.Contains)))
            .Where(p => p.Count > 0 && (p.Map == Here(c.World) || c.MapWay.Reaches(c.World, p.Map))).ToList();

    /// <summary>Какое из мест быстрее: на этой карте — по времени пути; на другой время не посчитать — у которой ближе дверь.</summary>
    public static LearnPlace Quickest(BrainContext c, IReadOnlyList<LearnPlace> places)
    {
        var (w, here) = (c.World, Here(c.World));
        var near = places.Where(p => p.Map == here).ToList();
        return near.Count > 0 ? near.First(p => p.At == c.Teleport.Quickest(c, near.Select(x => x.At).ToList()).At)
            : places.OrderBy(p => c.MapWay.Maps.Door(here, p.Map, w.Host.Position, w.Host.Level)?.Center.HorizontalDistanceTo(w.Host.Position) ?? 0).First();
    }

    // Выбрать учителя и место: null — выбран (или ждём группу: в её городе учить некому); пусто — учить больше нечего; иначе — почему идти некуда
    private string? Choose(BrainContext c, IReadOnlyList<SkillTeacher> teachers, IReadOnlyCollection<int> ready)
    {
        var w = c.World;
        var here = Here(w);
        var fit = teachers.Select(t => (Teacher: t, Count: ready.Count(t.Skills.Contains))).Where(x => x.Count > 0).ToList();
        if (fit.Count == 0)
            return "";
        var all = fit.SelectMany(x => x.Teacher.Places.Select(p => (x.Teacher, x.Count, Place: p))).ToList();
        var left = all.Where(x => !_missed.Contains((x.Teacher.Tid, x.Place.Map, x.Place.At)) && !_shut.Contains(x.Place.Map)).ToList();
        if (left.Count == 0)
            return $"ни до одного учителя не дойти{(_missedWhy is null ? "" : $" ({_missedWhy})")}";
        var maps = left.Where(x => x.Place.Map == here || home is null && c.MapWay.Reaches(w, x.Place.Map)).ToList();
        if (maps.Count == 0)
        {
            var name = c.MapWay.Maps.Name(left[0].Place.Map) ?? $"карта №{left[0].Place.Map}";
            return home is null ? $"учитель на карте «{name}», а перехода туда отсюда не знаю"
                : $"учитель на карте «{name}», а в этом режиме бот оттуда не вернётся — сходите сами или включите «Выполнение квестов»";
        }
        if (City is { } city)
            maps = maps.Where(x => city(x.Place.Map, x.Place.At)).ToList();
        if (maps.Count == 0)
            return null;
        var best = maps.Where(x => x.Count == maps.Max(m => m.Count)).ToList();
        var to = Quickest(c, best.Select(x => new LearnPlace(x.Teacher.Name, x.Place.Map, x.Place.At, x.Count)).ToList());
        var pick = best.First(x => (x.Place.Map, x.Place.At) == (to.Map, to.At));
        (_teacher, _place) = (pick.Teacher, pick.Place);
        c.Log.Info($"Скиллы: пора учиться, доступно {ready.Count} — иду к {pick.Teacher.Name}"
                   + (pick.Place.Map == here ? $" ({pick.Place.At.HorizontalDistanceTo(w.Host.Position):0} м)" : $" на карту «{c.MapWay.Maps.Name(pick.Place.Map)}»"));
        return null;
    }

    private static NpcAsk Ask(DevelopBehavior.SkillStep step)
        => new($"учу «{step.Goal.Name}» до {step.Level}", () => new NpcLearnSkillAction(step.Goal.Id),
            w => (w.LearnedSkill(step.Goal.Id)?.Level ?? 0) >= step.Level, $"Выучил «{step.Goal.Name}» до {step.Level}{DevelopBehavior.Spent(step.Need)}");

    // Скилл выучен — следующий в том же разговоре; нечего или не хватает — null, окно закрываем
    private NpcAsk? Next()
    {
        _learned++;
        _spirit += _step?.Need?.Spirit ?? 0;
        _money += _step?.Need?.Money ?? 0;
        (_refusedRow, _silentSince) = (0, null);
        _step = _next(_teacher!.Skills) is { Saving: null } step ? step : null;
        return _step is null ? null : Ask(_step);
    }

    private bool Deal(BrainContext c, Action<int> refused)
    {
        var deal = _deal!;
        switch (deal.Tick(c))
        {
            case DealStep.Done:
                _teacher = null;
                Close(c);
                return true;
            // Не отказ: перса откинуло или учитель пропал из снимка — поищем его или подойдём снова
            case DealStep.Failed when !deal.Silent && !c.World.Npcs.Any(n => n.Kind == NpcKind.Npc && n.Tid == _teacher!.Tid):
                Close(c);
                return true;
            case DealStep.Failed when !deal.Silent && deal.Refusals >= NpcDeal.Tries && _step is { } step:
                c.Log.Warning($"{_teacher!.Name} не выучил «{step.Goal.Name}» до {step.Level} ({deal.Failed}) — до нового уровня не прошу");
                refused(step.Goal.Id);
                Close(c);
                return ++_refusedRow < RefusedInRow || Finish(c, $"учитель отказал {RefusedInRow} раза подряд{(_learned > 0 ? $", выучил {_learned}" : "")}", problem: true);
            case DealStep.Failed when deal.Silent:
                Close(c);
                _silentSince ??= c.Now;
                _pauseUntil = c.Now + TalkPause;
                if (c.Now - _silentSince < (City is null ? SilentLimit : GroupSilentLimit))
                    return true;
                if (_learned == 0 && ++_empty >= MaxEmpty)
                    return Finish(c, $"{_teacher!.Name} так и не ответил", problem: true);
                c.Alarm("learn-silent", $"Скиллы: {_teacher!.Name} не отвечает — попробую снова через {SilentPause.TotalMinutes:0} мин");
                RetryAt = c.Now + SilentPause;
                Leave();
                return true;
            case DealStep.Failed:
                Close(c);
                Miss(c, deal.Failed ?? "не подойти");
                return true;
            default:
                Status = $"скиллы: {deal.What}";
                return true;
        }
    }

    private void Close(BrainContext c) => (_deal, _step, _closeAt, _closeUntil) = (null, null, c.Now, c.Now + CloseWait);

    private void Miss(BrainContext c, string why)
    {
        c.Log.Warning($"Скиллы: {_teacher!.Name} — {why}, ищу другого учителя");
        DriveWalk.Forget(c);
        _missed.Add((_teacher.Tid, _place.Map, _place.At));
        (_teacher, _goneSince, _missedWhy) = (null, null, why);
    }

    // Поход прекращён, ступень не закрыта
    private void Leave() => (_teacher, _started, _pauseUntil, _back) = (null, false, default, home is not null);

    /// <summary>Прервать поход: перс встаёт, окно учителя закрывается, учёба остаётся наступившей.</summary>
    public void Interrupt(BrainContext c)
    {
        c.Teleport.Cancel(c, "к учителю не иду", "остаюсь");
        DriveWalk.Forget(c);
        if (_deal is not null)
        {
            if (c.World.NpcDialogOpen == true)
                c.Send(new NpcDialogCloseAction());
            Close(c);
        }
        Leave();
    }

    /// <summary>
    /// Группа закончила учёбу, а этот поход ещё идёт (<paramref name="why"/> — что сорвалось; null — ничего): что выучил — то выучил;
    /// ничего — поход пустой (<paramref name="empty"/> false — не в счёт: пропадал со связи), учёба остаётся наступившей.
    /// </summary>
    public void Conclude(BrainContext c, string? why, bool empty)
    {
        Interrupt(c);
        why = why is null ? "" : $"учёба группы сорвалась: {why}";
        if (_learned > 0)
            Finish(c, $"выучил {_learned}{(why.Length > 0 ? $"; {why}" : "")}", problem: false);
        else if (empty && ++_empty >= MaxEmpty)
            Finish(c, $"второй поход без толку{(why.Length > 0 ? $"; {why}" : "")}", problem: true);
    }

    /// <summary>Перс погиб (раз на смерть): смерти за поход считаем.</summary>
    public void Died()
    {
        if (_started)
            _deaths++;
    }

    private bool Finish(BrainContext c, string result, bool problem)
    {
        (Result, Problem) = (result, problem);
        Leave();
        var text = $"Скиллы: {result}{(_learned > 0 ? $"; потрачено: дух {_spirit}, деньги {_money}" : "")}";
        if (problem)
            c.Alarm("learn-failed", text);
        else
            c.Log.Info(text);
        return true;
    }

    // «Бить мобов»: обратно к центру фарма; уже в радиусе — никуда
    private bool Back(BrainContext c)
    {
        if (c.Aggressor is not null || c.Fight.Busy)
        {
            _trip?.Cancel(c);
            _trip = null;
            return false;
        }
        if (_trip is null)
        {
            if (home?.Invoke(c) is not { } spot
                || spot.Position.HorizontalDistanceTo(c.World.Host.Position) <= Math.Max(ReturnBehavior.NearCenter, c.Settings.Target.FarmRadius))
            {
                _back = false;
                return false;
            }
            _trip = new Trip(c, spot, c.Settings.Target.TravelHeight * 10, c.Settings.Target.WalkUpTo, "места");
            c.Log.Info("Скиллы: возвращаюсь на фарм");
        }
        Status = $"скиллы: возвращаюсь на фарм, {c.World.Host.Position.HorizontalDistanceTo(_trip.To):0} м";
        switch (_trip.Step(c))
        {
            case TripStep.Going:
                return true;
            case TripStep.Failed:
                c.Log.Warning($"Не добрался до фарма: {_trip.Failed} — остаюсь здесь");
                break;
        }
        (_trip, _back) = (null, false);
        return false;
    }

    // Напали: разговор бросаем, окно закрываем; после боя подойдём снова
    private bool Drop(BrainContext c)
    {
        c.Log.Info("Напали — учёбу прерываю");
        DriveWalk.Forget(c);
        if (c.World.NpcDialogOpen == true)
            c.Send(new NpcDialogCloseAction());
        Close(c);
        return false;
    }

    /// <summary>Учить скиллы выключили посреди похода: перс встаёт.</summary>
    public void Cancel(BrainContext c)
    {
        _trip?.Cancel(c);
        if (_started)
            c.Teleport.Cancel(c, "к учителю не иду", "остаюсь");
        DriveWalk.Forget(c);
        if (_deal is not null && c.World.NpcDialogOpen == true)
            c.Send(new NpcDialogCloseAction());
        Reset();
    }

    public void OnOutcome(BrainContext c, ActionOutcome outcome)
    {
        _trip?.OnOutcome(c, outcome);
        // Водитель не довёл до учителя или до двери на его карту — другое место
        if (_deal is not null || _teacher is null || c.Flight.GaveUp(outcome) is not { } drive)
            return;
        if (drive.Goal == _place.At)
            Miss(c, $"не дойти ({outcome.Details})");
        else if (Door(c)?.Center == drive.Goal)
            Shut(c, $"— не дойти ({outcome.Details})");
    }

    public void Reset()
    {
        (_teacher, _deal, _step, _trip, _started, _back) = (null, null, null, null, false, false);
        (_silentSince, _goneSince, _pauseUntil, _closeUntil, RetryAt) = (null, null, default, default, default);
        (Problem, Status) = (false, null);
        Forget();
        (_door, _atDoor, _missedWhy, _deaths) = (default, default, null, 0);
        _missed.Clear();
        _shut.Clear();
    }
}
