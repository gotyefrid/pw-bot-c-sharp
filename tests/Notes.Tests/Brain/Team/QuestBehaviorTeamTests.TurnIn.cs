using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Brain;
using Notes.Core.Brain.Team;
using Notes.Core.World;
using Xunit;

namespace Notes.Tests.Brain.Team;

/// <summary>
/// Сдача группой: шестеро с готовыми строками очереди, случайные расстояния, задержки окна NPC и ответа сервера (зерно задано). Каждую
/// строку сдают все, и только потом группа идёт к следующей — что бы игра ни отвечала сдавшему на «можно взять».
/// </summary>
public partial class QuestBehaviorTeamTests
{
    private static readonly string[] Six = ["Альфа", "Бета", "Гамма", "Дельта", "Эпсилон", "Дзета"];

    // Что игра отвечает про сданное задание, через сколько секунд — правильное «уже сдано» (6; null — никогда) и пишет ли его в сданные
    private sealed record Reply(uint Code, double? Later = null, bool Listed = true, double ListDelay = 5);

    // Готовое задание: у него своя сдача (part 0) или подзадание с тем же номером + 1, а само оно — из подзаданий
    private static List<QuestInfo> Ready(int id, uint npc, bool parts)
    {
        var whole = new QuestInfo(id, $"Дело {id}", 0, QuestGoals.Kill, npc, [new QuestTarget(Moth, 1, 1)], []) { GiverNpc = npc };
        return parts ? [whole with { Goal = QuestGoals.Parts, Monsters = [] }, whole with { Id = id + 1, Name = $"Часть {id}", ParentId = id, GiverNpc = 0 }] : [whole];
    }

    private sealed class HandIn(Random random)
    {
        public List<(string Nick, int Quest)> Handed { get; } = [];
        /// <summary>Какие строки сдавала группа — по порядку, без повторов подряд.</summary>
        public List<int> Steps { get; } = [];
        /// <summary>Кому и какое задание NPC не принимает.</summary>
        public HashSet<(string Nick, int Quest)> Refuses { get; } = [];
        /// <summary>Каким по счёту дошедшим (с 0) NPC не принимает задание (номер — в значении); пусто — всем принимает.</summary>
        public Dictionary<int, int> RefusesNth { get; } = [];
        private readonly List<(string Nick, int Quest)> _came = [];
        public bool Refused(string nick, int quest)
        {
            if (!_came.Contains((nick, quest)))
            {
                _came.Add((nick, quest));
                if (RefusesNth.TryGetValue(_came.Count(x => x.Quest == quest) - 1, out var not) && not == quest)
                    Refuses.Add((nick, quest));
            }
            return Refuses.Contains((nick, quest));
        }
        /// <summary>Перед ходом персонажа (номер хода с 0).</summary>
        public Action<int, Member>? Before { get; set; }
        /// <summary>Окно NPC открывается не позже чем через столько секунд после «привет».</summary>
        public double DialogDelay { get; set; } = 2;
        public double Next(double max) => random.NextDouble() * max;
        public string Text => string.Join(", ", Handed.Select(h => $"{h.Nick} {h.Quest}")) + $"\nшаги: {string.Join(" → ", Steps)}";
    }

    // Шестеро у начала пути: строки очереди rows (задание и его NPC) у всех готовы
    private QuestQueue HandInGroup(HandIn run, (int Id, uint Npc)[] rows, bool parts = false, int? frequency = null, bool canRedo = false)
    {
        var infos = rows.SelectMany(r => Ready(r.Id, r.Npc, parts)).ToList();
        _cardOf = id => infos.FirstOrDefault(q => q.Id == id) is { } q ? new QuestCard(q) { Frequency = frequency, CanRedo = canRedo } : null;
        (_walk, _wholeGroup) = (true, true);
        var queue = GroupQueue(rows.Select(r => r.Id).ToArray());
        Group(Six);
        for (var i = 0; i < Six.Length; i++)
        {
            var m = Add(Six[i], (uint)(0x100 * (i + 1)), new Position((float)run.Next(200) - 30, 0, (float)run.Next(60)));
            m.World.Quests = infos.ToList();
            m.World.QuestsDone = [];
            m.World.NpcDialogOpen = false;
            m.World.Npcs.Add(new NpcInfo(0x80103F92, 0x80103F92, NpcKind.Npc, NpcState.Standing, 0, new Position(120, 0, 0), "Хранитель", 0) { Tid = (int)Keeper });
            _groups.Report(Six[i], true);
        }
        return queue;
    }

