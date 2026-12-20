using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.Brain;
using Notes.Core.GameFiles;
using Notes.Core.Logging;
using Notes.Core.Profiles;
using Notes.Core.Settings;
using Notes.Core.World;
using Notes.Tests.Fakes;
using Notes.Tests.GameFiles;
using Xunit;

namespace Notes.Tests.Brain;

/// <summary>
/// Задание в подземелье — для режима обычная локация: мобы цели — в точках карты подземелья, из мира к ним — через вход (ведёт
/// автопуть), сдать NPC в мире — через выход.
/// </summary>
public sealed class QuestDungeonTests
{
    private const uint Wolf = 6360;
    private const uint Keeper = 4100;
    private static readonly MapInfo World = new(1, "world", "Большой мир");
    private static readonly MapInfo Cave = new(106, "a06", "Волчья нора");

    // Волк — в «норе» (в мире — точка входа), сдать — NPC в мире
    private static readonly GuidePoints Points = GuidePoints.OfMaps(GuidePoints.Parse(
        "6360\tworld\t-303.40\t310.85\t708.19\r\n" +
        "6360\ta06\t-200.00\t330.00\t250.00\r\n" +
        "4100\tworld\t-250.00\t300.00\t800.00\r\n"), GameMapsTests.Sample());

    private readonly FakeWorld _world = new() { AvailableQuests = [] };
    private readonly FakeActions _actions = new();
    private readonly BotSettings _settings = new();
    private readonly IBotRunner _brain;

    public QuestDungeonTests()
    {
        _settings.Pet.Enabled = false;
        _settings.Potions.MpPercent = 0;
        _world.AddSkill(_settings.Combat.AttackSkillId);
        _brain = BotModes.Create(BotMode.LevelUp, new ActionRunner(new GameControl(_actions, driver: new FakeDriver(_actions, _world)), NullLogger.Instance),
            new ClassSkills(), _settings, NullLogger.Instance, random: new Random(1), quests: new QuestGuide(Points), land: FakeLand.Flat());
    }

    private static QuestInfo Hunt(int done) => new(20183, "Безумный зверь", 0, QuestGoals.Kill, Keeper, [new QuestTarget(Wolf, 10, done)], []);

    private void Tick(MapInfo map) => _brain.Tick(_world.Wait(0.25).Snapshot() with { Map = map });

    private string[] Drives => _actions.Calls.Where(c => c.StartsWith("drive (")).ToArray();

    [Fact]
    public void From_world_goes_to_dungeon_entrance_not_to_entrance_point_as_mob_place()
    {
        _world.Quests = [Hunt(0)];

        Tick(World);
        Tick(World);

        Assert.Equal(["drive (-303,4; 708,2; h 310,9) — входу в Волчья нора"], Drives.Distinct());
    }

    [Fact]
    public void Inside_dungeon_searches_mobs_at_its_points()
    {
        _world.Quests = [Hunt(0)];
        _world.Position = new Position(-385, 334, 328);

        Tick(Cave);
        Tick(Cave);

        Assert.Equal(["drive (-200,0; 250,0; h 330,0) — месту, где водятся моб 6360"], Drives.Distinct());
    }

    [Fact]
    public void Done_inside_goes_out_to_turn_in()
    {
        _world.Quests = [Hunt(10)];
        _world.Position = new Position(-200, 330, 250);

        Tick(Cave);
        Tick(Cave);

        Assert.Equal(["drive (-398,2; 317,4; h 336,5) — выходу из Волчья нора"], Drives.Distinct());
    }
}
