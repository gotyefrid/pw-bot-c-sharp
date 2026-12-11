using System.Collections.Generic;
using System.Linq;
using Notes.Core.Control;
using Notes.Core.GameFiles;
using Notes.Core.World;
using Notes.Tests.Fakes;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Notes.Tests.Control;

/// <summary>Снимок мира для агента: что попадает в JSON и как считаются задания.</summary>
public class AgentViewTests
{
    private readonly FakeWorld _world = new() { Name = "Танк", Level = 2, Exp = 17, ExpToLevel = 220 };

    // Как world без parts
    private JObject Compact() => AgentView.World(_world.Snapshot(), WorldQuery.From(new JObject()));

    [Fact]
    public void Host_with_coordinates_x_y_and_height()
    {
        _world.Position = new Position(10, 5, 20);
        var host = (JObject)AgentView.World(_world.Snapshot())["host"]!;

        Assert.Equal("Танк", (string?)host["name"]);
        Assert.Equal(2, (int)host["level"]!);
        Assert.Equal(10, (double)host["at"]!["x"]!);
        Assert.Equal(20, (double)host["at"]!["y"]!);
        Assert.Equal(5, (double)host["at"]!["h"]!);
    }

    [Fact]
    public void Npcs_nearest_first_with_wid_and_distance()
    {
        _world.AddMob(0x80000002, "Росянка", 12, hp: 30);
        _world.AddMob(0x80000001, "Мотыль", 3, hp: 30);

        var mobs = (JArray)AgentView.World(_world.Snapshot())["mobs"]!;

        Assert.Equal(new[] { "Мотыль", "Росянка" }, mobs.Select(n => (string?)n["name"]));
        Assert.Equal("0x80000001", (string?)mobs[0]["wid"]);
        Assert.Equal(3, (double)mobs[0]["distance"]!);
    }

    [Fact]
    public void Trader_shows_shop_pages_and_shop_lists_goods_with_gear_verdict()
    {
        var sword = new GearInfo(36, "Парные мечи", GearKind.Weapon, 0) { DamageLow = 10, DamageHigh = 20, Classes = 0xFFF };
        var goods = new[]
        {
            new ShopGood(0, "Мечи", 0, 0, 36, "Парные мечи") { Gear = sword, Price = 80 },
            new ShopGood(6, "Стрелы", 0, 192, 410, "Стрела Волчий клык") { Price = 2 },
        };
        _world.Class = 4;
        _world.Stats = new HostStats(5, 5, 5, 5);
        var trader = _world.AddMob(0x80000003, "Кузнец", 2) with { Kind = NpcKind.Npc, Shop = goods };
        _world.Npcs[0] = trader;

        var npc = (JObject)Compact()["npcs"]![0]!;
        Assert.Equal(new[] { "Мечи", "Стрелы" }, npc["shop"]!["pages"]!.Select(p => (string?)p));
        Assert.Equal(2, (int)npc["shop"]!["goods"]!);

        var world = _world.Snapshot();
        var shop = AgentView.Shop(world.Npcs[0], goods, GearCompare.Offers(goods, world, new GearCatalog(_ => null, _ => [], _ => 0)));
        var first = shop["pages"]![0]!["goods"]![0]!;
        Assert.Equal(80, (int)first["price"]!);
        Assert.True((bool)first["gear"]!["better"]!);
        Assert.Null(shop["pages"]![1]!["goods"]![0]!["gear"]);
    }

    [Fact]
    public void Quest_monsters_get_name_from_nearby_and_progress()
    {
        var mob = _world.AddMob(0x80000001, "Росянка", 5, hp: 30) with { Tid = 3303 };
        _world.Npcs[0] = mob;
        _world.Quests = [new QuestInfo(1178, "Испытание", 1177, QuestGoals.Kill, 3518, [new QuestTarget(3303, 10, 9)], [])];

        var quest = Compact()["quests"]![0]!;

        Assert.Equal("убить", (string?)quest["goal"]);
        Assert.Equal(1177, (int)quest["parentId"]!);
        Assert.Equal("Росянка", (string?)quest["monsters"]![0]!["name"]);
        Assert.Equal(9, (int)quest["monsters"]![0]!["done"]!);
    }

