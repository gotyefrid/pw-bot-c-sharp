using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Brain.Quests;
using Notes.Core.Brain.Team;
using Notes.Core.Logging;
using Notes.Core.World;

namespace Notes.Core.Brain;

// Круг обменов (ItemChain, «Гео») — одна строка очереди. Планировщик заданий его не видит: какой том выпадет, заранее неизвестно, а где
// мы, говорит сумка заданий. В группе — один шаг на весь круг (TeamStep.Apart): начинают и сдают награду вместе, а по томам каждый ходит
// сам; не вышло у одного — он выбывает (Circle.Out), остальных не держит
public sealed partial class QuestBehavior
{
    // Строка круга на этом ходу. Due — можно делать; At — где мы (null — сумка не прочитана: стоим)
    private sealed record CircleRun(PreparedQuest Quest, QuestQueueRow Row, int Rank, ItemChainAt? At, bool Due)
    {
        public ItemChain Chain => Quest.Chain!;
        // Ждём 30 с, не пропал ли предмет только из-за перезахода; игра ещё не посчитала сдачу награды
        public string? Wait { get; init; }
        // Награда на выбор не выбрана
        public string? Ask { get; init; }
    }

    private CircleRun? _circle;
    // Где были на прошлом ходу и с каких пор; с каких пор сумка пуста, хотя предмет был
    private ItemChainAt? _circleAt;
    private DateTime _circleSince;
    private DateTime? _circleEmpty;
    // Сколько наград сдано в этот запуск
    private int _circleRound;
    // Группа: неудачи подряд на одном предмете, пауза после неудачи и почему выбыл
    private int _circleTries;
    private (string Why, DateTime Until)? _circlePause;
    private string? _circleOut;
    // Ответ игры «можно взять»: спрашиваем не чаще раза в секунду; с каких пор — «сегодня нельзя»
    private (int Quest, DateTime At, uint? Code) _circleCheck;
    private DateTime? _circleNot;
    // На этом ходу дело круга — моё: что делаю, видно на странице
    private bool _circleActs;
    // Почему круг в группе не мой: помогаю или выбыл — клетка на странице
    private (string Kind, string Text, string Why)? _circleAside;

    // Предмет был, а сумка заданий пуста: столько не верим (перезаход читает её не сразу); знак выдан, а его нет — столько же
    private static readonly TimeSpan CircleGone = TimeSpan.FromSeconds(30);

    private ItemChain? ChainOf(int id) => PreparedOf(id)?.Chain;

