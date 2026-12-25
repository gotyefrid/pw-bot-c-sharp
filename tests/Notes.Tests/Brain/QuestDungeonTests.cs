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

    // Нора без двери (туда пускает NPC, как Куб судьбы); в мире — другие мобы 1517
    private static readonly GuidePoints Closed = GuidePoints.OfMaps(GuidePoints.Parse(
        "6360\ta06\t-200.00\t330.00\t250.00\r\n" +
        "1517\tworld\t100.00\t300.00\t900.00\r\n" +
        "4100\tworld\t-250.00\t300.00\t800.00\r\n"),
        new GameMaps(new Dictionary<int, (string, string)> { [1] = ("world", "Большой мир"), [106] = ("a06", "Волчья нора") }, []));

    private static readonly QuestInfo Field = new(1340, "Загадка", 0, QuestGoals.Kill, Keeper, [new QuestTarget(1517, 10, 0)], []);

    private string? _stopped;

    // Мозг на карте без двери; withCards — карточки заданий (по ним места знает план), без них — только поиск
    private IBotRunner ClosedBrain(bool withCards, QuestQueue? queue = null)
    {
        var brain = BotModes.Create(BotMode.LevelUp, new ActionRunner(new GameControl(_actions, driver: new FakeDriver(_actions, _world)), NullLogger.Instance),
            new ClassSkills(), _settings, NullLogger.Instance, random: new Random(1),
            quests: new QuestGuide(Closed) { Card = withCards ? _ => new QuestCard(Field) { ByNpc = true } : null, Queue = _ => queue }, land: FakeLand.Flat());
        brain.StopRequested += reason => _stopped = reason;
        return brain;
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
    public void Dungeon_without_door_is_left_for_other_quest_with_reason()
    {
        var brain = ClosedBrain(withCards: true);
        _world.Quests = [Hunt(0), Field];

        for (var i = 0; i < 4; i++)
            brain.Tick(_world.Wait(0.25).Snapshot() with { Map = World });

        Assert.Equal(["drive (100,0; 900,0; h 300,0) — месту, где водятся моб 1517"], Drives.Distinct());
        Assert.Contains(brain.Part<IQuestReport>()!.Report!.Deferred, h => h.Id == 20183 && h.Why.Contains("«Волчья нора», а двери туда отсюда нет"));
        Assert.Null(_stopped);
    }

    [Fact]
    public void Only_dungeon_without_door_stops_with_reason()
    {
        var brain = ClosedBrain(withCards: true);
        _world.Quests = [Hunt(0)];

        brain.Tick(_world.Wait(0.25).Snapshot() with { Map = World });

        Assert.Empty(Drives);
        Assert.Contains("двери туда отсюда нет", _stopped);
    }

    // С очередью: задание из неё — строка застряла, бот ждёт повтора, а не встаёт
    [Fact]
    public void Only_dungeon_without_door_in_queue_is_stuck_not_stop()
    {
        var queue = new QuestQueue();
        queue.Add(20183, false, row => [row.Id], id => id.ToString());
        var brain = ClosedBrain(withCards: true, queue);
        _world.Quests = [Hunt(0)];

        for (var i = 0; i < 4; i++)
            brain.Tick(_world.Wait(0.25).Snapshot() with { Map = World });

        Assert.Empty(Drives);
        Assert.Null(_stopped);
        Assert.Contains("двери туда отсюда нет", queue.Stuck[20183].Why);
        Assert.Equal(1, queue.Stuck[20183].Tries);
    }

    [Fact]
    public void Without_card_search_blocks_dungeon_without_door()
    {
        var brain = ClosedBrain(withCards: false);
        _world.Quests = [Hunt(0)];

        for (var i = 0; i < 3; i++)
            brain.Tick(_world.Wait(0.25).Snapshot() with { Map = World });

        Assert.Empty(Drives);
        Assert.Contains("не дойти ни до одного места цели", _stopped);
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