    [Fact]
    public void Quests_null_when_not_read()
        => Assert.Equal(JTokenType.Null, Compact()["quests"]!.Type);

    [Fact]
    public void Dialog_open_with_text_and_options_numbered_from_one()
    {
        _world.NpcDialogOpen = true;
        _world.NpcTalk = new NpcTalk("Поздравляем с достижением пятого уровня!", ["Отлично!", "Позже"]);

        var dialog = AgentView.World(_world.Snapshot())["dialog"]!;

        Assert.True((bool)dialog["open"]!);
        Assert.Equal("Поздравляем с достижением пятого уровня!", (string?)dialog["text"]);
        Assert.Equal(new[] { 1, 2 }, dialog["options"]!.Select(o => (int)o["option"]!));
        Assert.Equal(new[] { "Отлично!", "Позже" }, dialog["options"]!.Select(o => (string?)o["text"]));
    }

    [Fact]
    public void Dialog_closed_and_unknown()
    {
        _world.NpcDialogOpen = false;
        Assert.False((bool)AgentView.World(_world.Snapshot())["dialog"]!["open"]!);

        // На сервере, где окно не найдено, — null: «закрыто» агенту не врём
        _world.NpcDialogOpen = null;
        Assert.Equal(JTokenType.Null, AgentView.World(_world.Snapshot())["dialog"]!.Type);
    }

    [Fact]
    public void Dialog_open_but_content_not_read_has_no_options()
    {
        _world.NpcDialogOpen = true;

        var dialog = AgentView.World(_world.Snapshot())["dialog"]!;

        Assert.True((bool)dialog["open"]!);
        Assert.Null(dialog["options"]);
    }

    [Fact]
    public void Passive_skills_in_the_same_list_marked_passive()
    {
        _world.Skills.Add(new SkillInfo(102, 2, 1500, 3000, 0, "Звериный молот"));
        _world.PassiveSkills.Add(new SkillInfo(109, 1, 0, 0, 0, "Сила зверя") { Passive = true });

        var skills = (JArray)AgentView.World(_world.Snapshot())["skills"]!;

        Assert.Equal(new[] { 102, 109 }, skills.Select(s => (int)s["id"]!));
        Assert.Equal(1500, (int)skills[0]["cooldownMs"]!);
        Assert.Null(skills[0]["passive"]);
        Assert.True((bool)skills[1]["passive"]!);
        Assert.Equal(1, (int)skills[1]["level"]!);
        Assert.Null(skills[1]["cooldownMs"]);
    }

    [Fact]
    public void Default_parts_without_bags_and_skills()
    {
        _world.Skills.Add(new SkillInfo(102, 2, 0, 3000, 0, "Звериный молот"));

        var view = Compact();

        Assert.Equal(new[] { "host", "target", "quests", "npcs", "mobs", "dialog" }, view.Properties().Select(p => p.Name));
    }

    [Fact]
    public void Only_asked_parts()
    {
        var query = WorldQuery.From(new JObject { ["parts"] = new JArray("bag", "skills") });

        var view = AgentView.World(_world.Snapshot(), query);

        Assert.Equal(new[] { "bag", "skills" }, view.Properties().Select(p => p.Name));
        Assert.False(query.Has("bot"));
    }

    [Fact]
    public void Parts_as_comma_string_and_all()
    {
        Assert.True(WorldQuery.From(new JObject { ["parts"] = "host, available" }).Has("available"));
        Assert.All(WorldQuery.All, part => Assert.True(WorldQuery.From(new JObject { ["parts"] = new JArray("all") }).Has(part)));
    }

    [Fact]
    public void Unknown_part_is_refused_with_list()
    {
        var error = Assert.Throws<ControlException>(() => WorldQuery.From(new JObject { ["parts"] = new JArray("mobz") }));

        Assert.Contains("mobz", error.Message);
        Assert.Contains("mobs", error.Message);
    }