    // Строка круга на этом ходу: где мы, что мешает, пора ли закрыть. false — строка закрыта
    private bool CircleTick(BrainContext c, QuestQueue queue, QuestQueueRow row, int rank, PreparedQuest quest, string group, bool unread,
        Dictionary<int, string> notes, HashSet<int> held, Dictionary<int, string> choices)
    {
        var (w, chain) = (c.World, quest.Chain!);
        var at = unread ? null : chain.At(w.QuestItems, w.Quests, w.Host.Level);
        if (at is { Item: 0, Taken: false } && _circleAt is { } was && (was.Item != 0 || was.Taken) && c.Now - (_circleEmpty ??= c.Now) < CircleGone)
            at = null;
        else if (at is not null)
            _circleEmpty = null;
        if (at is not null && at != _circleAt)
        {
            if (_circleAt is { Stage: ItemChainStage.Final } && at.Stage == ItemChainStage.Start && at.Item != 0)
                _circleRound++;
            (_circleAt, _circleSince, _circleTries, _circlePause, _circleOut, _circleNot) = (at, c.Now, 0, null, null, null);
            queue.Passed(w.Host.Name, at.Tome);
            // Неудачи считаем на одном предмете
            if (group.Length == 0)
                queue.Unstick(quest.Common);
        }

        // Строку держу, даже если выбыл: группа её без меня не закроет
        void Run(bool due, string? note = null, string? wait = null)
        {
            _circle = new CircleRun(quest, row, rank, at, due) { Wait = wait };
            if (note is not null)
                notes[row.Id] = note;
            if (group.Length > 0)
                held.Add(row.Id);
        }

        if (at is null)
        {
            Run(true, wait: "читаю сумку заданий");
            return true;
        }
        if (queue.IsStuck(quest.Common, c.Now))
        {
            Run(false, group.Length == 0 && queue.Stuck.TryGetValue(quest.Common, out var stuck) ? $"застряло: {stuck.Why}" : null);
            return true;
        }
        if (_circleOut is { } gone)
        {
            Run(false, $"{w.Host.Name}: {gone} — остальные доделают без него");
            _circleAside = ("stuck", "не может", gone);
            // Делать больше некому — «Повторить» у всех; ждущий выбора награды ещё доделает
            if (GroupCircles(c, group).Count == 0 && !GroupChooses(c, group))
                Stuck(c, quest.Common, gone, forever: true, queue: queue, group: group);
            return true;
        }

        // Выше последнего уровня награды нет — и начатый круг ни к чему
        uint? code = at.Taken ? null : w.Host.Level < chain.MinLevel ? 7u : w.Host.Level > chain.MaxLevel ? 8u : CircleCode(c, at);
        if (code == 7)
        {
            // Мал уровень — подрастёт; в группе помогает
            _circleAside = ("help", "мал уровень", $"мал уровень: нужен {chain.MinLevel} — помогает");
            if (!Mates(c, group, row.Id))
                notes[row.Id] = group.Length == 0 ? $"{QuestRefusals.Text(7)}: нужен {chain.MinLevel}" : "никому в группе не по уровню";
            return true;
        }
        if (code is { } no and not (0 or 3))
        {
            // Знак выдают один раз: сдан, а его нет — ждём, вдруг сумка ещё не вся
            if (at.Item == 0 && no == 6)
            {
                Run(true, wait: "ищу знак в сумке заданий");
                if (c.Now - _circleSince >= CircleGone)
                    CircleFail(c, "знак пропал из сумки заданий, а второй раз его не дают", forever: true);
                return true;
            }
            if (QuestRefusals.NotToday(no))
            {
                if (c.Now - (_circleNot ??= c.Now) < NotTodaySure)
                {
                    Run(true, wait: "смотрю, даст ли игра следующий круг");
                    return true;
                }
                // Сегодня прошёл или перерос — помогаю; не держит никто — строка сделана
                var why = no == 21 ? "сегодня уже пройдено" : no == 8 ? $"уровень выше {chain.MaxLevel} — награды уже нет" : QuestRefusals.Text(no);
                _circleAside = ("help", no == 21 ? "сегодня уже прошёл" : no == 8 ? "перерос" : "не дают", $"{why} — помогает");
                if (Mates(c, group, row.Id))
                    return true;
                queue.Complete(row, done: group.Length > 0 || _circleRound > 0);
                if (group.Length == 0 && _circleRound == 0)
                    _closed.Add($"{LinkTitle(quest.Common)} — {why}");
                c.Log.Info($"Очередь: {LinkTitle(quest.Common)} — {why}, строку закрываю");
                return false;
            }
            // Журнал полон, нет места… — попробуем позже
            Run(true);
            if (_circlePause is null)
                CircleFail(c, QuestRefusals.Text(no) ?? $"код {no}");
            return true;
        }
        _circleNot = null;

        // Награду сдал — игра отвечает по-старому ещё миг: не бежим за следующим кругом сразу
        if (_circleRound > 0 && at.Quest == chain.Open && c.Now - _circleSince < NotTodaySure)
        {
            Run(true, wait: "смотрю, даст ли игра следующий круг");
            return true;
        }
        if (at.Stage == ItemChainStage.Final && chain.RewardPick(w.Host.Name, w.Host.Level, queue.State.Picks, Card) is { Id: 0 } pick)
        {
            var ask = $"{TeamPlanner.ForkWait}: {(group.Length > 0 ? $"{w.Host.Name} — " : "")}награда — {string.Join(" или ", pick.Options.Select(i => ItemTitle((uint)i)))}";
            // Группа: пока кто-то ещё в пути или сдаёт, жду здесь же; остались только такие, как я, — строка ждёт игрока, группа идёт дальше
            var last = GroupCircles(c, group).Count == 0 && !GroupUnknown(c, group);
            Run(!last, ask);
            _circle = _circle! with { Ask = ask };
            if (last && group.Length > 0)
                choices[rank] = ask;
            return true;
        }
        Run(true);
        return true;
    }

