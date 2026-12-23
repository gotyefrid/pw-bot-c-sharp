using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Brain;
using Notes.Core.Brain.Group;
using Notes.Core.Brain.Team;
using Notes.Core.World;
using Xunit;

namespace Notes.Tests.Brain.Team;

/// <summary>
/// Общий шаг группы: самая ранняя стадия среди участников (подзадания — по порядку карточки, отложенное на время держит стадию),
/// порядок строк (лимит, «сейчас», закреплённое, догоняющее, общее, «впереди»), «мал уровень» — не берём, роли, табло заданий и строка
/// шага для вкладки «Группа».
/// </summary>
public class TeamPlannerTests
{
    internal static readonly DateTime T0 = new(2026, 12, 18, 12, 0, 0, DateTimeKind.Utc);
    private const QuestStepKind Take = QuestStepKind.Take, Do = QuestStepKind.Do, TurnIn = QuestStepKind.TurnIn;

    internal static TeamStep S(QuestStepKind kind, int quest, int? root = null, bool timed = false)
        => new(kind, quest, $"«{quest}»", root ?? quest, null, timed);

    internal static QuestFacts M(string nick, TeamStep[]? steps = null, int[]? journal = null, (int Quest, uint Code)[]? refused = null,
        QuestHold[]? held = null, DateTime? at = null, Position? pos = null)
        => new(nick, at ?? T0, 10, null, pos ?? new Position(0, 0, 0), true, steps ?? [], journal ?? [],
            (refused ?? []).ToDictionary(r => r.Quest, r => r.Code), held ?? [], null);

    private static string Roles(TeamCandidate c) => string.Join(", ", c.Roles.Select(r => $"{r.Nick} {r.Text}"));

    [Fact]
    public void EarliestStageAmongMembers_OthersWait()
    {
        var choice = TeamPlanner.Choose([M("Альфа", [S(Do, 100)], journal: [100]), M("Бета", [S(Take, 100)])]);

        Assert.Equal(Take, choice.Step!.Step.Kind);
        Assert.Equal("Бета", choice.Step.Owner);
        Assert.Equal("Альфа сделал, Бета нужен", Roles(choice.Step));
    }

    [Fact]
    public void HandInTogether_WhenOneStillHunts()
    {
        var choice = TeamPlanner.Choose([M("Альфа", [S(TurnIn, 100)], journal: [100]), M("Бета", [S(Do, 100)], journal: [100])]);

        Assert.Equal(Do, choice.Step!.Step.Kind);
        Assert.Equal("Альфа сделал, Бета нужен", Roles(choice.Step));
    }

    // Прогресс «нужен (Волк 3/5)» у роли, «выполнили 1 из 3, ждём…» у шага; цели помощника — мобы всех отстающих
    [Fact]
    public void Progress_InRoles_TargetsOfAllNeeders()
    {
        var choice = TeamPlanner.Choose([
            M("Альфа", [S(TurnIn, 100)], journal: [100]),
            M("Бета", [S(Do, 100) with { Targets = [11], Progress = "Волк 3/5" }], journal: [100]),
            M("Гамма", [S(Do, 100) with { Targets = [11, 12], Progress = "Волк 4/5, Медведь 0/2" }], journal: [100]),
        ]);

        Assert.Equal("Альфа сделал, Бета нужен (Волк 3/5), Гамма нужен (Волк 4/5, Медведь 0/2)", Roles(choice.Step!));
        Assert.Equal("выполнили 1 из 3, ждём: Бета (Волк 3/5), Гамма (Волк 4/5, Медведь 0/2)", choice.Step!.Progress);
        Assert.Equal([11, 12], choice.Step.Targets);
        Assert.Equal("нужен", choice.Step.Roles[1].Name);
    }

    [Fact]
    public void Order_TimedCatchUpCommonAhead()
    {
        var alpha = M("Альфа", [S(Take, 1), S(Take, 2), S(Take, 3), S(Do, 5, timed: true)], journal: [5]);
        var beta = M("Бета", [S(Take, 1)], refused: [(2, 15), (3, 6)]);

        var choice = TeamPlanner.Choose([alpha, beta]);

        Assert.Equal([5, 3, 1, 2], choice.Queue.Select(c => c.Step.Quest));
        Assert.Equal([TeamRow.Timed, TeamRow.CatchUp, TeamRow.Common, TeamRow.Ahead], choice.Queue.Select(c => c.Row));
        Assert.Equal("догоняем: Бета уже прошёл", choice.Queue[1].Why);
        Assert.Equal("впереди: Бета ещё не дошёл", choice.Queue[3].Why);
        Assert.Equal("общее", choice.Queue[2].Why);
    }

