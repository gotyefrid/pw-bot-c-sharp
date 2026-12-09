using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.Brain;
using Notes.Core.Logging;
using Notes.Core.Navigation;
using Notes.Core.Profiles;
using Notes.Core.Settings;
using Notes.Core.Travel;
using Notes.Core.World;
using Notes.Tests.Fakes;
using Xunit;
using Bricks = Notes.Tests.Navigation.Bricks;

namespace Notes.Tests.Brain;

/// <summary>Сценарии части 5: последовательность подставных снимков → какие действия отправил мозг.</summary>
public class BrainScenarioTests
{
    private static readonly ClassSkills Skills = new() { HealPet = 330, RevivePet = 329, DefaultAttack = 299, NotAttack = [167, 329, 330] };

    private readonly FakeWorld _world = new();
    private readonly FakeActions _actions = new();
    private readonly List<LogEntry> _log = [];
    private readonly BotSettings _settings = new();
    private IBotRunner? _brain;
    private FakeDriver? _driver;

    /// <summary>Водитель-подделка (<see cref="FakeDriver"/>): походы — «drive …» в журнале вызовов, итог задаёт тест.</summary>
    private FakeDriver Driver => _driver ??= new(_actions, _world);

    /// <summary>Местность нового пути (<see cref="FakeLand"/>): своя — до первого хода мозга.</summary>
    private Land? _land = FakeLand.Flat();

    private PathPlanner? _planner;

    private sealed class ListSink(List<LogEntry> entries) : ILogSink
    {
        public void Write(LogEntry entry) => entries.Add(entry);
    }

    private IBotRunner Brain => _brain ??= BotModes.Create(BotMode.FarmMobs,
        new ActionRunner(new GameControl(_actions, driver: Driver), NullLogger.Instance), Skills, _settings,
        new Logger { MinLevel = LogLevel.Debug }.AddSink(new ListSink(_log)).For("мозг"), [Pickaxe], random: new Random(1), planner: _planner, land: _land);

    private const uint Pickaxe = 3073;

    private void Tick(double seconds = 0.25) => Brain.Tick(_world.Wait(seconds).Snapshot());

    private string LastCall => _actions.Calls.Last();

    private int PetPresses => _actions.Calls.Count(c => c.StartsWith("pet-attack"));

    /// <summary>Приказ пету жмётся 2–3 раза по снимкам: дожать до конца, вернуть, сколько нажатий ушло.</summary>
    // Повторы приказа — не чаще ограничителя игры (450 мс): все нажатия укладываются в секунду
    private int FinishPetOrder()
    {
        Tick();
        Tick();
        Tick();
        Tick();
        Assert.InRange(PetPresses, 2, 3);
        return PetPresses;
    }

    public BrainScenarioTests()
    {
        // По умолчанию — только то, что проверяет сценарий
        _settings.Target.KillMobs = false;
        _settings.Pet.Enabled = false;
        _settings.Potions.MpPercent = 0;
        _settings.Target.NoStartTrip = true; // «Старт» в центр фарма не летит: сценарии — не про перелёт
        Driver.Teleport = true; // походы водителя — сразу у цели: сценарии — не про ход (про ход — со своим итогом)
    }

    // ── Банки ───────────────────────────────────────────────────────────────

    [Fact]
    public void LowHpDrinksWeakestSuitablePotion()
    {
        _settings.Potions.HpPercent = 50;
        _world.Hp = 150; // 30 %
        _world.Level = 4;
        _world.AddPotion(1, 8618, 10, hp: 80, level: 5); // не по уровню
        _world.AddPotion(2, 8616, 10, hp: 50);
        _world.AddPotion(3, 8617, 10, hp: 30);

        Tick();

        Assert.Equal(["use 3"], _actions.Calls);
    }

    [Fact]
    public void PotionNotPressedOnCooldown()
    {
        _settings.Potions.HpPercent = 50;
        _world.Hp = 150;
        _world.AddPotion(3, 8617, 10, hp: 30);
        _world.HpPotionCooldownMs = 0;

        Tick();
        _world.Consume(3);
        _world.HpPotionCooldownMs = 15_000;
        for (var i = 0; i < 20; i++)
            Tick(0.25); // 5 с — банка на перезарядке

        Assert.Single(_actions.Calls);
        _world.HpPotionCooldownMs = 0;
        Tick();
        Assert.Equal(2, _actions.Calls.Count);
    }

    [Fact]
    public void NoPotionsIsLoggedOnce()
    {
        _settings.Potions.HpPercent = 50;
        _world.Hp = 100;

        for (var i = 0; i < 20; i++)
            Tick();

        Assert.Single(_log, e => e.Message.Contains("нет банок"));
        Assert.Empty(_actions.Calls);
    }

    [Fact]
    public void AutoTakesWeakestWhateverItsHealTime()
    {
        // «Авто» — самая слабая; сколько секунд банка лечит, не важно
        _settings.Potions.HpPercent = 50;
        _world.Hp = 150;
        _world.AddPotion(1, 8617, 10, hp: 30, seconds: 30);
        _world.AddPotion(2, 8616, 10, hp: 50);

        Tick();

        Assert.Equal(["use 1"], _actions.Calls);
    }

    [Fact]
    public void ChosenPotionIsDrunkInsteadOfWeakest()
    {
        _settings.Potions.HpPercent = 50;
        _settings.Potions.HpPotion = "Средняя микстура жизни";
        _world.Hp = 150;
        _world.AddPotion(1, 8617, 10, hp: 30, name: "Малая микстура жизни");
        _world.AddPotion(2, 8616, 10, hp: 50, name: "Средняя микстура жизни");

        Tick();

        Assert.Equal(["use 2"], _actions.Calls);
    }

    [Fact]
    public void MissingChosenPotionSwitchesToAutoAndIsLoggedOnce()
    {
        _settings.Potions.HpPercent = 50;
        _settings.Potions.HpPotion = "Большая микстура жизни";
        _world.Hp = 150;
        _world.AddPotion(1, 8617, 10, hp: 30, name: "Малая микстура жизни");

        Tick();
        Assert.Equal(["use 1"], _actions.Calls);
        Assert.Single(_log, e => e.Message.Contains("«Большая микстура жизни» нет в сумке"));

        // Окно узнаёт о переключении один раз
        var fallback = Brain.Part<IPotionFallback>()!;
        Assert.True(fallback.TryTakeSwitch(out var kind, out var name));
        Assert.Equal((PotionKind.Hp, "Большая микстура жизни"), (kind, name));
        Assert.False(fallback.TryTakeSwitch(out _, out _));

        // Окно ещё не успело поставить «Авто» и прислало старый выбор — в лог второй раз не пишем
        Brain.UpdateSettings(_settings);
        _world.Consume(1);
        Tick(11);
        Assert.Single(_log, e => e.Message.Contains("нет в сумке"));
    }

    [Fact]
    public void ChosenPotionAboveLevelWaitsForLevelAndKeepsChoice()
    {
        // «Малая микстура духа» с 40-го, персонаж 39-го: пьём «Авто», выбор не сбрасываем, в лог — один раз
        _settings.Potions.MpPercent = 50;
        _settings.Potions.MpPotion = "Малая микстура духа";
        _world.Mp = 10;
        _world.Level = 39;
        _world.AddPotion(1, 8642, 10, mp: 730, level: 40, name: "Малая микстура духа");
        _world.AddPotion(2, 8647, 10, mp: 40, name: "Малая микстура бодрости");

        Tick();
        Assert.Equal(["use 2"], _actions.Calls);
        Assert.Single(_log, e => e.Message.Contains("нужен ур. 40"));
        Assert.DoesNotContain(_log, e => e.Message.Contains("нет в сумке"));
        Assert.False(Brain.Part<IPotionFallback>()!.TryTakeSwitch(out _, out _));

        // Взял 40-й — пьём выбранную
        _world.Level = 40;
        Tick(11);
        Assert.Equal("use 1", LastCall);
        Assert.Single(_log, e => e.Message.Contains("нужен ур."));
    }

    [Fact]
    public void PotionsSwitchedOffAreNotDrunk()
    {
        _settings.Potions.UseHp = false;
        _settings.Potions.UseMp = false;
        _settings.Potions.HpPercent = 50;
        _settings.Potions.MpPercent = 50;
        _world.Hp = 100;
        _world.Mp = 10;
        _world.AddPotion(1, 8617, 10, hp: 30);
        _world.AddPotion(2, 8618, 10, mp: 30);

        Tick();

        Assert.Empty(_actions.Calls);
    }

    [Fact]
    public void HostDeadStopsBot()
    {
        string? stop = null;
        Brain.StopRequested += reason => stop = reason;
        _world.Hp = 0;

        Tick();

        Assert.Equal("персонаж погиб", stop);
        Assert.Empty(_actions.Calls);
    }

    // ── Пет ─────────────────────────────────────────────────────────────────

    [Fact]
    public void DeadPetIsRevivedThenSummoned()
    {
        _settings.Pet.Enabled = true;
        _world.SetPet(1, hpRatio: 0, summoned: false);
        _world.AddSkill(329);

        Tick();
        Assert.Equal("cast 329 0", LastCall);

        _world.CastingSkillId = 329;
        for (var i = 0; i < 20; i++)
            Tick(0.5); // каст ~11 с — ничего не повторяем
        Assert.Single(_actions.Calls);

        _world.SetPet(1, hpRatio: 0.1f, summoned: false);
        Tick();
        _world.CastingSkillId = 0;
        Tick();

        Assert.Equal(["cast 329 0", "summon 1"], _actions.Calls);
    }

    [Fact]
    public void BrokenReviveIsCastAgainAtOnce()
    {
        // Пока кастуется воскрешение, перса ударили и каст сорвался — жмём снова в ту же секунду, а не через 20 с
        _settings.Pet.Enabled = true;
        _world.SetPet(1, hpRatio: 0, summoned: false);
        _world.AddSkill(329);

        Tick();
        _world.CastingSkillId = 329;
        for (var i = 0; i < 10; i++)
            Tick(0.5);
        _world.CastingSkillId = 0;
        for (var i = 0; i < 4; i++)
            Tick();

        Assert.Equal(["cast 329 0", "cast 329 0"], _actions.Calls);
    }

    private static readonly PetInCage Scorpion = new(1, 1, 0) { Name = "Молодой узорчатый скорпион", Habitat = Habitat.Ground };
    private static readonly PetInCage Bee = new(2, 1, 0) { Name = "Молодая лиственная пчела", Habitat = Habitat.Air };
    private static readonly PetInCage Phoenix = new(3, 1, 0) { Name = "Крошка пылающий феникс", Habitat = Habitat.Ground | Habitat.Water | Habitat.Air };
    private static readonly PetInCage Carp = new(4, 1, 0) { Name = "Священный карп", Habitat = Habitat.Water };

    [Fact]
    public void InWaterSummonsWaterPet()
    {
        _settings.Pet.Enabled = true;
        _settings.Pet.WaterPet = "Священный карп";
        _world.InWater = true;
        _world.SetPets(null, Scorpion, Bee, Carp);

        Tick();

        Assert.Equal(["summon 4"], _actions.Calls);
    }

    [Theory]
    [InlineData(false, "summon 1")] // на земле — скорпион
    [InlineData(true, "summon 2")]  // в воздухе — пчела (скорпиона сервер не призовёт)
    public void SummonsPetThatLivesWhereHostIs(bool flying, string call)
    {
        _settings.Pet.Enabled = true;
        _world.Flying = flying;
        _world.SetPets(null, Scorpion, Bee, Phoenix);

        Tick();

        Assert.Equal([call], _actions.Calls);
    }

    [Fact]
    public void PetNotSummonedGoesToFarmCenterAndCallsAgain()
    {
        // «Здесь невозможно призвать питомца» — перс стоит вплотную к дереву: идём в центр фарма и зовём оттуда
        _settings.Pet.Enabled = true;
        _world.SetPets(null, Scorpion);
        Tick(); // центр фарма — место старта (0, 0)
        Assert.Equal(["summon 1"], _actions.Calls);

        _world.Position = new Position(20, 0, 0);
        Tick(9); // призыв не подтвердился за 8 с
        Tick();
        Assert.StartsWith("move", LastCall);
        Assert.EndsWith(" автопуть", LastCall);

        _world.Position = new Position(0, 0, 0);
        Tick();
        Tick();
        Assert.Equal("summon 1", LastCall);
    }

    [Fact]
    public void OnGroundFlyingPetIsSummonedToo()
    {
        // Летающих призывают и на земле; водного (карп в клетке раньше пчелы) — нет
        _settings.Pet.Enabled = true;
        _world.SetPets(null, Carp with { Cage = 1 }, Bee);

        Tick();

        Assert.Equal(["summon 2"], _actions.Calls);
    }

    [Fact]
    public void FlyingPetOnGroundIsSwappedForGroundOne()
    {
        // На земле призвана пчела (позвали руками), а скорпион есть — до новой цели меняем на наземного
        _settings.Pet.Enabled = true;
        _world.SetPets(2, Scorpion, Bee);

        Tick();

        Assert.Contains("recall", _actions.Calls);
        Assert.Contains(_log, e => e.Message.StartsWith("Призван пет из клетки 2, а здесь нужен из клетки 1 — отзываю"));
    }

    [Fact]
    public void FlyingPetOnGroundIsKeptWithoutGroundOne()
    {
        // Наземного нет (только карп и пчела) — пчелу на земле оставляем
        _settings.Pet.Enabled = true;
        _world.SetPets(2, Carp with { Cage = 1 }, Bee);

        Tick();

        Assert.DoesNotContain(_actions.Calls, call => call.StartsWith("summon") || call.StartsWith("recall"));
    }

    [Fact]
    public void WrongPetInAirIsSwappedBeforeNextMob()
    {
        // В воздухе призван наземный скорпион (звали на земле) — между мобами отзываем, потом зовём пчелу
        _settings.Pet.Enabled = true;
        _world.SetPets(1, Scorpion, Bee);
        _world.Flying = true;

        Tick();

        Assert.Contains("recall", _actions.Calls);
        Assert.Contains(_log, e => e.Message.StartsWith("Призван пет из клетки 1, а здесь нужен из клетки 2 — отзываю"));
    }

    [Fact]
    public void OnlyForFight_WrongPetWithoutFightIsRecalledNotSwapped()
    {
        // 04.12: бой кончился, на земле призвана пчела — меняли на скорпиона (отзыв, призыв) и через 3 с отзывали.
        // «Только на время боя», боя нет — не меняем, просто отзываем
        _settings.Pet.Enabled = true;
        _settings.Pet.OnlyForFight = true;
        _world.SetPets(2, Scorpion, Bee);

        for (var i = 0; i < 5; i++)
            Tick(1);

        Assert.Equal(["recall"], _actions.Calls);
        Assert.DoesNotContain(_log, e => e.Message.Contains("позову нужного"));
    }

    [Fact]
    public void WrongPetIsKeptDuringFight()
    {
        // Бой уже идёт — пета не меняем, сменим после
        _settings.Pet.Enabled = true;
        _settings.Combat.UseSkill = true;
        _world.AddSkill(299);
        _world.SetPets(1, Scorpion, Bee);
        _world.Flying = true;
        _world.TargetWid = _world.AddMob(0x80000001, "Волк", 5, targetWid: FakeWorld.HostWid).Wid;

        Tick();

        Assert.DoesNotContain("recall", _actions.Calls);
    }

    [Fact]
    public void ChosenPetByNameWinsOverFirstSuitable()
    {
        _settings.Pet.Enabled = true;
        _settings.Pet.AirPet = "Крошка пылающий феникс";
        _world.Flying = true;
        _world.SetPets(null, Scorpion, Bee, Phoenix);

        Tick();

        Assert.Equal(["summon 3"], _actions.Calls);
    }

    [Fact]
    public void NoPetForAirMeansNoSummonAndSaysWhy()
    {
        _settings.Pet.Enabled = true;
        _world.Flying = true;
        _world.SetPets(null, Scorpion);

        Tick();

        Assert.Empty(_actions.Calls);
        Assert.Contains(_log, e => e.Message == "Нет питомца, которого можно призвать в воздухе — пета пропускаю");
    }

    [Fact]
    public void UnknownHabitatFallsBackToCageNumber()
    {
        // 1.3.6: где живут питомцы — неизвестно, зовём из клетки настроек, как раньше
        _settings.Pet.Enabled = true;
        _settings.Pet.Cage = 2;
        _world.Flying = true;
        _world.SetPets(null, new PetInCage(1, 1, 0), new PetInCage(2, 1, 0));

        Tick();

        Assert.Equal(["summon 2"], _actions.Calls);
    }