    private string ItemTitle(uint tid) => _guide.ItemName?.Invoke(tid) ?? $"предмет {tid}";

    private uint? CircleCode(BrainContext c, ItemChainAt at)
    {
        if (at.Taken || at.Stage == ItemChainStage.Tomes)
            return null;
        if (_circleCheck.Quest != at.Quest || c.Now - _circleCheck.At >= Replan)
            _circleCheck = (at.Quest, c.Now, c.Executor.Control.Calls.QuestChecks([at.Quest]) is { Ok: true, Values: { Count: 1 } codes } ? codes[0] : null);
        return _circleCheck.Code;
    }

    // Кто ещё из группы делает круг — и вылетевший (по последним фактам): его ждут, пока ждёт группа
    private List<(string Nick, ItemChainStage Stage, int Round)> GroupCircles(BrainContext c, string group)
        => group.Length == 0 || _team is null || _groups is null ? []
            : _groups.Members(group).Where(m => !string.Equals(m.Nick, c.World.Host.Name, StringComparison.OrdinalIgnoreCase))
                .Select(m => (m.Nick, Circle: _team.Last(m.Nick)?.Circle)).Where(m => m.Circle is not null)
                .Select(m => (m.Nick, m.Circle!.Value.Stage, m.Circle.Value.Round)).ToList();

    // О ком-то ещё не знаем, делает ли он круг: только запустились или вылетел со своей строкой
    private bool GroupUnknown(BrainContext c, string group)
        => _team is not null && _groups?.Members(group).Any(m => _team.Of([m.Nick], c.Now).Count == 0 && _team.Last(m.Nick) is not { Rows.Count: 0 }
            && !string.Equals(m.Nick, c.World.Host.Name, StringComparison.OrdinalIgnoreCase)) == true;

    // Кто-то ещё с наградой на руках ждёт выбора игрока: его круг — не в счёт (Circle — null), а строка — его
    private bool GroupChooses(BrainContext c, string group)
        => _groups?.Members(group).Any(m => !string.Equals(m.Nick, c.World.Host.Name, StringComparison.OrdinalIgnoreCase)
            && _team?.Last(m.Nick) is { } f && (f.Choices.Count > 0 || f.Steps.Any(s => s.Apart))) == true;

    // Мой шаг круга — на табло: он один и тот же у всех, кто его делает
    private QuestFacts CircleFacts(QuestFacts facts)
    {
        if (_circle is not { Due: true } run)
            return facts;
        // Сумка ещё не прочитана — он не «готов» и не «помогает»: ждём, как начинающего
        var at = run.At ?? _circleAt ?? new ItemChainAt(ItemChainStage.Start, run.Chain.Open, 0, 0);
        var card = Card(run.Chain.Open);
        var step = new TeamStep(QuestStepKind.Take, run.Quest.Common, LinkTitle(run.Quest.Common), run.Quest.Common, null, false)
            { Apart = true, Queue = run.Rank, Npc = card?.Quest.GiverNpc ?? 0, Progress = CircleText(run.Chain, at) };
        return facts with { Steps = [step, .. facts.Steps], Circle = run.Ask is null ? (at.Stage, _circleRound) : null };
    }