    [Fact]
    public void Timed_WhenOtherHasNotTakenYet()
    {
        var choice = TeamPlanner.Choose([M("Альфа", [S(Take, 1), S(Do, 5, timed: true)], journal: [5]), M("Бета", [S(Take, 1), S(Take, 5)])]);

        Assert.Equal(TeamRow.Timed, choice.Step!.Row);
        Assert.Equal((Take, 5), (choice.Step.Step.Kind, choice.Step.Step.Quest));
    }

    [Fact]
    public void OutgrownLevel_IsCatchUp()
    {
        var choice = TeamPlanner.Choose([M("Альфа", [S(Take, 1), S(Take, 2)]), M("Бета", [S(Take, 1)], refused: [(2, 8)])]);

        Assert.Equal(2, choice.Step!.Step.Quest);
        Assert.Equal("Альфа нужен, Бета помогает (уровень выше нужного)", Roles(choice.Step));
    }

    [Fact]
    public void TooYoungForOne_NotTaken()
    {
        var choice = TeamPlanner.Choose([M("Альфа", [S(Take, 1), S(Take, 2)]), M("Бета", [S(Take, 1)], refused: [(2, 7)])]);

        Assert.Equal([1], choice.Queue.Select(c => c.Step.Quest));
        Assert.Equal(["«2»: не по уровню для Бета"], choice.NotTaken);
        Assert.Equal([2], choice.Waiting);
        Assert.False(choice.OnlyTooYoung);
    }

    // Решение владельца: не по уровню младшему — группа не делает; кроме таких — ничего: «растим младших»
    [Fact]
    public void OnlyTooYoungLeft_Flagged_OtherWaitNot()
    {
        var young = TeamPlanner.Choose([M("Альфа", [S(Take, 2)]), M("Бета", refused: [(2, 7)])]);
        Assert.True(young.OnlyTooYoung);
        Assert.Equal(["«2»: не по уровню для Бета"], young.TooYoungText);

        // Ещё ждём, пока Альфа сможет другое, — не «только уровень»
        var later = new QuestHold(3, "«3»", "на месте не засчитали", T0.AddMinutes(5));
        var other = TeamPlanner.Choose([M("Альфа", [S(Take, 2), S(Do, 3) with { Ready = false }], journal: [3], held: [later]), M("Бета", refused: [(2, 7)])]);
        Assert.False(other.OnlyTooYoung);
    }

    // «Задания группы»: старое задание одного (остальные сдали) и задание двоих из трёх — по положению; «любые» — как было
    [Fact]
    public void Scope_CommonMostAny()
    {
        QuestFacts[] Members() =>
        [
            M("Альфа", [S(Take, 1), S(Take, 2), S(Take, 3)]),
            M("Бета", [S(Take, 1), S(Take, 2)], refused: [(3, 6)]),
            M("Гамма", [S(Take, 1)], refused: [(2, 15), (3, 6)], held: [new QuestHold(4, "«4»", "в «не брать»", null)]),
        ];

        Assert.Equal([3, 1, 2], TeamPlanner.Choose(Members()).Queue.Select(c => c.Step.Quest));
        Assert.Empty(TeamPlanner.Choose(Members()).Uncommon);

        var most = TeamPlanner.Choose(Members(), TeamScope.Most);
        Assert.Equal([1, 2], most.Queue.Select(c => c.Step.Quest));
        Assert.Equal(["«3»: не общее — нужно: Альфа (1 из 3); нет у: Бета — уже сдано, повторить нельзя, Гамма — уже сдано, повторить нельзя"],
            most.NotTaken);
        Assert.Contains(3, most.Waiting);

        var common = TeamPlanner.Choose(Members(), TeamScope.Common);
        Assert.Equal([1], common.Queue.Select(c => c.Step.Quest));
        Assert.Equal([2, 3], common.Uncommon.Select(u => u.Root).OrderBy(r => r));
        Assert.Equal(["Гамма — не сданы предыдущие задания"], common.Uncommon.Single(u => u.Root == 2).Lack);
    }

    // Рычаг не трогает «идёт время»; начатое группой доводим до конца
    [Fact]
    public void Scope_KeepsTimedAndStarted()
    {
        var alpha = M("Альфа", [S(Do, 5, timed: true), S(Take, 7), S(Take, 8)], journal: [5]);
        var beta = M("Бета", refused: [(7, 6), (8, 6)]);

        var choice = TeamPlanner.Choose([alpha, beta], TeamScope.Common, started: [8]);

        Assert.Equal([5, 8], choice.Queue.Select(c => c.Step.Quest));
        Assert.Equal([7], choice.Uncommon.Select(u => u.Root));
        Assert.False(choice.Idle);
    }