    [Fact]
    public void Mobs_grouped_by_kind_with_nearest_and_aggro()
    {
        _world.AddMob(0x80000001, "Волк", 20);
        _world.AddMob(0x80000002, "Волк", 8, targetWid: FakeWorld.HostWid);
        _world.AddMob(0x80000003, "Волк", 30, state: NpcState.Dead);
        _world.AddMob(0x80000004, "Кабан", 12);
        for (var i = 0; i < _world.Npcs.Count; i++)
            _world.Npcs[i] = _world.Npcs[i] with
            {
                Tid = _world.Npcs[i].Name == "Волк" ? 3303 : 3304, Level = 5, Aggressive = _world.Npcs[i].Name == "Волк", AggroRadius = 10,
            };

        var mobs = (JArray)Compact()["mobs"]!;

        Assert.Equal(2, mobs.Count);
        var wolf = mobs[0];
        Assert.Equal("Волк", (string?)wolf["name"]);
        Assert.Equal(3303, (int)wolf["tid"]!);
        Assert.Equal(2, (int)wolf["count"]!);
        Assert.Equal("0x80000002", (string?)wolf["wid"]);
        Assert.Equal(8, (double)wolf["distance"]!);
        Assert.True((bool)wolf["aggressive"]!);
        Assert.Equal(10, (int)wolf["aggroRadius"]!);
        Assert.Equal(1, (int)wolf["attacksHost"]!);
        Assert.False((bool)mobs[1]["aggressive"]!);
        Assert.Null(mobs[1]["aggroRadius"]);
        Assert.Null(mobs[1]["attacksHost"]);
    }

    [Fact]
    public void Npc_without_aggro_hp_state_and_nulls()
    {
        // У NPC агр читается мусором — не отдаём
        _world.Npcs.Add(new NpcInfo(1, 0x80000010, NpcKind.Npc, NpcState.Standing, 0, new Position(4, 0, 0), "Старейшина", 0)
            { Tid = 3518, Aggressive = true, AggroRadius = 1_000_000 });

        var npc = (JObject)Compact()["npcs"]![0]!;

        Assert.Equal(new[] { "name", "tid", "wid", "distance", "at" }, npc.Properties().Select(p => p.Name));
    }

    [Fact]
    public void Host_flags_only_when_true()
    {
        _world.Hp = 0;
        var host = (JObject)Compact()["host"]!;

        Assert.True((bool)host["dead"]!);
        Assert.Null(host["flying"]);
        Assert.Null(host["sitting"]);
    }

    [Fact]
    public void Full_view_lists_every_mob_and_reward_items()
    {
        _world.AddMob(0x80000001, "Волк", 20, hp: 30);
        _world.AddMob(0x80000002, "Волк", 8, hp: 30);
        _world.Quests = [new QuestInfo(1178, "Испытание", 0, QuestGoals.Kill, 3518, [new QuestTarget(3303, 10, 9)], [])
            { RewardChoices = [[new RewardItem(36, 1)], [new RewardItem(37, 1)]] }];

        var compact = Compact();
        var full = AgentView.World(_world.Snapshot(), WorldQuery.From(new JObject { ["full"] = true }));

        Assert.Equal(2, (int)compact["quests"]![0]!["rewardChoices"]!);
        Assert.Equal(36, (int)full["quests"]![0]!["rewardChoices"]![0]!["items"]![0]!["tid"]!);
        Assert.Single((JArray)compact["mobs"]!);
        Assert.Equal(2, ((JArray)full["mobs"]!).Count);
        Assert.Equal("Standing", (string?)full["mobs"]![0]!["state"]);
        Assert.False((bool)full["host"]!["dead"]!);
    }

