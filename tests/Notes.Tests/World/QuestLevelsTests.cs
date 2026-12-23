using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Notes.Core.Memory;
using Notes.Core.Profiles;
using Notes.Core.World;
using Xunit;

namespace Notes.Tests.World;

/// <summary>Уровни задания для показа: подпись, технические границы, подзадания, порядок списков, уровни по названию.</summary>
public class QuestLevelsTests
{
    private static QuestCard Card(int id, int min, int max, int parent = 0)
        => new(new QuestInfo(id, $"Задание {id}", parent, QuestGoals.Talk, 0, [], [])) { MinLevel = min, MaxLevel = max };

    [Theory]
    [InlineData(21, 0, "(21+)")]
    [InlineData(21, 55, "(21-55)")]
    [InlineData(0, 55, "(до 55)")]
    [InlineData(0, 0, null)]
    [InlineData(-1, -1, null)]
    // Предел уровня и «до 150», «до 999» — верхней границы нет
    [InlineData(2, 105, "(2+)")]
    [InlineData(30, 150, "(30+)")]
    [InlineData(1, 999, "(1+)")]
    [InlineData(90, 104, "(90-104)")]
    [InlineData(103, 105, "(103+)")]
    // «150–150» — выдаёт сервер, уровень тут ни при чём
    [InlineData(150, 150, null)]
    [InlineData(149, 149, null)]
    [InlineData(200, 300, null)]
    // Верхняя ниже нижней — мусор
    [InlineData(60, 50, "(60+)")]
    public void Label_of_record_bounds(int min, int max, string? label) => Assert.Equal(label, QuestLevels.Of(min, max).Label);

    [Theory]
    [InlineData(0, 0, "(21-55)")]
    // Заготовка записи «1–150» и «149–149» — не свои границы
    [InlineData(1, 150, "(21-55)")]
    [InlineData(149, 149, "(21-55)")]
    [InlineData(30, 39, "(30-39)")]
    // Своя граница только одна или слабее верхней — недостающее и большее «от» берём у верхнего
    [InlineData(30, 0, "(30-55)")]
    [InlineData(30, 150, "(30-55)")]
    [InlineData(10, 0, "(21-55)")]
    [InlineData(10, 40, "(21-40)")]
    [InlineData(0, 40, "(21-40)")]
    [InlineData(5, 10, "(21-55)")]
    [InlineData(60, 0, "(60+)")]
    public void Part_bounds_are_completed_by_the_top_ones(int min, int max, string label)
    {
        // 3 — подзадание 2, а то — подзадание 1
        var cards = new[] { Card(1, 21, 55), Card(2, 0, 0, 1), Card(3, min, max, 2) }.ToDictionary(c => c.Quest.Id);

        Assert.Equal(label, QuestLevels.Of(3, id => cards[id]).Label);
        // Родителя в записи не видно — верхнее называет тот, кто спрашивает
        cards[3] = Card(3, min, max);
        Assert.Equal(label, QuestLevels.Of(3, id => cards[id], root: 1).Label);
    }

    [Fact]
    public void Without_bounds_anywhere_or_card_no_label()
    {
        var cards = new[] { Card(1, 150, 150), Card(2, 1, 150, 1), Card(3, 0, 0, 1) }.ToDictionary(c => c.Quest.Id);
        QuestCard? Of(int id) => cards.TryGetValue(id, out var c) ? c : null;

        Assert.Equal("(1+)", QuestLevels.Of(2, Of).Label);
        Assert.Null(QuestLevels.Of(3, Of).Label);
        Assert.Null(QuestLevels.Of(9, Of, root: 9).Label);
    }

    // Нижний, верхний (без верхнего — выше любого), название; без уровня — первыми
    [Fact]
    public void Sort_low_to_high_then_name()
    {
        (string Name, int Min, int Max)[] quests =
            [("Я", 21, 0), ("Г", 21, 55), ("Б", 21, 30), ("А", 40, 0), ("в", 21, 55), ("Д", 0, 55), ("Е", 0, 0), ("Ж", 5, 0)];

        Assert.Equal(["Е", "Д", "Ж", "Б", "в", "Г", "Я", "А"],
            QuestLevels.Sort(quests, q => new QuestLevels(q.Min, q.Max), q => q.Name).Select(q => q.Name));
    }

    // «Не брать» помнит только название: одно у нескольких — от самого низкого до самого высокого, выдаваемые сервером не в счёт
    [Fact]
    public void Levels_by_name_from_the_game_list()
    {
        var profile = new ProfileCatalog().Load("comeback146").Data;
        const uint lists = 0x0A00_0000, listsAt = 0x0A10_0000, all = 0x0B00_0000, first = 0x0D00_0000;
        var memory = new MemoryImage();
        (string Name, int Min, int Max)[] records = [("^ffffffВолки", 20, 29), ("Волки", 40, 49), ("Волки", 150, 150), ("Рыба", 30, 150), ("Другое", 5, 0)];
        memory.WriteUInt32(lists, listsAt);
        memory.WriteUInt32(listsAt + profile.Quests.All, all);
        memory.WriteUInt32(listsAt + profile.Quests.All + 4, all + (uint)records.Length * 4);
        memory.Map(all, 0x100);
        for (var i = 0; i < records.Length; i++)
        {
            var at = first + (uint)i * 0x1000;
            memory.WriteUInt32(all + (uint)i * 4, at);
            memory.Map(at, 0x600);
            memory.WriteBytes(at + profile.Quests.Name, Encoding.Unicode.GetBytes(records[i].Name + "\0"));
            memory.WriteBytes(at + profile.Quests.MinLevel, BitConverter.GetBytes(records[i].Min));
            memory.WriteBytes(at + profile.Quests.MaxLevel, BitConverter.GetBytes(records[i].Max));
        }
        IReadOnlyDictionary<string, QuestLevels>? Read(uint? variable)
            => new WorldReader(memory, new GameRoots(memory, 0x009B_3EEC, profile, questLists: variable), profile).ReadQuestLevels(["волки", "Рыба", "Нет такого"]);

        var read = Read(lists)!;

        Assert.Equal(["(20-49)", "(30+)"], new[] { "Волки", "Рыба" }.Select(n => read[n].Label));
        Assert.Equal(2, read.Count);
        // Экран входа: списка нет — не «уровня нет», а «не знаем»
        Assert.Null(Read(0x0A20_0000));
    }
}