    // Общих нет, ждать нечего — группе делать нечего (стоп); у кого-то «подождать» — нет
    [Fact]
    public void Scope_NothingCommon_Idle()
    {
        Assert.True(TeamPlanner.Choose([M("Альфа", [S(Take, 7)]), M("Бета", refused: [(7, 6)])], TeamScope.Common).Idle);
        Assert.False(TeamPlanner.Choose([M("Альфа", [S(Take, 7)]) with { Waits = true }, M("Бета", refused: [(7, 6)])], TeamScope.Common).Idle);
    }

    [Fact]
    public void TooYoungForOne_TakenAlready_StillDone()
    {
        var choice = TeamPlanner.Choose([M("Альфа", [S(Do, 2)], journal: [2]), M("Бета", refused: [(2, 7)])]);

        Assert.Equal(2, choice.Step!.Step.Quest);
    }

    [Fact]
    public void SkippedByOne_HeHelps()
    {
        var choice = TeamPlanner.Choose([M("Альфа"), M("Бета", [S(Take, 9)]), M("Гамма", [S(Take, 9)])]);

        Assert.Equal("Альфа помогает, Бета нужен, Гамма нужен", Roles(choice.Step!));
        Assert.Equal("нужно: Бета, Гамма", choice.Step!.Why);
    }

    [Fact]
    public void WithinRow_FirstMembersPlanOrder()
    {
        var both = TeamPlanner.Choose([M("Альфа", [S(Take, 10), S(Take, 11)]), M("Бета", [S(Take, 11), S(Take, 10)])]);
        var second = TeamPlanner.Choose([M("Альфа", [S(Take, 11)]), M("Бета", [S(Take, 10), S(Take, 11)])]);

        Assert.Equal([10, 11], both.Queue.Select(c => c.Step.Quest));
        Assert.Equal([11, 10], second.Queue.Select(c => c.Step.Quest));
    }

    [Fact]
    public void Roles_CannotHelpDone()
    {
        var held = new QuestHold(1, "Волки", "не дойти ни до одного места цели", null);
        var choice = TeamPlanner.Choose(
        [
            M("Альфа", [S(Take, 1)]),
            M("Бета", held: [held]),
            M("Гамма", refused: [(1, 4)]),
            M("Дельта", refused: [(1, 13)]),
            M("Эпсилон", [S(TurnIn, 1)], journal: [1]),
            // Взято, а шага нет — не «сделал»: отставший или бот не знает, как делать
            M("Дзета", journal: [1]),
        ]);

        Assert.Equal("Альфа нужен, Бета не может (не дойти ни до одного места цели), Гамма не может (журнал заданий полон), "
                     + "Дельта помогает (не тот класс), Эпсилон сделал, Дзета не может (взято, а шага нет)", Roles(choice.Step!));
    }

    [Fact]
    public void SubQuests_ComparedByTopQuest()
    {
        var choice = TeamPlanner.Choose([M("Альфа", [S(Do, 201, root: 200)], journal: [200, 201]), M("Бета", [S(Do, 202, root: 200)], journal: [200, 202])]);

        Assert.Single(choice.Queue);
        Assert.Equal(201, choice.Step!.Step.Quest);
        Assert.Equal("Альфа нужен, Бета нужен", Roles(choice.Step));
    }

    [Fact]
    public void SubQuests_ByCardOrder()
    {
        var choice = TeamPlanner.Choose(
        [
            M("Альфа", [S(Take, 202, root: 200) with { Part = [1] }], journal: [200]),
            M("Бета", [S(TurnIn, 201, root: 200) with { Part = [0] }], journal: [200, 201]),
        ]);

        Assert.Single(choice.Queue);
        Assert.Equal(201, choice.Step!.Step.Quest);
        Assert.Equal("Альфа сделал, Бета нужен", Roles(choice.Step));
    }

    [Fact]
    public void PostponedForAWhile_HoldsStage_NobodyReady_Waits()
    {
        var later = new QuestHold(1, "«1»", "на месте не засчитали", T0.AddMinutes(5));
        var choice = TeamPlanner.Choose([M("Альфа", [S(Do, 1) with { Ready = false }], journal: [1], held: [later]), M("Бета", [S(TurnIn, 1)], journal: [1])]);

        Assert.Null(choice.Step);
        Assert.Equal(["«1»: ждём, пока Альфа сможет"], choice.NotTaken);
        Assert.Equal([1], choice.Waiting);
    }

    [Fact]
    public void NotReadyForGood_DoesNotHoldStage()
    {
        var choice = TeamPlanner.Choose([M("Альфа", [S(Do, 1) with { Ready = false }], journal: [1]), M("Бета", [S(TurnIn, 1)], journal: [1])]);

        Assert.Equal(TurnIn, choice.Step!.Step.Kind);
        Assert.Equal("Альфа не может (шаг пока не сделать), Бета нужен", Roles(choice.Step));
    }

