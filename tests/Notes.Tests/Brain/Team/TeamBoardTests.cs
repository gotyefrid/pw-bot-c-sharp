using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Brain;
using Notes.Core.Brain.Team;
using Notes.Core.World;
using Xunit;
using static Notes.Tests.Brain.Team.TeamPlannerTests;

namespace Notes.Tests.Brain.Team;

/// <summary>
/// Общий шаг группы на табло: один на группу и держится, пока не закончен; конец — по стадиям участников; «пройти сейчас» перебивает,
/// лимит — нет; сбор у места (все пришли или 2 минуты с первого), меньше двух — шага нет.
/// </summary>
public class TeamBoardTests
{
    private const QuestStepKind Take = QuestStepKind.Take, Do = QuestStepKind.Do, TurnIn = QuestStepKind.TurnIn;
    private const int Gather = 15;
    private static readonly Position Spot = new(100, 0, 100);

    // Боты спрашивают шаг каждый ход: от from до to раз в секунду; последний ответ
    private static TeamTask Run(TeamBoard board, Func<QuestFacts[]> members, DateTime from, DateTime to)
    {
        TeamTask? task = null;
        for (var at = from; at <= to; at = at.AddSeconds(1))
            task = board.Step("1", members(), Gather, at);
        return task!;
    }

    private static TeamStep Kill(int quest, bool timed = false) => S(Do, quest, timed: timed) with { At = Spot, Targets = [7] };

    [Fact]
    public void SecondAsker_GetsSameStep_UntilItEnds()
    {
        var board = new TeamBoard();
        var first = board.Step("1", [M("Альфа", [S(Take, 1), S(Take, 2)]), M("Бета", [S(Take, 1), S(Take, 2)])], Gather, T0)!;

        // Через миг у Беты план другой — шаг тот же
        var second = board.Step("1", [M("Альфа", [S(Take, 1), S(Take, 2)]), M("Бета", [S(Take, 2), S(Take, 1)])], Gather, T0.AddSeconds(0.2))!;

        Assert.Equal(1, first.Step.Quest);
        Assert.Equal(1, second.Step.Quest);
        Assert.Equal(T0, second.Since);
        Assert.Same(second, board.Current("1"));
    }

    [Fact]
    public void Ends_WhenEveryNeederMovedOn()
    {
        var board = new TeamBoard();
        board.Step("1", [M("Альфа", [S(Take, 1)]), M("Бета", [S(Take, 1)])], Gather, T0);

        // Альфа взял — шаг держится, пока не взял Бета
        var half = board.Step("1", [M("Альфа", [Kill(1)], journal: [1]), M("Бета", [S(Take, 1)])], Gather, T0.AddSeconds(5))!;
        Assert.Equal(Take, half.Step.Kind);
        Assert.Equal("Альфа сделал, Бета нужен", string.Join(", ", half.Candidate.Roles.Select(r => $"{r.Nick} {r.Text}")));

        var next = board.Step("1", [M("Альфа", [Kill(1)], journal: [1]), M("Бета", [Kill(1)], journal: [1])], Gather, T0.AddSeconds(6))!;
        Assert.Equal(Do, next.Step.Kind);
        Assert.Equal(T0.AddSeconds(6), next.Since);
    }

    [Fact]
    public void AllCannot_StepClosed()
    {
        var board = new TeamBoard();
        board.Step("1", [M("Альфа", [S(Take, 1), S(Take, 2)]), M("Бета")], Gather, T0);

        var held = new QuestHold(1, "«1»", "NPC не дал 3 раза", null);
        var task = board.Step("1", [M("Альфа", [S(Take, 2)], held: [held]), M("Бета")], Gather, T0.AddSeconds(1))!;

        Assert.Equal(2, task.Step.Quest);
    }

    // Лимит времени перебивает начатый шаг, начатый с лимитом — ничто
    [Fact]
    public void Timed_Preempts_TimedStepIsKept()
    {
        var board = new TeamBoard();
        board.Step("1", [M("Альфа", [S(Take, 1)]), M("Бета")], Gather, T0);
        var timed = board.Step("1", [M("Альфа", [S(Take, 1), Kill(2, timed: true)], journal: [2]), M("Бета")], Gather, T0.AddSeconds(1))!;
        Assert.Equal(2, timed.Step.Quest);

        var other = new TeamBoard();
        other.Step("1", [M("Альфа", [Kill(1, timed: true)], journal: [1]), M("Бета")], Gather, T0);
        var still = other.Step("1", [M("Альфа", [Kill(1, timed: true), Kill(2, timed: true)], journal: [1, 2]), M("Бета")], Gather, T0.AddSeconds(1))!;
        Assert.Equal(1, still.Step.Quest);
    }

    [Fact]
    public void KillStep_GathersFirst_WorkWhenAllArrived()
    {
        var board = new TeamBoard();
        var far = new Position(300, 0, 300);
        var task = board.Step("1", [M("Альфа", [Kill(1)], journal: [1], pos: Spot), M("Бета", [S(TurnIn, 1)], journal: [1], pos: far)], Gather, T0)!;
        Assert.Equal(TeamPhase.Gather, task.Phase);
        Assert.Equal("сбор 1 из 2", task.PhaseText);
        Assert.Equal(Spot, task.At);

        task = board.Step("1", [M("Альфа", [Kill(1)], journal: [1], pos: Spot), M("Бета", [S(TurnIn, 1)], journal: [1], pos: new Position(110, 0, 100))], Gather, T0.AddSeconds(20))!;
        Assert.Equal(TeamPhase.Work, task.Phase);
    }

    [Fact]
    public void Gather_StartsWithoutLateOne_AfterTwoMinutes()
    {
        var board = new TeamBoard();
        var far = new Position(300, 0, 300);
        QuestFacts[] Members() => [M("Альфа", [Kill(1)], journal: [1], pos: Spot), M("Бета", [S(TurnIn, 1)], journal: [1], pos: far)];

        Assert.Equal(TeamPhase.Gather, Run(board, Members, T0, T0 + TeamBoard.GatherWait - TimeSpan.FromSeconds(1)).Phase);
        Assert.Equal(TeamPhase.Work, board.Step("1", Members(), Gather, T0 + TeamBoard.GatherWait)!.Phase);
    }

    [Fact]
    public void Gather_NobodyReachesSpot_WorkAfterTwiceTheWait()
    {
        var board = new TeamBoard();
        var far = new Position(300, 0, 300);
        QuestFacts[] Members() => [M("Альфа", [Kill(1)], journal: [1], pos: far), M("Бета", [S(TurnIn, 1)], journal: [1], pos: far)];

        Assert.Equal(TeamPhase.Gather, Run(board, Members, T0, T0 + TeamBoard.GatherWait).Phase);
        Assert.Equal(TeamPhase.Work, Run(board, Members, T0 + TeamBoard.GatherWait, T0 + TeamBoard.GatherWait + TeamBoard.GatherWait).Phase);
    }

