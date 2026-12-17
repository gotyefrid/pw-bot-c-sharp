using System;
using System.Collections.Generic;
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

/// <summary>«Старт» вдали от центра фарма: добраться до него походом водителя, потом фармить.</summary>
public class StartTripBehaviorTests
{
    private static readonly ClassSkills Skills = new() { HealPet = 330, RevivePet = 329, DefaultAttack = 299, NotAttack = [167, 329, 330] };

    private readonly FakeWorld _world = new();
    private readonly FakeActions _actions = new();
    private readonly List<LogEntry> _log = [];
    private readonly BotSettings _settings = new();
    private IBotRunner? _brain;
    private FakeDriver? _driver;

    /// <summary>Водитель-подделка (<see cref="FakeDriver"/>): походы — «drive …» в журнале вызовов, итог задаёт тест.</summary>
    private FakeDriver Driver => _driver ??= new(_actions, _world) { Teleport = true };

    /// <summary>Местность нового пути (<see cref="FakeLand"/>): своя — до первого хода мозга.</summary>
    private Land? _land = FakeLand.Flat();

    private sealed class ListSink(List<LogEntry> entries) : ILogSink
    {
        public void Write(LogEntry entry) => entries.Add(entry);
    }

    public StartTripBehaviorTests()
    {
        _settings.Target.KillMobs = false;
        _settings.Pet.Enabled = false;
        _settings.Potions.MpPercent = 0;
        _settings.Potions.UseHp = false;
        _settings.Target.TravelHeight = 23;
    }

    private void FarmAt(Position p, bool flying = false)
    {
        _settings.Target.FarmPoints = [FarmPoint.At("Поляна", p, flying)];
        _settings.Target.FarmCenter = "Поляна";
    }

    private IBotRunner Brain => _brain ??= BotModes.Create(BotMode.FarmMobs, new ActionRunner(new GameControl(_actions, driver: Driver), NullLogger.Instance),
        Skills, _settings, new Logger { MinLevel = LogLevel.Debug }.AddSink(new ListSink(_log)).For("мозг"), random: new Random(1), land: _land);

    private void Tick() => Brain.Tick(_world.Wait(0.25).Snapshot());

    private void TickFor(double seconds)
    {
        for (var t = 0.0; t < seconds; t += 0.25)
            Tick();
    }

    private bool Logged(string text) => _log.Any(e => e.Message.Contains(text));

    private IEnumerable<string> Drives => _actions.Calls.Where(c => c.StartsWith("drive"));

    [Fact]
    public void NearStartWalksToCenterInsteadOfFlying()
    {
        // Центр на земле в 80 м (ближе «пешком, если ближе» — 150): пешком, не взлетаем
        FarmAt(new Position(80, 0, 0));

        TickFor(2);

        Assert.Equal(["drive (80,0; 0,0; h 0,0) — места"], Drives);
        Assert.True(Logged("иду туда пешком"));
        Assert.True(Logged("Дошёл"));
    }

    [Fact]
    public void WalkingTrip_JumpsOff_NoJumpsButDescents()
    {
        _settings.Walk.Jumps = false;
        FarmAt(new Position(80, 0, 0));

        TickFor(1);

        Assert.False(Driver.Options!.Costs!.Jumps);
        Assert.True(Driver.Options.Costs.Descents);
    }

    [Fact]
    public void FarStartFliesAtTravelHeightAndLands()
    {
        FarmAt(new Position(500, 0, 0));

        TickFor(2);

        Assert.Equal(["drive (500,0; 0,0; h 0,0) воздух сесть — места"], Drives);
        Assert.Equal(230, Driver.Options!.Air!.Cruise);
        Assert.True(Driver.Options.AvoidAggro);
        Assert.False(_world.Flying);
        Assert.True(Logged("лечу туда на высоте 23"));
        Assert.True(Logged("Долетел"));
    }

    [Fact]
    public void FlyingPointHoversAtItsHeight()
    {
        FarmAt(new Position(500, 300, 0), flying: true);

        TickFor(2);

        Assert.Equal(["drive (500,0; 0,0; h 300,0) воздух — места"], Drives);
        Assert.True(_world.Flying);
        Assert.Equal(new Position(500, 300, 0), _world.Position);
    }

    [Fact]
    public void WaterPointDives()
    {
        _settings.Target.FarmPoints = [FarmPoint.At("Озеро", new Position(500, -5, 0), inWater: true)];
        _settings.Target.FarmCenter = "Озеро";

        TickFor(1);

        Assert.True(Driver.Options!.Dive);
        Assert.False(Driver.Options.Land);
    }

