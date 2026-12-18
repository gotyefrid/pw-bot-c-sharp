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

/// <summary>Умер не от слива опыта: «встать в городе и вернуться» — или стоп, как раньше.</summary>
public class AccidentalDeathTests
{
    private static readonly ClassSkills Skills = new() { HealPet = 330, RevivePet = 329, DefaultAttack = 299, NotAttack = [167, 329, 330] };
    private static readonly Position Town = new(300, 0, 0);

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

    private string? _stop;
    private int _seen;
    // Лечение пета перезаряжается до этого времени
    private DateTime _healReadyAt;

    private sealed class ListSink(List<LogEntry> entries) : ILogSink
    {
        public void Write(LogEntry entry) => entries.Add(entry);
    }

    public AccidentalDeathTests()
    {
        _settings.Target.KillMobs = false;
        _settings.Pet.Enabled = false;
        _settings.Potions.MpPercent = 0;
        _settings.Potions.UseHp = false;
        _settings.Target.ReviveAndReturn = true;
        _settings.Target.TravelHeight = 30;
        _settings.Target.FarmPoints = [FarmPoint.At("Поляна", new Position(0, 0, 0))];
        _settings.Target.FarmCenter = "Поляна";
    }

    private IBotRunner Brain
    {
        get
        {
            if (_brain is not null)
                return _brain;
            _brain = BotModes.Create(BotMode.FarmMobs, new ActionRunner(new GameControl(_actions, driver: Driver), NullLogger.Instance), Skills, _settings,
                new Logger { MinLevel = LogLevel.Debug }.AddSink(new ListSink(_log)).For("мозг"), random: new Random(1), land: _land);
            _brain.StopRequested += reason => _stop = reason;
            return _brain;
        }
    }

    private void Tick()
    {
        if (_world.Skills.Any(s => s.Id == Skills.HealPet) && _world.Time >= _healReadyAt)
            _world.SetCooldown(Skills.HealPet, 0);
        Brain.Tick(_world.Wait(0.25).Snapshot());
        foreach (var call in _actions.Calls.Skip(_seen).ToList())
        {
            switch (call.Split(' ')[0])
            {
                // Пет: воскрешение — жив с малым HP, лечение — +40 %, призыв и отзыв — с тем же HP
                case "cast" when call == $"cast {Skills.RevivePet} 0":
                    _world.SetPet(1, hpRatio: 0.1f, summoned: false);
                    break;
                case "apply" when call.StartsWith($"apply {Skills.HealPet} "):
                    _world.SetPet(1, hpRatio: Math.Min(1f, PetHp + 0.4f));
                    _world.SetCooldown(Skills.HealPet, 1500);
                    _healReadyAt = _world.Time.AddSeconds(1.5);
                    break;
                case "summon":
                    _world.SetPet(1, hpRatio: PetHp);
                    break;
                case "recall":
                    _world.SetPet(1, hpRatio: PetHp, summoned: false);
                    break;
                case "revive-town":
                    _world.Hp = _world.MaxHp;
                    _world.Flying = false;
                    _world.Position = Town;
                    break;
            }
        }
        _seen = _actions.Calls.Count;
    }

    private bool Logged(string text) => _log.Any(e => e.Message.Contains(text));

    private float PetHp => _world.Pet!.Cages[0].HpRatio;

    // Пет включён, на фарме призван и полный; умираем — пет в таком виде
    private void DieWithPet(float hp, bool summoned, double seconds = 40)
    {
        _settings.Pet.Enabled = true;
        _settings.Pet.Cage = 1;
        _world.AddSkill(Skills.RevivePet);
        _world.AddSkill(Skills.HealPet);
        _world.SetPet(1);
        TickFor(1);

        _world.Hp = 0;
        _world.SetPet(1, hpRatio: hp, summoned: summoned);
        TickFor(seconds);
    }

    // Вызовы с «Ближнего города» до похода на место
    private List<string> InTown()
    {
        var calls = _actions.Calls.SkipWhile(c => c != "revive-town").Skip(1).ToList();
        return calls.TakeWhile(c => !c.StartsWith("drive")).ToList();
    }