    [Fact]
    public void OldStep_FromPreviousRun_StartsOver()
    {
        var board = new TeamBoard();
        QuestFacts[] Members(DateTime at) => [M("Альфа", [Kill(1)], journal: [1], pos: Spot, at: at), M("Бета", [S(TurnIn, 1)], journal: [1], pos: new Position(300, 0, 300), at: at)];
        Assert.Equal(TeamPhase.Work, Run(board, () => Members(T0), T0, T0 + TeamBoard.GatherWait).Phase);

        var later = T0.AddHours(1);
        var task = board.Step("1", Members(later), Gather, later)!;

        Assert.Equal(later, task.Since);
        Assert.Equal(TeamPhase.Gather, task.Phase);
    }

    [Fact]
    public void NoStep_GroupWaits_KeysKnown()
    {
        var board = new TeamBoard();
        var later = new QuestHold(1, "«1»", "на месте не засчитали", T0.AddMinutes(5));

        Assert.Null(board.Step("1", [M("Альфа", [S(Do, 1) with { Ready = false }], journal: [1], held: [later]), M("Бета", [S(TurnIn, 1)], journal: [1])], Gather, T0));
        Assert.Equal([1], board.Waiting("1"));
        Assert.Empty(board.Waiting("2"));
    }

    [Fact]
    public void TakeStep_NoGathering()
        => Assert.Equal(TeamPhase.Work, new TeamBoard().Step("1", [M("Альфа", [S(Take, 1)]), M("Бета", pos: new Position(500, 0, 0))], Gather, T0)!.Phase);

    [Fact]
    public void FewerThanTwo_NoStep()
    {
        var board = new TeamBoard();
        board.Step("1", [M("Альфа", [S(Take, 1)]), M("Бета")], Gather, T0);

        Assert.Null(board.Step("1", [M("Альфа", [S(Take, 1)])], Gather, T0.AddSeconds(1)));
        Assert.Null(board.Current("1"));
    }

    // Делать нечего, кроме роста младших: StuckWait подряд — группа останавливается; держится, пока участники спрашивают; одно письмо
    [Fact]
    public void OnlyTooYoung_GroupStopsAfterWait_OneNotice()
    {
        var board = new TeamBoard();
        QuestFacts[] Members() => [M("Альфа", [S(Take, 2)]), M("Бета", refused: [(2, 7)])];

        Run(board, Members, T0, T0 + TeamBoard.StuckWait - TimeSpan.FromSeconds(1));
        Assert.Null(board.Stopping("1", T0 + TeamBoard.StuckWait - TimeSpan.FromSeconds(1)));

        Assert.Null(board.Step("1", Members(), Gather, T0 + TeamBoard.StuckWait));
        Assert.Contains("«2»: не по уровню для Бета", board.Stopping("1", T0 + TeamBoard.StuckWait));
        Assert.True(board.TakeStopNotice("1"));
        Assert.False(board.TakeStopNotice("1"));

        // Бета уже остановилась — Альфа всё равно останавливается, а не берёт задание один
        Assert.Null(board.Step("1", [M("Альфа", [S(Take, 2)])], Gather, T0 + TeamBoard.StuckWait + TimeSpan.FromSeconds(1)));
        Assert.NotNull(board.Stopping("1", T0 + TeamBoard.StuckWait + TimeSpan.FromSeconds(1)));

        // Все встали: новый запуск — с нуля; причина для вкладки — пока группа снова не работает
        Assert.Null(board.Stopping("1", T0 + TeamBoard.StuckWait + TimeSpan.FromSeconds(10)));
        Assert.NotNull(board.Stopped("1"));
        board.Step("1", [M("Альфа", [S(Take, 3)]), M("Бета", [S(Take, 3)])], Gather, T0 + TeamBoard.StuckWait + TimeSpan.FromSeconds(10));
        Assert.Null(board.Stopped("1"));
    }

    // «Только общие», а общих нет: StuckWait — стоп группы с причиной, одно письмо
    [Fact]
    public void NothingCommon_GroupStopsAfterWait()
    {
        var board = new TeamBoard();
        QuestFacts[] Members() => [M("Альфа", [S(Take, 2), S(Take, 3)]), M("Бета", refused: [(2, 6), (3, 15)])];
        var end = T0 + TeamBoard.StuckWait;

        for (var at = T0; at < end; at = at.AddSeconds(1))
            Assert.Null(board.Step("1", Members(), Gather, at, scope: TeamScope.Common));
        Assert.Null(board.Stopping("1", end - TimeSpan.FromSeconds(1)));

        Assert.Null(board.Step("1", Members(), Gather, end, scope: TeamScope.Common));
        Assert.Equal("общих заданий нет: не общих 2 — поставьте нужное в очередь или переключите «Задания группы»", board.Stopping("1", end));
        Assert.True(board.TakeStopNotice("1"));
        Assert.Equal([2, 3], board.Waiting("1").OrderBy(r => r));
    }

    // Начатое группой доводим: Бете NPC не дал взять (журнал полон) — задание уже не общее, а шаг группы держится и после его конца
    [Fact]
    public void StartedByGroup_StaysAfterItStopsBeingCommon()
    {
        var board = new TeamBoard();
        Assert.Equal(1, board.Step("1", [M("Альфа", [S(Take, 1)]), M("Бета", [S(Take, 1)])], Gather, T0, scope: TeamScope.Common)!.Step.Quest);

        var after = board.Step("1", [M("Альфа", [Kill(1)], journal: [1]), M("Бета", refused: [(1, 4)])], Gather, T0.AddSeconds(1), scope: TeamScope.Common);

        Assert.Equal((Do, 1), (after!.Step.Kind, after.Step.Quest));
    }

    // У кого-то идёт «подождать» — задание засчитается само, скоро будет что делать: это не «только младшие», группа не останавливается
    [Fact]
    public void OnlyTooYoung_SomeoneWaits_NoStop()
    {
        var board = new TeamBoard();
        QuestFacts[] Members() => [M("Альфа", [S(Take, 2)]) with { Waits = true }, M("Бета", refused: [(2, 7)])];

        Run(board, Members, T0, T0 + TeamBoard.StuckWait + TimeSpan.FromSeconds(5));

        Assert.Null(board.Stopping("1", T0 + TeamBoard.StuckWait + TimeSpan.FromSeconds(5)));
        Assert.Null(board.Stopped("1"));
    }