    [Fact]
    public void WithoutFlightWalks()
    {
        _actions.Capabilities = Capabilities.All.Without(Capability.FlyTo, "нет полёта в точку");
        FarmAt(new Position(500, 0, 0));

        TickFor(2);

        Assert.Equal(["drive (500,0; 0,0; h 0,0) — места"], Drives);
        Assert.True(Logged("Лететь не умею (нет полёта в точку) — иду пешком"));
    }

    // PWC: сервер не знает, в воздухе ли перс, — водитель лететь не возьмётся: сразу пешком, без остановки бота
    [Fact]
    public void UnknownFlyingWalks()
    {
        _world.Flying = null;
        FarmAt(new Position(500, 0, 0));

        TickFor(2);

        Assert.Equal(["drive (500,0; 0,0; h 0,0) — места"], Drives);
        Assert.True(Logged("Сервер не знает, в воздухе ли перс"));
    }

    [Fact]
    public void WithoutFlyerWalksEvenFar()
    {
        // Полётника нет — пешком всегда, хоть дальше «пешком, если ближе»
        _world.HasFlyer = false;
        FarmAt(new Position(300, 0, 0));

        TickFor(2);

        Assert.Equal(["drive (300,0; 0,0; h 0,0) — места"], Drives);
        Assert.True(Logged("Полётника нет — иду пешком"));
        Assert.True(Logged("иду туда пешком"));
    }

    // Перелёт не удался, а полётника, оказывается, нет — дальше пешком
    [Fact]
    public void AirFailedWithoutFlyerWalks()
    {
        Driver.Teleport = false;
        FarmAt(new Position(500, 0, 0));
        Tick();

        _world.HasFlyer = false;
        Driver.Finish(DriveStatus.Failed, "полётника нет — «Полёт» не жму");
        TickFor(1);

        Assert.Equal(["drive (500,0; 0,0; h 0,0) воздух сесть — места", "drive (500,0; 0,0; h 0,0) — места"], Drives);
        Assert.True(Logged("иду пешком"));
    }

    [Fact]
    public void FiveAirFailsThenWalks()
    {
        Driver.Teleport = false;
        _world.HasFlyer = true;
        FarmAt(new Position(500, 0, 0));
        Tick();

        for (var i = 0; i < Trip.AirFails; i++)
        {
            Driver.Finish(DriveStatus.Failed, "застрял 5 раз");
            TickFor(0.5);
        }

        var drives = Drives.ToList();
        Assert.Equal(Trip.AirFails + 1, drives.Count);
        Assert.All(drives.Take(Trip.AirFails), d => Assert.Contains("воздух", d));
        Assert.DoesNotContain("воздух", drives.Last());
        Assert.True(Logged("дальше пешком"));
    }

    [Fact]
    public void WalkFailedStaysHere()
    {
        Driver.Teleport = false;
        FarmAt(new Position(80, 0, 0));
        Tick();

        Driver.Finish(DriveStatus.Failed, "застрял 9 раз");
        TickFor(1);

        Assert.Single(Drives);
        Assert.True(Logged("Не добрался: не дошёл: застрял 9 раз — остаюсь здесь"));
    }

    // Было: в 10 м от центра на земле взлетал и садился почти туда же
    [Fact]
    public void GroundPointInsideFarmRadiusStays()
    {
        _settings.Target.FarmRadius = 60;
        FarmAt(new Position(50, 0, 0));

        TickFor(3);

        Assert.Empty(Drives);
        Assert.False(Logged("лечу туда"));
    }

    [Fact]
    public void GroundPointOutsideFarmRadiusGoes()
    {
        _settings.Target.FarmRadius = 30;
        FarmAt(new Position(50, 0, 0));

        TickFor(2);

        Assert.Equal(["drive (50,0; 0,0; h 0,0) — места"], Drives);
    }

    // Радиус не задан — «на месте» ближе NearCenter (15 м)
    [Fact]
    public void NoFarmRadiusStaysNearCenter()
    {
        _settings.Target.FarmRadius = 0;
        FarmAt(new Position(10, 0, 0));
        TickFor(3);
        Assert.Empty(_actions.Calls);

        _brain = null;
        FarmAt(new Position(500, 0, 0));
        TickFor(1);
        Assert.StartsWith("drive (500,0; 0,0; h 0,0) воздух", _actions.Calls[0]);
    }

    // В воде над центром на земле — не «на земле»: летим, как раньше
    [Fact]
    public void InWaterInsideRadiusStillGoes()
    {
        _world.InWater = true;
        FarmAt(new Position(20, 0, 0));

        TickFor(1);

        Assert.True(Logged("лечу туда"));
    }

    [Fact]
    public void FlyingOverGroundPointLands()
    {
        _world.Flying = true;
        _world.Position = new Position(0, 100, 0);
        FarmAt(new Position(2, 0, 0));

        TickFor(2);

        Assert.Equal(["drive (2,0; 0,0; h 0,0) воздух сесть — места"], Drives);
        Assert.False(_world.Flying);
    }