    [Fact]
    public void Lookup_names_targets_far_away_and_rewards_with_gear()
    {
        // Моба цели рядом нет — название из справочника; награда — с названием и сравнением с надетым
        _world.Quests = [new QuestInfo(1178, "Испытание", 0, QuestGoals.Kill, 3518, [new QuestTarget(3303, 10, 9) { DropItem = 11531, DropNeed = 1 }], [])
            { RewardChoices = [[new RewardItem(36, 1)], [new RewardItem(8647, 5)]] }];
        var names = new System.Collections.Generic.Dictionary<uint, string> { [3303] = "Волк", [11531] = "Клык", [36] = "Меч", [8647] = "Микстура" };
        var sword = new GearOffer(new ShopGood(0, null, 0, 0, 36, "Меч"), new GearInfo(36, "Меч", GearKind.Weapon, 0), new GearScore { Attack = 12 },
            null, GearScore.None) { Verdict = GearVerdict.Better, Why = "место пустое: атака +12" };
        var lookup = new AgentLookup(tid => names.TryGetValue(tid, out var n) ? n : null, (tid, _) => tid == 36 ? sword : null);

        var quest = AgentView.World(_world.Snapshot(), WorldQuery.From(new JObject { ["full"] = true }), lookup)["quests"]![0]!;

        Assert.Equal("Волк", (string?)quest["monsters"]![0]!["name"]);
        Assert.Equal("Клык", (string?)quest["monsters"]![0]!["dropItemName"]);
        var first = quest["rewardChoices"]![0]!["items"]![0]!;
        Assert.Equal("Меч", (string?)first["name"]);
        Assert.True((bool)first["gear"]!["better"]!);
        var second = quest["rewardChoices"]![1]!["items"]![0]!;
        Assert.Equal("Микстура", (string?)second["name"]);
        Assert.Null(second["gear"]);
    }

    [Fact]
    public void Bag_gear_and_valuable_items_in_full_view()
    {
        // Оборотень: надет зелёный меч (ценный), в сумке секира сильнее и простой шлем; подробно — у секиры то же, что у наград
        _world.Class = 4;
        _world.Stats = new HostStats(10, 10, 10, 10);
        _world.Equipment.Add(new InventoryItem(0, 14900, 0, 1, null, null) { Name = "Зелёный меч", Wearable = true });
        _world.Bag.Add(new InventoryItem(3, 2, 0, 1, null, null) { Name = "Секира" });
        _world.Bag.Add(new InventoryItem(4, 8647, 0, 5, null, null) { Name = "Микстура" });
        var gear = new Dictionary<uint, GearInfo>
        {
            [14900] = new(14900, "Зелёный меч", GearKind.Weapon, 0) { DamageLow = 20, DamageHigh = 20, Classes = 0xFFF },
            [2] = new(2, "Секира", GearKind.Weapon, 0) { DamageLow = 60, DamageHigh = 60, Classes = 0xFFF },
        };
        var catalog = new GearCatalog(tid => gear.TryGetValue(tid, out var g) ? g : null, _ => [], tid => tid == 14900 ? 7 : 0);
        var lookup = new AgentLookup(_ => null, (_, _) => null) { Catalog = catalog };

        var view = AgentView.World(_world.Snapshot(), WorldQuery.From(new JObject { ["parts"] = "bag,equipment", ["full"] = true }), lookup);

        Assert.Equal("цвет названия", (string?)view["equipment"]![0]!["valuable"]);
        var axe = view["bag"]!["items"]![0]!;
        Assert.Equal("лучше", (string?)axe["gear"]!["verdict"]);
        Assert.Equal("цвет названия", (string?)axe["gear"]!["wornValuable"]);
        Assert.Null(view["bag"]!["items"]![1]!["gear"]);

        var upgrades = AgentView.Upgrades(_world.Snapshot(), catalog);
        Assert.Equal("оборотень", (string?)upgrades["class"]);
        Assert.Equal(3, (int)upgrades["bag"]![0]!["slot"]!);
        Assert.Single((JArray)upgrades["better"]!);
    }