    [Fact]
    public void HungryPetFedThenPauseWhileStillHungry()
    {
        _settings.Pet.Enabled = true;
        _world.SetPet(1, hunger: 1);
        _world.AddFood(0, 12842, 150, loyalty: 10);

        Tick();
        Assert.Equal(["use 0"], _actions.Calls);
        _world.Consume(0);

        // Сытость ещё не обновилась — 25 с снимков «голоден», корм не отправляется
        for (var i = 0; i < 100; i++)
            Tick(0.25);
        Assert.Single(_actions.Calls);

        Tick(6);
        Assert.Equal(2, _actions.Calls.Count);
    }

    [Fact]
    public void ChosenFoodIsFed()
    {
        _settings.Pet.Enabled = true;
        _settings.Pet.Food = "Зеленая трава";
        _world.SetPet(1, hunger: 1);
        _world.AddFood(0, 8796, 150, loyalty: 10, "Чистая вода");
        _world.AddFood(4, 9757, 3, loyalty: 20, "Зеленая трава");

        Tick();

        Assert.Equal(["use 4"], _actions.Calls);
    }

    [Fact]
    public void ChosenFoodMissingIsReplacedAndSaid()
    {
        _settings.Pet.Enabled = true;
        _settings.Pet.Food = "Зеленая трава";
        _world.SetPet(1, hunger: 1);
        _world.AddFood(0, 8796, 150, loyalty: 10, "Чистая вода");

        Tick();

        Assert.Equal(["use 0"], _actions.Calls);
        Assert.Contains(_log, e => e.Message == "Корма «Зеленая трава» нет в сумке — кормлю «Чистая вода»");
    }

    [Fact]
    public void FeedingOffMeansNoFood()
    {
        _settings.Pet.Enabled = true;
        _settings.Pet.Feed = false;
        _world.SetPet(1, hunger: 1);
        _world.AddFood(0, 8796, 150, loyalty: 10, "Чистая вода");

        for (var i = 0; i < 10; i++)
            Tick(1);

        Assert.Empty(_actions.Calls);
        Assert.DoesNotContain(_log, e => e.Message.Contains("корм"));
    }

    [Fact]
    public void RefusedFoodIsNotNoFood()
    {
        _settings.Pet.Enabled = true;
        _world.SetPet(1, hunger: 1);
        _world.AddFood(0, 12842, 150, loyalty: 10);

        Tick();
        for (var i = 0; i < 20; i++)
            Tick(0.25); // стопка не уменьшилась — отказ

        Assert.DoesNotContain(_log, e => e.Message.Contains("нет корма"));
        Tick(10);
        Assert.Equal(2, _actions.Calls.Count); // через 10 с — ещё попытка тем же кормом
    }

    [Fact]
    public void LowPetHpIsHealed()
    {
        _settings.Pet.Enabled = true;
        _settings.Pet.HealPercent = 70;
        _world.SetPet(1, hpRatio: 0.5f);
        _world.AddSkill(330);

        Tick();

        Assert.Equal($"apply 330 {FakeWorld.PetWid:X}", LastCall);
    }

    [Fact]
    public void PetIsNotHealedWithoutMana()
    {
        _settings.Pet.Enabled = true;
        _settings.Pet.HealPercent = 70;
        _world.SetPet(1, hpRatio: 0.5f);
        _world.Mp = 10;
        _world.AddSkill(330, mana: 15);

        Tick();

        Assert.DoesNotContain(_actions.Calls, c => c.StartsWith("apply 330"));
        Assert.Contains(_log, e => e.Message == "Скилл «скилл 330» пропускаю: мало маны: 10 из 15");

        _world.Mp = 300;
        Tick(1);
        Assert.Equal($"apply 330 {FakeWorld.PetWid:X}", LastCall);
    }

    [Fact]
    public void NoPetAtAllMeansNoPetActionsAndNoPetLog()
    {
        // Не друид: петов нет, а галочка «пет» включена по умолчанию
        _settings.Pet.Enabled = true;
        _settings.Target.KillMobs = true;
        _settings.Combat.UseSkill = true;
        _settings.Potions.HpPercent = 90;
        _world.Hp = 300;
        _world.AddPotion(1, 8617, 5, hp: 30);
        _world.AddSkill(299);
        _world.TargetWid = _world.AddMob(0x80000001, "Волк", 5).Wid;

        for (var i = 0; i < 10; i++)
            Tick();

        Assert.Contains("use 1", _actions.Calls);
        Assert.Contains("apply 299 0", _actions.Calls);
        Assert.DoesNotContain(_actions.Calls, c => c.StartsWith("summon") || c.StartsWith("pet") || c == "cast 329 0");
        Assert.DoesNotContain(_log, e => e.Message.ToLowerInvariant().Contains("пет"));
    }

    [Fact]
    public void PetDisabledIsIgnoredEvenIfPresent()
    {
        _world.SetPet(1, hpRatio: 0, summoned: false);
        _world.AddSkill(329);

        for (var i = 0; i < 5; i++)
            Tick();

        Assert.Empty(_actions.Calls);
    }

    // ── Цель и бой ──────────────────────────────────────────────────────────

    [Fact]
    public void MobAttackingPetIsTargetedEvenIfNotInList()
    {
        _settings.Target.KillMobs = true;
        _settings.Target.UseMobList = true;
        _settings.Target.MobNames = ["Волк"];
        _world.SetPet(1);
        _world.AddMob(0x80000001, "Волк", 5);
        var bear = _world.AddMob(0x80000002, "Медведь", 12, targetWid: FakeWorld.PetWid);

        Tick();

        Assert.Equal($"select {bear.Wid:X}", LastCall);
    }

    [Fact]
    public void EmptyMobListMeansOnlyAttackers()
    {
        // Галка «только из списка», список пуст: сами никого не выбираем — но напавшего бьём
        _settings.Target.KillMobs = true;
        _settings.Target.UseMobList = true;
        _world.AddMob(0x80000001, "Волк", 5);

        Tick();
        Assert.DoesNotContain(_actions.Calls, c => c.StartsWith("select"));
        Assert.Equal("ищу цель: список мобов пуст — бью только напавших", Brain.Status);

        var bear = _world.AddMob(0x80000002, "Медведь", 8, targetWid: FakeWorld.HostWid);
        Tick();
        Assert.Equal($"select {bear.Wid:X}", LastCall);
    }

    [Fact]
    public void MobListByNameNearestOfThatName()
    {
        _settings.Target.KillMobs = true;
        _settings.Target.UseMobList = true;
        _settings.Target.MobNames = ["волк"];
        _world.AddMob(0x80000001, "Медведь", 5);
        _world.AddMob(0x80000002, "Волк", 25);
        var nearWolf = _world.AddMob(0x80000003, "Волк", 15);
        _world.AddMob(0x80000004, "Волк", 30);

        Tick();

        Assert.Equal($"select {nearWolf.Wid:X}", LastCall);
    }

    [Fact]
    public void MobsOutsideFarmRadiusAreIgnored()
    {
        _settings.Target.KillMobs = true;
        _settings.Target.FarmRadius = 30;
        _world.AddMob(0x80000001, "Волк", 40);
        var inside = _world.AddMob(0x80000002, "Волк", 25);

        Tick();

        Assert.Equal($"select {inside.Wid:X}", LastCall);
    }

    [Fact]
    public void RadiusCountsFromStartNotFromWhereHostWalked()
    {
        _settings.Target.KillMobs = true;
        _settings.Target.FarmRadius = 30;
        Tick(); // точка старта — (0, 0)

        // Перс убежал на 50 м: моб рядом с ним (55 м от старта) — нельзя, моб в 20 м от старта — можно
        _world.Position = new Position(50, 0, 0);
        _world.Npcs.Add(new NpcInfo(0, 0x80000001, NpcKind.Mob, NpcState.Standing, 0, new Position(55, 0, 0), "Волк", 0));
        _world.Npcs.Add(new NpcInfo(0, 0x80000002, NpcKind.Mob, NpcState.Standing, 0, new Position(20, 0, 0), "Волк", 0));
        Tick();

        Assert.Equal("select 80000002", LastCall);
    }

    [Fact]
    public void NothingInRadiusMeansWait()
    {
        _settings.Target.KillMobs = true;
        _settings.Target.FarmRadius = 30;
        _world.AddMob(0x80000001, "Волк", 45);

        Tick();

        Assert.Empty(_actions.Calls);
        Assert.Contains("в радиусе 30 м", Brain.Status);
    }

    [Fact]
    public void AggressorOutsideRadiusIsStillFought()
    {
        _settings.Target.KillMobs = true;
        _settings.Target.FarmRadius = 30;
        var bear = _world.AddMob(0x80000001, "Медведь", 45, targetWid: FakeWorld.HostWid);

        Tick();

        Assert.Equal($"select {bear.Wid:X}", LastCall);
    }

    [Fact]
    public void ZeroRadiusIsUnlimited()
    {
        _settings.Target.KillMobs = true;
        _settings.Target.FarmRadius = 0;
        var far = _world.AddMob(0x80000001, "Волк", 300);

        Tick();

        Assert.Equal($"select {far.Wid:X}", LastCall);
    }

    [Fact]
    public void RestartSetsNewStartPoint()
    {
        _settings.Target.KillMobs = true;
        _settings.Target.FarmRadius = 30;
        _settings.Target.ReturnToCenter = false;
        Tick(); // старт в (0, 0)
        _world.Position = new Position(100, 0, 0);
        _world.Npcs.Add(new NpcInfo(0, 0x80000001, NpcKind.Mob, NpcState.Standing, 0, new Position(110, 0, 0), "Волк", 0));
        Tick();
        Assert.Empty(_actions.Calls);

        Brain.Reset(); // Стоп → Старт уже здесь
        Tick();

        Assert.Equal("select 80000001", LastCall);
    }

    [Fact]
    public void DeadMobsAndNpcsAreNotTargets()
    {
        _settings.Target.KillMobs = true;
        _world.AddMob(0x80000001, "Волк", 3, state: NpcState.Dead);
        _world.Npcs.Add(new NpcInfo(0, 0x80000002, NpcKind.Npc, NpcState.Standing, 0, new Position(2, 0, 0), "Отшельник", 0));
        var alive = _world.AddMob(0x80000003, "Волк", 20);

        Tick();

        Assert.Equal($"select {alive.Wid:X}", LastCall);
    }

    [Fact]
    public void SkillNotResentWhileApproaching()
    {
        _settings.Target.KillMobs = true;
        _settings.Combat.UseSkill = true;
        _world.AddSkill(299);
        _world.TargetWid = _world.AddMob(0x80000001, "Волк", 30).Wid;

        for (var i = 0; i < 4; i++)
            Tick(0.3); // перс идёт к цели

        Assert.Equal(["apply 299 0"], _actions.Calls);
    }

    [Fact]
    public void NothingSentWhileCasting()
    {
        _settings.Target.KillMobs = true;
        _settings.Combat.UseSword = true;
        _world.TargetWid = _world.AddMob(0x80000001, "Волк", 3).Wid;
        _world.Casting = true;

        Tick();

        Assert.Empty(_actions.Calls);
    }

    [Fact]
    public void SwordEverySecond()
    {
        _settings.Target.KillMobs = true;
        _settings.Combat.UseSword = true;
        _world.TargetWid = _world.AddMob(0x80000001, "Волк", 3, hp: 500).Wid;

        for (var i = 0; i < 40; i++)
            Tick(0.25); // 10 с

        Assert.Equal(10, _actions.Calls.Count(c => c == "attack"));
    }

    [Fact]
    public void ComeCloserWhenSwordOff()
    {
        _settings.Target.KillMobs = true;
        _settings.Combat.ComeCloser = true;
        _settings.Combat.ComeCloserDistance = 8;
        _world.TargetWid = _world.AddMob(0x80000001, "Волк", 20).Wid;

        Tick();

        Assert.StartsWith("move", LastCall);
        Assert.Contains("(14,0;", LastCall); // 20 м до моба → точка в 6 м от него (8 − запас 2)
    }

    [Fact]
    public void ComeCloserInAirFliesDownToMob()
    {
        // Перс висит в 30 м над землёй: обычный ход в полёте высоту не меняет — летим в точку с высотой у моба
        _settings.Target.KillMobs = true;
        _settings.Combat.ComeCloser = true;
        _settings.Combat.ComeCloserDistance = 8;
        _world.Flying = true;
        _world.Position = new Position(0, 30, 0);
        _world.TargetWid = _world.AddMob(0x80000001, "Волк", 20).Wid;

        Tick();

        Assert.Equal("fly (16,7; 0,0; h 5,0)", LastCall); // 6 м до моба по прямой, с высотой
    }

    [Fact]
    public void ComeCloserInAirCountsHeight()
    {
        // Моб почти под нами (3 м в сторону), но на 40 м ниже — в воздухе это не «рядом»: подлетаем, а не бьём сверху
        _settings.Target.KillMobs = true;
        _settings.Combat.ComeCloser = true;
        _settings.Combat.ComeCloserDistance = 8;
        _world.Flying = true;
        _world.Position = new Position(0, 40, 0);
        _world.TargetWid = _world.AddMob(0x80000001, "Оса", 3).Wid;

        Tick();

        Assert.Equal("fly (2,6; 0,0; h 6,0)", LastCall); // 6 м до моба по прямой
    }

    [Fact]
    public void ComeCloserInWaterSwimsDownToMob()
    {
        // Как в игре 08.10: черепаха на дне, 6 м в сторону и 8 м ниже. Обычный ход в воде держит глубину — перс висел над ней;
        // плывём в точку с высотой, а «рядом» считаем по прямой
        _settings.Target.KillMobs = true;
        _settings.Combat.ComeCloser = true;
        _settings.Combat.ComeCloserDistance = 8;
        _world.InWater = true;
        _world.Position = new Position(0, 8, 0);
        _world.TargetWid = _world.AddMob(0x80000001, "Горная черепаха", 6).Wid;

        Tick();

        Assert.Equal("fly (2,4; 0,0; h 4,8)", LastCall); // 6 м до моба по прямой, с высотой
    }

    [Fact]
    public void ComeCloserInWaterWithoutPointMoveKeepsOldWay()
    {
        // Сервер не умеет ход в точку с высотой — в воде как раньше: по горизонтали моб рядом, не плывём
        _settings.Target.KillMobs = true;
        _settings.Combat.ComeCloser = true;
        _settings.Combat.ComeCloserDistance = 8;
        _actions.Capabilities = Capabilities.All.Without(Capability.FlyTo, "тест");
        _world.InWater = true;
        _world.Position = new Position(0, 8, 0);
        _world.TargetWid = _world.AddMob(0x80000001, "Горная черепаха", 6).Wid;

        Tick();

        Assert.DoesNotContain(_actions.Calls, call => call.StartsWith("fly") || call.StartsWith("move"));
    }

    [Fact]
    public void ComeCloserOnGroundUnderLedgeDoesNotRun()
    {
        // На земле моб на уступе прямо над нами (1 м в сторону, 20 м выше) — ближе пешком не подойти, не бегаем на месте
        _settings.Target.KillMobs = true;
        _settings.Combat.ComeCloser = true;
        _settings.Combat.ComeCloserDistance = 8;
        var mob = _world.AddMob(0x80000001, "Волк", 1);
        _world.Replace(mob, m => m with { Position = new Position(1, 20, 0) });
        _world.TargetWid = mob.Wid;

        Tick();

        Assert.DoesNotContain(_actions.Calls, call => call.StartsWith("move"));
    }

    [Fact]
    public void ComeCloserOnGroundCountsHeight()
    {
        // Было: моб в 7 м по карте, но на 6 м выше (9 м по прямой) считался в 8 м — бил не доставая
        _settings.Target.KillMobs = true;
        _settings.Combat.ComeCloser = true;
        _settings.Combat.ComeCloserDistance = 8;
        var mob = _world.AddMob(0x80000001, "Волк", 7);
        _world.Replace(mob, m => m with { Position = new Position(7, 6, 0) });
        _world.TargetWid = mob.Wid;

        Tick();

        Assert.StartsWith("move", LastCall);
    }

    [Fact]
    public void ComeCloserOnGroundWalksUnderHighMob()
    {
        // Моб на скале: 10 м по карте, 20 м выше — подходим под него
        _settings.Target.KillMobs = true;
        _settings.Combat.ComeCloser = true;
        _settings.Combat.ComeCloserDistance = 8;
        var mob = _world.AddMob(0x80000001, "Волк", 10);
        _world.Replace(mob, m => m with { Position = new Position(10, 20, 0) });
        _world.TargetWid = mob.Wid;

        Tick();

        Assert.StartsWith("move", LastCall);
    }