    private static string CircleText(ItemChain chain, ItemChainAt at) => at.Stage switch
    {
        ItemChainStage.Tomes => $"том {at.Tome}",
        ItemChainStage.Final => "награда",
        _ => "начало круга",
    };

    // Места NPC — одни на всех только в начале и у награды. Награда — у того места, что ближе к последнему тому. shortcut: по прямой, а не
    // по времени пути всех; станет мешать — выбирать, когда собрались
    private TeamTask CirclePlaces(BrainContext c, TeamTask task)
    {
        if (_guide.Prepared.FirstOrDefault(q => q.Common == task.Step.Root)?.Chain is not { } chain || task.Step.Npc == 0)
            return task;
        IReadOnlyList<Position> Spots(int quest) => Card(quest)?.Quest.GiverNpc is { } npc and not 0 && Places(c, [npc]) is { Map: null, Points: var all }
            ? all.Where(p => !task.SpotOf(npc).Missed.ContainsKey(p)).ToList() : [];
        var (npc, home) = (task.Step.Npc, Spots(chain.Open));
        var starting = _mates.Append(_facts!).Any(m => m.Circle?.Stage == ItemChainStage.Start);
        if (starting && task.SpotOf(npc).At is null)
            TeamSpotOf(c, ref task, npc, task.Step.What);
        else if (!starting && home.Count > 0 && Spots(chain.TomeQuest(chain.Count)) is { Count: > 0 } last)
            task = _team!.Move(task, npc, Nearest(home, last[0]));
        if (starting && Card(chain.Swap.Quest)?.Quest.GiverNpc is { } second and not 0 && Spots(chain.Swap.Quest) is { Count: > 0 } near)
            task = _team!.Move(task, second, Nearest(near, task.At));
        return task;
    }

    // Круг раньше шага плана: того нет, его сейчас не сделать или его строка ниже. Идёт лимит времени или сдаём готовое — сначала это
    private bool CircleFirst(BrainContext c, QuestPlanStep? step)
        => _circle is { Due: true } run && !_groupHolds
           && (step is null || !CanDo(c, step)
               || !_flushing && !(Taken(c, step.Quest) && (step.Quest.TimeLimit > 0 || step.Quest.TimeLimitInside > 0)) && (QueueRank(c, step.Quest) ?? int.MaxValue) > run.Rank);