    // Участник погиб DeathLimit раз за DeathWindow — группа останавливается сразу, письмо одно; реже — не считается
    [Fact]
    public void RepeatedDeaths_GroupStops_OneNotice()
    {
        var board = new TeamBoard();
        var wait = TimeSpan.FromMinutes(10);
        QuestFacts[] Members(bool betaAlive) => [M("Альфа", [S(Take, 1)]), M("Бета", [S(Take, 1)]) with { Alive = betaAlive }];
        void Die(DateTime at)
        {
            board.Step("1", Members(false), Gather, at, [], wait);
            board.Step("1", Members(false), Gather, at.AddSeconds(1), [], wait);
            board.Step("1", Members(true), Gather, at.AddSeconds(30), [], wait);
        }

        // Первая смерть — давно: за окно ушла
        Die(T0);
        var late = T0 + TeamBoard.DeathWindow + TimeSpan.FromMinutes(1);
        Die(late);
        Die(late.AddMinutes(5));
        Assert.Null(board.Stopping("1", late.AddMinutes(5).AddSeconds(30)));

        var third = late.AddMinutes(10);
        Assert.Null(board.Step("1", Members(false), Gather, third, [], wait));
        Assert.Contains("Бета погиб 3 раза за 15 мин", board.Stopping("1", third));
        Assert.Contains("Бета погиб", board.Stopped("1"));
        Assert.True(board.TakeStopNotice("1"));
        Assert.False(board.TakeStopNotice("1"));

        // Все встали, потом «Старт» владельца — счёт с нуля: новая смерть группу не останавливает
        var restart = third.AddMinutes(1);
        Assert.NotNull(board.Step("1", Members(true), Gather, restart, [], wait));
        board.Step("1", Members(false), Gather, restart.AddSeconds(1), [], wait);
        Assert.Null(board.Stopping("1", restart.AddSeconds(1)));
    }

    // Выпавший: начатый шаг доделывают без него, новый не начинают — ждут у последнего NPC; не вернулся за «ждать» — дальше без него
    [Fact]
    public void Lost_StepFinished_ThenWaitAtLastNpc_ThenGoOn()
    {
        var board = new TeamBoard();
        var wait = TimeSpan.FromMinutes(2);
        var npc = new Position(10, 0, 10);
        TeamStep TakeAt() => S(Take, 1) with { At = npc };
        TeamStep TurnInAt() => S(TurnIn, 1) with { At = npc };
        TeamTask? Step(DateTime at, TeamAbsent[] absent, params QuestFacts[] members) => board.Step("1", members, Gather, at, absent, wait);

        Assert.Equal(Take, Step(T0, [], M("Альфа", [TakeAt()]), M("Бета", [TakeAt()]), M("Гамма", [TakeAt()]))!.Step.Kind);
        Assert.Equal(Do, Step(T0.AddSeconds(1), [], M("Альфа", [Kill(1)], journal: [1]), M("Бета", [Kill(1)], journal: [1]), M("Гамма", [Kill(1)], journal: [1]))!.Step.Kind);

        // Гамма вылетела посреди «убить» — шаг тот же
        var gone = new TeamAbsent("Гамма", "нет на связи");
        var task = Step(T0.AddSeconds(2), [gone], M("Альфа", [Kill(1)], journal: [1]), M("Бета", [Kill(1)], journal: [1]))!;
        Assert.Equal(Do, task.Step.Kind);
        Assert.Null(board.Hold("1"));

        // Двое добили — сдавать не идут: ждут Гамму у последнего NPC
        Assert.Null(Step(T0.AddSeconds(3), [gone], M("Альфа", [TurnInAt()], journal: [1]), M("Бета", [TurnInAt()], journal: [1])));
        var hold = board.Hold("1")!;
        Assert.Equal(npc, hold.At);
        Assert.Equal("Гамма (нет на связи)", hold.Names);
        Assert.Equal(T0.AddSeconds(2) + wait, hold.Until);

        // Не вернулась за «ждать» — дальше без неё (двое всё это время на табло: запуск тот же)
        for (var at = T0.AddSeconds(7); at < T0.AddSeconds(2) + wait; at = at.AddSeconds(4))
            Assert.Null(Step(at, [gone], M("Альфа", [TurnInAt()], journal: [1]), M("Бета", [TurnInAt()], journal: [1])));
        Assert.Equal(TurnIn, Step(T0.AddSeconds(2) + wait, [gone], M("Альфа", [TurnInAt()], journal: [1]), M("Бета", [TurnInAt()], journal: [1]))!.Step.Kind);
        Assert.False(board.Lost("1").Single().Waited(T0.AddSeconds(2) + wait));

        // Вернулась — снова участник, не выпавшая
        Step(T0.AddSeconds(3) + wait, [], M("Альфа", [TurnInAt()], journal: [1]), M("Бета", [TurnInAt()], journal: [1]), M("Гамма", [Kill(1)], journal: [1]));
        Assert.Empty(board.Lost("1"));
    }

    // Погиб (факты свежие, но мёртв) — выпал «погиб»; двое — ждут его, а не работают вдвоём
    [Fact]
    public void Dead_IsLost_GroupWaits()
    {
        var board = new TeamBoard();
        var task = board.Step("1", [M("Альфа", [S(Take, 1)]), M("Бета", [S(Take, 1)]), M("Гамма", [S(Take, 1)]) with { Alive = false }], Gather, T0, [],
            TimeSpan.FromMinutes(1));

        Assert.Null(task);
        Assert.Equal("Гамма (погиб)", board.Hold("1")!.Names);
    }

    // «Старт группы»: товарищи ещё не вошли в задания — первые секунды группа их ждёт, но не как выпавших (без ложного «жду выпавших»);
    // не пришли за паузу — выпали. Кто в этом запуске уже был и пропал — выпал сразу
    [Fact]
    public void Start_NotYetJoined_JoiningNotLost_DuringGrace()
    {
        var board = new TeamBoard();
        var wait = TimeSpan.FromMinutes(2);
        TeamAbsent[] late = [new("Бета", "бот не в заданиях"), new("Гамма", "бот остановлен")];
        TeamTask? Step(DateTime at, TeamAbsent[] absent, params QuestFacts[] members) => board.Step("1", members, Gather, at, absent, wait);
        (string, bool)[] Lost() => board.Lost("1").Select(l => (l.Nick, l.Joining)).ToArray();

        Assert.Null(Step(T0, late, M("Альфа", [S(Take, 1)])));
        Assert.True(board.Hold("1")!.Joining);
        Assert.Equal([("Бета", true), ("Гамма", true)], Lost());
        Assert.Equal("входит в задания", board.Lost("1")[0].Text(T0));

        // Бета вошла и пропала — выпала сразу; Гамма ещё входит
        Step(T0.AddSeconds(2), [late[1]], M("Альфа", [S(Take, 1)]), M("Бета", [S(Take, 1)]));
        Assert.Null(Step(T0.AddSeconds(4), late, M("Альфа", [S(Take, 1)])));
        Assert.Equal([("Бета", false), ("Гамма", true)], Lost());
        Assert.False(board.Hold("1")!.Joining);

        // Пауза прошла — Гамма, так и не пришедшая, тоже выпала; ждём её от первого «нет»
        Step(T0.AddSeconds(8), late, M("Альфа", [S(Take, 1)]));
        Step(T0 + TeamBoard.StartGrace, late, M("Альфа", [S(Take, 1)]));
        Assert.Equal([("Бета", false), ("Гамма", false)], Lost());
        Assert.Equal(T0 + wait, board.Lost("1")[1].Until);

        // Перерыв дольше Fresh — новый запуск: снова «входит в задания»
        Step(T0.AddMinutes(10), late, M("Альфа", [S(Take, 1)]));
        Assert.Equal([("Бета", true), ("Гамма", true)], Lost());
    }