    [Fact]
    public void AtGroundPointStays()
    {
        FarmAt(new Position(2, 0, 0));

        TickFor(3);

        Assert.Empty(_actions.Calls);
    }

    [Fact]
    public void NearAirPointOnGroundTakesOffToItsHeight()
    {
        _world.HasFlyer = true;
        FarmAt(new Position(30, 260, 0), flying: true);

        TickFor(2);

        Assert.Equal(["drive (30,0; 0,0; h 260,0) воздух — места"], Drives);
        Assert.True(_world.Flying);
    }

    [Fact]
    public void AtAirPointFlyingStays()
    {
        _world.HasFlyer = true;
        _world.Flying = true;
        _world.Position = new Position(1, 258, 0);
        FarmAt(new Position(0, 260, 0), flying: true);

        TickFor(3);

        Assert.Empty(_actions.Calls);
    }

    [Fact]
    public void StartPointCenterDoesNotGo()
    {
        TickFor(3);

        Assert.Empty(Drives);
    }

    [Fact]
    public void FarCenterIsVisitedToo()
    {
        FarmAt(new Position(5000, 0, 0));

        TickFor(3);

        Assert.NotEmpty(Drives);
        Assert.False(Logged("слишком далеко"));
    }

    [Fact]
    public void OnlyOncePerStart()
    {
        FarmAt(new Position(500, 0, 0));
        TickFor(3);

        _world.Position = new Position(0, 0, 0);
        TickFor(3);

        Assert.Single(Drives, d => d.EndsWith("— места"));
    }

    // Слив опыта стоит раньше, но в воздухе на полпути не начинается
    [Fact]
    public void ExpDrainWaitsUntilArrived()
    {
        Driver.Teleport = false;
        _settings.ExpDrain.Enabled = true;
        _settings.ExpDrain.MaxLevel = 10;
        _settings.ExpDrain.StartPercent = 80;
        _world.Level = 10;
        _world.Exp = 900;
        _world.ExpToLevel = 1000;
        FarmAt(new Position(500, 0, 0));

        TickFor(2);

        Assert.StartsWith("drive (500,0; 0,0; h 0,0) воздух", _actions.Calls[0]);
        Assert.False(Logged("сливаю"));
        _world.Position = new Position(500, 0, 0);
        Driver.Finish(DriveStatus.Arrived);
        TickFor(1);
        Assert.True(Logged("Долетел"));
        Assert.True(Logged("сливаю"));
    }

    // Было: слив ждал, пока перелёт решит, а бой тем временем брал моба — слив начинался только после боя
    [Fact]
    public void NearStartDrainsBeforeFight()
    {
        _settings.Target.KillMobs = true;
        _settings.ExpDrain.Enabled = true;
        _settings.ExpDrain.MaxLevel = 10;
        _settings.ExpDrain.StartPercent = 80;
        _world.Level = 10;
        _world.Exp = 900;
        _world.ExpToLevel = 1000;
        _world.AddMob(0x80000002, "Волк", 10);
        _world.HasFlyer = false;
        FarmAt(new Position(20, 0, 0));

        Tick();

        Assert.True(Logged("сливаю"));
        Assert.False(Logged("Бой:"));
    }

    // Пора сливать и есть точка для смертей — сразу туда, а не на фарм; слив начинается там, на фарм вернёт сам
    [Fact]
    public void DrainDueGoesStraightToDeathPoint()
    {
        _settings.ExpDrain.Enabled = true;
        _settings.ExpDrain.MaxLevel = 10;
        _settings.ExpDrain.StartPercent = 80;
        _settings.ExpDrain.DeathPoints = [FarmPoint.At("Смерть", new Position(0, 0, 400))];
        _settings.ExpDrain.DeathPoint = "Смерть";
        _world.Level = 10;
        _world.Exp = 900;
        _world.ExpToLevel = 1000;
        FarmAt(new Position(20, 0, 0));

        TickFor(3);

        Assert.True(Logged("точка для смертей «Смерть» в 400 м"));
        Assert.StartsWith("drive (0,0; 400,0; h 0,0) воздух сесть", _actions.Calls[0]);
        Assert.True(Logged("сливаю"));
    }

    // Пет «только на время боя» призван — перед взлётом отозвать: отзыв — каст, он сбил бы полёт
    [Fact]
    public void RecallsPetBeforeTakeOff()
    {
        _settings.Pet.Enabled = true;
        _settings.Pet.OnlyForFight = true;
        _world.SetPet(0);
        FarmAt(new Position(500, 0, 0));

        Tick();

        Assert.Equal(["recall"], _actions.Calls);
        Assert.True(Logged("перед взлётом отзываю пета"));
    }
}