    private int Drives => _actions.Calls.Count(c => c.StartsWith("drive"));

    private void TickFor(double seconds)
    {
        for (var t = 0.0; t < seconds; t += 0.25)
            Tick();
    }

    private void Die()
    {
        _world.Hp = 0;
        TickFor(15);
    }

    [Fact]
    public void RevivesAndFliesBackToFarmAtTravelHeight()
    {
        TickFor(1);

        Die();

        Assert.Contains("revive-town", _actions.Calls);
        Assert.Equal("drive (0,0; 0,0; h 0,0) воздух сесть — места", _actions.Calls.Last(c => c.StartsWith("drive")));
        Assert.Equal(300, Driver.Options!.Air!.Cruise);
        Assert.Equal(new Position(0, 0, 0), _world.Position);
        Assert.False(_world.Flying);
        Assert.True(Logged("Вернулся на место"));
        Assert.Null(_stop);
    }

    // Убили посреди похода («Старт» к фарму): поход бросается, после «Ближнего города» — свой поход на место, а не ждать старого
    [Fact]
    public void DeathDropsTripInProgress()
    {
        Driver.Teleport = false;
        _settings.Target.FarmPoints = [FarmPoint.At("Поляна", new Position(500, 0, 0))];
        TickFor(1);
        Assert.Equal(1, Drives);

        _world.Hp = 0;
        TickFor(10);

        Assert.Contains("drive (0,0; 0,0; h 0,0) стоять", _actions.Calls);
        Assert.Equal(3, Drives);
        Assert.Equal("drive (500,0; 0,0; h 0,0) воздух сесть — места", _actions.Calls.Last(c => c.StartsWith("drive")));
    }

    // Не дойти и пешком — бот останавливается: в городе он не фармит
    [Fact]
    public void TripFailedStopsBot()
    {
        _world.HasFlyer = false;
        TickFor(1);
        Driver.Teleport = false;

        _world.Hp = 0;
        TickFor(15);
        Driver.Finish(DriveStatus.Failed, "застрял 9 раз");
        TickFor(1);

        Assert.Equal("после смерти не дошёл: застрял 9 раз", _stop);
    }

    [Fact]
    public void DeadPetIsRevivedHealedAndRecalledInTownBeforeFlight()
    {
        // На месте фарма мобы могут нападать сами: воскрешать и лечить там долго и опасно — всё делаем в городе
        DieWithPet(0, summoned: false);

        var heal = $"apply {Skills.HealPet} {FakeWorld.PetWid:X}";
        Assert.Equal([$"cast {Skills.RevivePet} 0", "summon 1", heal, heal, heal, "recall"], InTown());
        // Долетели с полным петом — на месте только призвали
        Assert.True(_world.Position.HorizontalDistanceTo(new Position(0, 0, 0)) <= Trip.Arrived);
        Assert.Equal(1f, PetHp);
        Assert.Equal("summon 1", _actions.Calls.Last());
        Assert.True(Logged("Пет вылечен — отзываю"));
    }

    [Fact]
    public void OnlyGroundPetForAirSpotIsStillRevivedAndHealedInTown()
    {
        // Место в воздухе, а пет только наземный — всё равно готовим его в городе: на месте бот сядет ради него
        _settings.Target.FarmPoints = [FarmPoint.At("Поляна", new Position(0, 0, 0), flying: true)];
        _world.PetHabitat = Habitat.Ground;
        DieWithPet(0, summoned: false);

        var heal = $"apply {Skills.HealPet} {FakeWorld.PetWid:X}";
        Assert.Equal([$"cast {Skills.RevivePet} 0", "summon 1", heal, heal, heal, "recall"], InTown());
        Assert.False(Logged("пета не готовлю"));
    }

