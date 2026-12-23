using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Brain;
using Notes.Core.Brain.Quests;
using Notes.Core.World;
using Notes.Tests.Fakes;
using Xunit;

namespace Notes.Tests.Brain.Quests;

/// <summary>Каталог подготовленных квестов: вшитый файл, выбор номера по уровню, камни в сумке до взятия.</summary>
public class PreparedQuestsTests
{
    private static PreparedQuest Jade => PreparedQuests.Embedded.For("comeback146").Single(q => q.Key == "jade");
    private static int? Pick(PreparedQuest quest, IReadOnlyList<QuestInfo> journal, int level)
        => PreparedQuests.Todo(quest, journal, level).Cast<int?>().FirstOrDefault();

    [Fact]
    public void Embedded_JadeHas70LevelsWithoutMorai()
    {
        var jade = Jade;
        Assert.Equal(70, jade.Ids.Count());
        Assert.Equal("30–99 ур.", jade.Levels);
        Assert.Equal("(30-99)", jade.LevelLabel);
        Assert.DoesNotContain(25960, jade.Ids);
        Assert.Empty(PreparedQuests.Embedded.For("pwclassic136"));
    }

    [Theory]
    [InlineData(30, 7320, 5292u)]
    [InlineData(40, 7342, 5292u)]
    [InlineData(41, 7345, 5293u)]
    [InlineData(60, 7401, 5293u)]
    [InlineData(61, 7404, 5294u)]
    [InlineData(80, 7461, 5294u)]
    [InlineData(81, 7464, 5295u)]
    [InlineData(99, 7518, 5295u)]
    public void Pick_ByLevel_RightIdAndStones(int level, int id, uint whiteStone)
    {
        var picked = Pick(Jade, [], level);

        Assert.Equal(id, picked);
        var stones = Jade.VariantOf(id)!.Items;
        Assert.Equal(5, stones.Count);
        Assert.Equal(whiteStone, stones[0]);
    }

    [Theory]
    [InlineData(29)]
    [InlineData(100)]
    public void Pick_OutOfLevels_None(int level) => Assert.Null(Pick(Jade, [], level));

    [Fact]
    public void Pick_TakenWins_EvenAfterLevelUp()
    {
        // Взят на 40, перс уже 41: делаем взятый, а не новый номер
        var top = new QuestInfo(7342, "Безумный камень", 0, QuestGoals.Parts, 0, [], []);
        var part = new QuestInfo(7343, "Безумный камень", 7342, QuestGoals.Collect, 0, [], []);

        Assert.Equal(7342, Pick(Jade, [top, part], 41));
        // В журнале только подзадание — по его родителю
        Assert.Equal(7342, Pick(Jade, [part], 41));
        // Чужое взятое не мешает
        Assert.Equal(7345, Pick(Jade, [new QuestInfo(1179, "Другое", 0, QuestGoals.Talk, 0, [], [])], 41));
    }

    // Висит вариант 79 ур., перс уже 81: сначала взятый, потом вариант нынешнего уровня — и в очереди «Старта» так же
    [Fact]
    public void Todo_TakenOldFirst_ThenCurrentLevel()
    {
        QuestInfo[] journal = [new QuestInfo(7459, "Сила пяти элементов", 7458, QuestGoals.Collect, 0, [], [new QuestTarget(5294, 1, null)])];

        Assert.Equal([7458, 7464], PreparedQuests.Todo(Jade, journal, 81));
        Assert.Equal([7458], PreparedQuests.Todo(Jade, journal, 79));
        Assert.Equal([7458], PreparedQuests.Todo(Jade, journal, 100));
        Assert.True(PreparedQuests.Asks(Jade, 7458, journal));
        Assert.False(PreparedQuests.Asks(Jade, 7464, journal));

        var queue = new QuestQueues(isPublic: true).OfCharacter("comeback146", "Персонаж");
        PreparedQuests.Fill(queue, PreparedQuests.Embedded.For("comeback146"), ["jade"], journal, 81);
        Assert.Equal([7458, 7464], queue.State.Rows.Select(r => r.Id));
    }

    [Fact]
    public void Items_HaveAndNeed_ByBag()
    {
        var world = new FakeWorld();
        world.Bag.Add(new InventoryItem(0, 5293, 0, 1, null, null));
        world.Bag.Add(new InventoryItem(1, 5300, 0, 1, null, null));
        world.Bag.Add(new InventoryItem(2, 5300, 0, 1, null, null));
        world.Bag.Add(new InventoryItem(3, 5307, 0, 1, null, null));

        var items = PreparedQuests.Items(Jade, 7345, world.Snapshot());

        Assert.Equal([5293u, 5300u, 5307u, 5314u, 5321u], items.Select(i => i.Tid));
        Assert.Equal([1, 2, 1, 0, 0], items.Select(i => i.Have));
        Assert.All(items, i => Assert.Equal(1, i.Need));
        Assert.Equal([5314u, 5321u], items.Where(i => i.Missing).Select(i => i.Tid));
        Assert.Empty(PreparedQuests.Items(Jade, 1179, world.Snapshot()));
    }

    [Theory]
    [InlineData("""{ "s": [ { "key": "a", "variants": [ { "levels": [1, 3], "ids": [1, 2] } ] } ] }""", "уровней 1–3, а номеров 2")]
    [InlineData("""{ "s": [ { "key": "a", "variants": [] } ] }""", "нет variants")]
    [InlineData("""{ "s": [ { "key": "a", "variants": [ { "levels": [1, 1], "ids": [5] } ] }, { "key": "b", "variants": [ { "levels": [2, 2], "ids": [5] } ] } ] }""", "задание 5 дважды")]
    public void Parse_BrokenFile_Throws(string json, string why)
        => Assert.Contains(why, Assert.Throws<FormatException>(() => PreparedQuests.Parse(json)).Message);

    [Fact]
    public void Kept_AllStonesOfEnabledQuests()
    {
        var kept = PreparedQuests.Embedded.Kept(["jade"]);
        Assert.Equal(20, kept.Count);
        Assert.Contains(5292u, kept);
        Assert.Contains(5323u, kept);
        Assert.Empty(PreparedQuests.Embedded.Kept([]));
    }

    // «Старт»: очередь — ровно включённые квесты, номер по уровню; прежние строки убраны
    [Fact]
    public void Fill_QueueIsEnabledQuestsByLevel()
    {
        var queue = new QuestQueues(isPublic: true).OfCharacter("comeback146", "Персонаж");
        queue.Add(7320, false, r => [r.Id], id => $"{id}");

        PreparedQuests.Fill(queue, PreparedQuests.Embedded.For("comeback146"), ["jade"], [], 61);
        Assert.Equal([new QuestQueueRow(7404, false)], queue.State.Rows);

        PreparedQuests.Fill(queue, PreparedQuests.Embedded.For("comeback146"), [], [], 61);
        Assert.Empty(queue.State.Rows);
    }

    [Fact]
    public void Replace_KeepsPlace_RefusesOutsideList()
    {
        var queue = new QuestQueues(isPublic: true).OfCharacter("comeback146", "Персонаж");
        queue.Add(7342, false, r => [r.Id], id => $"{id}");

        queue.Replace(7342, 7345);
        Assert.Equal([7345], queue.State.Rows.Select(r => r.Id));
        queue.Replace(7345, 1179);
        Assert.Equal([7345], queue.State.Rows.Select(r => r.Id));
    }
}