    [Fact]
    public void Candidate_RankAndHold()
    {
        var choice = TeamPlanner.Choose([M("Альфа", [S(Do, 1, timed: true) with { Queue = 0 }, S(Take, 2) with { Queue = 1 }], journal: [1]), M("Бета")], queued: true);

        Assert.True(choice.Queue[0].Hold);
        Assert.False(choice.Queue[1].Hold);
        Assert.Equal(1, choice.Queue[1].Rank);
        Assert.Equal(["Альфа"], choice.Queue[1].Needers);
    }

    // Очередь группы: шаг с местом в очереди (строка, звено)
    private static TeamStep Q(QuestStepKind kind, int quest, int row, int link = 0, bool timed = false)
        => S(kind, quest, timed: timed) with { Queue = row, Link = link };

    [Fact]
    public void Queue_Order_TimedFlushRow()
    {
        var alpha = M("Альфа", [Q(Take, 2, row: 1), Q(Take, 1, row: 0), Q(TurnIn, 3, row: 2), Q(Do, 4, row: 3, timed: true)], journal: [3, 4])
            with { Flushing = true };
        var beta = M("Бета", [Q(Take, 1, row: 0)]);

        var choice = TeamPlanner.Choose([alpha, beta], queued: true);

        Assert.Equal([4, 3, 1, 2], choice.Queue.Select(c => c.Step.Quest));
        Assert.Equal([TeamRow.Timed, TeamRow.Flush, TeamRow.Queued, TeamRow.Queued], choice.Queue.Select(c => c.Row));
        Assert.Equal("досдаём готовое (строка 3), потом строка 1", choice.Queue[1].Why);
        Assert.Equal("очередь, строка 1", choice.Queue[2].Why);
    }

    // Отставший на звено: в строке раньше — его звено, остальные помогают (звено уже сдали), своё следующее звено не берут
    [Fact]
    public void Queue_BehindOnLink_CatchesUpFirst()
    {
        var alpha = M("Альфа", [Q(Take, 102, row: 0, link: 2)]);
        var beta = M("Бета", [Q(Do, 101, row: 0, link: 1)], journal: [101]);

        var choice = TeamPlanner.Choose([alpha, beta], queued: true);

        Assert.Equal([101], choice.Queue.Select(c => c.Step.Quest));
        Assert.Equal("«102»: ждёт — дотягиваем Бета: звено 2", Assert.Single(choice.Blocked).Why);
        Assert.Equal("Альфа помогает, Бета нужен", Roles(choice.Step!));
    }

    // Чужой класс: задания у него нет — помогает, шаг группы тот же
    [Fact]
    public void Queue_OtherClass_Helps()
    {
        var choice = TeamPlanner.Choose([M("Альфа", [Q(Take, 1, row: 0)]), M("Бета")], queued: true);

        Assert.Equal(1, choice.Step!.Step.Quest);
        Assert.Equal("Альфа нужен, Бета помогает", Roles(choice.Step));
    }

    // 5 готовых у одного: сдаём то, что готово у всех, у кого оно есть; не готовое у другого — не сдача
    [Fact]
    public void Queue_FlushByOne_OnlyWhatIsReadyForAll()
    {
        var alpha = M("Альфа", [Q(TurnIn, 1, row: 3), Q(TurnIn, 2, row: 4), Q(Take, 7, row: 0)], journal: [1, 2]) with { Flushing = true };
        var beta = M("Бета", [Q(Do, 2, row: 4)], journal: [2]);

        var choice = TeamPlanner.Choose([alpha, beta], queued: true);

        Assert.Equal((TeamRow.Flush, 1), (choice.Step!.Row, choice.Step.Step.Quest));
        Assert.Equal([TeamRow.Flush, TeamRow.Queued, TeamRow.Queued], choice.Queue.Select(c => c.Row));
        Assert.Equal([1, 7, 2], choice.Queue.Select(c => c.Step.Quest));
    }

    // Строку игрока «Задания группы» не отсеивают; помогает без своего задания только тот, кому игра его уже не даст (сдал раньше)
    [Fact]
    public void Queue_Scope_DoesNotFilterRow_HandedHelps()
    {
        var choice = TeamPlanner.Choose([M("Альфа", [Q(Take, 2, row: 0)]), M("Бета", refused: [(2, 6)])], TeamScope.Common, queued: true);

        Assert.Equal(2, choice.Step!.Step.Quest);
        Assert.Empty(choice.NotTaken);
        Assert.Empty(choice.Uncommon);
        Assert.Equal("Альфа нужен, Бета помогает (уже сдано, повторить нельзя)", Roles(choice.Step));
    }