    private static TeamStep Q(QuestStepKind kind, int quest, int row) => S(kind, quest) with { Queue = row, At = Spot, Targets = kind == Do ? [7] : [] };

    // Очередь: попутное и строка выше (её звено пришло позже) начатый шаг не сбивают — только новая версия очереди
    [Fact]
    public void Queue_StepSticky_UntilQueueVersionChanges()
    {
        var board = new TeamBoard();
        board.Step("1", [M("Альфа", [Q(Take, 2, row: 1)]), M("Бета", [Q(Take, 2, row: 1)])], Gather, T0, queue: 7);

        QuestFacts[] Later() => [M("Альфа", [Q(Take, 1, row: 0), S(Take, 9), Q(Take, 2, row: 1)]), M("Бета", [Q(Take, 2, row: 1)])];
        Assert.Equal(2, board.Step("1", Later(), Gather, T0.AddSeconds(1), queue: 7)!.Step.Quest);

        var moved = board.Step("1", Later(), Gather, T0.AddSeconds(2), queue: 8)!;
        Assert.Equal((1, 8), (moved.Step.Quest, moved.Queue));
        Assert.Equal(T0.AddSeconds(2), moved.Since);
    }

    // Новая версия, а сверху тот же шаг — держим, сбор не начинается заново
    [Fact]
    public void Queue_NewVersion_SameTop_Kept()
    {
        var board = new TeamBoard();
        QuestFacts[] Members() => [M("Альфа", [Q(Do, 1, row: 0)], journal: [1], pos: Spot), M("Бета", [Q(Do, 1, row: 0)], journal: [1], pos: Spot)];
        board.Step("1", Members(), Gather, T0, queue: 1);

        var kept = board.Step("1", Members(), Gather, T0.AddSeconds(1), queue: 2)!;

        Assert.Equal((T0, TeamPhase.Work, 2), (kept.Since, kept.Phase, kept.Queue));
    }

    // Очередь, копка: счётчики встали второй раз — не стоп группы, а строка застряла (отдаётся один раз)
    [Fact]
    public void Queue_StallTwice_RowStuck_NotGroupStop()
    {
        var board = new TeamBoard();
        QuestFacts[] Members() => [M("Альфа", [Q(Do, 1, row: 0) with { Targets = [], Progress = "собрано 1/5" }], journal: [1], pos: Spot),
            M("Бета", [Q(Do, 1, row: 0) with { Targets = [], Progress = "собрано 2/5" }], journal: [1], pos: Spot)];
        var at = T0;
        // Первый раз — отложено на 5 мин, после срока — снова шаг и снова стоит
        for (; at < T0 + TeamBoard.StallLimit + TeamBoard.DeferFor + TeamBoard.StallLimit + TimeSpan.FromSeconds(10); at = at.AddSeconds(1))
            board.Step("1", Members(), Gather, at, queue: 1);

        Assert.Null(board.Stopped("1"));
        Assert.Null(board.Stopping("1", at));
        Assert.Equal([1], board.TakeStalled("1").Select(s => s.Root));
        Assert.Empty(board.TakeStalled("1"));
    }

    // Счётчики стоят, а кто-то из «нужных» не копал из-за сильных мобов — это и есть причина
    [Theory]
    [InlineData(true, ", у ресурсов сильные мобы")]
    [InlineData(false, "")]
    public void Queue_Stall_SaysStrongMobs(bool guarded, string because)
    {
        var board = new TeamBoard();
        for (var at = T0; at <= T0 + TeamBoard.StallLimit + TimeSpan.FromSeconds(5); at = at.AddSeconds(1))
        {
            QuestFacts[] members = [M("Альфа", [Q(Do, 1, row: 0) with { Targets = [], Progress = "собрано 1/5" }], journal: [1], pos: Spot),
                M("Бета", [Q(Do, 1, row: 0) with { Targets = [], Progress = "собрано 2/5" }], journal: [1], pos: Spot) with { Guarded = guarded }];
            foreach (var m in members)
                board.Publish(m);
            board.Step("1", members, Gather, at, queue: 1);
        }

        Assert.Equal(because, board.Deferred("1", T0 + TeamBoard.StallLimit + TimeSpan.FromSeconds(5)).Single().Because);
    }

    [Fact]
    public void View_ShowsStepInWork()
    {
        var board = new TeamBoard();
        board.Publish(M("Альфа", [Kill(1)], journal: [1], pos: Spot));
        board.Publish(M("Бета", [S(TurnIn, 1)], journal: [1], pos: new Position(300, 0, 300)));
        board.Step("1", board.Of(["Альфа", "Бета"], T0), Gather, T0);
        Notes.Core.Brain.Group.GroupMemberView Member(string nick) => new(nick, false, Notes.Core.Brain.Group.GroupTone.Ok, "", true, true, true);
        var view = new Notes.Core.Brain.Group.GroupViewModel(1, "comeback146", 10, true, Notes.Core.Brain.Group.GroupTone.Ok, "", [Member("Альфа"), Member("Бета")], null, null, false);

        var team = TeamView.Add(view, board, T0);

        Assert.Equal("шаг: выполнить «1» (нужно: Альфа) — сбор 1 из 2", team.Step);
        // В окне — с уровнем после названия; не знаем его или там не шаг — строка как есть
        Assert.Equal("шаг: выполнить «1» (21-55) (нужно: Альфа) — сбор 1 из 2", TeamView.StepText(team, new QuestLevels(21, 55)));
        Assert.Equal(team.Step, TeamView.StepText(team, default));
        Assert.Equal("жду", TeamView.StepText(view with { Step = "жду" }, new QuestLevels(21, 55)));
        Assert.Equal(["нужен", "сделал"], team.Members.Select(m => m.Role));
    }