    [Fact]
    public void ComeCloserGoesStraight()
    {
        // Подход к мобу — по прямой, без автопути клиента: препятствия обходит свой путь
        _settings.Target.KillMobs = true;
        _settings.Combat.ComeCloser = true;
        _world.TargetWid = _world.AddMob(0x80000001, "Волк", 20).Wid;

        Tick();

        Assert.StartsWith("move", LastCall);
        Assert.DoesNotContain(" автопуть", LastCall);
    }

    [Fact]
    public void ComeCloserFirstThenSkill()
    {
        // Строго по очереди: бег и скилл «как кнопкой» разом перебивают работы клиента (падение 1.4.6)
        _settings.Target.KillMobs = true;
        _settings.Combat.ComeCloser = true;
        _settings.Combat.ComeCloserDistance = 8;
        _settings.Combat.UseSkill = true;
        _settings.Combat.AttackSkillId = 299;
        _world.AddSkill(299);
        var mob = _world.AddMob(0x80000001, "Волк", 20);
        _world.TargetWid = mob.Wid;

        Tick();
        Tick(1);
        Assert.Single(_actions.Calls, c => c.StartsWith("move"));
        Assert.DoesNotContain(_actions.Calls, c => c.StartsWith("apply"));

        // Добежали: моб в 7 м — теперь скилл
        _world.Position = new Position(13, 0, 0);
        Tick();
        Tick();
        Assert.Equal("apply 299 0", LastCall);
    }

    [Fact]
    public void NoRunningWhileSkillPending()
    {
        // Скилл ушёл, моб отошёл дальше — пока скилл ждёт подтверждения, не бежим поверх него
        _settings.Target.KillMobs = true;
        _settings.Combat.ComeCloser = true;
        _settings.Combat.ComeCloserDistance = 8;
        _settings.Combat.UseSkill = true;
        _settings.Combat.AttackSkillId = 299;
        _world.AddSkill(299);
        var mob = _world.AddMob(0x80000001, "Волк", 5);
        _world.TargetWid = mob.Wid;
        Tick();
        Tick();
        Assert.Equal("apply 299 0", LastCall);

        _world.Replace(mob, m => m with { Position = new Position(20, 0, 0) });
        Tick(1);

        Assert.DoesNotContain(_actions.Calls, c => c.StartsWith("move"));
    }

    [Fact]
    public void ComeCloserRetargetsWhenMobRunsAway()
    {
        _settings.Target.KillMobs = true;
        _settings.Combat.ComeCloser = true;
        _settings.Combat.ComeCloserDistance = 8;
        var mob = _world.AddMob(0x80000001, "Волк", 20);
        _world.TargetWid = mob.Wid;
        Tick();
        Assert.Contains("(14,0;", LastCall);

        // Моб отбежал на 2 м — к старой точке бежим дальше; ещё на 5 м — сразу к новому месту
        _world.Replace(mob, m => m with { Position = new Position(22, 0, 0) });
        Tick(1.5);
        Assert.Single(_actions.Calls, c => c.StartsWith("move"));

        _world.Replace(mob, m => m with { Position = new Position(27, 0, 0) });
        Tick(1.5);
        Assert.Contains("(21,0;", LastCall);
        Assert.Equal(2, _actions.Calls.Count(c => c.StartsWith("move")));
    }

    [Fact]
    public void PetOrderedToAttackTargetSecondAfterSelecting()
    {
        _settings.Target.KillMobs = true;
        _settings.Pet.Enabled = true;
        _world.SetPet(1);
        _world.TargetWid = _world.AddMob(0x80000001, "Волк", 10).Wid;

        // Цель только что выбрана — пету пока не приказываем
        Tick();
        Assert.DoesNotContain(_actions.Calls, c => c.StartsWith("pet-attack"));

        Tick(0.5);
        Assert.DoesNotContain(_actions.Calls, c => c.StartsWith("pet-attack"));

        Tick(0.5);
        Assert.Equal("pet-attack 80000001", LastCall);
    }

    [Fact]
    public void StandingPetWithLeftoverTargetIsOrdered()
    {
        // Цель у пета осталась от прошлого боя, а возродившийся моб — с тем же WID: пет стоит «с целью», но не бьёт
        _settings.Target.KillMobs = true;
        _settings.Pet.Enabled = true;
        _world.SetPet(1);
        var pet = _world.Npcs.Single(n => n.Kind == NpcKind.Pet);
        _world.Replace(pet, p => p with { TargetWid = 0x80000001 });
        _world.TargetWid = _world.AddMob(0x80000001, "Волк", 10).Wid;

        Tick();
        Tick(1);
        Assert.Equal("pet-attack 80000001", LastCall);
        var presses = FinishPetOrder();

        // Побежал к мобу — приказ принят, больше не повторяем
        _world.Replace(pet, p => p with { State = NpcState.Moving });
        Tick(1);
        Tick(6);
        Assert.Equal(presses, PetPresses);
    }

    [Fact]
    public void FarMobGivesPetTimeToRunBeforeOrderIsRepeated()
    {
        // Цель у пета меняется, только когда он добежал: моб в 38 м от пета — бежать ~9 с, повторять приказ раньше незачем
        _settings.Target.KillMobs = true;
        _settings.Pet.Enabled = true;
        _world.SetPet(1);
        var pet = _world.Npcs.Single(n => n.Kind == NpcKind.Pet);
        _world.TargetWid = _world.AddMob(0x80000001, "Волк", 40, hp: 100).Wid;

        Tick();
        Tick(1);
        Assert.Equal("pet-attack 80000001", LastCall);
        var presses = FinishPetOrder();

        _world.Replace(pet, p => p with { State = NpcState.Moving });
        for (var i = 0; i < 9; i++)
            Tick(1);
        Assert.Equal(presses, PetPresses);

        // Добежал и бьёт — цель у пета наш моб: приказ подтверждён, повторов нет
        _world.Replace(pet, p => p with { State = NpcState.Casting, TargetWid = 0x80000001 });
        Tick(1);
        Tick(6);
        Assert.Equal(presses, PetPresses);
    }

    [Fact]
    public void NearMobOrderIsRepeatedSoonIfPetIgnoresIt()
    {
        // Моб рядом с петом: срок короткий (4 с) — пет не послушался, через 5 с приказ повторяется
        _settings.Target.KillMobs = true;
        _settings.Pet.Enabled = true;
        _world.SetPet(1);
        _world.TargetWid = _world.AddMob(0x80000001, "Волк", 3, hp: 100).Wid;

        Tick();
        Tick(1);
        var presses = FinishPetOrder();
        // Последнее нажатие — через 1 с после первого (повторы не чаще 450 мс): срок 4 с вышел, и 5 с с прошлого приказа прошли
        Tick(4.25);

        // Новый приказ — его первое нажатие
        Assert.Equal(presses + 1, PetPresses);
    }

    [Fact]
    public void MobGivenUpAfterTimeout()
    {
        _settings.Target.KillMobs = true;
        _settings.Target.MobTimeoutSeconds = 120;
        _settings.Combat.UseSword = true;
        var stuck = _world.AddMob(0x80000001, "Волк", 3);
        var other = _world.AddMob(0x80000002, "Волк", 8);
        _world.TargetWid = stuck.Wid;

        Tick();
        Tick(121);

        Assert.Contains("unselect", _actions.Calls);
        _world.TargetWid = 0;
        Tick(2.5);
        Assert.Equal($"select {other.Wid:X}", LastCall);
    }

    [Fact]
    public void MobGivenUpWhenHpDoesNotDrop()
    {
        // Бьём, а HP не падает (не достаём: моб в воде, в текстурах) — бросаем через 30 с, не ждём общий лимит
        _settings.Target.KillMobs = true;
        _settings.Target.MobTimeoutSeconds = 120;
        _settings.Combat.UseSword = true;
        var stuck = _world.AddMob(0x80000001, "Черепаха", 3, hp: 500);
        var other = _world.AddMob(0x80000002, "Волк", 8);
        _world.TargetWid = stuck.Wid;

        Tick();
        // Отхил моба не сбивает счёт: важно, что HP не стало ниже, чем было
        _world.Replace(stuck, m => m with { Hp = 520 });
        Tick(29);
        Assert.DoesNotContain("unselect", _actions.Calls);

        Tick(1.5);
        Assert.Contains("unselect", _actions.Calls);
        Assert.Contains(_log, e => e.Message.Contains("HP не падает"));
        _world.TargetWid = 0;
        Tick(2.5);
        Assert.Equal($"select {other.Wid:X}", LastCall);
    }

    [Fact]
    public void SlowlyDroppingHpKeepsFight()
    {
        _settings.Target.KillMobs = true;
        _settings.Target.MobTimeoutSeconds = 120;
        _settings.Combat.UseSword = true;
        var mob = _world.AddMob(0x80000001, "Медведь", 3, hp: 500);
        _world.TargetWid = mob.Wid;

        Tick();
        for (var hp = 490; hp > 400; hp -= 10)
        {
            _world.Replace(mob, m => m with { Hp = hp });
            Tick(10);
        }

        Assert.DoesNotContain("unselect", _actions.Calls);
        Assert.DoesNotContain(_log, e => e.Message.Contains("HP не падает"));
    }

    // ── Каст без цели ───────────────────────────────────────────────────────

    [Fact]
    public void AttackCastAfterMobDeathIsCancelledOncePerCast()
    {
        // Каст атаки ещё идёт, а моб умер — бить некого: прерываем один раз, даже если прерывание не подтвердилось
        KillMobForLoot();
        _world.Casting = true;
        _world.CastingSkillId = 299;
        Tick();
        Tick();
        Tick(3);
        Assert.Single(_actions.Calls, c => c == "cancel");
        Assert.Contains(_log, e => e.Message.Contains("Живой цели нет"));

        // Следующий такой каст — снова
        _world.Casting = false;
        _world.CastingSkillId = 0;
        Tick();
        _world.Casting = true;
        _world.CastingSkillId = 299;
        Tick();
        Assert.Equal(2, _actions.Calls.Count(c => c == "cancel"));
    }

    [Fact]
    public void AttackCastAtLiveTargetIsKept()
    {
        _settings.Target.KillMobs = true;
        _settings.Combat.UseSkill = true;
        _world.TargetWid = _world.AddMob(0x80000001, "Волк", 2, hp: 100).Wid;
        _world.Casting = true;
        _world.CastingSkillId = 299;

        Tick();
        Tick();

        Assert.DoesNotContain("cancel", _actions.Calls);
    }

    [Theory]
    [InlineData(330)] // лечение пета — цель ему не нужна
    [InlineData(null)] // какой скилл кастуется, не видно
    public void OtherCastWithoutTargetIsKept(int? skill)
    {
        _world.Casting = true;
        _world.CastingSkillId = skill;

        Tick();

        Assert.DoesNotContain("cancel", _actions.Calls);
    }

    // ── Макрос ──────────────────────────────────────────────────────────────

    [Fact]
    public void ComboPressesRowsTopDown()
    {
        // Связка: «Огненный шар» пока готов, на перезарядке — «Молния»; строку «добить» (HP моба < 30 %) не трогаем
        _settings.Target.KillMobs = true;
        _settings.Combat.UseSkill = true;
        _settings.Combat.UseCombo = true;
        _settings.Combat.Combo =
        [
            new ComboRow { SkillId = 3, Conditions = [new ComboCondition { Check = ComboCheck.MobHp, Below = true, Value = 30 }] },
            new ComboRow { SkillId = 1 },
            new ComboRow { SkillId = 2 },
        ];
        _world.AddSkill(1);
        _world.AddSkill(2);
        _world.AddSkill(3);
        var mob = _world.AddMob(0x80000001, "Волк", 2, hp: 100);
        _world.Replace(mob, m => m with { MaxHp = 100 });
        _world.TargetWid = mob.Wid;

        Tick();
        Tick();
        Assert.Equal("apply 1 0", LastCall);

        // Шар ушёл на перезарядку — подтверждён; дальше молния
        _world.Skills[0] = _world.Skills[0] with { CooldownLeftMs = 3000 };
        Tick();
        Tick();
        Assert.Equal("apply 2 0", LastCall);

        // Моб почти умер — добивание
        _world.Skills[1] = _world.Skills[1] with { CooldownLeftMs = 3000 };
        _world.Replace(mob, m => m with { Hp = 20 });
        Tick();
        Tick();
        Assert.Equal("apply 3 0", LastCall);
    }

    [Fact]
    public void ComboWaitRowHoldsSword()
    {
        // Строка «ждать» на перезарядке: ниже не смотрим и меч не жмём — ждём её
        _settings.Target.KillMobs = true;
        _settings.Combat.UseSkill = true;
        _settings.Combat.UseSword = true;
        _settings.Combat.UseCombo = true;
        _settings.Combat.Combo = [new ComboRow { SkillId = 1, WaitReady = true }, new ComboRow { SkillId = 2 }];
        _world.AddSkill(1, cooldownLeftMs: 2000);
        _world.AddSkill(2);
        _world.TargetWid = _world.AddMob(0x80000001, "Волк", 2, hp: 100).Wid;

        Tick();
        Tick();

        Assert.DoesNotContain(_actions.Calls, c => c.StartsWith("apply") || c.StartsWith("attack"));
    }

    [Fact]
    public void ComboSkipsRowWithoutChiAndLogsIt()
    {
        // На «Удар дракона» нужно 100 ярости, есть 30 — не стоим, бьём следующей строкой; в лог — почему
        _settings.Target.KillMobs = true;
        _settings.Combat.UseSkill = true;
        _settings.Combat.UseCombo = true;
        _settings.Combat.Combo = [new ComboRow { SkillId = 1, WaitReady = true }, new ComboRow { SkillId = 2 }];
        _world.Chi = 30;
        _world.AddSkill(1, chi: 100);
        _world.AddSkill(2);
        _world.TargetWid = _world.AddMob(0x80000001, "Волк", 2, hp: 100).Wid;

        Tick();
        Tick();
        Tick();

        Assert.Equal("apply 2 0", LastCall);
        Assert.DoesNotContain(_actions.Calls, c => c == "apply 1 0");
        Assert.Single(_log, e => e.Level == LogLevel.Info && e.Message == "Скилл «скилл 1» пропускаю: мало ярости: 30 из 100");

        // Ярость набралась — строка снова в ходу
        _world.Skills[1] = _world.Skills[1] with { CooldownLeftMs = 3000 };
        _world.Chi = 120;
        Tick();
        Tick();
        Assert.Equal("apply 1 0", LastCall);
    }

    [Fact]
    public void AttackSkillWithoutManaFallsBackToSword()
    {
        _settings.Target.KillMobs = true;
        _settings.Combat.UseSkill = true;
        _settings.Combat.UseSword = true;
        _settings.Combat.AttackSkillId = 299;
        _world.Mp = 20;
        _world.AddSkill(299, mana: 40.6f);
        _world.TargetWid = _world.AddMob(0x80000001, "Волк", 2, hp: 100).Wid;

        Tick();
        Tick();

        Assert.DoesNotContain(_actions.Calls, c => c.StartsWith("apply"));
        Assert.Contains(_actions.Calls, c => c.StartsWith("attack"));
        Assert.Contains(_log, e => e.Message == "Скилл «скилл 299» пропускаю: мало маны: 20 из 41");
    }

    [Fact]
    public void EmptyComboFallsBackToSword()
    {
        _settings.Target.KillMobs = true;
        _settings.Combat.UseSkill = true;
        _settings.Combat.UseSword = true;
        _settings.Combat.UseCombo = true;
        _world.TargetWid = _world.AddMob(0x80000001, "Волк", 2, hp: 100).Wid;

        Tick();
        Tick();

        Assert.DoesNotContain(_actions.Calls, c => c.StartsWith("apply"));
        Assert.Contains(_log, e => e.Message.Contains("Связка скиллов пуста"));
    }

    // ── Лут ─────────────────────────────────────────────────────────────────

    [Fact]
    public void LootGoesStraightToItemSkippingResources()
    {
        _settings.Target.KillMobs = true;
        _settings.Combat.UseSword = true;
        _settings.Loot.Enabled = true;
        _settings.Loot.Attempts = 4;
        var mob = _world.AddMob(0x80000001, "Волк", 10, hp: 100);
        _world.TargetWid = mob.Wid;
        Tick();

        // Моб умер в 10 м; рядом с ним ресурс и мех
        _world.Replace(mob, m => m with { State = NpcState.Dead });
        _world.TargetWid = 0;
        _world.Ground.Add(new GroundItem(0, 0xC0000001, 3089, GroundItemKind.Resource, new Position(10, 0, 0), "Шахта угля"));
        _world.Ground.Add(new GroundItem(0, 0xC0000002, 8094, GroundItemKind.Item, new Position(11, 0, 0), "Мягкий мех"));
        Tick();
        Tick();

        // К месту смерти не идём — водитель подводит к самому предмету
        Assert.Equal("pickup-approach C0000002", LastCall);
        Assert.Contains("drive (11,0; 0,0; h 0,0) дальность 2,5 — Мягкий мех", _actions.Calls);
        Assert.DoesNotContain("pickup-approach C0000001", _actions.Calls);
        Assert.DoesNotContain(_actions.Calls, c => c.StartsWith("move"));
    }