    [Fact]
    public void WoundedPetIsHealedInTown()
    {
        DieWithPet(0.5f, summoned: true);

        var heal = $"apply {Skills.HealPet} {FakeWorld.PetWid:X}";
        Assert.Equal([heal, heal, "recall"], InTown());
    }

    [Fact]
    public void FullPetInCageFliesRightAway()
    {
        DieWithPet(1, summoned: false);

        Assert.Empty(InTown());
        Assert.True(Logged("Пет готов"));
    }

    [Fact]
    public void PetNotReadyInAMinuteFliesAnyway()
    {
        // Скилл воскрешения перезаряжается дольше минуты — не стоим в городе вечно
        _world.AddSkill(Skills.RevivePet, cooldownLeftMs: 10 * 60 * 1000);
        DieWithPet(0, summoned: false, seconds: 90);

        Assert.True(Logged("пета подготовить не вышло"));
        Assert.True(_world.Position.HorizontalDistanceTo(new Position(0, 0, 0)) <= Trip.Arrived);
        Assert.Null(_stop);
    }

    [Fact]
    public void PetOffFliesAsBefore()
    {
        TickFor(1);

        Die();

        Assert.Empty(InTown());
        Assert.DoesNotContain(_log, e => e.Message.ToLowerInvariant().Contains("пет"));
    }

    [Fact]
    public void OffStopsAsBefore()
    {
        _settings.Target.ReviveAndReturn = false;
        TickFor(1);

        _world.Hp = 0;
        Tick();

        Assert.Equal("персонаж погиб", _stop);
        Assert.DoesNotContain("revive-town", _actions.Calls);
    }

    private bool FliesWithin(double minutes)
    {
        var drives = Drives;
        TickFor(minutes * 60);
        return Drives > drives;
    }

    // Встали в городе (первый живой снимок после «Ближнего города»)
    private void DieAndRevive()
    {
        _world.Hp = 0;
        TickFor(3);
    }

    [Fact]
    public void KilledAgainSoonWaitsInTownLongerEachTime()
    {
        TickFor(1);
        Die();
        Assert.True(_world.Position.HorizontalDistanceTo(new Position(0, 0, 0)) <= Trip.Arrived);

        // Убили через 3 мин — стоим 5 мин
        TickFor(3 * 60);
        DieAndRevive();
        Assert.False(FliesWithin(4.5));
        Assert.True(FliesWithin(1));
        TickFor(15);
        Assert.Contains(_log, e => e.Message.Contains("постою в городе 5 мин"));

        // И снова — 10 мин
        TickFor(60);
        DieAndRevive();
        Assert.False(FliesWithin(9.5));
        Assert.True(FliesWithin(1));
        Assert.Null(_stop);
    }

    [Fact]
    public void TenQuietMinutesResetPause()
    {
        TickFor(1);
        Die();
        TickFor(60);
        DieAndRevive();
        TickFor(6 * 60); // 5 мин в городе, долетели

        TickFor(10 * 60);
        DieAndRevive();

        Assert.True(FliesWithin(0.5));
    }

    // «Старт» над трупом, сохранённой точки нет: центром фарма станет место трупа — после «Ближнего города» возврат к нему
    [Fact]
    public void StartOverCorpseWithoutSavedPoint_ReturnsToCorpsePlace()
    {
        _settings.Target.FarmCenter = "";
        _world.Position = new Position(500, 0, 0);
        _world.Hp = 0;

        TickFor(15);

        Assert.Contains("revive-town", _actions.Calls);
        Assert.Equal("drive (500,0; 0,0; h 0,0) воздух сесть — места", _actions.Calls.Last(c => c.StartsWith("drive")));
        Assert.Equal(new Position(500, 0, 0), _world.Position);
    }

    [Fact]
    public void NoFlyerWalksBack()
    {
        _world.HasFlyer = false;
        TickFor(1);

        Die();

        Assert.Equal("drive (0,0; 0,0; h 0,0) — места", _actions.Calls.Single(c => c.StartsWith("drive")));
        Assert.Equal(new Position(0, 0, 0), _world.Position);
    }
}
