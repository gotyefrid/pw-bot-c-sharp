using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Brain;
using Notes.Core.Brain.Team;
using Notes.Core.World;
using Xunit;

namespace Notes.Tests.Brain.Team;

// Группа и «выполнить одно из»: выбор у каждого свой, взявший раньше не мешает взять остальным
public partial class QuestBehaviorTeamTests
{
    private static QuestInfo Variant(int id) => new(id, $"Вариант {id}", 510, QuestGoals.Kill, Elder, [new QuestTarget(Moth, 10, 0)], []) { GiverNpc = Elder };

    private static QuestInfo OneOf() => new(510, "Одно из", 0, QuestGoals.Parts, 0, [], []) { GiverNpc = Elder, Options = [Variant(511), Variant(512)] };

    private QuestQueue ChoiceQueue()
    {
        _cardOf = id => id == 510 ? new QuestCard(OneOf()) { ByNpc = false, Parts = OneOf().Options } : id is 511 or 512 ? new QuestCard(Variant(id)) { ByNpc = true, Teamwork = true } : null;
        return GroupQueue(510);
    }

    private static void Choose(QuestQueue queue, string nick, int id)
        => queue.Choose(new QuestPick(nick, 510, id) { Part = true, Options = [511, 512] }, n => n.ToString());

    private static void Take(Member m, int id)
    {
        m.World.Quests = [OneOf(), Variant(id)];
        m.Actions.QuestCheckAnswers[510] = 3;
    }

    // Сервер: попросили вариант — он в журнале
    private void Serve(int rounds)
    {
        for (var i = 0; i < rounds; i++)
        {
            Round();
            foreach (var m in _members.Where(m => m.World.Quests!.Count == 0))
                if (m.Actions.Calls.LastOrDefault(c => c.StartsWith("accept-task ")) is { } call)
                    Take(m, int.Parse(call.Substring("accept-task ".Length)));
        }
    }

    private static readonly Position AtElder = new(-28, 0, 0);

    // Альфа выбрал, Бета нет: строка ждёт Бету, никто не берёт; выбрала — берут оба, каждый своё
    [Theory]
    [InlineData(511)]
    [InlineData(512)]
    public void Queue_Group_OneOf_WaitsForEveryonesChoice(int betaPick)
    {
        var queue = ChoiceQueue();
        var alpha = Add("Альфа", 0x100, AtElder, quest: false);
        var beta = Add("Бета", 0x200, AtElder, quest: false);
        Choose(queue, "Альфа", 511);
        Serve(6);

        Assert.Equal("ждёт выбора игрока: Бета — «Вариант 511» или «Вариант 512»", queue.Notes[510]);
        Assert.Empty(queue.Stuck);
        Assert.DoesNotContain(_members, m => m.Actions.Calls.Any(c => c.StartsWith("accept-task")));

        Choose(queue, "Бета", betaPick);
        Serve(40);

        Assert.Contains("accept-task 511", alpha.Actions.Calls);
        Assert.Contains($"accept-task {betaPick}", beta.Actions.Calls);
    }

    // Долго ждём Бету: никто не остановился, сообщение одно, в лог не пишем; выбрала — оба продолжают без «Старт»
    [Fact]
    public void Queue_Group_OneOf_WaitsLongWithoutStopAndGoesOn()
    {
        var queue = ChoiceQueue();
        var alpha = Add("Альфа", 0x100, AtElder, quest: false);
        var beta = Add("Бета", 0x200, AtElder, quest: false);
        Choose(queue, "Альфа", 511);
        Serve(60);
        // Строку сторожа пати не считаем: он пишет о ней и без заданий
        int Lines() => _members.Sum(m => m.Log.Count(e => !e.Message.Contains("в группе больше никого нет")));
        var logged = Lines();
        for (var i = 0; i < 1500; i++)
            Round(1);

        Assert.Null(_team.Stopped("1"));
        Assert.Equal(logged, Lines());
        Assert.Contains("Бета — «Вариант 511» или «Вариант 512» — выберите в строке очереди", TeamPlanner.ChoiceWait(_team.Of(["Альфа", "Бета"], alpha.World.Time)));
        Assert.StartsWith("Группа 1: Очередь: жду вашего выбора на странице заданий — ", Assert.Single(_alerts));
        Assert.Contains("Бета — «Вариант 511» или «Вариант 512»", _alerts[0]);

        Choose(queue, "Бета", 512);
        Serve(40);
        Assert.Contains("accept-task 511", alpha.Actions.Calls);
        Assert.Contains("accept-task 512", beta.Actions.Calls);
    }

    // Альфа взял раньше (сам или бот): Бета берёт сразу, а не после его сдачи, потом охотятся вместе
    [Fact]
    public void Queue_Group_OneOf_OneTookEarlier_OtherTakesAtOnce()
    {
        var queue = ChoiceQueue();
        var alpha = Add("Альфа", 0x100, AtElder, quest: false);
        var beta = Add("Бета", 0x200, AtElder, quest: false);
        Take(alpha, 511);
        Choose(queue, "Бета", 511);
        Serve(24);

        Assert.Contains("accept-task 511", beta.Actions.Calls);
        Assert.Equal(1, beta.Actions.Calls.Count(c => c.StartsWith("accept-task")));
        Assert.DoesNotContain(alpha.Actions.Calls, c => c.StartsWith("accept-task") || c.StartsWith("return-task"));
        Assert.Equal((QuestStepKind.Do, 511), (_team.Current("1")!.Step.Kind, _team.Current("1")!.Step.Quest));
        Assert.False(queue.Notes.ContainsKey(510));
    }