    [Fact]
    public void LootWaitsWhileCasting()
    {
        // Скилл, заказанный по живому мобу, кастуется уже после его смерти — подбор в это время клиент отбрасывает
        KillMobForLoot();
        _world.Ground.Add(new GroundItem(0, 0xC0000001, 3044, GroundItemKind.Money, new Position(3, 0, 0), "Монета"));
        _world.Casting = true;
        Tick();
        Assert.DoesNotContain("pickup-approach C0000001", _actions.Calls);

        _world.Casting = false;
        Tick();
        Tick();
        Assert.Equal("pickup-approach C0000001", LastCall);
    }

    [Fact]
    public void LootWaitsForDropThatFallsAfterDeath()
    {
        // Лут ложится на землю чуть позже, чем моб помечен мёртвым: на снимке смерти земля ещё пуста — к следующему мобу не бежим
        KillMobForLoot();
        _world.TargetWid = 0;
        _world.AddMob(0x80000002, "Волк", 20, hp: 100);
        Tick();
        Assert.Equal("лут: жду, пока упадёт", Brain.Status);

        _world.Ground.Add(new GroundItem(0, 0xC0000001, 3044, GroundItemKind.Money, new Position(3, 0, 0), "Монета"));
        Tick();
        Tick();

        Assert.Equal("pickup-approach C0000001", LastCall);
        Assert.DoesNotContain("select 80000002", _actions.Calls);
    }

    [Fact]
    public void NothingDroppedMeansNextMobAfterShortWait()
    {
        KillMobForLoot();
        _world.TargetWid = 0;
        _world.AddMob(0x80000002, "Волк", 20, hp: 100);
        Tick();
        Tick();
        Assert.DoesNotContain("select 80000002", _actions.Calls);

        Tick();
        Tick();
        Assert.Equal("select 80000002", LastCall);
    }

    [Theory]
    [InlineData(5, false)]
    [InlineData(10, true)]
    public void LootRadiusIsCountedFromDeathPlace(int radius, bool picked)
    {
        // Моб умер в (2, 0); предмет в 7 м от места смерти — подбирается только при радиусе больше 7
        _settings.Loot.Radius = radius;
        KillMobForLoot();
        _world.Ground.Add(new GroundItem(0, 0xC0000002, 8094, GroundItemKind.Item, new Position(9, 0, 0), "Мягкий мех"));
        Tick();
        Tick();

        Assert.Equal(picked, _actions.Calls.Contains("pickup-approach C0000002"));
    }

    [Fact]
    public void LootOnlyAroundDeathPlace()
    {
        _settings.Target.KillMobs = true;
        _settings.Combat.UseSword = true;
        _settings.Loot.Enabled = true;
        var mob = _world.AddMob(0x80000001, "Волк", 2, hp: 100);
        _world.TargetWid = mob.Wid;
        Tick();

        // Моб умер в (2, 0); монета с него рядом, старый мех — в 14 м от места смерти (и в 12 м от перса)
        _world.Replace(mob, m => m with { State = NpcState.Dead });
        _world.Ground.Add(new GroundItem(0, 0xC0000001, 3044, GroundItemKind.Money, new Position(3, 0, 0), "Монета"));
        _world.Ground.Add(new GroundItem(0, 0xC0000002, 8094, GroundItemKind.Item, new Position(-12, 0, 0), "Мягкий мех"));
        Tick();
        Tick();
        Assert.Equal("pickup-approach C0000001", LastCall);

        _world.Ground.RemoveAt(0);
        Tick(2);
        Tick();

        Assert.DoesNotContain("pickup-approach C0000002", _actions.Calls);
    }

    // Убить моба, уронить мех и не отдавать его: подбор отказан (стоим рядом, а предмет не исчезает)
    private void KillAndFailPickup(uint mobWid, uint itemId)
    {
        _settings.Target.KillMobs = true;
        _settings.Combat.UseSword = true;
        _settings.Loot.Enabled = true;
        var mob = _world.AddMob(mobWid, "Волк", 2, hp: 100);
        _world.TargetWid = mob.Wid;
        Tick();
        _world.Replace(mob, m => m with { State = NpcState.Dead });
        _world.TargetWid = 0;
        _world.Ground.Add(new GroundItem(0, itemId, 8094, GroundItemKind.Item, new Position(0.5f, 0, 0), "Мягкий мех"));
        for (var i = 0; i < 30; i++)
            Tick(0.5);
        Assert.Contains($"pickup-approach {itemId:X}", _actions.Calls);
        _world.Ground.Clear();
        _world.Npcs.RemoveAll(n => n.Wid == mobWid);
        Tick();
    }

    private bool OnlyMoneyPause => _log.Any(e => e.Message.Contains("подбираю только монеты"));

    [Fact]
    public void ItemFailuresHoursApartDoNotPauseItems()
    {
        KillAndFailPickup(0x80000001, 0xC0000001);
        _world.Wait(3 * 3600);
        KillAndFailPickup(0x80000002, 0xC0000002);

        Assert.False(OnlyMoneyPause);
    }

    [Fact]
    public void ItemFailuresInARowPauseItems()
    {
        KillAndFailPickup(0x80000001, 0xC0000001);
        KillAndFailPickup(0x80000002, 0xC0000002);

        Assert.True(OnlyMoneyPause);
    }

    private NpcInfo KillMobForLoot()
    {
        _settings.Target.KillMobs = true;
        _settings.Combat.UseSword = true;
        _settings.Loot.Enabled = true;
        var mob = _world.AddMob(0x80000001, "Волк", 2, hp: 100);
        _world.TargetWid = mob.Wid;
        Tick();
        _world.Replace(mob, m => m with { State = NpcState.Dead });
        return mob;
    }

    // Моб убит, лут упал — и сразу напал второй: лут бросаем, бьём напавшего (место смерти первого — запомнено в фоне)
    private NpcInfo AttackedRightAfterKill(int attempts = 1)
    {
        _settings.Target.PreferAggressive = true;
        _settings.Loot.Attempts = attempts;
        KillMobForLoot();
        _world.TargetWid = 0;
        _world.Ground.Add(new GroundItem(0, 0xC0000001, 8094, GroundItemKind.Item, new Position(3, 0, 0), "Мягкий мех"));
        _world.Ground.Add(new GroundItem(0, 0xC0000003, 8090, GroundItemKind.Item, new Position(2, 0, 1), "Клык"));
        var second = _world.AddMob(0x80000002, "Волк", 15, targetWid: FakeWorld.HostWid, hp: 100);
        Tick();
        Assert.Contains("select 80000002", _actions.Calls);
        Assert.DoesNotContain("pickup-approach C0000001", _actions.Calls);
        _world.TargetWid = second.Wid;
        Tick(1);
        Tick(1);
        return second;
    }

    // Подбор «как в игре»: что подбираем — пропадает с земли
    private void LootFor(double seconds)
    {
        for (var t = 0.0; t < seconds; t += 0.5)
        {
            Tick(0.5);
            if (_actions.Calls.LastOrDefault() is { } call && call.StartsWith("pickup-approach "))
                _world.Ground.RemoveAll(i => call == $"pickup-approach {i.Id:X}");
        }
    }

    // Второй убит в 15 м, с него упала монета; подбираем
    private void SecondKilled(NpcInfo second)
    {
        _world.Replace(second, m => m with { State = NpcState.Dead, TargetWid = 0 });
        _world.TargetWid = 0;
        _world.Ground.Add(new GroundItem(0, 0xC0000002, 3044, GroundItemKind.Money, new Position(15, 0, 0), "Монета"));
        LootFor(10);
    }

    private int Picked(uint id) => _actions.Calls.Count(c => c == $"pickup-approach {id:X}");

    [Fact]
    public void LootLeftWhenAttackedIsPickedAfterNextKill()
    {
        var second = AttackedRightAfterKill();

        SecondKilled(second);

        // Лут и со второго, и с места смерти первого — у каждого места свой 1 подбор
        Assert.Equal(1, Picked(0xC0000002));
        Assert.Equal(1, Picked(0xC0000001) + Picked(0xC0000003));
        Assert.Contains(_log, e => e.Message.Contains("мест смерти: 2"));
    }

    [Fact]
    public void EveryDeathPlaceGetsItsOwnAttempts()
    {
        var second = AttackedRightAfterKill(attempts: 3);

        SecondKilled(second);

        Assert.Equal(1, Picked(0xC0000001));
        Assert.Equal(1, Picked(0xC0000002));
        Assert.Equal(1, Picked(0xC0000003));
    }

    [Fact]
    public void DeathPlacesAreForgottenOnlyAfterLootFinished()
    {
        // Лут кончился сам — места облутаны: то, что осталось у первого (подборы вышли), на следующем луте не ищем
        var second = AttackedRightAfterKill();
        SecondKilled(second);
        var picks = _actions.Calls.Count(c => c.StartsWith("pickup-approach"));

        var third = _world.AddMob(0x80000004, "Волк", 20, hp: 100);
        _world.TargetWid = third.Wid;
        Tick(1);
        _world.Replace(third, m => m with { State = NpcState.Dead });
        _world.TargetWid = 0;
        LootFor(5);

        Assert.Equal(picks, _actions.Calls.Count(c => c.StartsWith("pickup-approach")));
    }

    [Fact]
    public void FullBagPicksOnlyMoneyAndFittingStacks()
    {
        _world.BagSlots = 2;
        _world.Bag.Add(new InventoryItem(0, 8094, 8, 5, null, null) { MaxCount = 99 }); // «Мягкий мех» ×5 из 99
        _world.Bag.Add(new InventoryItem(1, 830, 8, 1, null, null) { MaxCount = 1 });
        KillMobForLoot();
        _world.Ground.Add(new GroundItem(0, 0xC0000001, 8083, GroundItemKind.Item, new Position(2, 0, 0), "Разорванный мех"));
        _world.Ground.Add(new GroundItem(0, 0xC0000002, 8094, GroundItemKind.Item, new Position(3, 0, 0), "Мягкий мех"));
        _world.Ground.Add(new GroundItem(0, 0xC0000003, 3044, GroundItemKind.Money, new Position(4, 0, 0), "Монета"));

        Tick();
        Tick();
        Assert.Equal("pickup-approach C0000002", LastCall); // ляжет в стопку
        _world.Ground.RemoveAt(1);
        Tick(2);
        Tick(1.5); // пауза между подборами 0.7–1.3 с
        Assert.Equal("pickup-approach C0000003", LastCall); // монеты — всегда

        Assert.DoesNotContain("pickup-approach C0000001", _actions.Calls);
        Assert.Contains(_log, e => e.Message.Contains("Сумка полна"));
    }

    [Fact]
    public void TwoFailedItemPickupsMeanOnlyMoneyForAWhile()
    {
        _settings.Loot.Attempts = 10;
        KillMobForLoot();
        _world.Ground.Add(new GroundItem(0, 0xC0000001, 8083, GroundItemKind.Item, new Position(2, 0, 0), "Разорванный мех"));
        _world.Ground.Add(new GroundItem(0, 0xC0000002, 8094, GroundItemKind.Item, new Position(3, 0, 0), "Мягкий мех"));
        _world.Ground.Add(new GroundItem(0, 0xC0000003, 8090, GroundItemKind.Item, new Position(3, 0, 0), "Клык"));
        _world.Ground.Add(new GroundItem(0, 0xC0000004, 3044, GroundItemKind.Money, new Position(4, 0, 0), "Монета"));

        // Два предмета подряд не поднялись (лежат на земле дольше 10 с)
        Tick();
        Tick(10.5);
        Tick(2); // водитель — ко второму
        Tick();
        Tick(10.5);
        Tick(2);

        Assert.Equal("pickup-approach C0000004", LastCall);
        Assert.DoesNotContain("pickup-approach C0000003", _actions.Calls);
        Assert.Contains(_log, e => e.Message.Contains("только монеты"));
    }

    [Fact]
    public void PickupInterruptedByPetHealIsRepeated()
    {
        // Лечение пета срочное — сбивает начатый подбор. Это не неудача: попытка не тратится, предмет не бросаем,
        // «сумка полна?» не думаем — после лечения подбираем тот же предмет
        _settings.Pet.Enabled = true;
        _settings.Pet.HealPercent = 70;
        _settings.Loot.Attempts = 1;
        _world.SetPet(1);
        _world.AddSkill(330);
        KillMobForLoot();
        _world.Ground.Add(new GroundItem(0, 0xC0000002, 8094, GroundItemKind.Item, new Position(3, 0, 0), "Мягкий мех"));
        Tick(); // водитель подвёл к меху

        for (var i = 0; i < 2; i++)
        {
            Tick();
            Assert.Equal("pickup-approach C0000002", LastCall);

            _world.SetPet(1, hpRatio: 0.5f);
            _world.SetCooldown(330, 0);
            Tick();
            Assert.Equal($"apply 330 {FakeWorld.PetWid:X}", LastCall);

            // Вылечили: пошла перезарядка, HP пета в норме
            _world.SetPet(1);
            _world.SetCooldown(330, 10000);
        }

        Tick();
                Assert.Equal("pickup-approach C0000002", LastCall);
        Assert.DoesNotContain(_log, e => e.Message.Contains("только монеты"));
    }

    [Fact]
    public void LootFilterBlackList()
    {
        _settings.Target.KillMobs = true;
        _settings.Combat.UseSword = true;
        _settings.Loot.Enabled = true;
        _settings.Loot.ListMode = LootListMode.ExceptListed;
        _settings.Loot.ItemNames = ["Разорванный мех"];
        var mob = _world.AddMob(0x80000001, "Волк", 2, hp: 100);
        _world.TargetWid = mob.Wid;
        Tick();

        _world.Replace(mob, m => m with { State = NpcState.Dead });
        _world.Ground.Add(new GroundItem(0, 0xC0000001, 8083, GroundItemKind.Item, new Position(1, 0, 0), "Разорванный мех"));
        _world.Ground.Add(new GroundItem(0, 0xC0000002, 3044, GroundItemKind.Money, new Position(3, 0, 0), "Монета"));
        Tick();
        Tick();

        Assert.Equal("pickup-approach C0000002", LastCall);
    }

    [Fact]
    public void AggressorInterruptsLoot()
    {
        _settings.Target.KillMobs = true;
        _settings.Combat.UseSword = true;
        _settings.Loot.Enabled = true;
        var mob = _world.AddMob(0x80000001, "Волк", 2, hp: 100);
        _world.TargetWid = mob.Wid;
        Tick();
        _world.Replace(mob, m => m with { State = NpcState.Dead });
        _world.Ground.Add(new GroundItem(0, 0xC0000002, 3044, GroundItemKind.Money, new Position(3, 0, 0), "Монета"));
        Tick();
        Tick();
        Assert.Equal("pickup-approach C0000002", LastCall);

        var attacker = _world.AddMob(0x80000009, "Медведь", 6, targetWid: FakeWorld.HostWid);
        _world.Ground.Clear();
        Tick();
        Tick();

        Assert.Equal($"select {attacker.Wid:X}", LastCall);
    }

    [Fact]
    public void SettingsChangeAppliesOnNextTick()
    {
        _world.AddMob(0x80000001, "Волк", 5);
        Tick();
        Assert.Empty(_actions.Calls);

        _settings.Target.KillMobs = true;
        Brain.UpdateSettings(_settings);
        Tick();

        Assert.Equal("select 80000001", LastCall);
    }

    // ── Копать ресурсы ─────────────────────────────────────────────────────────

    private GroundItem AddOre(uint id, float distance, string name = "Железная руда")
    {
        var ore = new GroundItem(0, id, 3079, GroundItemKind.Resource, new Position(distance, 0, 0), name);
        _world.Ground.Add(ore);
        return ore;
    }

    private void GatherWithPickaxe()
    {
        _settings.Target.KillMobs = true;
        _settings.Combat.UseSword = true;
        _settings.Loot.PickResources = true;
        _world.Bag.Add(new InventoryItem(5, Pickaxe, 0, 1, null, null));
    }

    [Fact]
    public void ResourceBehindRockIsReachedBySmartWalk()
    {
        // Камень в 25 м на прямой до руды в 50 м: сначала обход нашим путём («напрямик» в сторону), потом копать
        _planner = new PathPlanner((_, _, _, _) => new RockSpace());
        _planner.SpaceAround(new Position(0, 0, 0), new Position(50, 0, 0)); // место уже прочитано
        GatherWithPickaxe();
        AddOre(0xC0000001, 50);

        Tick();
        Tick();

        var first = _actions.Calls.First();
        Assert.StartsWith("move", first);
        Assert.DoesNotContain("автопуть", first);
        Assert.Contains(_log, e => e.Message.StartsWith("Подход к"));
    }

