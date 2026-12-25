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