    // Решение владельца (22.12): группа делает всё вместе. Кто-то из нуждающихся сейчас не может (мал уровень, журнал полон, NPC
    // отказал, шаг не сделать) — строку откладывают все и идут к следующей; кто и почему — в причине
    [Fact]
    public void Queue_OneCannot_RowDeferredForAll_GoToNext()
    {
        var young = TeamPlanner.Choose([M("Альфа", [Q(Take, 2, row: 0), Q(Take, 5, row: 1)]), M("Бета", [Q(Take, 5, row: 1)], refused: [(2, 7)])], queued: true);
        Assert.Equal(5, young.Step!.Step.Quest);
        Assert.Equal("«2»: отложено у всей группы — Бета: мал уровень", Assert.Single(young.Blocked).Why);
        Assert.Empty(young.Waiting);

        var full = TeamPlanner.Choose([M("Альфа", [Q(Take, 2, row: 0)]), M("Бета", refused: [(2, 4)])], queued: true);
        Assert.Null(full.Step);
        Assert.Equal([2], full.Blocked.Select(b => b.Root));
        // Журнал полон, а готовое не из очереди бот не сдаёт — причина говорит, что делать
        Assert.Contains("добавьте его готовые задания в очередь", full.Blocked[0].Why);
    }

    // У пятерых готово, у шестого цель не сделать (шаг не готов) — никто не сдаёт
    [Fact]
    public void Queue_FiveReady_SixthCannot_NobodyHandsIn()
    {
        QuestFacts Ready(string nick) => M(nick, [Q(TurnIn, 1, row: 0)], journal: [1]) with { Flushing = true };
        var sixth = M("Е", [Q(Do, 1, row: 0) with { Ready = false }], journal: [1]);

        var choice = TeamPlanner.Choose([Ready("А"), Ready("Б"), Ready("В"), Ready("Г"), Ready("Д"), sixth], queued: true);

        Assert.Null(choice.Step);
        Assert.Contains("Е: шаг пока не сделать", Assert.Single(choice.Blocked).Why);
    }

    // «5 готовых» у одного, а у другого этот квест ещё не выполнен — сдачи нет, сначала выполняют вместе
    [Fact]
    public void Queue_FlushByOne_OtherNotDone_NoHandIn()
    {
        var alpha = M("Альфа", [Q(TurnIn, 1, row: 0)], journal: [1]) with { Flushing = true };
        var beta = M("Бета", [Q(Do, 1, row: 0)], journal: [1]);

        var choice = TeamPlanner.Choose([alpha, beta], queued: true);

        Assert.Equal((Do, TeamRow.Queued), (choice.Step!.Step.Kind, choice.Step.Row));
        Assert.Equal("Альфа сделал, Бета нужен", Roles(choice.Step));
    }

    // NPC отказал одному после того, как остальные сдали: у него отсрочка — задание отложено у всей группы, и группа ждёт срока, если
    // больше делать нечего (не уходит без него)
    [Fact]
    public void Queue_NpcRefusedOneAfterOthersHandedIn_WholeGroupWaits()
    {
        var held = new QuestHold(1, "«1»", "NPC не принял", T0.AddMinutes(5));
        var choice = TeamPlanner.Choose([M("Альфа"), M("Бета", [Q(TurnIn, 1, row: 0) with { Ready = false }], journal: [1], held: [held])], queued: true);

        Assert.Null(choice.Step);
        Assert.Equal("«1»: отложено у всей группы — Бета: NPC не принял", Assert.Single(choice.Blocked).Why);
        Assert.Equal([1], choice.Waiting);
    }

    // «Не сданы предыдущие» у отставшего на звено той же строки строку не откладывает: группа сначала дотягивает его
    [Fact]
    public void Queue_BehindOnChain_NotBlocked()
    {
        var choice = TeamPlanner.Choose([M("Альфа", [Q(Take, 102, row: 0, link: 2)]), M("Бета", [Q(Take, 101, row: 0, link: 1)], refused: [(102, 15)])],
            queued: true);

        Assert.DoesNotContain(choice.Blocked, b => b.Why.Contains("отложено"));
        Assert.Equal([101], choice.Queue.Select(c => c.Step.Quest));
    }

    // Из игры (22.12): «сдаём готовое» начали с задания не из очереди, хотя верхняя строка тоже была готова. Верхняя строка — первой,
    // остальные — ближайшие (порядок плана, в нём ближние раньше)
    [Fact]
    public void Queue_Flush_TopRowFirst_RestNearest()
    {
        var alpha = M("Альфа", [Q(TurnIn, 9, row: 3), Q(TurnIn, 3, row: 2), Q(TurnIn, 1, row: 0)], journal: [9, 3, 1]) with { Flushing = true };

        var choice = TeamPlanner.Choose([alpha, M("Бета")], queued: true);

        Assert.Equal([1, 9, 3], choice.Queue.Select(c => c.Step.Quest));
        // Сдаём саму верхнюю — без «потом»
        Assert.Equal("досдаём готовое (строка 1)", choice.Queue[0].Why);
    }