    // Ход круга: своё звено или ожидание остальных. task — шаг группы (null — один)
    private bool Circle(BrainContext c, TeamTask? task)
    {
        // Ждали зачёта на месте другого задания — круг важнее: иначе ремонт, банк и учёба считали бы нас занятыми
        (_hunting, _circleActs, _zoneWait) = (false, true, null);
        var group = GroupKey(c);
        var mates = GroupCircles(c, group);
        if (_circle is not { Due: true } run)
            return Beside(_circleOut is { } why ? $"я выбыл: {why}" : "помогаю");
        var (chain, name) = (run.Chain, LinkTitle(run.Quest.Common));
        if (run.At is not { } at || run.Wait is not null)
            return Stand($"{name}: {run.Wait}");
        if (_circlePause is { } pause)
        {
            if (c.Now < pause.Until)
                return Stand($"{name}: {CircleText(chain, at)} — {pause.Why}, снова в {pause.Until.ToLocalTime():HH:mm}");
            _circlePause = null;
        }
        if (!ItemChain.Go(at, _circleRound, mates.Select(m => (m.Stage, m.Round))))
            return Beside(at.Stage == ItemChainStage.Final ? "жду на финале" : "жду, пока все начнут круг");
        if (run.Ask is { } ask)
        {
            if (_queueRun!.Queue.TakeChoiceNotice(c.Now))
                c.Alarm($"quest-choice-{ask}", $"{(group.Length == 0 ? "" : $"Группа {group}: ")}{name}: {ask} — выберите на странице заданий");
            return Beside(ask);
        }

        var card = Card(at.Quest);
        if (at.Taken)
        {
            var quest = c.World.Quests!.First(q => q.Id == at.Quest);
            // Выданное и тут же засчитанное мелькает в журнале — сдавать нечего
            return quest.AwardNpc == 0 ? Stand($"{name}: жду, пока игра засчитает награду")
                : Room(c, quest) ?? Go(quest.AwardNpc, quest.Id, accept: false, $"{name}: сдать награду");
        }
        if (card is null)
            return Stand($"{name}: игра ещё грузит задания");
        if (at.Stage == ItemChainStage.Final && Room(c, card.Quest) is { } busy)
            return busy;
        var what = at.Stage == ItemChainStage.Tomes ? $"{name}: отдать том {at.Tome}" : at.Stage == ItemChainStage.Final ? $"{name}: награда" : $"{name}: {LinkTitle(at.Quest)}";
        return Go(card.Quest.GiverNpc, at.Quest, accept: true, what);

        // Место NPC — моё: куда не дошёл я, дойдут другие. Общее (сбор в начале и у награды) — первым, пока сам там не пробовал
        bool Go(uint npc, int quest, bool accept, string what)
        {
            var shared = _task;
            if (shared?.SpotOf(npc).At is { } meet && (_npcSpot is not { } spot || spot.Tid != npc || c.Now - spot.Asked > SpotForget))
            {
                if (_npcSpot?.Tid != npc)
                    _npcMissed.Clear();
                _npcSpot = (npc, meet, c.Now);
            }
            _task = null;
            try
            {
                return Visit(c, npc, quest, accept, what);
            }
            finally
            {
                _task = shared;
            }
        }

        bool Stand(string status)
        {
            DriveWalk.Forget(c);
            Status = status;
            return true;
        }

        // Рядом с группой у места начала или награды: кого ждём — с томами
        bool Beside(string mine)
        {
            var rest = string.Join(", ", _mates.Where(m => m.Circle is not null).Select(m => $"{m.Nick} ({m.Steps.FirstOrDefault(s => s.Apart)?.Progress})"));
            var status = $"группа: {task?.Step.Title ?? "круг"} — {mine}{(rest.Length > 0 ? $": {rest}" : "")}";
            if (task is null)
                return Stand(status);
            var moving = Accompany(c, task);
            Status = status;
            return moving;
        }
    }

    // Обмен не вышел (не дойти, NPC не дал, нет места). Один — строка застряла, как обычная; в группе — моё дело: пауза, а с третьего раза
    // выбываю, и остальные доделывают без меня
    private bool CircleFail(BrainContext c, string why, bool forever = false)
    {
        DriveWalk.Forget(c);
        (_npcDrive, _plan) = (null, null);
        if (_circle is not { } run)
            return true;
        var group = GroupKey(c);
        var text = _circleAt is { } at ? $"{CircleText(run.Chain, at)} — {why}" : why;
        if (group.Length == 0)
        {
            Stuck(c, run.Quest.Common, text, forever: forever, queue: ActiveQueue(c), group: group);
            return true;
        }
        if (!forever && ++_circleTries < QuestQueue.StuckTries)
        {
            _circlePause = (why, c.Now + RetryAfter);
            c.Log.Warning($"Группа {group}: {LinkTitle(run.Quest.Common)}, {text} — попробую снова через {RetryAfter.TotalMinutes:0} мин");
            return true;
        }
        _circleOut = text;
        c.Alarm("quest-circle-out", $"Группа {group}: {c.World.Host.Name} — {LinkTitle(run.Quest.Common)}: {text}. Остальные доделают круг без него");
        return true;
    }

    // «Повторить», новый запуск: неудачи забыть
    private void CircleRetry(DateTime now) => (_circleTries, _circlePause, _circleOut, _circleSince) = (0, null, null, now);

    private void CircleReset()
    {
        (_circle, _circleAt, _circleEmpty, _circleRound, _circleCheck, _circleNot) = (null, null, null, 0, default, null);
        CircleRetry(default);
    }
}
