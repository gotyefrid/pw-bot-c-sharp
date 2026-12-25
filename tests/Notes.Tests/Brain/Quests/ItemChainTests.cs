using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Brain.Quests;
using Notes.Core.World;
using Xunit;

namespace Notes.Tests.Brain.Quests;

/// <summary>Круг обменов «Гео»: по сумке заданий и уровню — какое задание делать, сколько осталось, когда ждать группу.</summary>
public class ItemChainTests
{
    private static ItemChain Of(string server) => PreparedQuests.Embedded.For(server).Single(q => q.Key == "geo").Chain!;
    private static readonly ItemChain Geo = Of("comeback146");
    private static List<InventoryItem> Bag(params uint[] tids) => tids.Select((t, i) => new InventoryItem(i, t, 0, 1, null, null)).ToList();
    private static QuestInfo Quest(int id) => new(id, $"{id}", 0, QuestGoals.Talk, 14090, [], []);

    [Fact]
    public void EveryItem_LeadsToItsQuest()
    {
        Assert.Equal(new(ItemChainStage.Start, 8396, 0, 0), Geo.At([], [], 75));
        Assert.Equal(new(ItemChainStage.Start, 8397, 14067, 0), Geo.At(Bag(14067), [], 75));
        Assert.Equal(new(ItemChainStage.Start, 8398, 14066, 0), Geo.At(Bag(14066), [], 75));
        for (var n = 1; n <= 30; n++)
            Assert.Equal(new(ItemChainStage.Tomes, 8347 + n, (uint)(14030 + n), n), Geo.At(Bag((uint)(14030 + n)), [], 75));
        uint[] prizes = [14125, 14061, 14062, 14063, 14064, 14065];
        for (var i = 0; i < prizes.Length; i++)
            Assert.Equal(new(ItemChainStage.Final, 8378 + i, prizes[i], 0), Geo.At(Bag(prizes[i]), [], 75));
    }

    // Уровень — в момент сдачи: 79 → 80 по дороге меняет номер награды
    [Theory]
    [InlineData(70, 8378)]
    [InlineData(79, 8378)]
    [InlineData(80, 8384)]
    [InlineData(89, 8384)]
    [InlineData(90, 8390)]
    [InlineData(105, 8390)]
    public void Final_ByLevel(int level, int quest) => Assert.Equal(quest, Geo.At(Bag(14125), [], level)!.Quest);

    [Theory]
    [InlineData("comeback146", 105)]
    [InlineData("pwclassic136", 105)]
    [InlineData("comeback136", 150)]
    public void MaxLevel_ByServer(string server, int max)
    {
        var geo = PreparedQuests.Embedded.For(server).Single(q => q.Key == "geo");
        Assert.Equal((false, true, true, false), (geo.Fits(69), geo.Fits(70), geo.Fits(max), geo.Fits(max + 1)));
        Assert.Equal(8397, geo.Common);
        Assert.Equal(51, geo.Ids.Distinct().Count());
        Assert.False(geo.Has(8399));
    }

    // На PW Classic в игре он называется иначе, остальное — то же
    [Fact]
    public void Title_AsInGame()
    {
        PreparedQuest On(string server) => PreparedQuests.Embedded.For(server).Single(q => q.Key == "geo");
        Assert.Equal("Дом за скрепку (Гео)", On("pwclassic136").Title);
        Assert.Equal("Погнутая брошь за виллу (Гео)", On("comeback136").Title);
        Assert.Same(On("comeback146").Chain, On("pwclassic136").Chain);
    }

    // Не прочитано — не «ничего нет»; награда в журнале важнее сумки
    [Fact]
    public void Unread_IsUnknown_TakenRewardFirst()
    {
        Assert.Null(Geo.At(null, [], 75));
        Assert.Null(Geo.At([], null, 75));
        var at = Geo.At(Bag(14067), [Quest(8391)], 95)!;
        Assert.Equal((ItemChainStage.Final, 8391, true), (at.Stage, at.Quest, at.Taken));
    }