    // «Потом» — строка, к которой группа правда вернётся: отложенная у всех (одному мал уровень) не в счёт; делать больше нечего — без «потом»
    [Fact]
    public void Queue_Flush_ThenRowGroupCanDo()
    {
        TeamStep blocked = Q(Take, 1, row: 0), doing = Q(Do, 2, row: 1), ready = Q(TurnIn, 3, row: 2);
        string Why(params TeamStep[] steps)
        {
            var choice = TeamPlanner.Choose([M("Альфа", steps, journal: [2, 3]) with { Flushing = true }, M("Бета", refused: [(1, 7)])], queued: true);
            Assert.Equal([1], choice.Blocked.Select(b => b.Root));
            Assert.Equal(3, choice.Step!.Step.Quest);
            return choice.Step.Why;
        }

        Assert.Equal("досдаём готовое (строка 3), потом строка 2", Why(blocked, doing, ready));
        Assert.Equal("досдаём готовое (строка 3)", Why(blocked, ready));
    }

    [Fact]
    public void NothingReady_NoStep()
        => Assert.Null(TeamPlanner.Choose([M("Альфа"), M("Бета")]).Step);

    [Fact]
    public void Board_FreshFactsInGroupOrder()
    {
        var board = new TeamBoard();
        board.Publish(M("Альфа", at: T0));
        board.Publish(M("Бета", at: T0 - TeamBoard.Fresh - TimeSpan.FromSeconds(1)));
        board.Publish(M("Гамма", at: T0));

        Assert.Equal(["Гамма", "Альфа"], board.Of(["гамма", "Бета", "Альфа"], T0).Select(f => f.Nick));
    }

    [Fact]
    public void View_StepAndRoles_MemberWithoutQuestBot()
    {
        var board = new TeamBoard();
        board.Publish(M("Альфа", [S(Take, 1)]));
        board.Publish(M("Бета"));
        GroupMemberView Member(string nick) => new(nick, nick == "Альфа", GroupTone.Ok, "в пати", true, true, true);
        var view = new GroupViewModel(1, "comeback146", 10, true, GroupTone.Ok, "пати собрана", [Member("Альфа"), Member("Бета"), Member("Гамма")], null, null, false);

        var team = TeamView.Add(view, board, T0);

        Assert.Equal("шаг (прикидка): взять «1» (нужно: Альфа)", team.Step);
        Assert.Equal(["нужен", "помогает", "бот не в заданиях"], team.Members.Select(m => m.Role));
        Assert.Same(view, TeamView.Add(view, new TeamBoard(), T0));
    }

    // ── Дотягиваем отставшего (решение владельца 22.12): цель строки — пройдена всеми ──

    // Строка 0 — цепочка 100…109: у участника место строки → первое несделанное звено
    private static QuestFacts L(QuestFacts m, int link) => m with { Links = new Dictionary<int, (int Link, int Quest)> { [0] = (link, 100 + link) } };

    // Сдал строку целиком (или она не его) — строку не держит
    private static QuestFacts Passed(QuestFacts m) => m with { Links = new Dictionary<int, (int Link, int Quest)>() };

    private static QuestFacts[] Five(Func<string, QuestFacts> one) => new[] { "Альфа", "Бета", "Гамма", "Дельта", "Эпсилон" }.Select(one).ToArray();

    // Пример владельца: пятеро на звене 6, шестой звено 1 ещё не брал — группа идёт с ним брать звено 1, своё звено 6 пятеро не делают
    [Fact]
    public void Queue_Lag_FiveAhead_SixthNotTaken_AllPullHim()
    {
        var five = Five(n => L(M(n, [Q(Take, 105, row: 0, link: 5)], refused: [(100, 6)]), 5));
        var sixth = L(M("Шестой", [Q(Take, 100, row: 0, link: 0)]), 0);

        var choice = TeamPlanner.Choose([.. five, sixth], queued: true);

        Assert.Equal([100], choice.Queue.Select(c => c.Step.Quest));
        Assert.Equal(["Шестой"], choice.Step!.Needers);
        Assert.Equal("«105»: ждёт — дотягиваем Шестой: звено 1", Assert.Single(choice.Blocked).Why);

        // Дотянули до звена 6 — дальше вместе
        var together = TeamPlanner.Choose([.. five, L(M("Шестой", [Q(Take, 105, row: 0, link: 5)]), 5)], queued: true);
        Assert.Equal(105, together.Step!.Step.Quest);
        Assert.Equal(6, together.Step.Needers.Count());
        Assert.Empty(together.Blocked);
    }

