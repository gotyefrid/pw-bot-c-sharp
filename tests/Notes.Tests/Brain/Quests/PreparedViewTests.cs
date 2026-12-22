using System.Collections.Generic;
using Notes.Core.Brain.Quests;
using Notes.Core.World;
using Notes.Tests.Fakes;
using Xunit;

namespace Notes.Tests.Brain.Quests;

/// <summary>Строка квеста во вкладке «Задания»: состояние по номерам, сумке, журналу и ответу игры.</summary>
public class PreparedViewTests
{
    private static readonly PreparedQuest Jade = new("jade", "Камень", "5 камней", [new PreparedVariant(40, 41, [5292, 5299], [50, 60])]);
    private static readonly Dictionary<int, string> NoNotes = [];
    private readonly FakeWorld _world = new() { Level = 40, Quests = [] };

    private static string? Name(uint tid) => tid == 5299 ? "Зелёная яшма 1 ур." : null;

    private PreparedState State(bool on = true, bool running = false, IReadOnlyDictionary<int, uint>? checks = null, IReadOnlyDictionary<int, string>? notes = null)
        => PreparedView.State(Jade, on, _world.Snapshot(), running, checks, notes ?? NoNotes, Name);

    private void Stones()
    {
        _world.Bag.Add(new InventoryItem(0, 5292, 0, 1, null, null));
        _world.Bag.Add(new InventoryItem(1, 5299, 0, 1, null, null));
    }

    [Fact]
    public void Off_And_NoGame()
    {
        Assert.Equal(new PreparedState("Выключен", PreparedTone.Off), State(on: false));
        Assert.Equal(PreparedTone.Muted, PreparedView.State(Jade, true, null, false, null, NoNotes, Name).Tone);
    }

    [Fact]
    public void OutOfLevels_SaysLevels()
    {
        _world.Level = 30;
        Assert.Equal(new PreparedState("Квест для 40–41 ур., у персонажа 30", PreparedTone.Warn), State());
    }

    [Fact]
    public void MissingStones_NamedWithHint()
    {
        _world.Bag.Add(new InventoryItem(0, 5292, 0, 1, null, null));
        Assert.Equal(new PreparedState("Не хватает: Зелёная яшма 1 ур.", PreparedTone.Warn, "Положите в сумку: 5 камней"), State());
    }

    [Fact]
    public void GameAnswer_CanOrCannot()
    {
        Stones();
        Assert.Equal(new PreparedState("Доступен на 40 ур.", PreparedTone.Good), State(checks: new Dictionary<int, uint> { [50] = 0 }));
        // «Сделан сегодня» пока не отличаем: честно «сейчас нельзя»
        Assert.Equal("Сейчас нельзя взять: задание по расписанию — сейчас не его время", State(checks: new Dictionary<int, uint> { [50] = 21 }).Text);
        Assert.Equal(PreparedTone.Good, State().Tone);
    }

    // Квест сегодня уже сдан, камни ушли: «сейчас нельзя взять», а не «не хватает»
    [Fact]
    public void GameRefusal_BeforeMissingStones()
        => Assert.Equal(new PreparedState("Сейчас нельзя взять: задание по расписанию — сейчас не его время", PreparedTone.Warn),
            State(checks: new Dictionary<int, uint> { [50] = 21 }));

    // Квест с добычей: бот купит (и изготовит, если изготовление проверено) сам — подсказка с ценой и ячейками
    [Fact]
    public void MissingStones_WithCraft_BotWillSupply()
    {
        var craft = Jade with { Craft = new StoneCraft([900], 5396, 3, 530, [new StoneChain([5291, 5292], [671]), new StoneChain([5298, 5299], [678])]) };
        PreparedState Hint(bool canMake) => PreparedView.State(craft, true, _world.Snapshot(), false, null, NoNotes, Name, canMake);

        Assert.Equal("Бот купит и изготовит сам: 3 180 монет, свободных ячеек — 3", Hint(canMake: true).Hint);
        // Изготовление не проверено — кладёт игрок
        Assert.Equal("Положите в сумку: 5 камней", Hint(canMake: false).Hint);
        // Камни 1 ур. одного цвета уже в сумке — покупает только другой цвет
        _world.Bag.Add(new InventoryItem(0, 5291, 0, 3, null, null));
        Assert.Equal("Бот купит и изготовит сам: 1 590 монет, свободных ячеек — 2", Hint(canMake: true).Hint);
    }

    [Fact]
    public void Running_ShowsBotNote()
    {
        Stones();
        Assert.Equal(new PreparedState("В очереди", PreparedTone.Now), State(running: true));
        _world.Quests = [new QuestInfo(50, "Камень", 0, QuestGoals.Parts, 0, [], [])];
        Assert.Equal(new PreparedState("Взят на 40 ур.: Награда через 7:32", PreparedTone.Now), State(running: true, notes: new Dictionary<int, string> { [50] = "Награда через 7:32" }));
        Assert.Equal(new PreparedState("Взят на 40 ур. — «Старт» доделает", PreparedTone.Now), State());
    }

    // Взят на прошлом уровне: и какой взят, и что с вариантом нынешнего уровня
    [Theory]
    [InlineData(0u, "тоже доступен")]
    [InlineData(23u, "после него")]
    [InlineData(21u, "задание по расписанию — сейчас не его время")]
    public void TakenOnOldLevel_ShowsBoth(uint code, string next)
    {
        _world.Level = 41;
        _world.Quests = [new QuestInfo(50, "Камень", 0, QuestGoals.Parts, 0, [], [])];

        Assert.Equal($"Взят на 40 ур. — «Старт» доделает. На 41 ур. — {next}", State(checks: new Dictionary<int, uint> { [60] = code }).Text);
        Assert.Equal("Взят на 40 ур.: выполняется. На 41 ур.: покупаю камни",
            State(running: true, notes: new Dictionary<int, string> { [60] = "покупаю камни" }).Text);
    }
}