    // Игра для группы: перс идёт 8 м/с, окно NPC открывается через 0–2 с после «привет», сдачу сервер принимает через 0–1,6 с
    private void Play(HandIn run, Reply reply, Func<bool> until, int rounds = 1200)
    {
        const double tick = 0.25;
        var seen = _members.ToDictionary(m => m, m => m.Actions.Calls.Count);
        var events = new List<(DateTime At, Action Do)>();
        for (var round = 0; round < rounds && !until(); round++)
            foreach (var m in _members)
            {
                var w = m.World;
                w.Wait(tick);
                foreach (var due in events.Where(e => e.At <= w.Time).ToList())
                {
                    events.Remove(due);
                    due.Do();
                }
                if (_drivers[w.Name] is { State: { Done: false, Goal: { } goal } } driver)
                {
                    var left = goal.HorizontalDistanceTo(w.Position);
                    var part = left <= 2 ? 1 : Math.Min(1, 8 * tick / left);
                    w.Position = new Position((float)(w.Position.X + (goal.X - w.Position.X) * part), 0, (float)(w.Position.Y + (goal.Y - w.Position.Y) * part));
                    if (part >= 1)
                        driver.Finish(Core.Travel.DriveStatus.Arrived);
                }
                run.Before?.Invoke(round, m);
                m.Brain.Tick(w.Snapshot());
                foreach (var call in m.Actions.Calls.Skip(seen[m]).ToList())
                    if (call == "npc-hello")
                        events.Add((w.Time.AddSeconds(run.Next(run.DialogDelay)), () => w.NpcDialogOpen = true));
                    else if (call == "npc-back")
                        w.NpcDialogOpen = false;
                    else if (call.StartsWith("return-task ") && int.Parse(call.Split(' ')[1]) is var id && !run.Refused(w.Name, id))
                        events.Add((w.Time.AddSeconds(run.Next(1.6)), () => Accept(run, reply, m, id, events)));
                    else if (call.StartsWith("accept-task ") && int.Parse(call.Split(' ')[1]) is var take
                             && !(m.Actions.QuestCheckAnswers.TryGetValue(take, out var code) && code != 0) && w.Quests!.All(q => q.Id != take))
                        w.Quests = [.. w.Quests!, _cardOf!(take)!.Quest];
                seen[m] = m.Actions.Calls.Count;
                if (_team.Current("1") is { Step: { Kind: QuestStepKind.TurnIn } step } && run.Steps.LastOrDefault() != step.Quest)
                    run.Steps.Add(step.Quest);
            }
    }

    // Сервер принял сдачу: подзадание уходит вместе с самим заданием
    private static void Accept(HandIn run, Reply reply, Member m, int id, List<(DateTime At, Action Do)> events)
    {
        var w = m.World;
        if (w.Quests!.FirstOrDefault(q => q.Id == id) is not { } quest)
            return;
        var top = quest.ParentId == 0 ? id : quest.ParentId;
        run.Handed.Add((w.Name, id));
        w.Quests = w.Quests!.Where(q => q.Id != id && q.Id != top).ToList();
        m.Actions.QuestCheckAnswers[top] = reply.Code;
        if (reply.Later is { } later)
            events.Add((w.Time.AddSeconds(run.Next(later)), () => m.Actions.QuestCheckAnswers[top] = 6));
        if (reply.Listed)
            events.Add((w.Time.AddSeconds(run.Next(reply.ListDelay)), () => w.QuestsDone = [.. w.QuestsDone!, new QuestDone(top, false)]));
    }