    // Отставших двое на разных звеньях — с самого дальнего позади; дошёл до второго — дальше обоих вместе
    [Fact]
    public void Queue_Lag_TwoBehind_FarthestFirst()
    {
        QuestFacts At(string nick, int link) => L(M(nick, [Q(Take, 100 + link, row: 0, link: link)]), link);

        var choice = TeamPlanner.Choose([At("Альфа", 5), At("Бета", 2), At("Гамма", 0)], queued: true);
        Assert.Equal(100, choice.Step!.Step.Quest);
        Assert.All(choice.Blocked, b => Assert.EndsWith("дотягиваем Гамма: звено 1", b.Why));

        var next = TeamPlanner.Choose([At("Альфа", 5), At("Бета", 2), At("Гамма", 2)], queued: true);
        Assert.Equal(102, next.Step!.Step.Quest);
        Assert.Equal(["Бета", "Гамма"], next.Step.Needers);
        Assert.Equal("«105»: ждёт — дотягиваем Бета, Гамма: звено 3", Assert.Single(next.Blocked).Why);
    }

    // Сдал раньше — не помеха: помогает, строку делают остальные
    [Fact]
    public void Queue_Lag_PassedEarlier_Helps()
    {
        var choice = TeamPlanner.Choose([L(M("Альфа", [Q(Take, 100, row: 0)]), 0), L(M("Бета", [Q(Take, 100, row: 0)]), 0),
            Passed(M("Гамма", refused: [(100, 6)]))], queued: true);

        Assert.Equal(100, choice.Step!.Step.Quest);
        Assert.Empty(choice.Blocked);
        Assert.Equal(TeamRoleKind.Help, choice.Step.Roles.Single(r => r.Nick == "Гамма").Kind);
    }

    // Мал уровень на его звене — строку не начинают, откладывают у всей группы с причиной; уровень подрос — строка вернулась
    [Fact]
    public void Queue_Lag_TooYoungNow_RowSkipped_ThenBack()
    {
        var five = Five(n => L(M(n, [Q(Take, 105, row: 0, link: 5)], refused: [(100, 6)]), 5));

        var young = TeamPlanner.Choose([.. five, L(M("Шестой", refused: [(100, 7)]), 0)], queued: true);
        Assert.Null(young.Step);
        Assert.Equal("«105»: отложено у всей группы — Шестой: мал уровень (звено 1)", Assert.Single(young.Blocked).Why);

        var grown = TeamPlanner.Choose([.. five, L(M("Шестой", [Q(Take, 100, row: 0)]), 0)], queued: true);
        Assert.Equal(100, grown.Step!.Step.Quest);
    }

    // Мал уровень на дальнем звене: до него идут вместе, на нём строку откладывают
    [Fact]
    public void Queue_Lag_TooYoungAtFarLink_GoTogetherThenSkip()
    {
        QuestFacts At(string nick, int link, bool young = false)
            => L(young ? M(nick, refused: [(100 + link, 7)]) : M(nick, [Q(Take, 100 + link, row: 0, link: link)]), link);

        Assert.Equal(102, TeamPlanner.Choose([At("Альфа", 2), At("Бета", 2)], queued: true).Step!.Step.Quest);

        var far = TeamPlanner.Choose([At("Альфа", 3), At("Бета", 3, young: true)], queued: true);
        Assert.Null(far.Step);
        Assert.Equal("«103»: отложено у всей группы — Бета: мал уровень (звено 4)", Assert.Single(far.Blocked).Why);
    }

    // Пятеро строку прошли, нужна одному: строку не отсеивают ни «Задания группы», ни «уже сдано» — пятеро помогают ему
    [Fact]
    public void Queue_FivePassed_OneNeeds_AllHelp()
    {
        var five = Five(n => Passed(M(n, refused: [(100, 6)])));

        var choice = TeamPlanner.Choose([.. five, L(M("Шестой", [Q(Take, 100, row: 0)]), 0)], TeamScope.Common, queued: true);

        Assert.Equal(100, choice.Step!.Step.Quest);
        Assert.Equal(["Шестой"], choice.Step.Needers);
        Assert.Equal(5, choice.Step.Roles.Count(r => r.Kind == TeamRoleKind.Help));
        Assert.Empty(choice.Blocked);
        Assert.Empty(choice.Uncommon);
    }

