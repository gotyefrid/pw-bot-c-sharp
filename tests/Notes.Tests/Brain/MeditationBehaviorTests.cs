using System;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.Brain;
using Notes.Core.Logging;
using Notes.Core.Profiles;
using Notes.Core.Settings;
using Notes.Core.Travel;
using Notes.Core.World;
using Notes.Tests.Fakes;
using Xunit;

namespace Notes.Tests.Brain;

/// <summary>Медитация в режиме «Бить мобов»: когда садится, когда встаёт, что при нападении.</summary>
public class MeditationBehaviorTests
{
    private static readonly ClassSkills Skills = new() { DefaultAttack = 299 };

    private readonly FakeWorld _world = new() { Hp = 500, MaxHp = 500, Mp = 500, MaxMp = 500 };
    private readonly FakeActions _actions = new();
    private readonly BotSettings _settings = new();
    private IBotRunner? _brain;
    private BotMode _mode = BotMode.FarmMobs;
    private FakeDriver? _driver;

    /// <summary>Водитель-подделка (<see cref="FakeDriver"/>): походы — «drive …» в журнале вызовов, итог задаёт тест.</summary>
    private FakeDriver Driver => _driver ??= new(_actions, _world) { Teleport = true };

    /// <summary>Местность нового пути (<see cref="FakeLand"/>): своя — до первого хода мозга.</summary>
    private Land? _land = FakeLand.Flat();

    private IBotRunner Brain => _brain ??= BotModes.Create(_mode,
        new ActionRunner(new GameControl(_actions, driver: Driver), NullLogger.Instance), Skills, _settings, NullLogger.Instance, random: new Random(1), land: _land);

    public MeditationBehaviorTests()
    {
        _settings.Target.KillMobs = false;
        _settings.Pet.Enabled = false;
        _settings.Potions.UseHp = false;
        _settings.Potions.UseMp = false;
        _settings.Target.NoStartTrip = true;
        var m = _settings.Meditation;
        m.Enabled = true;
        m.UseHp = true;
        m.HpPercent = 50;
        m.UseMp = true;
        m.MpPercent = 40;
        m.StandHpPercent = 90;
        m.StandMpPercent = 80;
    }

    private int _seen;

    // Шаг мозга, потом ответ «игры» на то, что он отправил: сесть и встать (походы — у водителя)
    private void Tick(double seconds = 0.25)
    {
        Brain.Tick(_world.Wait(seconds).Snapshot());
        foreach (var call in _actions.Calls.Skip(_seen).ToList())
        {
            switch (call.Split(' ')[0])
            {
                case "sit":
                    _world.Sitting = true;
                    break;
                case "stand":
                    _world.Sitting = false;
                    break;
            }
        }
        _seen = _actions.Calls.Count;
    }

    private void TickUntil(Func<bool> done, int max = 200)
    {
        for (var i = 0; i < max && !done(); i++)
            Tick();
        Assert.True(done());
    }

    private int Count(string call) => _actions.Calls.Count(c => c == call);

    [Fact]
    public void FullHpAndMpDoesNotSit()
    {
        Tick();
        Assert.Equal(0, Count("sit"));
    }

    [Fact]
    public void LowHpSits()
    {
        _world.Hp = 200; // 40 %
        Tick();
        Assert.Equal(1, Count("sit"));
    }

    [Fact]
    public void BothRequiredWaitsForMpToo()
    {
        _settings.Meditation.RequireBoth = true;
        _world.Hp = 200;
        Tick();
        Assert.Equal(0, Count("sit"));

        _world.Mp = 100; // 20 %
        Tick();
        Assert.Equal(1, Count("sit"));
    }

    [Fact]
    public void AboveCompareSitsWhenHigher()
    {
        _settings.Meditation.UseHp = false;
        _settings.Meditation.MpCompare = MeditationCompare.AtLeast;
        _settings.Meditation.MpPercent = 30;
        _world.Mp = 200; // 40 % ≥ 30 %, но до «вставать при» 80 % не дошло
        Tick();
        Assert.Equal(1, Count("sit"));
    }

    [Fact]
    public void DisabledDoesNotSit()
    {
        _settings.Meditation.Enabled = false;
        _world.Hp = 100;
        Tick();
        Assert.Equal(0, Count("sit"));
    }

    [Fact]
    public void StandsWhenBothRestoredToOwnThresholds()
    {
        _world.Hp = 200;
        Tick();
        _world.Sitting = true;

        _world.Hp = 460; // 92 % ≥ 90 %, MP 100 % ≥ 80 %
        _world.Mp = 300; // 60 % < 80 % — ещё сидим
        Tick();
        Assert.Equal(0, Count("stand"));

        _world.Mp = 410; // 82 %
        Tick();
        Assert.Equal(1, Count("stand"));
    }

