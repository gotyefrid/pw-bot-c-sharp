using System;
using System.Linq;
using System.Text;
using Notes.Core.Memory;
using Notes.Core.Profiles;
using Notes.Core.World;
using Xunit;

namespace Notes.Tests.World;

/// <summary>Карточка задания из его записи (раскладка comeback146) — на «бумажной» памяти.</summary>
public class QuestCardTests
{
    private static readonly ProfileData Profile = new ProfileCatalog().Load("comeback146").Data;
    private readonly MemoryImage _memory = new();
    private const uint Template = 0x2000_0000, Text = 0x2001_0000, Award = 0x2002_0000, Zones = 0x2003_0000, Given = 0x2004_0000,
        Child = 0x2005_0000;

    private WorldReader Reader() => new(_memory, new GameRoots(_memory, 0x009B_3EEC, Profile), Profile);

    private void Int(uint at, int value) => _memory.WriteBytes(at, BitConverter.GetBytes(value));
    private void Float(uint at, float value) => _memory.WriteBytes(at, BitConverter.GetBytes(value));

    private void Record(uint at, int id, string name, int goal)
    {
        var q = Profile.Quests;
        _memory.Map(at, 0x600);
        Int(at + q.Id, id);
        _memory.WriteBytes(at + q.Name, Encoding.Unicode.GetBytes(name + "\0"));
        Int(at + q.Goal, goal);
    }

    [Fact]
    public void Card_reads_text_rules_needs_zone_and_award()
    {
        var q = Profile.Quests;
        Record(Template, 58217, "Зона спокойствия", 4);
        _memory.Map(Text, 0x100);
        _memory.WriteBytes(Text, Encoding.Unicode.GetBytes("Дойди до ^ffcb4aзоны^ffffff по координатам: 453 554\0"));
        _memory.WriteUInt32(Template + q.Text, Text);
        _memory.WriteBytes(Template + q.FinishType, [0]);
        _memory.WriteBytes(Template + q.CanGiveUp, [1]);
        _memory.WriteBytes(Template + q.FailOnDeath, [1]);
        Int(Template + q.MinLevel, 30);
        Int(Template + q.SuggestedLevel, 35);
        Int(Template + q.NeedMoney, 100000);
        Int(Template + q.PreviousCount, 2);
        Int(Template + q.Previous, 63863);
        Int(Template + q.Previous + 4, 63858);
        Int(Template + q.ClassCount, 2);
        Int(Template + q.Classes, 3);
        Int(Template + q.Classes + 4, 4);
        // Выдают письмо: запись как у предметов цели — +0 tid, +5 сколько
        Int(Template + q.GivenItemCount, 1);
        _memory.WriteUInt32(Template + q.GivenItems, Given);
        _memory.Map(Given, 0x20);
        Int(Given, 35843);
        Int(Given + q.ItemNeed, 1);
        // Зона: от (480, −999, −7) до (597, 260, 77), основной мир
        _memory.WriteUInt32(Template + q.Zones, Zones);
        Int(Template + q.ZoneCount, 1);
        Int(Template + q.ZoneMap, 1);
        _memory.Map(Zones, 0x20);
        foreach (var (i, v) in new[] { 480f, -999f, -7f, 597f, 260f, 77f }.Select((v, i) => (i, v)))
            Float(Zones + (uint)i * 4, v);
        // Награда: деньги в самом начале
        _memory.WriteUInt32(Template + q.Award, Award);
        _memory.Map(Award, 0x100);
        Int(Award + q.AwardMoney, 27200);
        Int(Award + q.AwardExp, 22700);
        Int(Award + q.AwardSpirit, 27000);
        Int(Award + q.AwardReputation, 4);

        var card = Reader().ReadQuestCard(Template)!;

        Assert.Equal((58217, "Зона спокойствия", 4), (card.Quest.Id, card.Quest.Name, card.Quest.Goal));
        Assert.Equal("Дойди до зоны по координатам: 453 554", card.Text);
        Assert.Equal((false, true, false, true), (card.ByNpc, card.CanGiveUp, card.CanRedo, card.FailOnDeath));
        Assert.Equal((30, 35, 100000), (card.MinLevel, card.SuggestedLevel, card.NeedMoney));
        Assert.Equal([63863, 63858], card.PreviousQuests!);
        Assert.Equal([3, 4], card.Classes!);
        Assert.Equal([new QuestTarget(35843, 1, null)], card.GivenItems!);
        Assert.Empty(card.NeedItems!);
        var zone = Assert.Single(card.Zones!);
        Assert.Equal(new Position(538.5f, -369.5f, 35f), zone.Center);
        Assert.Equal(1, card.ZoneMap);
        Assert.Equal(new QuestAward(27200, 22700, 27000, 4), card.Award);
    }

    [Fact]
    public void Card_lists_parts_in_order()
    {
        var q = Profile.Quests;
        Record(Template, 3429, "Первая Проба", QuestGoals.Parts);
        Record(Child, 3430, "Врата Города Оборотней", QuestGoals.Collect);
        Record(Child + 0x1000, 3431, "Следующий шаг", QuestGoals.Talk);
        _memory.WriteUInt32(Template + q.FirstChild, Child);
        _memory.WriteUInt32(Child + q.NextSibling, Child + 0x1000);

        var card = Reader().ReadQuestCard(Template)!;

        Assert.Equal([(3430, 3429), (3431, 3429)], card.Parts.Select(p => (p.Id, p.ParentId)));
        Assert.Null(card.Text);
    }

    [Fact]
    public void Fields_not_found_on_server_are_unknown()
    {
        var empty = new ProfileCatalog().Load("comeback136").Data;
        Record(Template, 3429, "Первая Проба", QuestGoals.Parts);

        var card = new WorldReader(_memory, new GameRoots(_memory, 0x009B_3EEC, empty), empty).ReadQuestCard(Template)!;

        Assert.Equal((null, null, null, null), (card.ByNpc, card.WaitSeconds, card.Zones, card.Award));
    }
}