    [Fact]
    public void GatherDigsResourcesBeforeMobs()
    {
        GatherWithPickaxe();
        _world.AddMob(0x80000001, "Волк", 8, hp: 100);
        AddOre(0xC0000002, 20);
        AddOre(0xC0000001, 12);

        Tick();

        Assert.Equal(["gather C0000001"], _actions.Calls);
    }

    [Fact]
    public void StuckAtResourceWithGroundFarmCenterGivesUpWithoutTakingOff()
    {
        // 06.12: застрял у ресурса — взлетал, поза у фарма (центр на земле) тут же сажала, и так 6 часов. На земле не взлетаем — бросаем
        GatherWithPickaxe();
        FarmAt(0, radius: 65);
        AddOre(0xC0000001, 26, "Ивовый брус");

        for (var i = 0; i < 70; i++)
            Tick(0.25); // 17,5 с — стоим на месте

        Assert.DoesNotContain("fly-toggle", _actions.Calls);
        Assert.Contains(_log, e => e.Message == "Ивовый брус: 15 с пешком не подхожу ближе (26 м), а здесь не летаю — не копаю 10 мин");

        // Брошен: больше к нему не идём
        _actions.Calls.Clear();
        for (var i = 0; i < 8; i++)
            Tick(0.25);
        Assert.DoesNotContain(_actions.Calls, c => c.StartsWith("gather") || c.StartsWith("move"));
    }

    [Theory]
    [InlineData(10, true)]  // в стопке корней место на самую большую копку (4)
    [InlineData(97, false)] // места на 2, а копка может дать 4
    public void FullBagDigsOnlyWhenWholeYieldFitsInStacks(int rootsInStack, bool digs)
    {
        GatherWithPickaxe();
        _world.BagSlots = 2;
        _world.Bag.Add(new InventoryItem(0, 795, 8, rootsInStack, null, null) { MaxCount = 99 });
        var root = AddOre(0xC0000002, 15, "Высохший древесный корень");
        _world.Ground[_world.Ground.IndexOf(root)] = root with { Mine = new MineInfo(Pickaxe, 0, new Dictionary<uint, int> { [795] = 4 }) };
        AddOre(0xC0000001, 5); // что даёт — неизвестно: при полной сумке не копаем

        Tick();

        Assert.Equal(digs ? ["gather C0000002"] : [], _actions.Calls.Where(c => c.StartsWith("gather")));
        Assert.Contains(_log, e => e.Message.Contains(digs ? "ляжет в начатую стопку" : "сумка полна"));
    }

    [Theory]
    [InlineData(20, false)] // Бузина с 20-го, перс 10-го — игра не даст копать
    [InlineData(10, true)]
    public void ResourceAboveHostLevelIsNotDug(int levelRequired, bool digs)
    {
        GatherWithPickaxe();
        var elder = AddOre(0xC0000002, 5, "Бузина");
        _world.Ground[_world.Ground.IndexOf(elder)] = elder with
        {
            Mine = new MineInfo(Pickaxe, 0, new Dictionary<uint, int> { [3102] = 1 }) { LevelRequired = levelRequired },
        };

        Tick();

        Assert.Equal(digs ? ["gather C0000002"] : [], _actions.Calls.Where(c => c.StartsWith("gather")));
        Assert.Equal(!digs, _log.Any(e => e.Message.Contains("нужен 20 уровень, у персонажа 10")));
    }

    [Theory]
    [InlineData(LootListMode.All, true)]
    [InlineData(LootListMode.OnlyListed, true)]
    [InlineData(LootListMode.ExceptListed, false)] // «кроме списка» — эти не трогать
    public void ListedNonResourceIsDugWithoutAnyConditions(LootListMode mode, bool digs)
    {
        GatherWithPickaxe();
        _world.Bag.Clear(); // ни кирки,
        _world.BagSlots = 1;
        _world.Bag.Add(new InventoryItem(0, 830, 8, 1, null, null) { MaxCount = 1 }); // ни места в сумке
        _settings.Loot.ResourceMode = mode;
        _settings.Loot.ResourceNames = ["Безымянный труп"];
        var corpse = AddOre(0xC0000003, 20, "Безымянный труп");
        _world.Ground[_world.Ground.IndexOf(corpse)] = corpse with { Special = true, Mine = new MineInfo(0, 1093, new Dictionary<uint, int>()) };

        Tick();

        Assert.Equal(digs ? ["gather C0000003"] : [], _actions.Calls.Where(c => c.StartsWith("gather")));
    }

    [Fact]
    public void NonResourceNotInListIsNeverDug()
    {
        GatherWithPickaxe();
        var corpse = AddOre(0xC0000003, 5, "Безымянный труп");
        _world.Ground[_world.Ground.IndexOf(corpse)] = corpse with { Special = true };
        AddOre(0xC0000001, 12);

        Tick();

        Assert.Equal(["gather C0000001"], _actions.Calls);
    }

    [Fact]
    public void GatherSkipsResourcesNotInList()
    {
        GatherWithPickaxe();
        _settings.Loot.ResourceMode = LootListMode.ExceptListed;
        _settings.Loot.ResourceNames = ["Железная руда"];
        AddOre(0xC0000001, 5);
        AddOre(0xC0000002, 15, "Залежи камня");

        Tick();

        Assert.Equal(["gather C0000002"], _actions.Calls);
    }

    [Fact]
    public void GatherDoesNotDependOnLoot()
    {
        // Лут с мобов не собираем (и список лута «только мех»), а ресурсы копаем — у них свой выбор
        GatherWithPickaxe();
        _settings.Loot.Enabled = false;
        _settings.Loot.ListMode = LootListMode.OnlyListed;
        _settings.Loot.ItemNames = ["Мягкий мех"];
        AddOre(0xC0000001, 5);

        Tick();

        Assert.Equal(["gather C0000001"], _actions.Calls);
    }

    [Fact]
    public void KillMobsTurnedOffMidFightLetsGatherGoOn()
    {
        // Включили «Бить мобов» ради напавшего, выключили, пока он ещё жив; умер — бой не должен висеть «дерусь», копаем дальше
        GatherWithPickaxe();
        var snake = _world.AddMob(0x80000001, "Уж", 3, hp: 100, targetWid: FakeWorld.HostWid);
        _world.TargetWid = snake.Wid;
        Tick();
        Assert.StartsWith("бой", Brain.Part<CombatBehavior>()!.Status);

        _settings.Target.KillMobs = false;
        Brain.UpdateSettings(_settings);
        Tick();
        _world.Replace(snake, m => m with { State = NpcState.Dead });
        _world.TargetWid = 0;
        AddOre(0xC0000001, 10);
        _actions.Calls.Clear();

        Tick();

        Assert.Equal(["gather C0000001"], _actions.Calls);
    }

    [Fact]
    public void GatherOffDigsNothingEvenWithLootOn()
    {
        GatherWithPickaxe();
        _settings.Loot.PickResources = false;
        _settings.Loot.Enabled = true;
        AddOre(0xC0000001, 5);

        Tick();

        Assert.DoesNotContain(_actions.Calls, c => c.StartsWith("gather"));
    }

    [Fact]
    public void NoPickaxeNoGatherFightsInstead()
    {
        GatherWithPickaxe();
        _world.Bag.Clear();
        _world.AddMob(0x80000001, "Волк", 8, hp: 100);
        AddOre(0xC0000001, 5);

        Tick();

        Assert.Equal("select 80000001", LastCall);
        Assert.DoesNotContain(_actions.Calls, c => c.StartsWith("gather"));
        Assert.Contains(_log, e => e.Message.Contains("нет кирки"));
    }

    [Fact]
    public void GatherStepsGoToLog()
    {
        // Бегу → копаю → выкопал: каждый шаг — одна строка, когда он начался
        GatherWithPickaxe();
        var ore = AddOre(0xC0000001, 12);
        _world.Gather = new GatherProgress(false, 0, 0);
        Tick();
        _world.Position = new Position(5, 0, 0);
        Tick(1);
        _world.Position = new Position(10, 0, 0);
        _world.Gather = new GatherProgress(true, 100, 7000);
        Tick(1);
        Tick(3);
        _world.Gather = new GatherProgress(false, 7000, 7000);
        Tick(4);
        _world.Ground.Remove(ore);
        Tick(1);

        var steps = _log.Select(e => e.Message).Where(m => m.Contains("Железная руда") && !m.StartsWith("собрать")).ToList();
        Assert.Equal(["Бегу к Железная руда, 12,0 м", "Копаю Железная руда: дошёл за 2,0 с, полоска 7 с",
            "Выкопал Железная руда за 7,0 с, жду добычу"], steps);
    }

    [Fact]
    public void AttackWhileGatheringDropsItAndFightsThenDigsAgain()
    {
        GatherWithPickaxe();
        var ore = AddOre(0xC0000001, 5);
        Tick();
        Assert.Equal("gather C0000001", LastCall);

        // Моб бьёт перса — копание бросаем, бьём его
        var mob = _world.AddMob(0x80000001, "Волк", 4, targetWid: FakeWorld.HostWid, hp: 100);
        Tick();
        Assert.Equal("select 80000001", LastCall);
        Assert.Contains(_log, e => e.Message.Contains("бросаю копать"));

        // Убили — копаем тот же ресурс снова
        _world.TargetWid = mob.Wid;
        Tick();
        _world.Replace(mob, m => m with { State = NpcState.Dead, TargetWid = 0 });
        _world.TargetWid = 0;
        Tick();
        Tick();

        Assert.Equal($"gather {ore.Id:X}", LastCall);
    }

    [Fact]
    public void MobWithOurTargetIsAnAggressorWhateverItDoes()
    {
        // Цель — перс: напал, стоит ли он между ударами или бежит за убегающим (застрявшую после отагра цель снимает
        // NpcTracker — до поведения она не доходит)
        var mob = _world.AddMob(0x80000001, "Паук", 3, targetWid: FakeWorld.HostWid, state: NpcState.Standing);
        Assert.NotNull(TargetSelector.Aggressor(_world.Snapshot()));

        _world.Replace(mob, m => m with { State = NpcState.Moving, Position = new Position(8, 0, 0) });
        Assert.NotNull(TargetSelector.Aggressor(_world.Snapshot()));
    }

    [Fact]
    public void ReturningMobIsNotAnAggressor()
    {
        // Бросил цель и идёт назад (неуязвим) — цель ещё показывает перса, но это не «напал»
        var mob = _world.AddMob(0x80000001, "Паук", 3, targetWid: FakeWorld.HostWid);
        _world.Replace(mob, m => m with { Returning = true });

        Assert.Null(TargetSelector.Aggressor(_world.Snapshot()));
        Assert.Equal(Threat.None, TargetSelector.ThreatOf(_world.Snapshot().Npcs[0], _world.Snapshot(), true, true));
    }

    [Fact]
    public void GatherNotSentSkipsResource()
    {
        // Копка не отправляется — ресурс откладываем, а не пробуем на каждом шаге
        GatherWithPickaxe();
        _actions.Refuse.Add("gather");
        AddOre(0xC0000001, 5);

        for (var i = 0; i < 8; i++)
            Tick();

        Assert.Single(_actions.Calls, c => c.StartsWith("gather"));
        Assert.Contains(_log, e => e.Message.StartsWith("Железная руда: тест") && e.Message.EndsWith("не копаю 1 мин"));
    }

    [Fact]
    public void GatherKnockedDownThreeTimesSkipsResource()
    {
        GatherWithPickaxe();
        AddOre(0xC0000001, 3);
        AddOre(0xC0000002, 10);
        for (var i = 0; i < 3; i++)
        {
            _world.Gather = new GatherProgress(false, 0, 0);
            Tick();
            Assert.Equal("gather C0000001", LastCall);
            _world.Gather = new GatherProgress(true, 500, 5000);
            Tick();
            _world.Gather = new GatherProgress(false, 1000, 5000);
            Tick();
        }

        Tick();

        Assert.Equal("gather C0000002", LastCall);
        Assert.Contains(_log, e => e.Message.Contains("сбили 3 раза подряд"));
    }

    [Fact]
    public void AfterLootDigsBeforeSelectingNextMob()
    {
        // Лут кончился — следующую цель не выбираем, пока в радиусе есть ресурсы
        GatherWithPickaxe();
        KillMobForLoot();
        _world.Ground.Add(new GroundItem(0, 0xC0000009, 3044, GroundItemKind.Money, new Position(2, 0, 0), "Монета"));
        _world.AddMob(0x80000002, "Волк", 15, hp: 100);
        _world.TargetWid = 0;
        Tick();
        Assert.Equal("pickup-approach C0000009", LastCall);
        _world.Ground.Clear();
        AddOre(0xC0000001, 12);
        Tick();
        Tick(1.5);
        Tick();

        Assert.Equal("gather C0000001", LastCall);
        Assert.DoesNotContain("select 80000002", _actions.Calls);
    }

    // ── Пет важнее всего ──────────────────────────────────────────────────────

    private void PetNeedsHealSoon()
    {
        _settings.Pet.Enabled = true;
        _settings.Pet.HealPercent = 70;
        _world.SetPet(1, hpRatio: 1f);
        _world.AddSkill(330);
    }

    [Fact]
    public void PetHealStopsRunToMob()
    {
        PetNeedsHealSoon();
        _settings.Target.KillMobs = true;
        _settings.Combat.ComeCloser = true;
        _settings.Combat.ComeCloserDistance = 8;
        _settings.Combat.UseSword = true;
        _world.TargetWid = _world.AddMob(0x80000001, "Волк", 40).Wid;
        Tick();
        Tick();
        Assert.StartsWith("move", LastCall);

        // Бежим, а пету плохо — лечим сразу, не добегая
        _world.SetPet(1, hpRatio: 0.4f);
        Tick();

        Assert.Equal($"apply 330 {FakeWorld.PetWid:X}", LastCall);
    }

    [Fact]
    public void PetHealInterruptsDiggingThenHeals()
    {
        PetNeedsHealSoon();
        GatherWithPickaxe();
        AddOre(0xC0000001, 3);
        Tick();
        Assert.Equal("gather C0000001", LastCall);
        _world.Gather = new GatherProgress(true, 1000, 8000);
        Tick();

        // Копаем, пету плохо — прерываем копание (как Esc), лечить — когда полоска пропала
        _world.SetPet(1, hpRatio: 0.4f);
        Tick();
        Assert.Equal("cancel", LastCall);
        Tick();
        Assert.Equal("cancel", LastCall);

        _world.Gather = new GatherProgress(false, 1500, 8000);
        Tick();
        Assert.Equal($"apply 330 {FakeWorld.PetWid:X}", LastCall);
    }

    [Fact]
    public void PetHealInterruptsCast()
    {
        PetNeedsHealSoon();
        _world.SetPet(1, hpRatio: 0.4f);
        _world.Casting = true;
        _world.CastingSkillId = 299;

        Tick();
        Assert.Equal("cancel", LastCall);

        _world.Casting = false;
        _world.CastingSkillId = 0;
        Tick();
        Assert.Equal($"apply 330 {FakeWorld.PetWid:X}", LastCall);
    }

    [Fact]
    public void WithoutCancelPetWaitsForCastToEnd()
    {
        PetNeedsHealSoon();
        _actions.Capabilities = Capabilities.All.Without(Capability.Cancel, "тест");
        _world.SetPet(1, hpRatio: 0.4f);
        _world.Casting = true;
        _world.CastingSkillId = 299;

        Tick();

        Assert.Empty(_actions.Calls);
    }

    // ── Пет цепляет всех, кто бьёт его, потом добиваем слабого ─────────────────

    private uint _attackNode;

    private void PetHits(uint mobWid)
        => _world.Attacks.Add(new AttackEvent(++_attackNode, 0, FakeWorld.PetWid, 0, [new AttackHit(mobWid, 100, 0)]));

    // Пет бьёт Волка (Волк бьёт пета); бой — с Волком
    private NpcInfo PetFightsWolf(int hp = 100, int maxHp = 1000)
    {
        _settings.Target.KillMobs = true;
        _settings.Combat.UseSword = true;
        _settings.Pet.Enabled = true;
        _world.SetPet(1);
        var a = _world.AddMob(0x80000001, "Волк", 4, targetWid: FakeWorld.PetWid, hp: hp, maxHp: maxHp);
        _world.TargetWid = a.Wid;
        PetHits(a.Wid);
        Tick();
        Tick();
        return a;
    }