    [Fact]
    public void AttackedWhileSittingStands()
    {
        _world.Hp = 200;
        Tick();
        _world.Sitting = true;
        Tick();

        _world.AddMob(0x80000001, "Волк", 5, targetWid: FakeWorld.HostWid);
        Tick();
        Assert.Equal(1, Count("stand"));
    }

    [Fact]
    public void AttackedDoesNotSit()
    {
        _world.Hp = 200;
        _world.AddMob(0x80000001, "Волк", 5, targetWid: FakeWorld.HostWid);
        Tick();
        Assert.Equal(0, Count("sit"));
    }

    [Fact]
    public void FlyingDoesNotSit()
    {
        _world.Hp = 200;
        _world.Flying = true;
        Tick();
        Assert.Equal(0, Count("sit"));
    }

    [Fact]
    public void FlyingHereLandsThenSits()
    {
        _world.Flying = true;
        _world.Position = new Position(10, 100, 10);
        _world.Hp = 200;

        TickUntil(() => _world.Sitting == true);

        // Сесть здесь: поход «в воздухе, сесть» к себе, без высоты перелёта
        Assert.Equal("drive (10,0; 10,0; h 100,0) воздух сесть — места медитации", _actions.Calls[0]);
        Assert.Null(Driver.Options!.Air!.Cruise);
        Assert.False(_world.Flying);
    }

    [Fact]
    public void FliesToPointThenSits()
    {
        _settings.Meditation.Points = [FarmPoint.At("Медитация 1", new Position(300, 0, 0))];
        _settings.Meditation.Point = "Медитация 1";
        _world.Hp = 200;

        TickUntil(() => _world.Sitting == true);

        Assert.Equal("drive (300,0; 0,0; h 0,0) воздух сесть — места медитации", _actions.Calls[0]);
        Assert.Equal(_settings.Meditation.FlightHeight * 10, Driver.Options!.Air!.Cruise);
        Assert.False(_world.Flying);
    }

    // Обход передаёт точку медитации из настроек, как фарм: сесть у неё, а не на месте
    [Fact]
    public void InGatherModeFliesToMeditationPointFromSettings()
    {
        _mode = BotMode.GatherResources;
        _settings.Meditation.Points = [FarmPoint.At("Медитация 1", new Position(300, 0, 0))];
        _settings.Meditation.Point = "Медитация 1";
        _world.Hp = 200;

        TickUntil(() => _world.Sitting == true);

        Assert.Equal("drive (300,0; 0,0; h 0,0) воздух сесть — места медитации", _actions.Calls[0]);
    }

    [Fact]
    public void AfterMeditationReturnsToAirFarm()
    {
        var farm = new Position(0, 300, 0);
        _settings.Target.FarmPoints = [FarmPoint.At("Поляна", farm, flying: true)];
        _settings.Target.FarmCenter = "Поляна";
        _settings.Meditation.Points = [FarmPoint.At("Медитация 1", new Position(200, 0, 0))];
        _settings.Meditation.Point = "Медитация 1";
        _world.Flying = true;
        _world.Position = farm;
        _world.Hp = 200;

        TickUntil(() => _world.Sitting == true);
        _world.Hp = 500;
        _world.Mp = 500;

        TickUntil(() => _world.Sitting == false && _world.Flying == true && _world.Position.DistanceTo(farm) <= Trip.Arrived);
    }

    [Fact]
    public void InGatherModeDoesNotFlyToFarmCenterAfterward()
    {
        // Обход сам летит к своей точке: центр фарма «Бить мобов» после медитации не нужен (в игре улетал к нему на 112 м)
        _mode = BotMode.GatherResources;
        _settings.Target.FarmPoints = [FarmPoint.At("Поляна", new Position(0, 300, 0), flying: true)];
        _settings.Target.FarmCenter = "Поляна";
        _world.Flying = true;
        _world.Position = new Position(10, 100, 10);
        _world.Hp = 200;

        TickUntil(() => _world.Sitting == true);
        _world.Hp = 500;
        TickUntil(() => _world.Sitting == false);
        for (var i = 0; i < 10; i++)
            Tick();

        Assert.DoesNotContain(_actions.Calls, c => c.StartsWith("drive (0,0; 0,0; h 300,0)"));
    }

