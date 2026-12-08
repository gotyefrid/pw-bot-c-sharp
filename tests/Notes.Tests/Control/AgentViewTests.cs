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

        var npcs = (JArray)AgentView.World(_world.Snapshot())["npcs"]!;

        Assert.Equal(new[] { "Мотыль", "Росянка" }, npcs.Select(n => (string?)n["name"]));
        Assert.Equal("0x80000001", (string?)npcs[0]["wid"]);
        Assert.Equal(3, (double)npcs[0]["distance"]!);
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

        var npc = (JObject)AgentView.World(_world.Snapshot())["npcs"]![0]!;
        Assert.Equal(new[] { "Мечи", "Стрелы" }, npc["shop"]!["pages"]!.Select(p => (string?)p));
        Assert.Equal(2, (int)npc["shop"]!["goods"]!);

        var world = _world.Snapshot();
        var shop = AgentView.Shop(world.Npcs[0], goods, GearCompare.Offers(goods, world, _ => null, _ => []));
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

        var quest = AgentView.World(_world.Snapshot())["quests"]![0]!;

        Assert.Equal("убить", (string?)quest["goal"]);
        Assert.Equal(1177, (int)quest["parentId"]!);
        Assert.Equal("Росянка", (string?)quest["monsters"]![0]!["name"]);
        Assert.Equal(9, (int)quest["monsters"]![0]!["done"]!);
    }

    [Fact]
    public void Quests_null_when_not_read()
        => Assert.Equal(JTokenType.Null, AgentView.World(_world.Snapshot())["quests"]!.Type);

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
        Assert.Equal(JTokenType.Null, dialog["options"]!.Type);
    }

    [Fact]
    public void Passive_skills_in_the_same_list_marked_passive()
    {
        _world.Skills.Add(new SkillInfo(102, 2, 1500, 3000, 0, "Звериный молот"));
        _world.PassiveSkills.Add(new SkillInfo(109, 1, 0, 0, 0, "Сила зверя") { Passive = true });

        var skills = (JArray)AgentView.World(_world.Snapshot())["skills"]!;

        Assert.Equal(new[] { 102, 109 }, skills.Select(s => (int)s["id"]!));
        Assert.Equal(1500, (int)skills[0]["cooldownMs"]!);
        Assert.Equal(JTokenType.Null, skills[0]["passive"]!.Type);
        Assert.True((bool)skills[1]["passive"]!);
        Assert.Equal(1, (int)skills[1]["level"]!);
        Assert.Equal(JTokenType.Null, skills[1]["cooldownMs"]!.Type);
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