    [Fact]
    public void MobHittingPetUntouchedByPetTakesFight()
    {
        PetFightsWolf();

        // Кабан бьёт пета, а пет его ещё не бил — лечение пета перевело бы Кабана на перса: сначала пусть пет ударит его
        _world.AddMob(0x80000002, "Кабан", 6, targetWid: FakeWorld.PetWid, hp: 100);
        Tick();

        Assert.Equal("select 80000002", LastCall);
        Assert.Contains(_log, e => e.Message.Contains("пет его ещё не бил"));
    }

    [Fact]
    public void MobTouchedByPetDoesNotTakeFightWhenStronger()
    {
        PetFightsWolf(hp: 100);
        _world.AddMob(0x80000002, "Кабан", 6, targetWid: FakeWorld.PetWid, hp: 300);
        PetHits(0x80000002);
        Tick();
        Tick();

        Assert.DoesNotContain("select 80000002", _actions.Calls);
    }

    [Fact]
    public void WeakerMobTouchedByPetTakesFight()
    {
        PetFightsWolf(hp: 800);
        _world.AddMob(0x80000002, "Кабан", 6, targetWid: FakeWorld.PetWid, hp: 300, maxHp: 1000);
        PetHits(0x80000002);
        Tick();

        Assert.Equal("select 80000002", LastCall);
        Assert.Contains(_log, e => e.Message.Contains("слабее (HP 30 % < 80 %)"));
    }

    // 90 % против 95 %: не добит ни один — бьём своего, пета не гоняем
    [Fact]
    public void SlightlyWeakerMobDoesNotTakeFight()
    {
        PetFightsWolf(hp: 950);
        _world.AddMob(0x80000002, "Кабан", 6, targetWid: FakeWorld.PetWid, hp: 900, maxHp: 1000);
        PetHits(0x80000002);
        Tick();
        Tick();

        Assert.DoesNotContain("select 80000002", _actions.Calls);
    }

    // Оба добиты (меньше 40 %) — добиваем того, у кого меньше процент
    [Fact]
    public void BothWeakLowerPercentTakesFight()
    {
        PetFightsWolf(hp: 350);
        _world.AddMob(0x80000002, "Кабан", 6, targetWid: FakeWorld.PetWid, hp: 200, maxHp: 1000);
        PetHits(0x80000002);
        Tick();

        Assert.Equal("select 80000002", LastCall);
    }

    // Процент, а не HP: у Кабана HP меньше, но это 50 % — не добит
    [Fact]
    public void WeakIsByPercentNotByHp()
    {
        PetFightsWolf(hp: 900, maxHp: 1000);
        _world.AddMob(0x80000002, "Кабан", 6, targetWid: FakeWorld.PetWid, hp: 100, maxHp: 200);
        PetHits(0x80000002);
        Tick();
        Tick();

        Assert.DoesNotContain("select 80000002", _actions.Calls);
    }

    // Моб с эффектом из «бить первыми» — раньше слабого, даже с полным HP
    private void WithEffect(uint wid, int effect)
    {
        var i = _world.Npcs.FindIndex(n => n.Wid == wid);
        _world.Npcs[i] = _world.Npcs[i] with { Effect = effect };
    }

    [Fact]
    public void MobWithFirstEffectTakesFightFromWeakerOne()
    {
        PetFightsWolf(hp: 100);
        _world.AddMob(0x80000002, "Кабан", 6, targetWid: FakeWorld.PetWid, hp: 300);
        WithEffect(0x80000002, MobEffects.Berserk);
        PetHits(0x80000002);
        Tick();

        Assert.Equal("select 80000002", LastCall);
        Assert.Contains(_log, e => e.Message.Contains("«Берсерк» — сначала его"));
    }

    [Fact]
    public void MobWithOtherEffectDoesNotTakeFight()
    {
        PetFightsWolf(hp: 100);
        _world.AddMob(0x80000002, "Кабан", 6, targetWid: FakeWorld.PetWid, hp: 300);
        WithEffect(0x80000002, 4); // Усиленная магическая защита — не из «бить первыми»
        PetHits(0x80000002);
        Tick();
        Tick();

        Assert.DoesNotContain("select 80000002", _actions.Calls);
    }

    [Fact]
    public void WithoutPetMobWithFirstEffectTakesFight()
    {
        _settings.Target.KillMobs = true;
        _settings.Combat.UseSword = true;
        var a = _world.AddMob(0x80000001, "Волк", 4, targetWid: FakeWorld.HostWid, hp: 100);
        _world.TargetWid = a.Wid;
        Tick();
        _world.AddMob(0x80000002, "Кабан", 6, targetWid: FakeWorld.HostWid, hp: 300);
        WithEffect(0x80000002, MobEffects.StrongAttack);
        Tick();

        Assert.Equal("select 80000002", LastCall);
    }

    [Fact]
    public void HarmlessEffectDoesNotSwitch()
    {
        // «Усиленная магическая защита» — не опасный эффект, ради него не переключаемся
        PetFightsWolf(hp: 100);
        _world.AddMob(0x80000002, "Кабан", 6, targetWid: FakeWorld.PetWid, hp: 300);
        WithEffect(0x80000002, 4);
        PetHits(0x80000002);
        Tick();
        Tick();

        Assert.DoesNotContain("select 80000002", _actions.Calls);
    }

    [Fact]
    public void WithoutPetWeakerMobDoesNotTakeFight()
    {
        // Пета нет — по HP не мечемся, как раньше
        _settings.Target.KillMobs = true;
        _settings.Combat.UseSword = true;
        var a = _world.AddMob(0x80000001, "Волк", 4, targetWid: FakeWorld.HostWid, hp: 300);
        _world.TargetWid = a.Wid;
        Tick();
        _world.AddMob(0x80000002, "Кабан", 6, targetWid: FakeWorld.HostWid, hp: 100);
        Tick();
        Tick();

        Assert.DoesNotContain("select 80000002", _actions.Calls);
    }

    // ── Снимать мобов с себя петом ──────────────────────────────────────────────

    [Fact]
    public void MobHittingHostTakesFightFromMobHittingPet()
    {
        _settings.Target.KillMobs = true;
        _settings.Combat.UseSword = true;
        _settings.Pet.Enabled = true;
        _world.SetPet(1);
        var a = _world.AddMob(0x80000001, "Волк", 4, targetWid: FakeWorld.PetWid, hp: 100);
        _world.TargetWid = a.Wid;
        Tick();
        Tick();

        // Пока пет держит А, на перса агрится Б — бой и пет переходят на Б
        _world.AddMob(0x80000002, "Кабан", 6, targetWid: FakeWorld.HostWid, hp: 100);
        Tick();
        Assert.Equal("select 80000002", LastCall);
        Assert.Contains(_log, e => e.Message.Contains("перевожу бой и пета"));

        _world.TargetWid = 0x80000002;
        Tick();
        Tick(1);
        Assert.Contains("pet-attack 80000002", _actions.Calls);
    }

    [Fact]
    public void WithoutPetMobHittingPetIsNotLeft()
    {
        // Пет не призван — правило не действует: текущий бьёт перса, второй тоже, не мечемся
        _settings.Target.KillMobs = true;
        _settings.Combat.UseSword = true;
        var a = _world.AddMob(0x80000001, "Волк", 4, targetWid: FakeWorld.HostWid, hp: 100);
        _world.TargetWid = a.Wid;
        Tick();
        _world.AddMob(0x80000002, "Кабан", 3, targetWid: FakeWorld.HostWid, hp: 100);
        Tick();
        Tick();

        Assert.DoesNotContain("select 80000002", _actions.Calls);
    }

    [Fact]
    public void PetTakesAggroOffKeepsFightingMobHittingPet()
    {
        _settings.Target.KillMobs = true;
        _settings.Combat.UseSword = true;
        _settings.Pet.Enabled = true;
        _settings.Target.PetTakesAggro = false;
        _world.SetPet(1);
        var a = _world.AddMob(0x80000001, "Волк", 4, targetWid: FakeWorld.PetWid, hp: 100);
        _world.TargetWid = a.Wid;
        Tick();
        _world.AddMob(0x80000002, "Кабан", 6, targetWid: FakeWorld.HostWid, hp: 100);
        Tick();
        Tick();

        Assert.DoesNotContain("select 80000002", _actions.Calls);
    }

    [Fact]
    public void PetHealDoesNotInterruptItself()
    {
        // Подтверждение пришло или вышло время, а каст лечения ещё идёт — это тот же скилл, отмену не шлём
        PetNeedsHealSoon();
        _world.SetPet(1, hpRatio: 0.4f);
        Tick();
        Assert.Equal($"apply 330 {FakeWorld.PetWid:X}", LastCall);

        _world.Casting = true;
        _world.CastingSkillId = 330;
        Tick(5.5);
        Tick();
        Tick();

        Assert.DoesNotContain("cancel", _actions.Calls);
    }

    [Fact]
    public void UnknownCastIsNotInterrupted()
    {
        // Сервер не показывает, какой скилл кастуется — вдруг это лечение: не сбиваем, пет ждёт
        PetNeedsHealSoon();
        _world.SetPet(1, hpRatio: 0.4f);
        _world.Casting = true;
        _world.CastingSkillId = null;

        Tick();

        Assert.DoesNotContain("cancel", _actions.Calls);
    }

    // ── Центр фарма ─────────────────────────────────────────────────────────

    [Fact]
    public void FarmCenterIsLoggedAtStartAndWhenRadiusChanges()
    {
        _settings.Target.FarmRadius = 60;
        Tick();
        Tick();
        _settings.Target.FarmRadius = 40;
        Brain.UpdateSettings(_settings);
        Tick();
        Tick();

        Assert.Equal(
            ["Центр фарма: точка старта (0,0; 0,0; h 0,0), радиус 60 м, до него 0 м", "Центр фарма: точка старта (0,0; 0,0; h 0,0), радиус 40 м, до него 0 м"],
            _log.Select(e => e.Message).Where(m => m.StartsWith("Центр фарма")));
    }

    private void FarmAt(float x, int radius = 20)
    {
        _settings.Target.KillMobs = true;
        _settings.Target.FarmRadius = radius;
        _settings.Target.FarmPoints = [FarmPoint.At("Поляна", new Position(x, 0, 0))];
        _settings.Target.FarmCenter = "Поляна";
    }

    // Возврат — только когда делать нечего 2 с подряд
    private void IdleUntilReturn()
    {
        Tick();
        Assert.DoesNotContain(_actions.Calls, c => c.StartsWith("move"));
        for (var i = 0; i < 8; i++)
            Tick();
    }

    [Fact]
    public void NoReturnRightAfterKillWhenNextMobIsPickedNextTick()
    {
        // Бой отдал ход (после лута), шагом позже нашёл моба — бег в центр не начинаем
        FarmAt(50, radius: 48);
        Tick();
        _world.AddMob(0x80000001, "Волк", 40);
        Tick();

        Assert.Equal(["select 80000001"], _actions.Calls);
    }

    [Fact]
    public void RadiusCountsFromSavedPointNotFromStart()
    {
        // Старт в 0, точка фарма в 100: моб рядом с персом — вне радиуса, моб у точки — цель
        FarmAt(100);
        _settings.Target.ReturnToCenter = false;
        _world.AddMob(0x80000001, "Волк", 10);
        _world.AddMob(0x80000002, "Кабан", 95);

        Tick();

        Assert.Equal(["select 80000002"], _actions.Calls);
    }

    // Ровная земля без препятствий — наш умный путь
    private sealed class FlatSpace : IAirSpace
    {
        public float? Ground(float x, float y) => 0;
        public bool Blocked(float x, float h, float y, float radius) => false;
    }

    [Fact]
    public void PetNotSummonedGoesToCenterBySmartWalk()
    {
        _planner = new PathPlanner((_, _, _, _) => new FlatSpace());
        _planner.SpaceAround(new Position(0, 0, 0), new Position(50, 0, 0)); // место уже прочитано
        FarmAt(50, radius: 100);
        _settings.Target.ReturnToCenter = false;
        _settings.Pet.Enabled = true;
        _world.SetPets(null, new PetInCage(1, 1, 0) { Name = "Скорпион", Habitat = Habitat.Ground });
        Tick();
        Assert.Equal(["summon 1"], _actions.Calls);

        Tick(9); // призыв не подтвердился за 8 с
        for (var i = 0; i < 6; i++)
            Tick();

        // Наш путь: команда «напрямик» в центр, не автопуть игры
        Assert.Contains("move (50,0; 0,0; h 0,0)", _actions.Calls);
        Assert.DoesNotContain(_actions.Calls, c => c.EndsWith("автопуть"));
        Assert.Contains(_log, e => e.Message.StartsWith("Пет отсюда не призывается — иду в центр фарма"));
    }

    // Уступ 8 м поперёк пути: с x = 30 земля выше — не взбежать, только запрыгнуть
    private sealed class LedgeSpace : IAirSpace
    {
        public float? Ground(float x, float y) => x >= 30 ? 8 : 0;
        public bool Blocked(float x, float h, float y, float radius) => false;
    }

    [Fact]
    public void SmartWalkJumpsOntoLedge()
    {
        WalkToLedge();

        // До уступа — бегом; у него — прыжок (двойной: 8 м одинарным не взять)
        Assert.True(_log.Any(e => e.Message.Contains("двойной прыжок — на уступ")), string.Join(" | ", _actions.Calls));
        Assert.Contains("jump", _actions.Calls);
    }

    [Fact]
    public void NoJumpsWhenSwitchedOff()
    {
        _settings.Walk.Jumps = false;
        WalkToLedge();
        Assert.DoesNotContain("jump", _actions.Calls);
    }

    [Fact]
    public void GameRouteWhenSmartWalkSwitchedOff()
    {
        _settings.Walk.Smart = false;
        WalkToLedge();
        Assert.DoesNotContain("jump", _actions.Calls);
        Assert.DoesNotContain(_log, e => e.Message.StartsWith("Наш путь"));
    }

    private void WalkToLedge()
    {
        _planner = new PathPlanner((_, _, _, _) => new LedgeSpace()) { Ground = new GroundPathOptions { Jumps = true } };
        _planner.SpaceAround(new Position(0, 0, 0), new Position(50, 0, 0));
        _world.Position = new Position(26, 0, 0); // разбег до уступа — 4 м
        FarmAt(50, radius: 100);
        _settings.Target.ReturnToCenter = false;
        _settings.Pet.Enabled = true;
        _world.SetPets(null, new PetInCage(1, 1, 0) { Name = "Скорпион", Habitat = Habitat.Ground });
        Tick();
        Tick(9);
        // Перс сразу оказывается там, куда послан бег (игры нет)
        for (var i = 0; i < 30 && !_actions.Calls.Contains("jump"); i++)
        {
            Tick();
            if (_actions.Calls.LastOrDefault(c => c.StartsWith("move (")) is { } move)
            {
                var xyz = move.Substring(6, move.IndexOf(')') - 6).Split(';');
                _world.Position = new Position(float.Parse(xyz[0]), 0, float.Parse(xyz[1]));
            }
        }
    }

    // Камень на прямой между персом (0) и центром фарма (50)
    private sealed class RockSpace : IAirSpace
    {
        public float? Ground(float x, float y) => 0;
        public bool Blocked(float x, float h, float y, float radius) => (x - 25) * (x - 25) + y * y < (3 + radius) * (3 + radius);
    }

    private sealed class OpenSpace : IAirSpace
    {
        public float? Ground(float x, float y) => 0;
        public bool Blocked(float x, float h, float y, float radius) => false;
    }

    // Наш путь по ровному месту, место уже прочитано
    private void OpenGround()
    {
        _planner = new PathPlanner((_, _, _, _) => new OpenSpace());
        _planner.SpaceAround(new Position(0, 0, 0), new Position(50, 0, 0));
    }

    [Fact]
    public void OreIsApproachedTo2_5mThenDug()
    {
        OpenGround();
        GatherWithPickaxe();
        AddOre(0xC0000001, 20);

        Tick();
        Tick();
        Assert.StartsWith("move", _actions.Calls.First());
        Assert.DoesNotContain(_actions.Calls, c => c.StartsWith("gather") || c.Contains("автопуть"));

        _world.Position = new Position(18, 0, 0); // дошли: 2 м
        Tick();
        Tick();
        Assert.Equal("gather C0000001", LastCall);
    }

    // Агрессивный моб: агр radius м, стоит в (x; y)
    private void AddAggressive(uint wid, string name, float x, float y, int radius)
    {
        var mob = _world.AddMob(wid, name, x);
        _world.Replace(mob, m => m with { Position = new Position(x, 0, y), Aggressive = true, AggroRadius = radius });
    }

    // Длина первого нашего пути до руды по логу, м
    private float FirstPathLength()
    {
        var line = _log.First(e => e.Message.StartsWith("Наш путь до Железная руда: путь: по земле")).Message;
        var text = line.Substring(line.IndexOf("по земле", StringComparison.Ordinal) + 9);
        return float.Parse(text.Substring(0, text.IndexOf(' ')));
    }