    // Справочник: названия, карточка «Загадки» (сдать NPC, награда), места — дающий и моб цели
    private static AgentLookup CardLookup(QuestCard card)
    {
        var names = new System.Collections.Generic.Dictionary<uint, string> { [3725] = "Фэн Потянь", [1517] = "Надгробие", [27350] = "?" };
        return new AgentLookup(tid => names.TryGetValue(tid, out var n) ? n : null, (_, _) => null)
        {
            Card = id => id == card.Quest.Id ? card : null,
            Places = (_, _) =>
            [
                new QuestPlace(QuestPlaceKind.Giver, 3725, new Position(2370, 0, 2810), 1),
                new QuestPlace(QuestPlaceKind.Monster, 1517, new Position(30, 0, 40), 6),
            ],
        };
    }

    private static QuestCard Riddle() => new(new QuestInfo(1340, "Загадка Бездушных", 0, QuestGoals.Kill, 3725, [new QuestTarget(1517, 0, 0)], [])
        { GiverNpc = 3725 })
    {
        Text = "Идите на запад", ByNpc = true, MinLevel = 39, MaxLevel = 105, Frequency = 1, CanGiveUp = true,
        PreviousQuests = [1339], Award = new QuestAward(27200, 22700, 27000, 4),
    };

    [Fact]
    public void Quest_card_for_agent_has_needs_rules_reward_places_and_why_not()
    {
        var card = Riddle();
        var view = AgentView.Card(card, CardLookup(card).Places!(card, default), _world.Snapshot(), CardLookup(card), "мал уровень: нужен 39", false);

        Assert.False((bool)view["canTake"]!);
        Assert.Equal("мал уровень: нужен 39", (string?)view["whyNot"]);
        Assert.Equal("Фэн Потянь", (string?)view["turnIn"]!["name"]);
        Assert.Equal(1339, (int)view["needs"]!["quests"]![0]!["id"]!);
        Assert.Equal(["раз в день", "можно отказаться"], view["rules"]!.Select(r => (string)r!));
        Assert.Equal("опыт 22700, деньги 27200, дух 27000, репутация 4", (string?)view["reward"]);
        Assert.Equal(("моб", "Надгробие", 6), ((string?)view["places"]![1]!["what"], (string?)view["places"]![1]!["name"], (int)view["places"]![1]!["known"]!));
        Assert.Equal(50.0, (double)view["places"]![1]!["distance"]!);
    }

    [Fact]
    public void Quest_card_says_given_by_itself_and_next_quest()
    {
        var card = Riddle() with { AutoDeliver = true, Award = new QuestAward(27200, 22700, 27000, 4) { NextQuest = 1340 } };
        var view = AgentView.Card(card, [], _world.Snapshot(), CardLookup(card), null, null);

        Assert.Equal("само", (string?)view["delivery"]);
        Assert.Equal((1340, "Загадка Бездушных"), ((int)view["thenQuest"]!["id"]!, (string?)view["thenQuest"]!["name"]));
        Assert.Null(AgentView.Card(Riddle(), [], _world.Snapshot(), null, null, null)["delivery"]);
    }

    [Fact]
    public void Quest_plan_lists_steps_with_place_and_walk()
    {
        var quest = new QuestInfo(1340, "Загадка", 0, QuestGoals.Kill, 3725, [], []);
        var plan = new Notes.Core.Brain.QuestPlan(
            [new Notes.Core.Brain.QuestPlanStep(Notes.Core.Brain.QuestStepKind.TurnIn, quest, new QuestPlace(QuestPlaceKind.Award, 3725, new Position(30, 0, 40), 1), "сдать «Загадка»") { Distance = 50.4f }],
            ["«Само»: выполнено, засчитается само"]);

        var view = AgentView.Plan(plan, _world.Snapshot(), null);

        var step = view["steps"]![0]!;
        Assert.Equal((1, "сдать", 1340, 50.0), ((int)step["n"]!, (string?)step["step"], (int)step["questId"]!, (double)step["walk"]!));
        Assert.Equal("сдать", (string?)step["place"]!["what"]);
        Assert.Single((JArray)view["notes"]!);
    }