    [Fact]
    public void Passed_OnlyWhenItemChanged()
    {
        var from = Geo.At(Bag(14031), [], 75)!;
        Assert.True(Geo.Passed(from, Bag(14033), [], 75));
        Assert.False(Geo.Passed(from, Bag(14031), [], 75));
        Assert.False(Geo.Passed(from, [], [], 75));
        Assert.False(Geo.Passed(from, null, [], 75));
        // Оба сразу — сумка на полпути
        Assert.False(Geo.Passed(from, Bag(14031, 14033), [], 75));
        // Знак выдали: раньше не было ничего
        Assert.True(Geo.Passed(Geo.At([], [], 75)!, Bag(14067), [], 75));
    }

    [Theory]
    [InlineData(1, 11, 30, 18.4)]
    [InlineData(27, 2, 4, 3.1)]
    [InlineData(28, 2, 3, 2.6)]
    [InlineData(29, 2, 2, 2)]
    [InlineData(30, 1, 1, 1)]
    public void Left_CountsHandIns(int tome, int min, int max, double usual)
    {
        var left = Geo.Left(tome);
        Assert.Equal((min, max), (left.Min, left.Max));
        Assert.Equal(usual, left.Usual, 1);
    }

    [Fact]
    public void Odds_Are100_AndInsideTheCircle()
    {
        for (var n = 1; n < 30; n++)
        {
            Assert.Equal(100, Geo.Next(n).Sum(x => x.Percent));
            Assert.All(Geo.Next(n), x => Assert.InRange(x.Tome, n + 1, 30));
        }
        Assert.Empty(Geo.Next(30));
        Assert.Equal([(29, 60), (30, 40)], Geo.Next(28));
    }

    // Старт и финал — вместе, тома — сами; кто уже на следующем круге, того не ждём
    [Fact]
    public void Go_WaitsOnlyAtStartAndFinal()
    {
        ItemChainAt Tome(int n) => new(ItemChainStage.Tomes, 0, 1, n);
        var (start, final) = (new ItemChainAt(ItemChainStage.Start, 0, 1, 0), new ItemChainAt(ItemChainStage.Final, 0, 1, 0));
        (ItemChainStage, int)[] S(params ItemChainStage[] stages) => stages.Select(s => (s, 0)).ToArray();

        Assert.True(ItemChain.Go(start, 0, S(ItemChainStage.Tomes)));
        Assert.False(ItemChain.Go(Tome(1), 0, S(ItemChainStage.Tomes, ItemChainStage.Start)));
        Assert.True(ItemChain.Go(Tome(1), 0, S(ItemChainStage.Tomes, ItemChainStage.Final)));
        Assert.True(ItemChain.Go(Tome(5), 0, S(ItemChainStage.Start)));
        Assert.False(ItemChain.Go(final, 0, S(ItemChainStage.Final, ItemChainStage.Tomes)));
        Assert.True(ItemChain.Go(final, 0, S(ItemChainStage.Final)));
        Assert.True(ItemChain.Go(final, 0, [(ItemChainStage.Start, 1)]));
        Assert.True(ItemChain.Go(final, 0, []));
    }

    [Fact]
    public void Parse_BadOdds_Throw()
    {
        const string chain = """{ "a": [ { "key": "x", "chain": { "token": [1, 1], "open": 2, "swap": [3, 2], "first": [4, 3], "count": 3, "odds": ODDS, "prizes": [9], "finals": { "1": 7 }, "maxLevel": 5 } } ] }""";
        Assert.Equal(3, PreparedQuests.Parse(chain.Replace("ODDS", """{ "1": [50, 50], "2": [100] }""")).For("a").Single().Chain!.Count);
        Assert.Throws<FormatException>(() => PreparedQuests.Parse(chain.Replace("ODDS", """{ "1": [50, 40], "2": [100] }""")));
        Assert.Throws<FormatException>(() => PreparedQuests.Parse(chain.Replace("ODDS", """{ "1": [50, 50] }""")));
    }
}