    // Повторяемый вариант без сдачи NPC: у обоих побыл в журнале и пропал — никто не просит второй раз, группа дожидается «сделано»
    [Fact]
    public void Queue_Group_OneOf_RepeatableCollectIsTakenOnce()
    {
        static QuestInfo Pay(int id) => Variant(id) with { Goal = QuestGoals.Collect, AwardNpc = 0, Monsters = [], Items = [new QuestTarget(900, 5, null)] };
        var parent = OneOf() with { Options = [Pay(511), Pay(512)] };
        _cardOf = id => id == 510 ? new QuestCard(parent) { ByNpc = false, CanRedo = true, RecordsDone = false }
            : id is 511 or 512 ? new QuestCard(Pay(id)) { ByNpc = false } : null;
        var queue = GroupQueue(510);
        Add("Альфа", 0x100, AtElder, quest: false);
        Add("Бета", 0x200, AtElder, quest: false);
        Choose(queue, "Альфа", 511);
        Choose(queue, "Бета", 512);
        var seen = new HashSet<Member>();
        for (var i = 0; i < 300 && _team.Stopped("1") is null; i++)
        {
            Round();
            foreach (var m in _members)
                if (m.World.Quests!.Count > 0)
                    m.World.Quests = [];
                else if (!seen.Contains(m) && m.Actions.Calls.LastOrDefault(c => c.StartsWith("accept-task ")) is { } call && seen.Add(m))
                    m.World.Quests = [parent, Pay(int.Parse(call.Substring("accept-task ".Length)))];
        }

        Assert.All(_members, m => Assert.Single(m.Actions.Calls, c => c.StartsWith("accept-task")));
        Assert.Equal((1, 0), (queue.DoneCount, queue.State.Rows.Count));
    }

    // Повторяемое «отдать вещи», которое может провалиться, вещи в сумке: каждый отдаёт один раз — и вариантом «одно из», и одиночным, и
    // когда в журнале его не увидели
    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    public void Queue_Group_GivingThatCanFail_IsAskedOnce(bool option, bool byDeath, bool seen)
    {
        var give = Variant(511) with { ParentId = option ? 510 : 0, Goal = QuestGoals.Collect, AwardNpc = 0, Monsters = [], Items = [new QuestTarget(900, 5, null)], TimeLimit = byDeath ? 0 : 10 };
        var parent = OneOf() with { Options = [give, give with { Id = 512 }] };
        _cardOf = id => id == 510 && option ? new QuestCard(parent) { ByNpc = false, CanRedo = true, RecordsDone = false }
            : id == 511 ? new QuestCard(give) { ByNpc = false, FailOnDeath = byDeath, CanRedo = !option, RecordsDone = option ? null : false } : null;
        var queue = GroupQueue(option ? 510 : 511);
        foreach (var m in new[] { Add("Альфа", 0x100, AtElder, quest: false), Add("Бета", 0x200, AtElder, quest: false) })
        {
            m.World.Bag.Add(new InventoryItem(0, 900, 0, 500, null, null));
            if (option)
                Choose(queue, m.World.Name, 511);
        }
        var asked = new Dictionary<Member, int>();
        for (var i = 0; i < 300 && _team.Stopped("1") is null; i++)
        {
            Round();
            foreach (var m in _members)
            {
                var now = m.Actions.Calls.Count(c => c.StartsWith("accept-task"));
                var before = asked.TryGetValue(m, out var n) ? n : 0;
                asked[m] = now;
                if (now > before)
                    m.World.Bag[0] = m.World.Bag[0] with { Count = m.World.Bag[0].Count - 5 };
                m.World.Quests = now > before && seen ? option ? [parent, give] : [give] : [];
            }
        }

        Assert.All(_members, m => Assert.Single(m.Actions.Calls, c => c.StartsWith("accept-task")));
        Assert.Equal(seen ? (1, 0) : (0, 1), (queue.DoneCount, queue.State.Rows.Count));
    }

    // Ни один вариант Бете не подходит: причина с ником и стоп, а не ожидание выбора
    [Fact]
    public void Queue_Group_OneOf_NoneFits_IsAReason()
    {
        _cardOf = id => id == 510 ? new QuestCard(OneOf()) { ByNpc = false } : id is 511 or 512 ? new QuestCard(Variant(id)) { ByNpc = true, MinLevel = 90 } : null;
        var queue = GroupQueue(510);
        Add("Альфа", 0x100, AtElder, quest: false).World.Level = 95;
        Add("Бета", 0x200, AtElder, quest: false);
        Choose(queue, "Альфа", 511);
        for (var i = 0; i < 60 && _team.Stopped("1") is null; i++)
            Round(1);

        Assert.Contains("Бета: ни один вариант не подходит: «Вариант 511» — с 90 уровня", _team.Stopped("1"));
        Assert.DoesNotContain("жду вашего выбора", Assert.Single(_alerts));
    }

    // Гамме игра задание не даст никогда — её выбора не ждём, она помогает
    [Fact]
    public void Queue_Group_OneOf_HelperIsNotAsked()
    {
        var queue = ChoiceQueue();
        var alpha = Add("Альфа", 0x100, AtElder, quest: false);
        var gamma = Add("Гамма", 0x300, AtElder, quest: false);
        gamma.Actions.QuestCheckAnswers[510] = 13;
        Choose(queue, "Альфа", 512);
        Serve(30);

        Assert.Contains("accept-task 512", alpha.Actions.Calls);
        Assert.DoesNotContain(gamma.Actions.Calls, c => c.StartsWith("accept-task"));
    }
}