    [Fact]
    public void Quest_card_drops_empty_blocks()
    {
        var card = new QuestCard(new QuestInfo(2669, "Путь", 2650, QuestGoals.Talk, 3136, [], [])) { MinLevel = 0, MaxLevel = 0 };

        var view = AgentView.Card(card, [], _world.Snapshot(), null, null, null);

        Assert.Null(view["needs"]);
        Assert.Null(view["level"]);
        Assert.Null(view["rules"]);
        Assert.Null(view["places"]);
    }

    [Fact]
    public void Taken_quest_says_reward_and_nearest_target_place()
    {
        var card = Riddle();
        _world.Quests = [card.Quest];

        var quest = AgentView.World(_world.Snapshot(), WorldQuery.From(new JObject()), CardLookup(card))["quests"]![0]!;

        Assert.Equal("опыт 22700, деньги 27200, дух 27000, репутация 4", (string?)quest["reward"]);
        Assert.Equal((1517, 50.0), ((int)quest["next"]!["tid"]!, (double)quest["next"]!["distance"]!));
        Assert.Null(quest["turnIn"]);
    }

    private static QuestInfo Kill(int id, string name, int done) => new(id, name, 0, QuestGoals.Kill, 3518, [new QuestTarget(3303, 10, done)], [])
        { RewardChoices = [[new RewardItem(36, 1)], [new RewardItem(37, 1)]] };

    [Fact]
    public void Quest_changes_only_what_moved()
    {
        _world.Quests = [Kill(1178, "Испытание", 3), Kill(1180, "Охота", 0), Kill(1181, "Сбор", 1)];
        var before = _world.Snapshot();
        _world.Quests = [Kill(1178, "Испытание", 4), Kill(1181, "Сбор", 1), Kill(1182, "Новое", 0)];

        var changes = (JObject)AgentView.QuestChanges(before, _world.Snapshot());

        Assert.Equal(1182, (int)changes["added"]!.Single()["id"]!);
        Assert.Equal(1180, (int)changes["removed"]!.Single()["id"]!);
        var moved = changes["changed"]!.Single();
        Assert.Equal(1178, (int)moved["id"]!);
        Assert.Equal(4, (int)moved["monsters"]![0]!["done"]!);
        // Награды и прочее неизменное — не повторяем
        Assert.Null(moved["rewardChoices"]);
        Assert.Null(moved["awardNpcTid"]);
    }

    [Fact]
    public void Quest_changes_say_so_when_nothing_moved_or_not_read()
    {
        _world.Quests = [Kill(1178, "Испытание", 3)];
        var before = _world.Snapshot();

        Assert.Equal("без изменений", (string?)AgentView.QuestChanges(before, _world.Snapshot()));

        _world.Quests = null;
        Assert.Equal("не читаются", (string?)AgentView.QuestChanges(before, _world.Snapshot()));
    }

    [Fact]
    public void Quest_progress_changes_with_collected_items()
    {
        _world.Quests = [new QuestInfo(1190, "Шкуры", 0, QuestGoals.Collect, 3518, [], [new QuestTarget(8001, 5, null)])];
        var before = AgentView.QuestProgress(_world.Snapshot());
        _world.QuestItems = [new InventoryItem(0, 8001, 0, 2, null, null)];

        Assert.NotEqual(before, AgentView.QuestProgress(_world.Snapshot()));
    }

    [Fact]
    public void Host_brief_has_hp_mp_level_exp_place_and_dead()
    {
        var brief = AgentView.HostBrief(_world.Snapshot().Host);

        Assert.Equal(new[] { "hp", "maxHp", "mp", "maxMp", "level", "exp", "expToLevel", "at", "dead" }, brief.Properties().Select(p => p.Name));
        Assert.False((bool)brief["dead"]!);
    }

    [Fact]
    public void Find_gives_nearest_known_places()
    {
        var guide = new GuidePoints(new() { [3303] = [new Position(100, 0, 0), new Position(20, 0, 20)] });

        var found = AgentView.Find(guide, 3303, new Position(10, 0, 20));

        Assert.Equal(2, (int)found["known"]!);
        Assert.Equal(20, (double)found["nearest"]![0]!["at"]!["x"]!);
        Assert.Equal(10, (double)found["nearest"]![0]!["distance"]!);
    }
}
