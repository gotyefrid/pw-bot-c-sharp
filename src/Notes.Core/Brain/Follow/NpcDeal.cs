using System;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.Logging;
using Notes.Core.Travel;
using Notes.Core.World;

namespace Notes.Core.Brain.Follow;

public enum DealStep
{
    Going,
    Done,
    Failed,
}

/// <summary>Просьба NPC в разговоре <see cref="NpcDeal"/>: что делаем (для лога и окна), действие, итог в снимке, строка в лог.</summary>
public sealed record NpcAsk(string What, Func<GameAction> Request, Func<WorldState, bool> Done, string DoneLog);

/// <summary>
/// Одна услуга NPC (или несколько подряд, не закрывая окна, — <c>next</c>): подойти водителем (<see cref="DriveAction"/>) почти вплотную <see cref="Reach.NpcApproach"/> (по прямой с
/// высотой), «стоять» и «привет», как откроется окно NPC (окна на сервере не знаем — через <see cref="DialogWait"/>) — попросить (взять или сдать задание, выучить скилл),
/// дождаться итога в снимке (<see cref="DealWait"/>), закрыть окно. Не вышло — ещё раз, всего <see cref="Tries"/> раза. Тот же
/// разговор, что у режима «Выполнение квестов» (<see cref="QuestBehavior"/>), без его скриптов после сдачи.
/// В полёте (ближе <see cref="TraceRange"/>) и пешком, когда ближе не подойти (NPC этажом выше или ниже), подход и «привет» отдаём
/// игре — как второй клик по NPC (<see cref="TalkToAction"/>): она сама летит к NPC по прямой, снижаясь, и заговаривает; дальность
/// разговора — её. Перс встал (<see cref="StillTime"/>) — дошли, окно открыто, дальше — как после своего «привет».
/// Игра летит по прямой сквозь тела NPC, а в теле «Камня грез» сервер откидывает назад: камень на прямой, игра не довела или окно
/// после неё не открылось — летим сами, водителем.
/// Пешком к NPC на модели (помост, балкон) — водителем на его пол (<see cref="Reach.OtherFloor"/>).
/// </summary>
public sealed class NpcDeal
{
    public const int Tries = 3;
    // Под (над) NPC ближе этого по земле — пешком высоту не набрать, м
    private const float NpcStop = 2.5f;
    // В полёте ближе этого (по прямой) подход отдаём игре
    private const float TraceRange = 15f;
    // Подход игры: перс не двигался столько — дошёл (или упёрся)
    private static readonly TimeSpan StillTime = TimeSpan.FromSeconds(0.6);
    // Подход игры не кончился за столько — не вышло
    private static readonly TimeSpan TraceWait = TimeSpan.FromSeconds(10);
    // Сдвинулся меньше — стоит, м
    private const float StillMove = 0.05f;
    /// <summary>После «стоять» и «привет» — столько до просьбы: окно NPC открывается за 0,2–0,7 с (замер), с запасом.</summary>
    public static readonly TimeSpan DialogWait = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan DealWait = TimeSpan.FromSeconds(4);
    // Окно известно и не открылось за DealWait — «привет» ещё раз (не отказ NPC), всего столько
    public const int HelloTries = 3;

    private enum Stage { Walk, Trace, Hello, Ask, Deal }

    private readonly int _npcTid;
    private readonly Func<BrainContext, NpcAsk?>? _next;
    private NpcAsk _ask;
    private readonly string _refused;
    private readonly int _maxTries;
    private Stage _stage;
    private DateTime _at;
    private int _tries;
    private int _hellos;
    // Подход игрой: где перс был на прошлом ходу, когда сдвинулся последний раз; игра не дала его начать — больше не просим
    private Position _traceAt;
    private DateTime _movedAt;
    private bool _noTrace;
    // Поход водителя к NPC: кончился, а до разговора не дошли (стоим под ним, на его пол не дойти) — подход игрой
    private DriveAction? _drive;

    /// <param name="npcTid">К какому NPC (tid).</param>
    /// <param name="key">Что делаем — номер задания или скилла (для списка «не вышло» у вызывающего).</param>
    /// <param name="what">Для лога и окна: «взять «Триумф»».</param>
    /// <param name="request">Просьба NPC (новое действие на каждую попытку).</param>
    /// <param name="done">Итог в снимке: вышло.</param>
    /// <param name="doneLog">В лог, когда вышло.</param>
    /// <param name="refused">Чего NPC не сделал — «дал задание 1179».</param>
    /// <param name="tries">Сколько раз просить, пока не сдаться (покупка просит меньше сама — ей хватает одного).</param>
    /// <param name="next">Вышло — о чём просить дальше в том же разговоре; null — больше ни о чём, окно закрываем.</param>
    public NpcDeal(int npcTid, int key, string what, Func<GameAction> request, Func<WorldState, bool> done, string doneLog, string refused,
        int tries = Tries, Func<BrainContext, NpcAsk?>? next = null)
    {
        _maxTries = tries;
        _npcTid = npcTid;
        Key = key;
        _ask = new NpcAsk(what, request, done, doneLog);
        _next = next;
        _refused = refused;
    }