    private string Story(HandIn run) => run.Text + "\n" + string.Join("\n", _members.SelectMany(m => m.Log.Select(e => (e.Time, Text: $"{e.Time:mm:ss.fff} {m.World.Name} {e.Message}")))
        .Where(l => l.Text.Contains("Группа") || l.Text.Contains("Сдал") || l.Text.Contains("Очередь") || l.Text.Contains("NPC не")).OrderBy(l => l.Time).Select(l => l.Text));

    // Каждую строку сдали все шестеро подряд, группа не возвращалась; взять сданное снова никто не просил
    private void AssertTogether(HandIn run, params int[] order)
    {
        Assert.True(run.Handed.Select(h => h.Quest).SequenceEqual(order.SelectMany(q => Enumerable.Repeat(q, Six.Length))) && run.Steps.SequenceEqual(order), Story(run));
        Assert.DoesNotContain(_members.SelectMany(m => m.Actions.Calls), c => c.StartsWith("accept-task"));
        Assert.DoesNotContain(_members.SelectMany(m => m.Log), e => e.Message.Contains("застряло"));
    }

    public static TheoryData<string, int> Replies()
    {
        var data = new TheoryData<string, int>();
        foreach (var kind in new[] { "6", "0 с задержкой", "5 с задержкой", "21 с задержкой", "23 с задержкой", "21 навсегда", "дневной", "повторяемый" })
            for (var seed = 1; seed <= 4; seed++)
                data.Add(kind, seed);
        return data;
    }

    [Theory]
    [MemberData(nameof(Replies))]
    public void Queue_Group_TurnIn_AnyReply_EveryRowByAll(string kind, int seed)
    {
        var run = new HandIn(new Random(seed));
        var queue = HandInGroup(run, [(1300, Elder), (1310, Keeper), (1320, Elder)], frequency: kind == "дневной" ? 1 : null, canRedo: kind == "повторяемый");
        Play(run, kind switch
        {
            "6" => new Reply(6),
            "21 навсегда" => new Reply(21),
            "дневной" => new Reply(21, Listed: false),
            "повторяемый" => new Reply(0, Listed: false),
            _ => new Reply(uint.Parse(kind.Split(' ')[0]), Later: 3),
        }, () => queue.State.Rows.Count == 0 || _team.Stopped("1") is not null);

        AssertTogether(run, 1300, 1320, 1310);
        Assert.Empty(queue.State.Rows);
    }

    // Сданное снова в журнале (сдача показалась) — отметка снята: он сдаёт ещё раз, строка до того не закрывается
    [Fact]
    public void Queue_Group_TurnIn_BackInJournal_HandsAgain()
    {
        var run = new HandIn(new Random(1));
        var queue = HandInGroup(run, [(1300, Elder)]);
        var back = false;
        run.Before = (_, m) =>
        {
            if (back || m.World.Name != "Бета" || !m.Log.Any(e => e.Message == "Сдал задание 1300"))
                return;
            back = true;
            m.World.Quests = Ready(1300, Elder, parts: false);
        };
        Play(run, new Reply(21, Listed: false), () => queue.State.Rows.Count == 0);

        Assert.True(back);
        Assert.Equal(2, run.Handed.Count(h => h.Nick == "Бета"));
        Assert.Equal(7, run.Handed.Count);
        Assert.Empty(queue.State.Rows);
    }

    // Журнал во время сдачи прочитан пустым (клиент перезаходит) — это не сдача: строки остаются
    [Fact]
    public void Queue_Group_TurnIn_BlankJournal_NotHanded()
    {
        var run = new HandIn(new Random(1));
        var queue = HandInGroup(run, [(1300, Elder), (1310, Keeper)]);
        foreach (var nick in Six)
            run.Refuses.Add((nick, 1300));
        var blank = new HashSet<string>();
        run.Before = (_, m) =>
        {
            if (m.World.Quests is { Count: > 0 } && m.Actions.Calls.LastOrDefault() == "return-task 1300" && blank.Add(m.World.Name))
                m.World.Quests = [];
            else if (m.World.Quests is { Count: 0 })
                m.World.Quests = [.. Ready(1300, Elder, parts: false), .. Ready(1310, Keeper, parts: false)];
        };
        Play(run, new Reply(6), () => blank.Count == Six.Length, 400);

        Assert.Equal(Six.Length, blank.Count);
        Assert.Equal(2, queue.State.Rows.Count);
        Assert.Empty(run.Handed);
    }