    [Fact]
    public void OreInGuardAggroIsApproachedStraight()
    {
        // 05.12: руда в агре сторожа (к ней идём драться с петом), а путь «обходил» и его: вход в его агр платил каждый путь — перебор на
        // сотни метров, путь не считался или выходил крюк. Сторож у цели — не помеха: прямо к руде
        OpenGround();
        GatherWithPickaxe();
        AddOre(0xC0000001, 60);
        AddAggressive(0x80000001, "Волк", 52, 0, 10); // руда в 8 м от него — в агре, встать — в 6 м

        for (var i = 0; i < 8 && !_actions.Calls.Any(c => c.StartsWith("move")); i++)
            Tick();

        Assert.Equal("move (58,0; 0,0; h 0,0)", _actions.Calls.First(c => c.StartsWith("move")));
    }

    [Fact]
    public void OreInGuardAggroOtherMobOnTheWayIsAvoided()
    {
        // Руда в агре сторожа, на прямой к ней — агр другого моба: его обходим, а сторожа — нет (к руде, не кругом сторожа)
        OpenGround();
        GatherWithPickaxe();
        AddOre(0xC0000001, 60);
        AddAggressive(0x80000001, "Волк", 52, 0, 10);
        AddAggressive(0x80000002, "Кабан", 18, 0, 4);

        for (var i = 0; i < 8 && !_actions.Calls.Any(c => c.StartsWith("move")); i++)
            Tick();

        var first = _actions.Calls.First(c => c.StartsWith("move"));
        Assert.NotEqual("move (58,0; 0,0; h 0,0)", first); // не напрямик через кабана
        Assert.InRange(FirstPathLength(), 58, 70);         // крюк — только вокруг кабана
    }

    [Fact]
    public void SwimmingApproachKeepsOurPathNotGameRoute()
    {
        // 05.12: перс поплыл посреди нашего пути — подход отдавался игре («Бегу к …»), та вела напрямик в агр. Вода для пути — земля:
        // ведём дальше обычной командой (в воде она держит глубину), на берегу — так же
        OpenGround();
        GatherWithPickaxe();
        AddOre(0xC0000001, 20);
        _world.InWater = true;

        Tick();
        Tick();
        Assert.Equal("move (18,0; 0,0; h 0,0)", _actions.Calls.First());
        Assert.DoesNotContain(_actions.Calls, c => c.StartsWith("gather") || c.StartsWith("fly") || c.Contains("автопуть"));

        _world.InWater = false; // вышли на берег
        _world.Position = new Position(10, 0, 0);
        Tick();
        Tick();
        Assert.DoesNotContain(_actions.Calls, c => c.StartsWith("gather") || c.StartsWith("fly") || c.Contains("автопуть"));
    }

    // Ровно; первое чтение земли не в потоке проверки (путь в фоне) — 3 с: ходы проверки за это время пути не дождутся
    private sealed class SlowSpace(int main) : IAirSpace
    {
        private int _slept;

        public float? Ground(float x, float y)
        {
            if (System.Environment.CurrentManagedThreadId != main && System.Threading.Interlocked.Exchange(ref _slept, 1) == 0)
                System.Threading.Thread.Sleep(3000);
            return 0;
        }

        public bool Blocked(float x, float h, float y, float radius) => false;
    }

    [Fact]
    public void ApproachWaitsForPathOnlyOnItsOwnTurns()
    {
        // 05.12: подход начался, ход забрал бой на 17 с — после боя «путь не считается» сразу, и перс бежал к руде игрой, напрямик
        // Поток проверки — тот, что ходит мозгом; место может читаться и в фоне (Ready)
        var main = System.Environment.CurrentManagedThreadId;
        _planner = new PathPlanner((_, _, _, _) => new SlowSpace(main)) { Background = true };
        _planner.SpaceAround(new Position(0, 0, 0), new Position(50, 0, 0));
        GatherWithPickaxe();
        AddOre(0xC0000001, 20);

        Tick();
        Tick();
        Tick(10); // ход был у других
        Tick();

        Assert.DoesNotContain(_actions.Calls, c => c.StartsWith("gather"));
        Assert.DoesNotContain(_log, e => e.Message.Contains("путь не считается"));

        Tick(1);
        Tick(1);
        Tick(1); // своими ходами — больше 2 с без шага
        Assert.Contains(_log, e => e.Message.Contains("путь не считается"));
    }

    // Ровно; после Slow() один расчёт не в потоке проверки идёт 150 мс — дольше 50 мс, которые ход мозга ждёт ход ведения
    private sealed class GatedSpace(int main) : IAirSpace
    {
        private int _slow;

        public void Slow() => System.Threading.Interlocked.Exchange(ref _slow, 1);

        public float? Ground(float x, float y)
        {
            Pause();
            return 0;
        }

        public bool Blocked(float x, float h, float y, float radius)
        {
            Pause();
            return false;
        }

        private void Pause()
        {
            if (System.Environment.CurrentManagedThreadId != main && System.Threading.Interlocked.Exchange(ref _slow, 0) == 1)
                System.Threading.Thread.Sleep(150);
        }
    }

    [Fact]
    public void ApproachKeepsOurPathWhenTargetMovesAway()
    {
        // 08.12: заяц бегал — через 2 с от начала подхода он отошёл, путь стал считаться заново, и подход принял это за «путь не
        // считается»: перс бежал к нему напрямик, за камень. Ждать первого шага — от последнего шага пути, а не от начала подхода
        var main = System.Environment.CurrentManagedThreadId;
        var space = new GatedSpace(main);
        _planner = new PathPlanner((_, _, _, _) => space) { Background = true };
        _planner.SpaceAround(new Position(0, 0, 0), new Position(80, 0, 0));
        _settings.Target.KillMobs = true;
        _settings.Combat.UseSword = true;
        var mob = _world.AddMob(0x80000001, "Заяц", 40, hp: 500);
        _world.TargetWid = mob.Wid;

        // Путь считается в фоне: ходы без сдвига времени игры с реальной паузой — под нагрузкой (тесты на файлах клиента рядом) расчёт
        // идёт дольше 2 с игры, и подход отдавал ход игре
        Tick();
        for (var i = 0; i < 200 && !_actions.Calls.Any(c => c.StartsWith("move")); i++)
        {
            System.Threading.Thread.Sleep(50);
            Tick(0);
        }
        Assert.Contains(_actions.Calls, c => c.StartsWith("move"));
        Tick(1);
        Tick(1);
        Tick(1); // идём уже 3 с

        space.Slow();
        _world.Replace(mob, n => n with { Position = new Position(55, 0, 0) }); // отбежал
        var moves = _actions.Calls.Count(c => c.StartsWith("move"));
        // Ходы по 0,1 с игры: 15 ходов — 1,5 с (меньше 2 с ожидания первого шага). Расчёт пути в фоне ходы не ждут — между ними
        // реальная пауза, как у бота: иначе все ходы проходят за миллисекунду, и путь не успевает
        for (var i = 0; i < 15 && _actions.Calls.Count(c => c.StartsWith("move")) == moves; i++)
        {
            System.Threading.Thread.Sleep(50);
            Tick(0.1);
        }

        Assert.DoesNotContain(_log, e => e.Message.Contains("путь не считается"));
        Assert.Contains(_log, e => e.Message.Contains("иду нашим путём"));
        Assert.Equal("move (52,5; 0,0; h 0,0)", _actions.Calls.Last(c => c.StartsWith("move")));
    }

    [Fact]
    public void SwordRunsTo3mThenAttacks()
    {
        OpenGround();
        _settings.Target.KillMobs = true;
        _settings.Combat.UseSword = true;
        _world.TargetWid = _world.AddMob(0x80000001, "Волк", 15, hp: 500).Wid;

        Tick();
        Tick();
        Assert.StartsWith("move", _actions.Calls.First());
        Assert.DoesNotContain("attack", _actions.Calls);

        _world.Position = new Position(12.5f, 0, 0); // 2,5 м
        Tick();
        Tick();
        Assert.Equal("attack", LastCall);
    }

    [Fact]
    public void SkillApproachRunsToRangeNotToMob()
    {
        // Моб в 40 м, скилл бьёт с 25,5: бежим в место в 24 м от моба (дальность − 1 м запаса − 0,5), а не к самому мобу —
        // иначе игра бежит к мобу и после «дошли», пока перса не остановит каст (05.12: пробегал в агр моба)
        OpenGround();
        _settings.Target.KillMobs = true;
        _settings.Combat.UseSkill = true;
        _settings.Combat.AttackSkillId = 299;
        var skill = _world.AddSkill(299);
        _world.Skills[_world.Skills.IndexOf(skill)] = skill with { Range = 25.5f };
        _world.TargetWid = _world.AddMob(0x80000001, "Волк", 40, hp: 500).Wid;

        Tick();
        Tick();

        Assert.Equal("move (16,0; 0,0; h 0,0)", _actions.Calls.First(c => c.StartsWith("move")));
    }

    [Theory]
    [InlineData(40, 0, 24, 16)]    // ровно: в 24 м от цели
    [InlineData(30, 8, 24, 7.37)]  // цель на 8 м выше: по карте 22,6 м — по прямой как раз 24
    [InlineData(10, 0, 24, 0)]     // уже ближе — стоим
    [InlineData(30, 30, 24, 30)]   // цель выше дальности — под неё
    public void StandIsAtRangeOnLineToTarget(float x, float height, float distance, float standX)
    {
        var stand = ApproachWalk.Stand(new Position(0, 0, 0), new Position(x, height, 0), distance);

        Assert.Equal(standX, stand.X, 1);
        Assert.Equal(0, stand.Y, 1);
        Assert.Equal(0, stand.Height, 1);
    }

    [Fact]
    public void FlyingApproachGoesToTargetItself()
    {
        // В полёте — к самой цели, как раньше: место на дальности от ресурса висит у земли, так низко полётник не опускается
        OpenGround();
        _settings.Target.KillMobs = true;
        _settings.Combat.UseSkill = true;
        _settings.Combat.AttackSkillId = 299;
        var skill = _world.AddSkill(299);
        _world.Skills[_world.Skills.IndexOf(skill)] = skill with { Range = 25.5f };
        _world.Flying = true;
        _world.Position = new Position(0, 10, 0);
        _world.TargetWid = _world.AddMob(0x80000001, "Волк", 40, hp: 500).Wid;

        Tick();
        Tick();

        Assert.StartsWith("fly (40,0; 0,0", _actions.Calls.First(c => c.StartsWith("fly")));
    }

    [Fact]
    public void StandSkipsPlaceWhereCannotStand()
    {
        // Место на прямой (16; 0) — в камне (или вода, дерево): берём ближайшее на той же дальности, 15° в сторону
        var stand = ApproachWalk.Stand(new Position(0, 0, 0), new Position(40, 0, 0), 24,
            (x, y) => (x - 16) * (x - 16) + y * y < 9 ? null : 0);

        Assert.Equal(24, stand.HorizontalDistanceTo(new Position(40, 0, 0)), 1);
        Assert.Equal(16.8, stand.X, 1);
        Assert.Equal(6.2, Math.Abs(stand.Y), 1);
    }

    [Fact]
    public void StandCountsGroundHeightOfThePlace()
    {
        // Перс на 0, цель на 8; земля у места — на 4: до цели по прямой 24 — по карте √(24² − 4²) = 23,7, а не 22,6
        var stand = ApproachWalk.Stand(new Position(0, 0, 0), new Position(40, 8, 0), 24, (_, _) => 4);

        Assert.Equal(40 - 23.66, stand.X, 1);
        Assert.Equal(4, stand.Height, 1);
    }

    [Fact]
    public void StandOnLineWhenNowhereToStand()
    {
        var stand = ApproachWalk.Stand(new Position(0, 0, 0), new Position(40, 0, 0), 24, (_, _) => null);

        Assert.Equal(16, stand.X, 1);
        Assert.Equal(0, stand.Y, 1);
    }

    // Плита 1,4 м 20 × 20 (x и y 0…20) на ровной земле
    private static PathPlanner PlatePlanner()
    {
        var planner = new PathPlanner((_, _, _, _) => Bricks.Space(0, Bricks.Box(0, 0, -1, 20, 20, 1.4f)));
        planner.SpaceAround(new Position(0, 0, 0), new Position(50, 0, 0));
        return planner;
    }

    // Мост 5 м (настил 4,5…5) вдоль x 20…60, y −3…3 над ровной землёй: под ним свободно
    private static PathPlanner BridgePlanner()
    {
        var planner = new PathPlanner((_, _, _, _) => Bricks.Space(0, Bricks.Box(20, -3, 4.5f, 60, 3, 5)));
        planner.SpaceAround(new Position(0, 0, 0), new Position(50, 0, 0));
        return planner;
    }

    [Fact]
    public void StandOnPlateWhenTargetIsOnIt()
    {
        // Цель на плите — встаём на плите в 2,5 м от неё (круг — от плиты), а не на земле в 2,1 м: там внутри плиты
        var planner = PlatePlanner();
        Position me = new(30, 0, 10), target = new(10, 1.4f, 10);

        var stand = ApproachWalk.Stand(me, target, 2.5f, (x, y) => planner.FootingNear(me, target, x, y, target.Height));

        Assert.Equal(12.5, stand.X, 1);
        Assert.Equal(10, stand.Y, 1);
        Assert.Equal(1.4, stand.Height, 2);
    }

    [Fact]
    public void StandUnderBridgeWhenMobIsUnderIt()
    {
        // Перс на мосту, моб под ним: встаём внизу рядом с мобом, а не на мосту над ним
        var planner = BridgePlanner();
        Position me = new(30, 5, 0), target = new(40, 0, 0);

        var stand = ApproachWalk.Stand(me, target, 2.5f, (x, y) => planner.FootingNear(me, target, x, y, target.Height));

        Assert.Equal(37.5, stand.X, 1);
        Assert.Equal(0, stand.Height, 2);
    }

    [Fact]
    public void NotInReachRightAboveMobOnOtherFloor()
    {
        // Перс на мосту прямо над мобом (5 м ниже): пешком «под ним» — это когда высоту не набрать; с моста вниз сойти можно
        var planner = BridgePlanner();
        _world.Position = new Position(40, 5, 0);
        var mob = new Position(40.5f, 0, 0);

        Assert.False(ApproachWalk.InReach(_world.Snapshot(), mob, 3, planner));
        Assert.True(ApproachWalk.InReach(_world.Snapshot(), mob, 3)); // без полов — по горизонтали, как раньше
        // Моб в воздухе над мостом — пола у него нет: под ним — подошли
        Assert.True(ApproachWalk.InReach(_world.Snapshot(), new Position(40.5f, 15, 0), 3, planner));
        // На земле под летящим мобом — тоже
        _world.Position = new Position(10, 0, 0);
        Assert.True(ApproachWalk.InReach(_world.Snapshot(), new Position(10.5f, 10, 0), 3, planner));
    }

    [Fact]
    public void OreUnderBridgeIsApproachedFromBelow()
    {
        // Руда под мостом, перс на мосту над ней: раньше — «в дальности» (по горизонтали 0,5 м) и копать с моста; теперь — вниз к ней
        _planner = BridgePlanner();
        GatherWithPickaxe();
        _world.Position = new Position(40, 5, 0);
        AddOre(0xC0000001, 40.5f);

        Tick();
        Tick();

        Assert.DoesNotContain(_actions.Calls, c => c.StartsWith("gather"));
        Assert.StartsWith("move", _actions.Calls.First());
        Assert.Contains(_log, e => e.Message.StartsWith("Подход к Железная руда"));
    }

    // Ровно, камень на месте в 24 м от моба (моб в 40 м) — на прямой к нему не встать
    private sealed class RockAtStandSpace : IAirSpace
    {
        public float? Ground(float x, float y) => 0;
        public bool Blocked(float x, float h, float y, float radius) => (x - 16) * (x - 16) + y * y < (2 + radius) * (2 + radius);
    }

    [Fact]
    public void SkillApproachRunsAroundRockToStand()
    {
        _planner = new PathPlanner((_, _, _, _) => new RockAtStandSpace());
        _planner.SpaceAround(new Position(0, 0, 0), new Position(50, 0, 0));
        _settings.Target.KillMobs = true;
        _settings.Combat.UseSkill = true;
        _settings.Combat.AttackSkillId = 299;
        var skill = _world.AddSkill(299);
        _world.Skills[_world.Skills.IndexOf(skill)] = skill with { Range = 25.5f };
        _world.TargetWid = _world.AddMob(0x80000001, "Волк", 40, hp: 500).Wid;

        Tick();
        Tick();

        // Не в камень (16; 0), а рядом — в 24 м от моба, где можно встать
        var move = _actions.Calls.First(c => c.StartsWith("move"));
        Assert.DoesNotContain("move (16,0; 0,0", move);
        Assert.Contains(_log, e => e.Message.StartsWith("Подход к Волк"));
        Assert.Equal("move (16,8; -6,2; h 0,0)", move);
    }