    /// <summary>Взять (<paramref name="accept"/>) или сдать задание; <paramref name="choice"/> — награда на выбор с 0.</summary>
    public static NpcDeal Task(int npcTid, int task, bool accept, string what, int choice = 0)
        => new(npcTid, task, what,
            () => accept ? new NpcAcceptTaskAction(task) : new NpcReturnTaskAction(task, choice),
            w => w.Quests is { } journal && journal.Any(q => q.Id == task) == accept,
            accept ? $"Взял задание {task}" : $"Сдал задание {task}",
            accept ? $"дал задание {task}" : $"принял задание {task}");

    /// <summary>Выучить скилл или поднять его уровень на один: было <paramref name="levelBefore"/> (0 — скилла нет).</summary>
    public static NpcDeal LearnSkill(int npcTid, int skill, int levelBefore, string what)
        => new(npcTid, skill, what,
            () => new NpcLearnSkillAction(skill),
            w => (w.LearnedSkill(skill)?.Level ?? 0) > levelBefore,
            levelBefore == 0 ? $"Выучил скилл {skill}" : $"Поднял скилл {skill} до ур. {levelBefore + 1}",
            $"учит скилл {skill}");

    public int Key { get; }
    public string What => _ask.What;

    /// <summary>Сколько раз NPC уже отказал (сделка пробует снова, пока не <see cref="Tries"/>).</summary>
    public int Refusals => _tries;

    /// <summary>Чего NPC не сделал в последний отказ: «NPC не принял задание 823».</summary>
    public string LastRefusal => $"NPC не {_refused}";

    /// <summary>Не вышло, потому что NPC не ответил на «привет» (окно не открылось), а не отказал: лаг, можно пробовать снова.</summary>
    public bool Silent { get; private set; }

    /// <summary>Почему не вышло (<see cref="DealStep.Failed"/>).</summary>
    public string? Failed { get; private set; }

    public DealStep Tick(BrainContext c)
    {
        var w = c.World;
        switch (_stage)
        {
            case Stage.Trace:
                return Trace(c);

            case Stage.Hello:
                // Сервер ставит «привет» в очередь за шагами перса (после бега ответ запаздывает), окно открывает его ответ; просьба
                // до ответа уходит прошлому собеседнику («Служба недоступна»). Окно открылось — сразу; не открылось за DealWait (после
                // перезахода ответ запаздывает) — «привет» ещё раз, просьбу не шлём и отказом NPC не считаем. Окна на сервере не знаем —
                // DialogWait
                var open = w.NpcDialogOpen;
                if (open != true && c.Now - _at < (open is null ? DialogWait : DealWait))
                    return DealStep.Going;
                if (open == false)
                {
                    Silent = ++_hellos >= HelloTries;
                    if (Silent)
                        return Fail($"окно NPC не открылось ({HelloTries} раза)");
                    c.Log.Warning($"{What}: окно NPC не открылось — «привет» ещё раз");
                    // В полёте игра могла встать, не долетев: дальше разговора — подлетим сами
                    if (w.Host.Flying == true)
                        (_noTrace, _drive) = (true, null);
                    _stage = Stage.Walk;
                    return DealStep.Going;
                }
                _hellos = 0;
                return Ask(c);

            case Stage.Ask:
                return Ask(c);

            case Stage.Deal:
                if (_ask.Done(w))
                {
                    c.Log.Info(_ask.DoneLog);
                    if (_next?.Invoke(c) is { } more)
                    {
                        (_ask, _tries) = (more, 0);
                        // Окно закрыли (игрок) — заговорить заново
                        if (w.NpcDialogOpen != false)
                            return Ask(c);
                        _stage = Stage.Walk;
                        return DealStep.Going;
                    }
                    c.Send(new NpcDialogCloseAction());
                    return DealStep.Done;
                }
                if (c.Now - _at < DealWait)
                    return DealStep.Going;
                c.Send(new NpcDialogCloseAction());
                if (++_tries >= _maxTries)
                    return Fail(_maxTries == 1 ? $"NPC не {_refused}" : $"NPC не {_refused} ({_maxTries} раза)");
                c.Log.Warning($"{What}: NPC не {_refused} — попробую ещё раз");
                _stage = Stage.Walk;
                return DealStep.Going;
        }

        var npc = w.Npcs.Where(n => n.Kind == NpcKind.Npc && n.Tid == _npcTid).OrderBy(n => n.Offset.Direct).FirstOrDefault();
        if (npc is null)
            return Fail($"NPC {_npcTid} пропал из виду");

        // Говорить — по прямой, с высотой: NPC на этаж выше или ниже сервер не слышит. «Стоять» (забыть поход), постоять (HelloTooEarly) и «привет»
        if (npc.Offset.Direct <= Reach.Npc)
        {
            ForgetWalk(c);
            if (c.Runner.BodyBusy(w) is not null || c.HelloTooEarly)
                return DealStep.Going;
            if (c.Send(new NpcHelloAction(npc.Wid)) == SubmitStatus.Sent)
                (_stage, _at) = (Stage.Hello, c.Now);
            return DealStep.Going;
        }

        // Под (над) NPC: на другой этаж, куда можно дойти, — водителем на его пол; иначе — подход игрой
        var drove = _drive is { Interrupted: false } && !c.Mine.Contains(_drive);
        var flying = w.Host.Flying == true;
        var cannotWalk = npc.Offset.WithinOnFoot(Reach.Npc, NpcStop)
                         && (drove || !flying && !Reach.OtherFloor(c.Land, w.Host.Position, npc.Position));
        var byGame = !_noTrace && !(flying && StoneOnWay(w, npc));
        if (byGame && (flying ? npc.Offset.Direct <= TraceRange : cannotWalk))
        {
            var traced = StartTrace(c, npc);
            if (traced is not null)
                return traced.Value;
        }

        if (cannotWalk)
            return Fail($"{npc.Name} {(npc.Offset.Vertical > 0 ? "выше" : "ниже")} на {Math.Abs(npc.Offset.Vertical):0} м — не подойти");
        if (flying && !byGame && drove && npc.Offset.Direct <= TraceRange)
            return Fail($"не долететь до {npc.Name}: {npc.Offset.Direct:0} м");

        if (c.Mine.Any(a => a is DriveAction))
            return DealStep.Going;
        var options = new DriveOptions
        {
            Reach = Reach.NpcApproach, Near = npc.Position, What = npc.Name, Air = w.Host.Flying == true ? new AirCosts() : null,
            Costs = DriveWalk.Costs(c), AvoidAggro = c.Settings.Walk.AvoidAggro, AggroMargin = c.Settings.Walk.AggroMargin,
        };
        var drive = new DriveAction(npc.Position, options);
        switch (c.Send(drive))
        {
            case SubmitStatus.Failed:
                return Fail("не идёт к NPC");
            case SubmitStatus.Sent:
                _drive = drive;
                break;
        }
        return DealStep.Going;
    }