    // Цепочка: сданное видно в списке сданных позже, до того игра не даёт следующее звено (15) — потом его спрашивают снова и берут все
    [Fact]
    public void Queue_Group_TurnIn_DoneListLate_NextLinkTaken()
    {
        _chains = new QuestChains([new QuestLink(1300, 0, [], 0, []), new QuestLink(1310, 0, [1300], 0, [])]);
        var run = new HandIn(new Random(1));
        var queue = HandInGroup(run, [(1300, Elder), (1310, Keeper)]);
        queue.Clear();
        queue.Add(1300, chain: true, QuestQueue.LinksOf(_chains, null, new HashSet<int>()), n => $"задание {n}");
        foreach (var m in _members)
        {
            m.World.Quests = Ready(1300, Elder, parts: false);
            m.Actions.QuestCheckAnswers[1310] = 15;
        }
        run.Before = (_, m) =>
        {
            if (m.World.QuestsDone!.Count > 0)
                m.Actions.QuestCheckAnswers[1310] = 0;
        };
        Play(run, new Reply(6), () => _members.All(m => m.Actions.Calls.Contains("accept-task 1310")), 400);

        Assert.All(_members, m => Assert.Contains("accept-task 1310", m.Actions.Calls));
    }

    // Подзадания: у одного на ход (и на 2 с) в журнале есть само задание, но нет подзадания — группа не уходит к другой строке
    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 8)]
    [InlineData(3, 1)]
    [InlineData(4, 8)]
    public void Queue_Group_TurnIn_PartMissingForMoment_NoTurnAround(int seed, int rounds)
    {
        var run = new HandIn(new Random(seed));
        var queue = HandInGroup(run, [(1300, Elder), (1310, Keeper)], parts: true);
        QuestInfo? part = null;
        var from = -1;
        run.Before = (round, m) =>
        {
            if (m.World.Name != "Дзета")
                return;
            if (from < 0 && _team.Current("1") is not null && m.World.Quests!.FirstOrDefault(q => q.Id == 1301) is { } has)
            {
                (from, part) = (round, has);
                m.World.Quests = m.World.Quests!.Where(q => q.Id != 1301).ToList();
            }
            else if (part is not null && round >= from + rounds)
            {
                m.World.Quests = [.. m.World.Quests!, part];
                part = null;
            }
        };
        Play(run, new Reply(6), () => queue.State.Rows.Count == 0);

        AssertTogether(run, 1301, 1311);
    }

    // Три готовые строки, 1 и 3 у одного NPC: сдали первую — там же третью, потом вторую. Первую бот закрывает, пока сдают третью, — это
    // не правка игрока, группа не разделяется
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    public void Queue_Group_TurnIn_ThreeRows_TwoAtSameNpc(int seed)
    {
        var run = new HandIn(new Random(seed)) { DialogDelay = 3.9 };
        var queue = HandInGroup(run, [(1300, Elder), (1310, Keeper), (1320, Elder)]);
        Play(run, new Reply(6), () => queue.State.Rows.Count == 0);

        AssertTogether(run, 1300, 1320, 1310);
    }

    // Порядок поменял игрок посреди сдачи — группа сразу идёт к новой верхней, потом досдаёт первую
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void Queue_Group_TurnIn_PlayerReorders_GoesToNewTopAtOnce(int seed)
    {
        var run = new HandIn(new Random(seed));
        var queue = HandInGroup(run, [(1300, Elder), (1310, Keeper)]);
        DateTime? moved = null;
        TimeSpan? turned = null;
        run.Before = (_, m) =>
        {
            if (moved is null && run.Handed.Count > 0)
            {
                moved = m.World.Time;
                queue.First(1310, r => [r.Id], n => $"задание {n}");
            }
            if (moved is { } at && turned is null && _team.Current("1")?.Step.Quest == 1310)
                turned = m.World.Time - at;
        };
        Play(run, new Reply(6), () => queue.State.Rows.Count == 0);

        Assert.True(turned <= TimeSpan.FromSeconds(1), $"{turned}\n{Story(run)}");
        Assert.True(run.Steps.SequenceEqual([1300, 1310, 1300]), Story(run));
        Assert.Equal(12, run.Handed.Count);
    }

    // NPC не принял сдачу у одного (первого, среднего, последнего дошедшего): остальные досдают, потом все вместе — ко второй строке; первая
    // остаётся с причиной, через 5 мин группа возвращается и он сдаёт
    [Theory]
    [InlineData(0, false)]
    [InlineData(2, false)]
    [InlineData(5, false)]
    [InlineData(0, true)]
    [InlineData(5, true)]
    public void Queue_Group_TurnIn_RefusedToOne_OthersHand_ThenBack(int nth, bool parts)
    {
        var run = new HandIn(new Random(nth + 1));
        var queue = HandInGroup(run, [(1300, Elder), (1310, Keeper)], parts);
        var part = parts ? 1 : 0;
        run.RefusesNth[nth] = 1300 + part;
        // Первый — у самого NPC, остальные идут долго: ему успеют отказать три раза, пока они в пути
        for (var i = 1; i < Six.Length; i++)
            _members[i].World.Position = new Position(200 + 60 * i, 0, 0);
        _members[0].World.Position = new Position(-28, 0, 0);
        Play(run, new Reply(6), () => queue.State.Rows.Count == 1, 800);

        var (who, _) = Assert.Single(run.Refuses);
        Assert.True(run.Steps.SequenceEqual([1300 + part, 1310 + part]), Story(run));
        Assert.Equal(Enumerable.Repeat(1300 + part, 5).Concat(Enumerable.Repeat(1310 + part, 6)), run.Handed.Select(h => h.Quest));
        Assert.Equal([1300], queue.State.Rows.Select(r => r.Id));
        Assert.Contains($"у {who}: NPC не принимает сдачу", queue.Stuck[1300].Why);
        Assert.Equal(1, queue.Stuck[1300].Tries);

        run.Refuses.Clear();
        Play(run, new Reply(6), () => queue.State.Rows.Count == 0, 1600);
        Assert.Equal((who, 1300 + part), run.Handed.Last());
        Assert.Equal(12, run.Handed.Count);
        Assert.Empty(queue.State.Rows);
    }

    // Одному отказали, а игрок тут же увёл группу к другой строке: брошенная сдача не зависает — застряла на 5 мин, потом сдают все
    [Fact]
    public void Queue_Group_TurnIn_RefusedToOne_PlayerReorders_ComesBack()
    {
        var run = new HandIn(new Random(1));
        var queue = HandInGroup(run, [(1300, Elder), (1310, Keeper)]);
        run.RefusesNth[0] = 1300;
        for (var i = 1; i < Six.Length; i++)
            _members[i].World.Position = new Position(200 + 60 * i, 0, 0);
        _members[0].World.Position = new Position(-28, 0, 0);
        var moved = false;
        run.Before = (_, m) =>
        {
            if (moved || !m.Log.Any(e => e.Message.Contains("остальные досдают")))
                return;
            moved = true;
            queue.First(1310, r => [r.Id], n => $"задание {n}");
            run.Refuses.Clear();
        };
        Play(run, new Reply(6), () => queue.State.Rows.Count == 0, 2400);

        Assert.True(run.Steps.SequenceEqual([1300, 1310, 1300]), Story(run));
        Assert.Equal(12, run.Handed.Count);
    }

    // Сумка полна у одного: остальные досдают, строка ждёт его, через 5 мин (место освободил) он сдаёт
    [Fact]
    public void Queue_Group_TurnIn_BagFullAtOne_OthersHand_ThenBack()
    {
        var run = new HandIn(new Random(1));
        var queue = HandInGroup(run, [(1300, Elder), (1310, Keeper)]);
        // Он у самого NPC: полную сумку видит первым, пока остальные идут
        var full = _members[2].World;
        (full.Position, full.BagSlots) = (new Position(-28, 0, 0), 1);
        full.AddPotion(0, 5000, 1);
        run.Before = (_, m) => full.BagSlots = _team.Current("1")?.Step.Quest == 1310 ? 10 : full.BagSlots;
        Play(run, new Reply(6), () => queue.State.Rows.Count == 1, 800);

        Assert.True(run.Steps.SequenceEqual([1300, 1310]), Story(run));
        Assert.Equal(Enumerable.Repeat(1300, 5).Concat(Enumerable.Repeat(1310, 6)), run.Handed.Select(h => h.Quest));
        Assert.DoesNotContain(run.Handed, h => h == ("Гамма", 1300));
        Assert.Equal([1300], queue.State.Rows.Select(r => r.Id));

        Play(run, new Reply(6), () => queue.State.Rows.Count == 0, 1600);
        Assert.Equal(("Гамма", 1300), run.Handed.Last());
        Assert.Empty(queue.State.Rows);
    }

    // NPC не принял ни у кого — строка отложена у всех (один раз, а не по разу на участника), группа сдаёт вторую; не примет и потом —
    // после третьего раза не ждём вечно: стоп с причиной
    [Fact]
    public void Queue_Group_TurnIn_RefusedToAll_RowStuck_GroupGoesOn_ThenStops()
    {
        var run = new HandIn(new Random(1));
        var queue = HandInGroup(run, [(1300, Elder), (1310, Keeper)]);
        foreach (var nick in Six)
            run.Refuses.Add((nick, 1300));
        Play(run, new Reply(6), () => queue.State.Rows.Count == 1, 800);

        Assert.True(run.Steps.SequenceEqual([1300, 1310]), Story(run));
        Assert.All(run.Handed, h => Assert.Equal(1310, h.Quest));
        Assert.Equal(1, queue.Stuck[1300].Tries);

        Play(run, new Reply(6), () => _team.Stopped("1") is not null, 4000);
        Assert.Contains("NPC не принимает сдачу", _team.Stopped("1"));
        Assert.Equal([1300], queue.State.Rows.Select(r => r.Id));
        Assert.Equal((QuestQueue.StuckTries, null), (queue.Stuck[1300].Tries, queue.Stuck[1300].Until));
    }

    // Строка 1 — цепочка 1300 → 1310, строка 2 — готовое 1400 у другого NPC; у всех готовы 1300 и 1400, 1310 игра пока не даёт (code)
    private QuestQueue ChainAndSecondRow(HandIn run, uint code)
    {
        _chains = new QuestChains([new QuestLink(1300, 0, [], 0, []), new QuestLink(1310, 0, [1300], 0, []), new QuestLink(1400, 0, [], 0, [])]);
        var queue = HandInGroup(run, [(1300, Elder), (1310, Elder), (1400, Keeper)]);
        queue.Clear();
        queue.Add(1300, chain: true, QuestQueue.LinksOf(_chains, null, new HashSet<int>()), n => $"задание {n}");
        queue.Add(1400, chain: false, r => [r.Id], n => $"задание {n}");
        foreach (var m in _members)
        {
            m.World.Quests = m.World.Quests!.Where(q => q.Id != 1310).ToList();
            m.Actions.QuestCheckAnswers[1310] = code;
        }
        return queue;
    }

    public static TheoryData<bool, double, int> NextLinkDelays()
    {
        var data = new TheoryData<bool, double, int>();
        foreach (var given in new[] { false, true })
            foreach (var delay in new[] { 0.6, 2.5, 5 })
                for (var seed = 1; seed <= 4; seed++)
                    data.Add(given, delay, seed);
        return data;
    }

    // Сдали звено, а следующее игра даёт (или выдаёт сама) не сразу, у каждого по-своему: группа ждёт его у NPC, а не уходит к строке 2
    [Theory]
    [MemberData(nameof(NextLinkDelays))]
    public void Queue_Group_TurnIn_NextLinkLate_ChainFirst(bool given, double delay, int seed)
    {
        var run = new HandIn(new Random(seed));
        var queue = ChainAndSecondRow(run, code: 15);
        var gave = new HashSet<string>();
        run.Before = (_, m) =>
        {
            if (m.World.QuestsDone!.All(d => d.Id != 1300) || !gave.Add(m.World.Name))
                return;
            if (given)
                m.World.Quests = [.. m.World.Quests!, .. Ready(1310, Elder, parts: false)];
            else
                m.Actions.QuestCheckAnswers[1310] = 0;
        };
        Play(run, new Reply(6, ListDelay: delay), () => queue.State.Rows.Count == 0);

        Assert.True(run.Handed.Select(h => h.Quest).SequenceEqual(new[] { 1300, 1310, 1400 }.SelectMany(q => Enumerable.Repeat(q, 6)))
                    && run.Steps.SequenceEqual([1300, 1310, 1400]), Story(run));
    }

    // Одному про следующее звено игра сразу ответила «никогда» (сдал, перерос, пол, класс) или «уже взято» (в журнале ещё не видно), остальным
    // ещё «не сданы предыдущие»: группа ждёт звено, а не уходит к строке 2; кому не дадут — помогает
    [Theory]
    [MemberData(nameof(OtherAnswers))]
    public void Queue_Group_TurnIn_NextLinkLate_OtherAnswerForOne_ChainFirst(uint code, int seed)
    {
        var run = new HandIn(new Random(seed));
        var queue = ChainAndSecondRow(run, code: 15);
        var one = _members[seed];
        one.Actions.QuestCheckAnswers[1310] = code;
        DateTime? handed = null;
        var gave = new HashSet<string>();
        // Список сданных (а с ним и ответ про звено) обновился у всех через 4 с после последней сдачи
        run.Before = (_, m) =>
        {
            handed ??= run.Handed.Count(h => h.Quest == 1300) == 6 ? m.World.Time : null;
            if (handed is not { } at || m.World.Time < at.AddSeconds(4) || !gave.Add(m.World.Name))
                return;
            m.World.QuestsDone = [.. m.World.QuestsDone!, new QuestDone(1300, false)];
            if (m != one)
                m.Actions.QuestCheckAnswers[1310] = 0;
            else if (code == 3)
                m.World.Quests = [.. m.World.Quests!, .. Ready(1310, Elder, parts: false)];
        };
        Play(run, new Reply(6, Listed: false), () => queue.State.Rows.Count == 0);

        Assert.True(run.Steps.SequenceEqual([1300, 1310, 1400]) && run.Handed.Count(h => h.Quest == 1310) == (code == 3 ? 6 : 5)
                    && run.Handed.Count(h => h.Quest == 1400) == 6, Story(run));
    }

    public static MatrixTheoryData<uint, int> OtherAnswers => new([3, 6, 8, 12, 13], [1, 2, 3, 4]);

    // Следующее звено не дают и потом: «не сданы предыдущие» — ждём 8 с один раз, причина ясна сразу (мал уровень) — не ждём; дальше строка 2
    [Theory]
    [InlineData(15u, 7, 10)]
    [InlineData(7u, 0, 1)]
    public void Queue_Group_TurnIn_NextLinkNever_GoesOnOnce(uint code, double from, double to)
    {
        var run = new HandIn(new Random(1));
        var queue = ChainAndSecondRow(run, code);
        DateTime? handed = null, left = null;
        run.Before = (_, m) =>
        {
            handed ??= run.Handed.Count(h => h.Quest == 1300) == 6 ? m.World.Time : null;
            left ??= _team.Current("1")?.Step.Quest == 1400 ? m.World.Time : null;
        };
        Play(run, new Reply(6), () => _team.Stopped("1") is not null);

        Assert.True(run.Steps.SequenceEqual([1300, 1400]), Story(run));
        Assert.InRange((left!.Value - handed!.Value).TotalSeconds, from, to);
        Assert.Equal(6, run.Handed.Count(h => h.Quest == 1400));
        Assert.Equal([1300], queue.State.Rows.Select(r => r.Id));
        Assert.NotNull(_team.Stopped("1"));
    }
}