    // У NPC — взять и сдать там же всё из очереди: строки 1 и 2 у одного NPC на одних мобах — один поход
    private static readonly Position Npc = new(-30, 0, 0);
    private static TeamStep AtNpc(QuestStepKind kind, int quest, int? row) => S(kind, quest) with { Queue = row, At = Npc };

    [Fact]
    public void Queue_AtNpc_TakeSecondRowThere_OneTrip()
    {
        var board = new TeamBoard();
        board.Step("1", [M("Альфа", [AtNpc(Take, 1, 0), AtNpc(Take, 2, 1)]), M("Бета", [AtNpc(Take, 1, 0), AtNpc(Take, 2, 1)])], Gather, T0, queue: 1);

        // Первое взяли — не к мобам, а взять второе у того же NPC
        QuestFacts Took1(string nick) => M(nick, [Q(Do, 1, row: 0), AtNpc(Take, 2, 1)], journal: [1]);
        var second = board.Step("1", [Took1("Альфа"), Took1("Бета")], Gather, T0.AddSeconds(1), queue: 1)!;
        Assert.Equal((Take, 2), (second.Step.Kind, second.Step.Quest));

        // Оба взяты — к мобам один раз
        QuestFacts Took2(string nick) => M(nick, [Q(Do, 1, row: 0), Q(Do, 2, row: 1)], journal: [1, 2]);
        Assert.Equal((Do, 1), (board.Step("1", [Took2("Альфа"), Took2("Бета")], Gather, T0.AddSeconds(2), queue: 1)!.Step.Kind,
            board.Current("1")!.Step.Quest));
    }

    // Второго задания у участника нет — он помогает, остальных у NPC не держит
    [Fact]
    public void Queue_AtNpc_MemberWithoutSecond_DoesNotHold()
    {
        var board = new TeamBoard();
        board.Step("1", [M("Альфа", [AtNpc(Take, 1, 0), AtNpc(Take, 2, 1)]), M("Бета", [AtNpc(Take, 1, 0)])], Gather, T0, queue: 1);

        var second = board.Step("1", [M("Альфа", [Q(Do, 1, row: 0), AtNpc(Take, 2, 1)], journal: [1]), M("Бета", [Q(Do, 1, row: 0)], journal: [1])],
            Gather, T0.AddSeconds(1), queue: 1)!;
        Assert.Equal(2, second.Step.Quest);
        Assert.Equal(["Альфа"], second.Candidate.Needers);
        Assert.Equal(TeamRoleKind.Help, second.RoleOf("Бета")!.Kind);

        var hunt = board.Step("1", [M("Альфа", [Q(Do, 1, row: 0), Q(Do, 2, row: 1)], journal: [1, 2]), M("Бета", [Q(Do, 1, row: 0)], journal: [1])],
            Gather, T0.AddSeconds(2), queue: 1)!;
        Assert.Equal((Do, 1), (hunt.Step.Kind, hunt.Step.Quest));
    }

    // Дневное и с лимитом времени заранее не берём; сдать готовое у того же NPC — сдаём; начатый шаг «заодно» не сбивает
    [Fact]
    public void Queue_AtNpc_LaterNotTaken_ReadyHandedIn_StartedNotBroken()
    {
        var board = new TeamBoard();
        board.Step("1", [M("Альфа", [AtNpc(Take, 1, 0)]), M("Бета", [AtNpc(Take, 1, 0)])], Gather, T0, queue: 1);
        QuestFacts Daily(string nick) => M(nick, [Q(Do, 1, row: 0), AtNpc(Take, 2, 1) with { Later = true }], journal: [1]);
        Assert.Equal(1, board.Step("1", [Daily("Альфа"), Daily("Бета")], Gather, T0.AddSeconds(1), queue: 1)!.Step.Quest);

        var turnIn = new TeamBoard();
        turnIn.Step("1", [M("Альфа", [AtNpc(TurnIn, 1, 0)], journal: [1]), M("Бета", [AtNpc(TurnIn, 1, 0)], journal: [1])], Gather, T0, queue: 1);
        QuestFacts Ready(string nick) => M(nick, [Q(Take, 4, row: 1), AtNpc(TurnIn, 3, 2)], journal: [3]);
        var next = turnIn.Step("1", [Ready("Альфа"), Ready("Бета")], Gather, T0.AddSeconds(1), queue: 1)!;
        Assert.Equal((TurnIn, 3), (next.Step.Kind, next.Step.Quest));
        // Начатый шаг держится до конца: «там же» выбирается только для нового шага
        Assert.Equal(3, turnIn.Step("1", [Ready("Альфа"), Ready("Бета")], Gather, T0.AddSeconds(2), queue: 1)!.Step.Quest);
    }

    // Первое задание выполнено, второму на тех же мобах нужно больше — сначала добить его, потом сдавать оба (у NPC — заодно)
    [Fact]
    public void Queue_SameMobs_FinishOtherRowBeforeTurnIn()
    {
        var board = new TeamBoard();
        QuestFacts Hunt(string nick) => M(nick, [Q(Do, 1, row: 0), Q(Do, 2, row: 1)], journal: [1, 2], pos: Spot);
        board.Step("1", [Hunt("Альфа"), Hunt("Бета")], Gather, T0, queue: 1);

        QuestFacts First(string nick) => M(nick, [AtNpc(TurnIn, 1, 0), Q(Do, 2, row: 1)], journal: [1, 2], pos: Spot);
        var more = board.Step("1", [First("Альфа"), First("Бета")], Gather, T0.AddSeconds(1), queue: 1)!;
        Assert.Equal((Do, 2), (more.Step.Kind, more.Step.Quest));
        // Пока добиваем — сдача первого шаг не сбивает
        Assert.Equal(2, board.Step("1", [First("Альфа"), First("Бета")], Gather, T0.AddSeconds(2), queue: 1)!.Step.Quest);

        QuestFacts Both(string nick) => M(nick, [AtNpc(TurnIn, 1, 0), AtNpc(TurnIn, 2, 1)], journal: [1, 2], pos: Spot);
        Assert.Equal((TurnIn, 1), (board.Step("1", [Both("Альфа"), Both("Бета")], Gather, T0.AddSeconds(3), queue: 1)!.Step.Kind, board.Current("1")!.Step.Quest));
        QuestFacts Second(string nick) => M(nick, [AtNpc(TurnIn, 2, 1)], journal: [2], pos: Npc);
        Assert.Equal(2, board.Step("1", [Second("Альфа"), Second("Бета")], Gather, T0.AddSeconds(4), queue: 1)!.Step.Quest);
    }