    // То же с цепочкой, которую пятеро прошли целиком: шестой на звене 4 — все с ним
    [Fact]
    public void Queue_FivePassedChain_OneOnLinkFour_AllHelp()
    {
        var five = Five(n => Passed(M(n, refused: [(103, 6)])));

        var choice = TeamPlanner.Choose([.. five, L(M("Шестой", [Q(Do, 103, row: 0, link: 3)], journal: [103]), 3)], TeamScope.Common, queued: true);

        Assert.Equal((Do, 103), (choice.Step!.Step.Kind, choice.Step.Step.Quest));
        Assert.Equal(["Шестой"], choice.Step.Needers);
        Assert.Empty(choice.Blocked);
    }

    // Коды игры: «никогда» (сдал, перерос, пол, класс) — он помогает, строку делают; «пока нельзя» и незнакомый код — строку
    // откладывают у всей группы. Культивация (14) сама по себе — «пока нельзя»: ступень ниже нужной или не прочитана
    [Theory]
    [InlineData(6u, true)]
    [InlineData(8u, true)]
    [InlineData(12u, true)]
    [InlineData(13u, true)]
    [InlineData(14u, false)]
    [InlineData(7u, false)]
    [InlineData(9u, false)]
    [InlineData(10u, false)]
    [InlineData(11u, false)]
    [InlineData(15u, false)]
    [InlineData(17u, false)]
    [InlineData(99u, false)]
    public void Queue_Refusal_NeverHelps_LaterSkips(uint code, bool never)
    {
        var choice = TeamPlanner.Choose([M("Альфа", [Q(Take, 1, row: 0)]), M("Бета", refused: [(1, code)])], queued: true);

        Assert.Equal(never, choice.Step is not null);
        Assert.Equal(never, choice.Blocked.Count == 0);
    }

    // Из игры (22.12): пятеро набрали 10/10, у шестого 6/10 — шаг «собрать»: дотягиваем его, он «нужен», пятеро «сделал»; сдают после
    [Fact]
    public void Queue_ItemsBehind_CollectFirst_HeIsNotDone()
    {
        var five = Five(n => M(n, [Q(TurnIn, 1, row: 0)], journal: [1]));
        var sixth = M("Шестой", [Q(Do, 1, row: 0) with { Progress = "собрано 6/10" }], journal: [1]);

        var choice = TeamPlanner.Choose([.. five, sixth], queued: true);

        Assert.Equal(Do, choice.Step!.Step.Kind);
        Assert.Equal("очередь, строка 1; дотягиваем Шестой: собрано 6/10", choice.Step.Why);
        Assert.Equal(TeamRoleKind.Need, choice.Step.Roles.Single(r => r.Nick == "Шестой").Kind);
        Assert.All(choice.Step.Roles.Where(r => r.Nick != "Шестой"), r => Assert.Equal(TeamRoleKind.Done, r.Kind));
    }

    // Прикидка показала «сдать» и «Шестой сделал»: у него взято, а шага не было. Взято без шага — не сделал, без него не сдают
    [Fact]
    public void Queue_TakenWithoutStep_NoTurnInWithoutHim()
    {
        var five = Five(n => M(n, [Q(TurnIn, 1, row: 0)], journal: [1]));

        var choice = TeamPlanner.Choose([.. five, M("Шестой", journal: [1])], queued: true);

        Assert.Null(choice.Step);
        Assert.Equal("«1»: отложено у всей группы — Шестой: взято, а шага нет", Assert.Single(choice.Blocked).Why);
    }

    // Развилка без выбора у одного: ветку другого группа не делает — строка отложена у всех с заметкой, чей выбор ждём
    [Fact]
    public void Queue_ForkNotChosen_RowWaitsForPlayer()
    {
        var alpha = M("Альфа", [Q(Do, 102, row: 0, link: 1)], journal: [102]);
        var beta = M("Бета") with { Choices = new Dictionary<int, string> { [0] = "ждёт выбора игрока: Бета — «102» или «103»" } };

        var choice = TeamPlanner.Choose([alpha, beta, M("Гамма", [Q(Take, 9, row: 1)])], queued: true);

        Assert.Equal(9, choice.Step!.Step.Quest);
        Assert.Equal("ждёт выбора игрока: Бета — «102» или «103»", Assert.Single(choice.Blocked).Why);
    }

    // Культивация (14), а ступень у него не ниже нужной (выше или другая ветка, бот это знает — Never): никогда, он помогает
    [Fact]
    public void Queue_Cultivation_HigherOrOtherBranch_Helps()
    {
        var choice = TeamPlanner.Choose([M("Альфа", [Q(Take, 1, row: 0)]), M("Бета", refused: [(1, 14)]) with { Never = [1] }], queued: true);

        Assert.Equal(1, choice.Step!.Step.Quest);
        Assert.Empty(choice.Blocked);
    }
}
