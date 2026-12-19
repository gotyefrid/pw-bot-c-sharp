using System;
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

    [Fact]
    public void NowRule_Preempts_TimedDoesNot()
    {
        var board = new TeamBoard();
        board.Step("1", [M("Альфа", [S(Take, 1), S(Take, 2)]), M("Бета")], Gather, T0);
        var now = board.Step("1", [M("Альфа", [S(Take, 1), S(Take, 2, urgent: 0)]), M("Бета")], Gather, T0.AddSeconds(1))!;
        Assert.Equal(2, now.Step.Quest);

        var timed = new TeamBoard();
        timed.Step("1", [M("Альфа", [Kill(1, timed: true)], journal: [1]), M("Бета")], Gather, T0);
        var still = timed.Step("1", [M("Альфа", [Kill(1, timed: true), S(Take, 2, urgent: 0)], journal: [1]), M("Бета")], Gather, T0.AddSeconds(1))!;
        Assert.Equal(1, still.Step.Quest);
    }

    [Fact]
    public void KillStep_GathersFirst_WorkWhenAllArrived()
    {
        var board = new TeamBoard();
        var far = new Position(300, 0, 300);
        var task = board.Step("1", [M("Альфа", [Kill(1)], journal: [1], pos: Spot), M("Бета", journal: [1], pos: far)], Gather, T0)!;
        Assert.Equal(TeamPhase.Gather, task.Phase);
        Assert.Equal("сбор 1 из 2", task.PhaseText);
        Assert.Equal(Spot, task.At);

        task = board.Step("1", [M("Альфа", [Kill(1)], journal: [1], pos: Spot), M("Бета", journal: [1], pos: new Position(110, 0, 100))], Gather, T0.AddSeconds(20))!;
        Assert.Equal(TeamPhase.Work, task.Phase);
    }

    [Fact]
    public void Gather_StartsWithoutLateOne_AfterTwoMinutes()
    {
        var board = new TeamBoard();
        var far = new Position(300, 0, 300);
        QuestFacts[] Members() => [M("Альфа", [Kill(1)], journal: [1], pos: Spot), M("Бета", journal: [1], pos: far)];

        Assert.Equal(TeamPhase.Gather, Run(board, Members, T0, T0 + TeamBoard.GatherWait - TimeSpan.FromSeconds(1)).Phase);
        Assert.Equal(TeamPhase.Work, board.Step("1", Members(), Gather, T0 + TeamBoard.GatherWait)!.Phase);
    }

    [Fact]
    public void Gather_NobodyReachesSpot_WorkAfterTwiceTheWait()
    {
        var board = new TeamBoard();
        var far = new Position(300, 0, 300);
        QuestFacts[] Members() => [M("Альфа", [Kill(1)], journal: [1], pos: far), M("Бета", journal: [1], pos: far)];

        Assert.Equal(TeamPhase.Gather, Run(board, Members, T0, T0 + TeamBoard.GatherWait).Phase);
        Assert.Equal(TeamPhase.Work, Run(board, Members, T0 + TeamBoard.GatherWait, T0 + TeamBoard.GatherWait + TeamBoard.GatherWait).Phase);
    }

    [Fact]
    public void OldStep_FromPreviousRun_StartsOver()
    {
        var board = new TeamBoard();
        QuestFacts[] Members(DateTime at) => [M("Альфа", [Kill(1)], journal: [1], pos: Spot, at: at), M("Бета", journal: [1], pos: new Position(300, 0, 300), at: at)];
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

    [Fact]
    public void View_ShowsStepInWork()
    {
        var board = new TeamBoard();
        board.Publish(M("Альфа", [Kill(1)], journal: [1], pos: Spot));
        board.Publish(M("Бета", journal: [1], pos: new Position(300, 0, 300)));
        board.Step("1", board.Of(["Альфа", "Бета"], T0), Gather, T0);
        Notes.Core.Brain.Group.GroupMemberView Member(string nick) => new(nick, false, Notes.Core.Brain.Group.GroupTone.Ok, "", true, true, true);
        var view = new Notes.Core.Brain.Group.GroupViewModel(1, "comeback146", 10, true, Notes.Core.Brain.Group.GroupTone.Ok, "", [Member("Альфа"), Member("Бета")], null, null, false);

        var team = TeamView.Add(view, board, T0);

        Assert.Equal("шаг: выполнить «1» (нужно: Альфа) — сбор 1 из 2", team.Step);
        Assert.Equal(["нужен", "сделал"], team.Members.Select(m => m.Role));
    }
}