    // Мобы другие — сначала сдача по очереди, как раньше
    [Fact]
    public void Queue_OtherMobs_TurnInFirst()
    {
        var board = new TeamBoard();
        QuestFacts Hunt(string nick) => M(nick, [Q(Do, 1, row: 0), Q(Do, 2, row: 1) with { Targets = [8] }], journal: [1, 2], pos: Spot);
        board.Step("1", [Hunt("Альфа"), Hunt("Бета")], Gather, T0, queue: 1);

        QuestFacts First(string nick) => M(nick, [AtNpc(TurnIn, 1, 0), Q(Do, 2, row: 1) with { Targets = [8] }], journal: [1, 2], pos: Spot);
        Assert.Equal(TurnIn, board.Step("1", [First("Альфа"), First("Бета")], Gather, T0.AddSeconds(1), queue: 1)!.Step.Kind);
    }

    // Отставший вылетел, пока его дотягивали: его звено без него не сделать — группа ждёт его («Ждать вылетевшего»), своё следующее
    // звено не начинает; не вернулся за это время — встаёт вся группа (решение владельца 22.12), вперёд без него не идут
    [Fact]
    public void Queue_Lag_LaggardLost_GroupWaitsThenStops()
    {
        var board = new TeamBoard();
        var wait = TimeSpan.FromMinutes(2);
        QuestFacts Ahead(string nick, DateTime at) => M(nick, [Q(Take, 105, row: 0) with { Link = 5 }], refused: [(100, 6)], at: at)
            with { Links = new Dictionary<int, (int Link, int Quest)> { [0] = (5, 105) } };
        var lag = M("Гамма", [Q(Take, 100, row: 0)], at: T0) with { Links = new Dictionary<int, (int Link, int Quest)> { [0] = (0, 100) } };
        board.Publish(lag with { Rows = [100] });
        Assert.Equal(100, board.Step("1", [Ahead("Альфа", T0), Ahead("Бета", T0), lag], Gather, T0, [], wait, queue: 1)!.Step.Quest);

        var gone = new TeamAbsent("Гамма", "нет на связи");
        var lost = T0.AddSeconds(5);
        Assert.Null(board.Step("1", [Ahead("Альфа", lost), Ahead("Бета", lost)], Gather, lost, [gone], wait, queue: 1));
        Assert.Equal("Гамма (нет на связи)", board.Hold("1")!.Names);

        // Двое всё это время на табло (запуск тот же) — новый шаг не начинают
        for (var at = lost.AddSeconds(4); at < lost + wait; at = at.AddSeconds(4))
            Assert.Null(board.Step("1", [Ahead("Альфа", at), Ahead("Бета", at)], Gather, at, [gone], wait, queue: 1));
        var after = lost + wait;
        Assert.Null(board.Step("1", [Ahead("Альфа", after), Ahead("Бета", after)], Gather, after, [gone], wait, queue: 1));
        Assert.Equal("Гамма не вернулся за 2 мин, группа стоит", board.Stopping("1", after));
    }

    // Ждёт конца долгого шага, чтобы пойти за банками, — не «не вернулся»: срок идёт с того, как шаг кончился и он ушёл
    [Fact]
    public void Queue_Errand_ClockStartsWhenStepEnds()
    {
        const string errand = "занят: иду за банками";
        var board = new TeamBoard();
        var wait = TimeSpan.FromMinutes(2);
        QuestFacts Busy(string nick) => M(nick, [Q(Do, 1, row: 0)], journal: [1], pos: Spot);
        board.Step("1", [Busy("Альфа"), Busy("Бета"), Busy("Гамма")], Gather, T0, [], wait, queue: 1);
        board.Publish(Busy("Гамма") with { Errand = errand, Rows = [1] });
        TeamAbsent[] gone = [new("Гамма", errand)];

        var end = T0.AddMinutes(10);
        for (var at = T0.AddSeconds(2); at < end; at = at.AddSeconds(2))
            Assert.NotNull(board.Step("1", [Busy("Альфа"), Busy("Бета")], Gather, at, gone, wait, queue: 1));

        // Шаг кончился: новый без него не начинаем, не вернулся за «ждать» — стоп
        QuestFacts Next(string nick) => M(nick, [Q(Take, 2, row: 1)]);
        for (var at = end; at < end + wait; at = at.AddSeconds(2))
            board.Step("1", [Next("Альфа"), Next("Бета")], Gather, at, gone, wait, queue: 1);
        Assert.Null(board.Current("1"));
        Assert.Null(board.Stopping("1", end + wait - TimeSpan.FromSeconds(1)));
        board.Step("1", [Next("Альфа"), Next("Бета")], Gather, end + wait, gone, wait, queue: 1);
        Assert.Contains("Гамма не вернулся", board.Stopping("1", end + wait));
    }

    // Шаг очереди, начатый группой: две строки, первая — у всех, кроме того, что сказано
    private static TeamTask? Row(TeamBoard board, double seconds, QuestFacts a, QuestFacts b, int queue = 1) => board.Step("1", [a, b], Gather, T0.AddSeconds(seconds), queue: queue);

    private static readonly TeamStep Second = Q(TurnIn, 2, row: 1) with { At = new Position(500, 0, 0) };

    // Чем может мигнуть отметка у одного: шаг пропал (взято, а подзадания нет; «можно взять» на миг ответило «нельзя») или откатился
    public static TheoryData<string> Blinks() => new("сдать: взято, а шага нет", "сдать: цель не набрана", "взять: журнал полон", "выполнить: журнала нет", "сдать: шаг не готов");

    private static (TeamStep Step, Func<string, QuestFacts> Ok, Func<string, QuestFacts> Bad) Blink(string kind)
    {
        QuestFacts Need(string nick, TeamStep step, int[] journal) => M(nick, [step, Second], journal: journal) with { Links = new Dictionary<int, (int, int)> { [0] = (0, 1), [1] = (0, 2) } };
        var (turnIn, take, work) = (Q(TurnIn, 1, row: 0), Q(Take, 1, row: 0), Q(Do, 1, row: 0));
        QuestFacts Gone(string nick, int[] journal, uint? code = null) => Need(nick, Second, journal) with { Steps = [Second], Refused = code is { } c ? new Dictionary<int, uint> { [1] = c } : [] };
        return kind switch
        {
            "сдать: взято, а шага нет" => (turnIn, n => Need(n, turnIn, [1, 2]), n => Gone(n, [1, 2])),
            "сдать: цель не набрана" => (turnIn, n => Need(n, turnIn, [1, 2]), n => Need(n, work, [1, 2])),
            "взять: журнал полон" => (take, n => Need(n, take, [2]), n => Gone(n, [2], code: 5)),
            "выполнить: журнала нет" => (work, n => Need(n, work, [1, 2]), n => Gone(n, [], code: 5)),
            _ => (turnIn, n => Need(n, turnIn, [1, 2]), n => Need(n, turnIn with { Ready = false }, [1, 2])),
        };
    }