    [Fact]
    public void InQuestModeDoesNotFlyToStartPlaceAfterward()
    {
        // Квесты: «дома» нет — после медитации ход возвращается заданиям, а не уводит перса к месту, где нажали «Старт»
        _mode = BotMode.LevelUp;
        _world.Flying = true;
        _world.Position = new Position(10, 100, 10);
        _world.Hp = 200;
        Tick();

        TickUntil(() => _world.Sitting == true);
        _world.Hp = 500;
        TickUntil(() => _world.Sitting == false);
        _world.Position = new Position(900, 100, 900);
        for (var i = 0; i < 10; i++)
            Tick();

        // После того как встал, никакого похода «обратно на фарм» (к месту старта)
        Assert.DoesNotContain(_actions.Calls.Skip(_actions.Calls.LastIndexOf("stand") + 1), c => c.StartsWith("drive"));
    }

    // Квесты: точка медитации из настроек за 500 м — к ней не летим (ход держали бы медитация, а не задания): садимся на месте
    [Fact]
    public void InQuestModeSitsWhereStandsNotAtFarMeditationPoint()
    {
        _mode = BotMode.LevelUp;
        _settings.Meditation.Points = [FarmPoint.At("Медитация 1", new Position(500, 0, 0))];
        _settings.Meditation.Point = "Медитация 1";
        _world.Hp = 200;

        TickUntil(() => _actions.Calls.Contains("sit"));

        Assert.DoesNotContain(_actions.Calls, c => c.StartsWith("drive"));
        Assert.Contains("sit", _actions.Calls);
    }

    [Fact]
    public void AttackedOnTheWayDropsTrip()
    {
        _settings.Meditation.Points = [FarmPoint.At("Медитация 1", new Position(3000, 0, 0))];
        _settings.Meditation.Point = "Медитация 1";
        Driver.Teleport = false;
        _world.Hp = 200;
        Tick();
        Tick();
        Assert.StartsWith("drive (3000,0; 0,0; h 0,0) воздух сесть", _actions.Calls[0]);

        _world.AddMob(0x80000001, "Волк", 5, targetWid: FakeWorld.HostWid);
        Tick();
        Tick();

        // Путь брошен: водитель встал, тело свободно для боя
        Assert.Equal(0, Count("sit"));
        Assert.Contains($"drive {_world.Position} стоять", _actions.Calls);
        Assert.Single(_actions.Calls, c => c.StartsWith("drive (3000"));
    }

    // Было 19.11: MP 12/1884, а бот бил моба за мобом и ни разу не сел
    [Fact]
    public void AfterKillSitsBeforeNextMob()
    {
        _settings.Target.KillMobs = true;
        _settings.Combat.UseSkill = true;
        _settings.Meditation.UseHp = false;
        _world.AddSkill(299);
        var wolf = _world.AddMob(0x80000001, "Волк", 5);
        _world.TargetWid = wolf.Wid;
        _world.AddMob(0x80000002, "Волк", 20);
        Tick();
        Tick();
        Assert.Contains(_actions.Calls, c => c.StartsWith("apply 299"));
        _world.Mp = 10; // потратил в бою
        Tick();
        Assert.Equal(0, Count("sit"));
        _world.Replace(wolf, m => m with { Hp = 0, State = NpcState.Dead });
        _world.TargetWid = 0;
        for (var i = 0; i < 20 && Count("sit") == 0; i++)
            Tick();
        Assert.Equal(1, Count("sit"));
    }

    // Пора медитировать — никого в цель не берём, садимся: и пока кастует, и с полоской копания в снимке
    [Fact]
    public void WantedSitsInsteadOfTargeting()
    {
        _settings.Target.KillMobs = true;
        _settings.Meditation.UseHp = false;
        _world.Mp = 10;
        _world.Casting = true;
        _world.Gather = new GatherProgress(false, 0, 0);
        _world.AddMob(0x80000002, "Волк", 20);
        for (var i = 0; i < 8; i++)
            Tick();
        _world.Casting = false; // каст кончился
        for (var i = 0; i < 20; i++)
            Tick();
        Assert.DoesNotContain(_actions.Calls, c => c.StartsWith("select"));
        Assert.True(Count("sit") >= 1);
    }

    [Fact]
    public void LiveTargetDoesNotSit()
    {
        _world.Hp = 200;
        _world.TargetWid = _world.AddMob(0x80000001, "Волк", 20).Wid;
        Tick();
        Assert.Equal(0, Count("sit"));
    }

    [Fact]
    public void DeadTargetSits()
    {
        _world.Hp = 200;
        var wolf = _world.AddMob(0x80000001, "Волк", 5);
        _world.Replace(wolf, m => m with { Hp = 0, State = NpcState.Dead });
        _world.TargetWid = wolf.Wid;
        Tick();
        Assert.Equal(1, Count("sit"));
    }

    [Fact]
    public void NoCapabilityDoesNotSit()
    {
        _actions.Capabilities = Capabilities.All.Without(Capability.Meditate, "нет");
        _world.Hp = 200;
        Tick();
        Assert.Equal(0, Count("sit"));
    }
}
