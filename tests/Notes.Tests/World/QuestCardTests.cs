using System;
using System.Linq;
using System.Text;
using Notes.Core.GameFiles;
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
        _memory.WriteBytes(Template + q.Teamwork, [1]);
        _memory.WriteBytes(Template + q.LeaveFails, [1]);
        Int(Template + q.MinLevel, 30);
        Int(Template + q.SuggestedLevel, 35);
        Int(Template + q.NeedMoney, 100000);
        Int(Template + q.PreviousCount, 2);
        Int(Template + q.Previous, 63863);
        Int(Template + q.Previous + 4, 63858);
        Int(Template + q.LeastPrevious, 1);
        _memory.WriteBytes(Template + q.RecordsDone, [1]);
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
        Assert.Equal(["зачёт: пати", "выход из пати — провал"], card.PartyRules);
        Assert.Equal((30, 35, 100000), (card.MinLevel, card.SuggestedLevel, card.NeedMoney));
        Assert.Equal([63863, 63858], card.PreviousQuests!);
        Assert.Equal((1, true), (card.LeastPrevious, card.RecordsDone));
        Assert.Equal([3, 4], card.Classes!);
        Assert.Equal([new QuestTarget(35843, 1, null)], card.GivenItems!);
        Assert.Empty(card.NeedItems!);
        var zone = Assert.Single(card.Zones!);
        Assert.Equal(new Position(538.5f, -369.5f, 35f), zone.Center);
        Assert.Equal(1, card.ZoneMap);
        Assert.Equal(new QuestAward(27200, 22700, 27000, 4), card.Award);
    }

    [Fact]
    public void Card_reads_how_quest_is_given_and_next_quest()
    {
        var q = Profile.Quests;
        Record(Template, 2653, "Портовый город", QuestGoals.Parts);
        _memory.WriteBytes(Template + q.AutoDeliver, [1]);
        _memory.WriteBytes(Template + q.ShowPrompt, [1]);
        // Выдаётся в зоне: флаг, карта, число зон, указатель
        _memory.WriteBytes(Template + q.DeliverInZone, [1]);
        Int(Template + q.DeliverMap, 1);
        Int(Template + q.DeliverZoneCount, 1);
        _memory.WriteUInt32(Template + q.DeliverZones, Zones);
        _memory.Map(Zones, 0x20);
        foreach (var (i, v) in new[] { 100f, 0f, 200f, 120f, 50f, 260f }.Select((v, i) => (i, v)))
            Float(Zones + (uint)i * 4, v);
        // После сдачи сервер сразу выдаёт 2671
        _memory.WriteUInt32(Template + q.Award, Award);
        _memory.Map(Award, 0x100);
        Int(Award + q.AwardExp, 3500);
        Int(Award + q.AwardNextQuest, 2671);

        var card = Reader().ReadQuestCard(Template)!;

        Assert.Equal((true, true, 1), (card.AutoDeliver, card.ShowPrompt, card.DeliverMap));
        Assert.Equal(new Position(110, 25, 230), Assert.Single(card.DeliverZones!).Center);
        Assert.Equal(2671, card.Award!.NextQuest);
    }

    [Fact]
    public void Card_from_npc_has_flags_off()
    {
        var q = Profile.Quests;
        Record(Template, 1177, "Первое приключение", QuestGoals.Parts);
        // Карта и зоны без флага — не в счёт
        Int(Template + q.DeliverMap, 1);
        Int(Template + q.DeliverZoneCount, 1);

        var card = Reader().ReadQuestCard(Template)!;

        Assert.Equal((false, false), (card.AutoDeliver, card.ShowPrompt));
        Assert.Equal((null, null), (card.DeliverZones, card.DeliverMap));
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
        var json = new ProfileCatalog().ReadJson("comeback136");
        foreach (var key in new[]
                 {
                     "finishType", "waitTime", "zones", "zoneCount", "zoneMap", "award", "awardExp", "awardSpirit",
                     "awardMoney", "awardReputation", "awardNextQuest", "autoDeliver", "deliverInZone", "deliverMap",
                     "deliverZoneCount", "deliverZones", "showPrompt", "category", "categoryNames", "categoryColors"
                 })
            json = System.Text.RegularExpressions.Regex.Replace(json, $"\"{key}\"\\s*:\\s*\"[^\"]*\"", $"\"{key}\": \"\"");
        var empty = ProfileJson.Parse(json);
        Record(Template, 3429, "Первая Проба", QuestGoals.Parts);

        var card = new WorldReader(_memory, new GameRoots(_memory, 0x009B_3EEC, empty), empty).ReadQuestCard(Template)!;

        Assert.Equal((null, null, null, null), (card.ByNpc, card.WaitSeconds, card.Zones, card.Award));
        Assert.Equal((null, null, null), (card.AutoDeliver, card.DeliverZones, card.ShowPrompt));
        Assert.Null(card.Category);
    }

    // Строки окон, как в ingame.stf 1.4.6: названия с 3101, цвета с 3121
    private static readonly UiStrings Strings = UiStrings.Parse("3100\t\"  ^00e83aNEW\"\n3101\t\"Ежедневные\"\n3102\t\"Престиж\"\n3109\t\"Сюжет\"\n3111 \t\"Задания дома\"\n"
        + "3122\t\"^EE9C0F\"\n3129\t\"^ff0000\"\n3301\t\"Чужая строка окна\"\n");

    private static QuestCategory? Named(QuestCategory? category)
        => category?.Named(Strings, Profile.Quests.CategoryNames, Profile.Quests.CategoryColors);

    [Fact]
    public void Part_takes_category_of_top_quest()
    {
        var q = Profile.Quests;
        Record(Template, 891, "Страх приводит к гневу...", QuestGoals.Parts);
        Record(Child, 892, "Подзадание", QuestGoals.Talk);
        Record(Child + 0x1000, 893, "Подзадание подзадания", QuestGoals.Talk);
        Int(Template + q.Category, 101);
        // Свой номер у подзадания окно не смотрит — раздел верхнего
        Int(Child + q.Category, 108);
        _memory.WriteUInt32(Child + q.Parent, Template);
        _memory.WriteUInt32(Child + 0x1000 + q.Parent, Child);

        Assert.Equal(new QuestCategory(101, "Престиж", "#EE9C0F"), Named(Reader().ReadQuestCard(Template)!.Category));
        Assert.Equal(new QuestCategory(101, "Престиж", "#EE9C0F"), Named(Reader().ReadQuestCard(Child + 0x1000)!.Category));
        // И номер родителя — у каждого свой, у верхнего 0
        Assert.Equal([0, 891, 892], new[] { Template, Child, Child + 0x1000 }.Select(at => Reader().ReadQuestCard(at)!.Quest.ParentId));
    }

    [Fact]
    public void Category_name_and_color_from_game_strings()
    {
        Assert.Equal(new QuestCategory(108, "Сюжет", "#FF0000"), Named(new QuestCategory(108)));
        // Строка с пробелом перед табуляцией, цвета нет
        Assert.Equal(new QuestCategory(110, "Задания дома"), Named(new QuestCategory(110)));
        // Номера нет в строках или строк нет — категории нет
        Assert.Null(Named(new QuestCategory(105)));
        Assert.Null(new QuestCategory(101).Named(null, Profile.Quests.CategoryNames, Profile.Quests.CategoryColors));
        // Битый номер: строка-код цвета (99 → «^00e83aNEW») или чужая строка окна за разделами (200+) — не категория
        Assert.Null(Named(new QuestCategory(99)));
        Assert.Null(Named(new QuestCategory(200)));
        // Записи без номера категории — тоже: названия у раздела 0 в этих строках нет
        Record(Template, 1177, "Первое приключение", QuestGoals.Parts);
        Assert.Null(Named(Reader().ReadQuestCard(Template)!.Category));
    }

    // PW Classic: разделы 0…9 — свои названия (3001 + номер), цвета у них нет
    [Fact]
    public void Category_zero_named_where_client_has_it()
    {
        var strings = UiStrings.Parse("3001\t\"Оснв.\"\n3010\t\"Общий\"\n3011\t\"Чужая строка\"\n");

        Assert.Equal(new QuestCategory(0, "Оснв."), new QuestCategory(0).Named(strings, 3001, 3021));
        Assert.Equal(new QuestCategory(9, "Общий"), new QuestCategory(9).Named(strings, 3001, 3021));
        Assert.Null(new QuestCategory(10).Named(strings, 3001, 3021));
    }
}