    // Начатый шаг мигнул у одного (и даже у всех) — держим; вернулся — тот же шаг; нет его 3 с подряд — причина настоящая, уходят все
    [Theory]
    [MemberData(nameof(Blinks))]
    public void Queue_StepBlinks_KeptThreeSeconds(string kind)
    {
        var (step, ok, bad) = Blink(kind);
        var board = new TeamBoard();
        void Same(TeamTask? task) => Assert.Equal((1, step.Kind, T0), (task!.Step.Quest, task.Step.Kind, task.Since));
        Same(Row(board, 0, ok("Альфа"), ok("Бета")));

        Same(Row(board, 1, ok("Альфа"), bad("Бета")));
        Assert.Empty(board.Blocked("1"));
        Same(Row(board, 2, bad("Альфа"), bad("Бета")));
        Same(Row(board, 3.5, ok("Альфа"), bad("Бета")));
        // Вернулся — счёт с нуля
        Same(Row(board, 3.8, ok("Альфа"), ok("Бета")));
        Same(Row(board, 5, bad("Альфа"), bad("Бета")));
        Same(Row(board, 7.5, bad("Альфа"), bad("Бета")));

        var next = Row(board, 8.1, bad("Альфа"), bad("Бета"));
        Assert.NotEqual((1, step.Kind), (next!.Step.Quest, next.Step.Kind));
    }

    // Сдача начата, а Бета не может (NPC не принял): Альфа досдаёт, сколько бы ни шёл; сдал — уходят сразу
    [Fact]
    public void Queue_TurnInRefusedToOne_OthersFinish()
    {
        var board = new TeamBoard();
        var turnIn = Q(TurnIn, 1, row: 0);
        QuestFacts Can(string nick) => M(nick, [turnIn, Second], journal: [1, 2]);
        var cannot = M("Бета", [turnIn with { Ready = false }, Second], journal: [1, 2], held: [new QuestHold(1, "1", "NPC не принимает сдачу", null)]);
        Row(board, 0, Can("Альфа"), Can("Бета"));
        for (var at = 1; at < 60; at++)
            Assert.Equal((1, "нужен", "не может (NPC не принимает сдачу)"),
                Row(board, at, Can("Альфа"), cannot) is { } t ? (t.Step.Quest, t.RoleOf("Альфа")!.Text, t.RoleOf("Бета")!.Text) : default);
        Assert.Equal(2, Row(board, 60, M("Альфа", [Second], journal: [2]), cannot)!.Step.Quest);
    }

    // Закончили все — ждать нечего: следующий шаг сразу
    [Fact]
    public void Queue_StepDoneByAll_NextAtOnce()
    {
        var board = new TeamBoard();
        QuestFacts F(string nick, TeamStep? step, params int[] journal) => M(nick, step is null ? [Second] : [step, Second], journal: journal);
        var (take, work, turnIn) = (Q(Take, 1, row: 0), Q(Do, 1, row: 0), Q(TurnIn, 1, row: 0));
        TeamTask? Both(double at, TeamStep? step, params int[] journal) => Row(board, at, F("Альфа", step, journal), F("Бета", step, journal));
        Assert.Equal(Take, Both(0, take, 2)!.Step.Kind);
        Assert.Equal(Do, Both(1, work, 1, 2)!.Step.Kind);
        Assert.Equal(TurnIn, Both(2, turnIn, 1, 2)!.Step.Kind);
        Assert.Equal(2, Both(3, null, 2)!.Step.Quest);
    }

    // Не ждут: лимит времени у другого задания и правка очереди игроком
    [Fact]
    public void Queue_StepBlinks_TimedAndPlayerEdit_AtOnce()
    {
        var (_, ok, bad) = Blink("сдать: взято, а шага нет");
        var board = new TeamBoard();
        Row(board, 0, ok("Альфа"), ok("Бета"));
        var timed = Q(TurnIn, 3, row: 2) with { Timed = true };
        QuestFacts WithTimed(QuestFacts f) => f with { Steps = [.. f.Steps, timed], Journal = [.. f.Journal, 3] };
        Assert.Equal(3, Row(board, 1, WithTimed(ok("Альфа")), WithTimed(bad("Бета")))!.Step.Quest);

        board = new TeamBoard();
        Row(board, 0, ok("Альфа"), ok("Бета"));
        Assert.Equal(2, Row(board, 1, ok("Альфа"), bad("Бета"), queue: 2)!.Step.Quest);
    }

    // Начатое задание с лимитом мигнуло — его тоже держим, хотя сверху другое с лимитом
    [Fact]
    public void Queue_TimedStepBlinks_KeptOverOtherTimed()
    {
        var board = new TeamBoard();
        TeamStep T(int quest, int row) => Q(TurnIn, quest, row) with { Timed = true };
        QuestFacts F(string nick, params TeamStep[] steps) => M(nick, steps, journal: [1, 2]);
        Row(board, 0, F("Альфа", T(1, 0), T(2, 1)), F("Бета", T(1, 0), T(2, 1)));
        Assert.Equal(1, Row(board, 1, F("Альфа", T(1, 0), T(2, 1)), F("Бета", T(2, 1)))!.Step.Quest);
    }

    // Один вылетел, у оставшегося шаг мигнул — начатое не бросаем: нового группа без вылетевшего не начнёт
    [Fact]
    public void Queue_StepBlinks_WhileWaitingLost_Kept()
    {
        var (_, ok, bad) = Blink("сдать: взято, а шага нет");
        var board = new TeamBoard();
        Row(board, 0, ok("Альфа"), ok("Бета"));
        TeamTask? Alone(double at, QuestFacts a) => board.Step("1", [a], Gather, T0.AddSeconds(at), [new TeamAbsent("Бета", "нет на связи")], TimeSpan.FromMinutes(10), queue: 1);
        Assert.Equal(1, Alone(1, bad("Альфа"))!.Step.Quest);
        Assert.Equal(1, Alone(2, ok("Альфа"))!.Step.Quest);
    }