    [Fact]
    public void LootIsApproachedTo2_5mThenPicked()
    {
        Driver.Teleport = false;
        _settings.Loot.Radius = 10;
        KillMobForLoot(); // моб умер в 2 м
        _world.Ground.Add(new GroundItem(0, 0xC0000002, 8094, GroundItemKind.Item, new Position(9, 0, 0), "Мягкий мех"));

        Tick();
        Tick();
        Assert.DoesNotContain(_actions.Calls, c => c.StartsWith("pickup"));
        Assert.Equal("drive (9,0; 0,0; h 0,0) дальность 2,5 — Мягкий мех", LastCall);

        _world.Position = new Position(7, 0, 0); // 2 м
        Driver.Finish(DriveStatus.Arrived);
        Tick();
        Assert.Equal("pickup-approach C0000002", LastCall);
    }

    [Fact]
    public void SmartReturnGoesAroundRockBySmartWalk()
    {
        _planner = new PathPlanner((_, _, _, _) => new RockSpace());
        _planner.SpaceAround(new Position(0, 0, 0), new Position(50, 0, 0)); // место уже прочитано
        FarmAt(50);

        IdleUntilReturn();

        // Первая команда — «напрямик» в обход камня (не в центр и не автопуть игры)
        var first = _actions.Calls.First(c => c.StartsWith("move"));
        Assert.DoesNotContain("автопуть", first);
        Assert.NotEqual("move (50,0; 0,0; h 0,0)", first);
        Assert.Contains(_log, e => e.Message.StartsWith("Наш путь до центра фарма: путь: по земле"));
    }

    [Fact]
    public void NoTargetsFarFromCenterRunsBack()
    {
        FarmAt(50);

        IdleUntilReturn();

        Assert.Equal(["move (50,0; 0,0; h 0,0) автопуть"], _actions.Calls);
        Assert.Contains(_log, e => e.Message.StartsWith("Вне радиуса фарма, целей нет — возвращаюсь в центр"));
    }

    [Fact]
    public void MobInRadiusBeatsReturn()
    {
        FarmAt(50);
        _world.AddMob(0x80000001, "Волк", 40);

        Tick();

        Assert.Equal(["select 80000001"], _actions.Calls);
    }

    [Fact]
    public void InsideRadiusOrReturnOffStaysPut()
    {
        // Центр — точка старта, перс отошёл на 30 м, но радиус 60: внутри — стоим
        _settings.Target.KillMobs = true;
        Tick();
        _world.Position = new Position(30, 0, 0);
        for (var i = 0; i < 12; i++)
            Tick();
        Assert.Empty(_actions.Calls);

        // Радиус 0 — без ограничения, возвращаться некуда
        _settings.Target.FarmRadius = 0;
        _brain = null;
        _world.Position = new Position(0, 0, 0);
        Tick();
        _world.Position = new Position(400, 0, 0);
        for (var i = 0; i < 12; i++)
            Tick();
        Assert.Empty(_actions.Calls);
        _settings.Target.FarmRadius = 60;

        // Ушёл далеко, но возврат выключен
        _settings.Target.ReturnToCenter = false;
        _brain = null;
        _world.Position = new Position(0, 0, 0);
        Tick();
        _world.Position = new Position(100, 0, 0);
        for (var i = 0; i < 12; i++)
            Tick();
        Assert.Empty(_actions.Calls);
    }

    [Theory]
    [InlineData(30, true)]  // на краю большого радиуса мобов из списка не видно — через 10 с идём в центр
    [InlineData(10, false)] // почти в центре — стоим и ждём
    public void InsideRadiusLongIdleFarFromCenterGoesToCenter(float fromCenter, bool goes)
    {
        FarmAt(fromCenter, radius: 60);

        for (var i = 0; i < 36; i++) // 9 с — ещё ждём: может, моб покажется
            Tick();
        Assert.Empty(_actions.Calls);

        for (var i = 0; i < 8; i++)
            Tick();

        Assert.Equal(goes ? [$"move ({fromCenter:0.0}; 0,0; h 0,0) автопуть"] : [], _actions.Calls);
        if (goes)
            Assert.Contains(_log, e => e.Message.StartsWith("Целей рядом нет 10 с — иду в центр фарма"));
    }

    [Fact]
    public void ReturnNotSentWaitsBeforeTryingAgain()
    {
        // Бег не отправляется (клиент отказал) — пауза, а не попытка на каждом снимке
        FarmAt(30, radius: 60);
        _actions.Refuse.Add("move");

        for (var i = 0; i < 64; i++) // 16 с: через 10 с без целей — в центр, отказ, дальше ждём
            Tick();

        Assert.Single(_actions.Calls, c => c.StartsWith("move"));
    }

    [Fact]
    public void ReturnInAirFliesAtOwnHeight()
    {
        // В воздухе за радиусом — к центру на своей высоте, а не к земле (на перелёте — в склон); сядет уже в радиусе
        FarmAt(30, radius: 60);
        _world.Flying = true;
        _world.Position = new Position(-40, 25, 0);

        for (var i = 0; i < 44; i++)
            Tick();

        Assert.Equal(["fly (30,0; 0,0; h 25,0)"], _actions.Calls);
    }

    [Fact]
    public void GroundFarmInAirLandsBeforeNewTarget()
    {
        // Точка фарма на земле, а перс в радиусе летит — до выбора цели садится, цель потом
        FarmAt(10, radius: 60);
        _settings.Combat.UseSkill = true;
        _world.AddSkill(299);
        _world.Flying = true;
        _world.Position = new Position(0, 20, 0);
        _world.AddMob(0x80000001, "Волк", 5);

        Tick();
        Tick();

        Assert.Equal(["fly-toggle"], _actions.Calls);
        Assert.Contains(_log, e => e.Message == "Центр фарма на земле, а перс в воздухе — сажусь");
    }

    [Fact]
    public void CastingAfterFightIsCancelledBeforeLanding()
    {
        // Бой кончился, а перс ещё кастует — игра «Полёт» не примет: сначала прервать каст, потом сесть
        FarmAt(10, radius: 60);
        _world.Flying = true;
        _world.Casting = true;
        _world.CastingSkillId = 299;
        _world.Position = new Position(0, 20, 0);

        Tick();
        Assert.Equal(["cancel"], _actions.Calls);
        _world.Casting = false;
        _world.CastingSkillId = 0;
        for (var i = 0; i < 4; i++)
            Tick();

        Assert.Equal(["cancel", "fly-toggle"], _actions.Calls);
    }

    [Fact]
    public void LandingIgnoredRetriesAndTakesNoTarget()
    {
        // Игра не приняла «сесть» — жмём снова, а цель не берём и пета не зовём, сколько бы ни ждать
        FarmAt(10, radius: 60);
        _settings.Combat.UseSkill = true;
        _world.AddSkill(299);
        _world.Flying = true;
        _world.Position = new Position(0, 20, 0);
        _world.AddMob(0x80000001, "Волк", 5);

        for (var i = 0; i < 4 * 60; i++) // минута — перс так и висит
            Tick();

        Assert.True(_actions.Calls.Count(x => x == "fly-toggle") >= 3);
        Assert.All(_actions.Calls, call => Assert.Equal("fly-toggle", call));
        Assert.Contains(_log, e => e.Message.StartsWith("Не смог сесть"));
    }

    [Fact]
    public void AttackedWhileLandingFightsBack()
    {
        // Пытаемся сесть (игра не принимает), а на нас напали — отбиваемся с полёта, сесть пробуем после боя
        FarmAt(10, radius: 60);
        _settings.Combat.UseSkill = true;
        _world.AddSkill(299);
        _world.Flying = true;
        _world.Position = new Position(0, 20, 0);
        Tick();
        Assert.Equal(["fly-toggle"], _actions.Calls);

        _world.AddMob(0x80000001, "Волк", 5, targetWid: FakeWorld.HostWid);
        for (var i = 0; i < 8; i++)
            Tick();

        Assert.Contains(_actions.Calls, call => call.StartsWith("select 80000001") || call.StartsWith("apply 299"));
    }

    [Fact]
    public void InFightStanceIsNotTouched()
    {
        // Взлетели посреди боя — бой не рвём, бьём дальше; сядем перед следующей целью
        FarmAt(10, radius: 60);
        _settings.Combat.UseSkill = true;
        _world.AddSkill(299);
        _world.TargetWid = _world.AddMob(0x80000001, "Волк", 5).Wid;
        for (var i = 0; i < 4; i++)
            Tick();
        Assert.Contains("apply 299 0", _actions.Calls);
        _world.Flying = true;
        _world.Position = new Position(0, 20, 0);

        for (var i = 0; i < 8; i++)
            Tick();

        Assert.DoesNotContain("fly-toggle", _actions.Calls);
    }

    [Fact]
    public void StartPointHasNoStance()
    {
        // Без сохранённой точки (центр — где нажали «Старт») позы нет: в воздухе не сажаем
        _settings.Target.KillMobs = true;
        _settings.Target.FarmRadius = 60;
        _world.Flying = true;
        _world.Position = new Position(0, 20, 0);

        for (var i = 0; i < 60; i++)
            Tick();

        Assert.DoesNotContain("fly-toggle", _actions.Calls);
    }

    // Центр фарма в воздухе (точку запоминали в полёте): старт — висим в нём, потом сели под ним (копали)
    private void FarmInAirThenLand(Position landed)
    {
        _settings.Target.KillMobs = true;
        _settings.Target.FarmRadius = 90;
        _settings.Target.FarmPoints = [FarmPoint.At("Небо", new Position(3, 50, 0), flying: true)];
        _settings.Target.FarmCenter = "Небо";
        _world.Flying = true;
        _world.Position = new Position(3, 50, 0);
        Tick();
        _world.Flying = landed.Height > 0;
        _world.Position = landed;
    }

    [Fact]
    public void BelowAirCenterTakesOffAndClimbsToIt()
    {
        // Оказались на земле под центром в воздухе — снизу мобов в воздухе не видно: до новой цели взлетаем и к центру
        FarmInAirThenLand(new Position(0, 0, 0));

        Tick();
        Assert.Equal(["fly-toggle"], _actions.Calls);
        Assert.Contains(_log, e => e.Message.StartsWith("Центр фарма в воздухе, а перс на земле — взлетаю"));

        _world.Flying = true;
        Tick();
        Tick();

        Assert.Equal(["fly-toggle", "fly (3,0; 0,0; h 50,0)"], _actions.Calls);
        Assert.Contains(_log, e => e.Message.StartsWith("Взлетел — поднимаюсь к центру фарма, 50 м вверх"));
    }

    [Fact]
    public void AfterDigInsideRadiusGoesToCenterWithoutLongWait()
    {
        // Выкопали, мобов нет — в центр через 2 с, а не через 10: копали, значит, рядом и так никого
        GatherWithPickaxe();
        FarmAt(30, radius: 60);
        var ore = AddOre(0xC0000001, 12);
        Tick();
        _world.Position = new Position(12, 0, 0);
        _world.Gather = new GatherProgress(true, 100, 7000);
        Tick(1);
        _world.Gather = new GatherProgress(false, 7000, 7000);
        _world.Ground.Remove(ore);
        Tick(4);

        for (var i = 0; i < 16; i++) // 4 с
            Tick();

        Assert.Equal(["gather C0000001", "move (30,0; 0,0; h 0,0) автопуть"], _actions.Calls);
        Assert.Contains(_log, e => e.Message.StartsWith("Выкопал, целей рядом нет — иду в центр фарма, 18 м"));
    }

    [Theory]
    [InlineData(40f, null)]  // в воздухе чуть ниже центра (меньше 15) — на месте
    [InlineData(80f, null)]  // выше центра — мобов в воздухе видно и так
    [InlineData(0f, false)]  // на земле, полётника нет — взлететь нечем
    public void NearAirCenterStaysPut(float height, bool? hasFlyer)
    {
        FarmInAirThenLand(new Position(0, height, 0));
        _world.HasFlyer = hasFlyer;

        for (var i = 0; i < 60; i++)
            Tick();

        Assert.Empty(_actions.Calls);
    }

    [Fact]
    public void ReturnInWaterSwimsToCenterWithItsHeight()
    {
        // В воде к центру — с его высотой: обычный ход держит глубину и до центра не доводит
        FarmAt(30, radius: 60);
        _world.InWater = true;
        _world.Position = new Position(0, -6, 0);

        for (var i = 0; i < 44; i++)
            Tick();

        Assert.Equal(["fly (30,0; 0,0; h 0,0)"], _actions.Calls);
    }

    [Fact]
    public void FightInterruptsReturn()
    {
        // Бежим в центр (фон) — появился моб: удар скиллом важнее бега
        FarmAt(50, radius: 48);
        _settings.Combat.UseSkill = true;
        _world.AddSkill(299);
        IdleUntilReturn();
        Assert.StartsWith("move", LastCall);

        _world.TargetWid = _world.AddMob(0x80000001, "Волк", 5).Wid;
        Tick();
        Tick();

        Assert.Equal("apply 299 0", LastCall);
    }

    [Fact]
    public void ComeCloserReplacesReturn()
    {
        // Бежим в центр — моб далеко: свой подход к нему вместо бега в центр
        FarmAt(50, radius: 48);
        _settings.Combat.ComeCloser = true;
        _settings.Combat.ComeCloserDistance = 8;
        _settings.Target.ReturnPath = ApproachPath.Direct;
        IdleUntilReturn();
        Assert.Equal("move (50,0; 0,0; h 0,0)", LastCall);

        _world.TargetWid = _world.AddMob(0x80000001, "Волк", 20).Wid;
        Tick();
        Tick();

        Assert.Equal("move (14,0; 0,0; h 0,0)", LastCall);
    }

    [Fact]
    public void ComeCloserMobNearDoesNotWaitForReturn()
    {
        // Бежим в центр — моб уже ближе нужного: бьём сразу, не «добегаем» до центра
        FarmAt(50, radius: 48);
        _settings.Combat.ComeCloser = true;
        _settings.Combat.ComeCloserDistance = 8;
        _settings.Combat.UseSkill = true;
        _world.AddSkill(299);
        IdleUntilReturn();
        Assert.StartsWith("move", LastCall);

        _world.TargetWid = _world.AddMob(0x80000001, "Волк", 5).Wid;
        Tick();
        Tick();

        Assert.Equal("apply 299 0", LastCall);
    }

    [Fact]
    public void ReturnPathIsSeparateFromApproach()
    {
        // В центр — как выбрано для возврата (прямо), подход к мобу его не меняет
        FarmAt(50);
        _settings.Target.ReturnPath = ApproachPath.Direct;

        IdleUntilReturn();

        Assert.Equal(["move (50,0; 0,0; h 0,0)"], _actions.Calls);
    }

    [Fact]
    public void ApproachStopsWithinDistanceNoSecondRun()
    {
        // Перс встал на краю допуска «дошли» (1.5 м до точки, дальше от моба) — всё равно ближе нужного: бьём, не доподходим
        _settings.Target.KillMobs = true;
        _settings.Combat.ComeCloser = true;
        _settings.Combat.ComeCloserDistance = 3;
        _settings.Combat.UseSkill = true;
        _world.AddSkill(299);
        var mob = _world.AddMob(0x80000001, "Скарабей", 20);
        _world.TargetWid = mob.Wid;
        Tick();
        Assert.Equal("move (19,0; 0,0; h 0,0)", LastCall); // точка в 1 м от моба (3 − 2)

        _world.Position = new Position(17.5f, 0, 0);
        Tick();
        Tick();

        Assert.Equal("apply 299 0", LastCall);
        Assert.Single(_actions.Calls, c => c.StartsWith("move"));
    }

    [Theory]
    [InlineData(1500, false)] // лечение вот-вот — атаку не начинаем
    [InlineData(10000, true)] // ждать долго — бьём
    public void PetStillLowWaitsForHealInsteadOfAttack(int healCooldownMs, bool attacks)
    {
        PetNeedsHealSoon();
        _world.SetPet(1, hpRatio: 0.4f);
        _world.Skills.RemoveAll(s => s.Id == 330);
        _world.AddSkill(330, healCooldownMs);
        _settings.Target.KillMobs = true;
        _settings.Combat.UseSkill = true;
        _world.AddSkill(299);
        _world.TargetWid = _world.AddMob(0x80000001, "Волк", 3).Wid;

        Tick();
        Tick();

        Assert.Equal(attacks, _actions.Calls.Contains("apply 299 0"));
    }
}