    // Не ушла (прошлая просьба ещё ждёт итога) — на следующем ходу
    private DealStep Ask(BrainContext c)
    {
        // Уже сделано: ответ на прошлую просьбу опоздал и пришёл, пока здоровались снова, — и на просьбу прошлого разговора тоже (после
        // долгого лага разговор новый). Просить нельзя: скилл поднялся бы ещё на уровень
        if (_ask.Done(c.World))
        {
            _stage = Stage.Deal;
            return DealStep.Going;
        }
        (_stage, _at) = (c.Send(_ask.Request()) is SubmitStatus.Busy or SubmitStatus.AlreadyPending ? Stage.Ask : Stage.Deal, c.Now);
        return DealStep.Going;
    }

    private static void ForgetWalk(BrainContext c)
    {
        foreach (var walking in c.Mine.Where(a => a is MoveAction or DriveAction).ToList())
            c.Forget(walking);
    }

    // Подход и «привет» — игрой, как второй клик по NPC. null — игра не дала (нет функций в профиле): дальше сами
    private DealStep? StartTrace(BrainContext c, NpcInfo npc)
    {
        ForgetWalk(c);
        switch (c.Send(new TalkToAction(npc.Wid)))
        {
            case SubmitStatus.Sent:
                (_stage, _at, _movedAt, _traceAt) = (Stage.Trace, c.Now, c.Now, c.World.Host.Position);
                return DealStep.Going;
            case SubmitStatus.Failed:
                c.Log.Debug($"{What}: подход игрой не вышел — иду сам");
                _noTrace = true;
                return null;
            default:
                return DealStep.Going;
        }
    }

    // «Камень грез» на прямой к NPC (по горизонтали, с полушириной перса): игра повела бы сквозь него
    private static bool StoneOnWay(WorldState w, NpcInfo npc)
        => w.Npcs.Any(n => n.Tid == NavNpc.DreamStone && n.Wid != npc.Wid
                           && AirNav.FlatSegmentDistance(w.Host.Position, npc.Position, n.Position) <= NavNpc.DreamStoneRadius + 0.5f);

    // Ждём, пока игра доведёт перса до NPC: встал — заговорил (окно открывает ответ сервера)
    private DealStep Trace(BrainContext c)
    {
        var at = c.World.Host.Position;
        if (at.DistanceTo(_traceAt) > StillMove)
            (_movedAt, _traceAt) = (c.Now, at);
        if (c.Now - _movedAt >= StillTime)
        {
            (_stage, _at) = (Stage.Hello, c.Now);
            return DealStep.Going;
        }

        if (c.Now - _at < TraceWait)
            return DealStep.Going;
        if (c.World.Host.Flying != true)
            return Fail("игра не довела до NPC");
        c.Log.Warning($"{What}: игра не довела до NPC — лечу сам");
        // Прошлый подлёт (издалека) — не попытка долететь самим
        (_stage, _noTrace, _drive) = (Stage.Walk, true, null);
        return DealStep.Going;
    }

    private DealStep Fail(string why)
    {
        Failed = why;
        return DealStep.Failed;
    }
}