    // Игрок поменял строки местами, а Бета (говорит с NPC) места ещё не пересчитал: группа идёт к новой верхней, его старые места правку
    // не гасят
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Queue_PlayerEdit_MateStillByOldOrder_NewTop(bool firstBehind)
    {
        var board = new TeamBoard();
        var far = new Position(500, 0, 0);
        QuestFacts F(string nick, int edits, params int[] rows) => M(nick, rows.Select((r, i) => S(TurnIn, r) with { Queue = i, At = r == 1 ? Spot : far }).ToArray(), journal: rows)
            with { Edits = edits, RowIds = rows };
        TeamTask? Both(double at, QuestFacts a, QuestFacts b, int queue, params int[] rows)
            => board.Step("1", firstBehind ? [b, a] : [a, b], Gather, T0.AddSeconds(at), queue: queue, rows: rows);
        Assert.Equal(1, Both(0, F("Альфа", 1, 1, 2), F("Бета", 1, 1, 2), 1, 1, 2)!.Step.Quest);

        Assert.Equal(2, Both(1, F("Альфа", 2, 2, 1), F("Бета", 1, 1, 2), 2, 2, 1)!.Step.Quest);
        Assert.Equal(2, Both(2, F("Альфа", 2, 2, 1), F("Бета", 2, 2, 1), 2, 2, 1)!.Step.Quest);
    }

    // Новую верхнюю строку игрока считают не все сразу: посчитал последний — группа идёт к ней, правка не теряется
    [Fact]
    public void Queue_PlayerAddsTop_StepsLater_NewTop()
    {
        var board = new TeamBoard();
        QuestFacts F(string nick, int edits, params int[] rows) => M(nick, rows.Select((r, i) => S(TurnIn, r) with { Queue = i, At = new Position(500 * r, 0, 0) }).ToArray(), journal: [1, 2, 3])
            with { Edits = edits, RowIds = rows };
        TeamTask? Both(double at, QuestFacts a, QuestFacts b, int queue, params int[] rows) => board.Step("1", [a, b], Gather, T0.AddSeconds(at), queue: queue, rows: rows);
        Both(0, F("Альфа", 1, 1, 2), F("Бета", 1, 1, 2), 1, 1, 2);
        Assert.Equal(1, Both(1, F("Альфа", 1, 1, 2), F("Бета", 1, 1, 2), 2, 3, 1, 2)!.Step.Quest);
        // Бета по новому порядку ещё не считал: строку 3 без него не начинаем
        Assert.Equal(1, Both(2, F("Альфа", 2, 3, 1, 2), F("Бета", 1, 1, 2), 2, 3, 1, 2)!.Step.Quest);
        Assert.Equal(3, Both(3, F("Альфа", 2, 3, 1, 2), F("Бета", 2, 3, 1, 2), 2, 3, 1, 2)!.Step.Quest);
    }

    // Строку закрыл бот — не правка: начатый шаг держим, хотя у Беты места ещё по прежним строкам
    [Fact]
    public void Queue_RowClosedByBot_StepKept()
    {
        var board = new TeamBoard();
        QuestFacts F(string nick, params int[] rows) => M(nick, rows.Where(r => r != 1).Select(r => S(TurnIn, r) with { Queue = Array.IndexOf(rows, r), At = r == 2 ? Spot : Npc }).ToArray(), journal: [2, 3])
            with { Edits = 1, RowIds = rows };
        board.Step("1", [F("Альфа", 3, 2), F("Бета", 3, 2)], Gather, T0, queue: 1, rows: [3, 2]);
        var third = board.Step("1", [F("Альфа", 2, 3), F("Бета", 1, 2, 3)], Gather, T0.AddSeconds(1), queue: 1, rows: [2, 3])!;

        Assert.Equal((3, T0), (third.Step.Quest, third.Since));
        Assert.Equal(1, third.Step.Queue);
    }

    // Звено сдали все, следующего ещё нет: почему ждём и почему нет
    [Theory]
    [InlineData("нет ответа", true)]
    [InlineData("15", true)]
    [InlineData("мал уровень", false)]
    [InlineData("отложил сам", false)]
    [InlineData("развилка", false)]
    [InlineData("одному 15, другому мал уровень", false)]
    [InlineData("одному 15, другому 3", true)]
    [InlineData("одному 15, другому 6", true)]
    [InlineData("одному 15, другому 8", true)]
    [InlineData("одному 15, другому 12", true)]
    [InlineData("одному 15, другому 13", true)]
    [InlineData("обоим никогда", false)]
    [InlineData("строка кончилась", false)]
    public void Queue_NextLinkNotGivenYet_KeptEightSeconds(string kind, bool waits)
    {
        var board = new TeamBoard();
        var turnIn = Q(TurnIn, 1, row: 0);
        QuestFacts Can(string nick) => M(nick, [turnIn, Second], journal: [1, 2]);
        QuestFacts Done(string nick, uint? code) => M(nick, [Second], journal: [2], refused: code is { } c ? [(5, c)] : [],
                held: kind == "отложил сам" ? [new QuestHold(5, "5", "не дойти", null)] : [])
            with
            {
                Links = kind == "строка кончилась" ? new Dictionary<int, (int, int)> { [1] = (0, 2) } : new Dictionary<int, (int, int)> { [0] = (1, 5), [1] = (0, 2) },
                Choices = kind == "развилка" ? new Dictionary<int, string> { [0] = "ждёт выбора игрока: Бета — X или Y" } : new Dictionary<int, string>(),
            };
        uint? code = kind switch { "мал уровень" => 7, "обоим никогда" => 13, "15" => 15, _ when kind.StartsWith("одному 15") => 15, _ => null };
        uint? other = !kind.StartsWith("одному") ? code : uint.TryParse(kind.Split(' ').Last(), out var own) ? own : 7;
        TeamTask? Both(double at) => Row(board, at, Done("Альфа", code), Done("Бета", other));
        Row(board, 0, Can("Альфа"), Can("Бета"));

        Assert.Equal(waits ? 1 : 2, Both(1)!.Step.Quest);
        Both(5);
        Assert.Equal(waits ? 1 : 2, Both(8.5)!.Step.Quest);
        if (waits)
            Assert.Empty(board.Blocked("1"));
        Assert.Equal(2, Both(9.1)!.Step.Quest);
        Assert.Equal(2, Both(12)!.Step.Quest);
    }

    // Одному следующее звено не дадут никогда, а другому его уже дали — берём сразу: того, кто только помогает, не ждём
    [Fact]
    public void Queue_NextLinkGiven_OtherNever_TakenAtOnce()
    {
        var board = new TeamBoard();
        var turnIn = Q(TurnIn, 1, row: 0);
        var links = new Dictionary<int, (int, int)> { [0] = (1, 5), [1] = (0, 2) };
        Row(board, 0, M("Альфа", [turnIn, Second], journal: [1, 2]), M("Бета", [turnIn, Second], journal: [1, 2]));

        var task = Row(board, 1, M("Альфа", [Q(Take, 5, row: 0) with { Link = 1 }, Second], journal: [2]) with { Links = links },
            M("Бета", [Second], journal: [2], refused: [(5, 6u)]) with { Links = links });

        Assert.Equal(5, task!.Step.Quest);
    }
}
