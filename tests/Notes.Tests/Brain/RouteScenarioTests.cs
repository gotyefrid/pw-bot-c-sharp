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

/// <summary>Режим «Собирать ресурсы»: обход точек по кругу, копание у точки, только защита.</summary>
public class RouteScenarioTests
{
    private const uint Pickaxe = 3073;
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

    private int _routeStart;
    private string? _stopped;

    private sealed class ListSink(List<LogEntry> entries) : ILogSink
    {
        public void Write(LogEntry entry) => entries.Add(entry);
    }

    public RouteScenarioTests()
    {
        _settings.Mode = BotMode.GatherResources;
        _settings.Pet.Enabled = false;
        _settings.Potions.MpPercent = 0;
        _world.Bag.Add(new InventoryItem(5, Pickaxe, 0, 1, null, null));
    }

    private IBotRunner Brain
    {
        get
        {
            if (_brain is not null)
                return _brain;
            _brain = BotModes.Create(BotMode.GatherResources, new ActionRunner(new GameControl(_actions, driver: Driver), NullLogger.Instance), Skills, _settings,
                new Logger { MinLevel = LogLevel.Debug }.AddSink(new ListSink(_log)).For("мозг"), [Pickaxe], _routeStart, new Random(1), land: _land);
            _brain.StopRequested += reason => _stopped = reason;
            return _brain;
        }
    }

    private void Tick(double seconds = 0.25) => Brain.Tick(_world.Wait(seconds).Snapshot());

    // Дошёл походом — «копать» только после покоя (DriveWalk.Quiet)
    private const double Settle = 0.6;

    // Вызовы без «drive отпущен»: поход обхода, вытесненный другим действием (бой, уход вверх), — не шаг поведения
    private List<string> Acts() => _actions.Calls.Where(c => c != "drive отпущен").ToList();

    private void Route(params float[] xs)
        => _settings.Route.Points = xs.Select((x, i) => RoutePoint.At($"Точка {i + 1}", new Position(x, 0, 0))).ToList();

    // Точки «в воздухе»: копаем с полётника, у точки не слезаем
    private void AirRoute(params float[] xs)
        => _settings.Route.Points = xs.Select((x, i) => RoutePoint.At($"Точка {i + 1}", new Position(x, 0, 0), flying: true)).ToList();

    private GroundItem AddResource(uint id, float x, string name)
    {
        var item = new GroundItem(0, id, 3079, GroundItemKind.Resource, new Position(x, 0, 0), name);
        _world.Ground.Add(item);
        return item;
    }

    [Fact]
    public void PointsAreVisitedInOrderAndAfterLastComesFirst()
    {
        // Водитель довёл (здесь — сразу у точки): «дошёл» → на точке ищем → нечего — к следующей
        Route(50, 100);
        Driver.Teleport = true;

        for (var i = 0; i < 7; i++)
            Tick();

        Assert.Equal(["drive (50,0; 0,0; h 0,0) — точки 1", "drive (100,0; 0,0; h 0,0) — точки 2", "drive (50,0; 0,0; h 0,0) — точки 1"],
            _actions.Calls);
        Assert.Contains(_log, e => e.Message.StartsWith("На точке 1/2 — ищу: все ресурсы"));
        Assert.Contains(_log, e => e.Message.StartsWith("Точка 2 — здесь всё; дальше 1/2"));
    }

    // Вода глубиной 1 м везде, где x меньше maxX
    private static Land WaterBelow(float maxX) => FakeLand.Flat(0, Notes.Tests.Travel.Bricks.Pool(-2000, -1000, maxX + 2000, 1));

    [Fact]
    public void FliesToAirPointAtItsHeightAroundAggro()
    {
        // Точка в воздухе: водителю — лётом на её высоте, в обход агра (путь — его дело)
        _settings.Route.Points = [RoutePoint.At("Руда", new Position(80, 30, 0), flying: true)];
        _world.Flying = true;
        _world.Position = new Position(0, 30, 0);

        Tick();

        Assert.Equal(["drive (80,0; 0,0; h 30,0) воздух — точки 1"], _actions.Calls);
        Assert.True(Driver.Options!.AvoidAggro);
        // Без высоты перелёта: её набирают строго вверх, а к точке — напрямую
        Assert.Null(Driver.Options.Air!.Cruise);
        Assert.Contains(_log, e => e.Message.StartsWith("Лечу к точке 1/1"));
    }

    [Fact]
    public void AfterDiggingGoesStraightToNextPoint()
    {
        // Копали у точки 1 и отошли на 8 м: к точке 2 — сразу оттуда, без возврата на точку 1
        Route(20, 60);
        _world.Position = new Position(20, 0, 0);
        AddResource(0xC0000001, 22, "Железная руда");
        Tick(); // на точке 1
        Tick(); // копать
        Assert.Contains(_actions.Calls, c => c.StartsWith("gather"));

        _world.Ground.Clear(); // выкопали
        _world.Position = new Position(28, 0, 0);
        _actions.Calls.Clear();
        for (var i = 0; i < 6; i++)
            Tick(1);

        Assert.DoesNotContain(_log, e => e.Message.Contains("возвращаюсь на неё"));
        Assert.Contains("drive (60,0; 0,0; h 0,0) — точки 2", _actions.Calls);
    }

    [Fact]
    public void StuckOnFootTakesOffThenGivesUpResourceIfStillNoCloser()
    {
        // 03.12: перс час прыгал на месте в 22 м от ресурса. Пешком 15 с не ближе — взлетаем и лётом; минуту не ближе — бросаем
        Route(0);
        AddResource(0xC0000001, 20, "Железная руда");

        for (var i = 0; i < 40; i++)
            Tick(0.25); // 10 с — ещё идём
        Assert.DoesNotContain(_actions.Calls, c => c.Contains("воздух"));

        for (var i = 0; i < 24; i++)
            Tick(0.25);
        Assert.Contains(_log, e => e.Message.StartsWith("Железная руда: 15 с пешком не подхожу ближе (20 м) — взлетаю, дальше лётом"));
        // Лётом — тот же подход водителем: он и взлетит
        Assert.Contains("drive (20,0; 0,0; h 0,0) воздух дальность 3,5 — Железная руда", _actions.Calls);

        _world.Flying = true;

        // И лётом не ближе — ресурс бросаем (своим пределом копания или нашей минутой — что раньше), по кругу не ходим
        for (var i = 0; i < 300 && !_log.Any(e => e.Message.Contains("— не копаю")); i++)
            Tick(0.25);
        Assert.Contains(_log, e => e.Message.StartsWith("Железная руда:") && e.Message.Contains("— не копаю"));
    }

    [Fact]
    public void WalkingCloserIsNotStuck()
    {
        Route(0);
        AddResource(0xC0000001, 40, "Железная руда");

        for (var i = 0; i < 100; i++)
        {
            Tick(0.25);
            _world.Position = new Position(i * 0.3f, 0, 0); // 1,2 м/с — медленно, но ближе
        }

        Assert.DoesNotContain(_log, e => e.Message.Contains("не подхожу ближе"));
        Assert.DoesNotContain(_actions.Calls, c => c.Contains("воздух"));
    }

    [Fact]
    public void SeenResourceOnTheWayIsDugWithoutReachingPoint()
    {
        // Точка в 60 м, её руда уже видна в 2 м от нас (в радиусе точки) — сразу копать, до точки не идём
        Route(60);
        AddResource(0xC0000001, 2, "Железная руда");

        Tick();
        Tick();

        Assert.Contains(_log, e => e.Message.StartsWith("Вижу ресурс у точки 1/1"));
        Assert.Contains("gather C0000001", _actions.Calls);
        Assert.DoesNotContain(_actions.Calls, c => c.StartsWith("drive (60"));
    }

    [Fact]
    public void FliesToResourceBelowByDriver()
    {
        // Висим на точке на 30 м, руда внизу в 20 м в сторону: к ней — водитель лётом на дальность копания (без «над ней — вниз»)
        _settings.Route.Points = [RoutePoint.At("Руда", new Position(0, 30, 0), flying: true)];
        _world.Flying = true;
        _world.Position = new Position(0, 30, 0);
        AddResource(0xC0000001, 20, "Железная руда");

        Tick();
        Tick();

        Assert.Equal(["drive (20,0; 0,0; h 0,0) воздух дальность 3,5 — Железная руда"], _actions.Calls);
        Assert.DoesNotContain(_log, e => e.Message.StartsWith("Лечу над") || e.Message.StartsWith("Спускаюсь к"));
    }

    // Висим на точке на 30 м, руда внизу в 20 м в сторону; пет «только для боя». Волк (агрессивный, не опасный — уровень не задан)
    // в 4 м от руды: его зона (8 + 1 м) накрывает её
    private void ResourceWithAggressiveWolf(Habitat petLives, bool wolf = true)
    {
        _settings.Route.Points = [RoutePoint.At("Руда", new Position(0, 30, 0), flying: true)];
        _settings.Pet.Enabled = true;
        _settings.Pet.OnlyForFight = true;
        _world.Flying = true;
        _world.Position = new Position(0, 30, 0);
        _world.SetPets(null, new PetInCage(1, 1, 0) { Habitat = petLives });
        AddResource(0xC0000001, 20, "Железная руда");
        if (wolf)
            AddAggressive(0x80000001, "Волк", 24, level: 10);
    }

    [Fact]
    public void GroundMobsAtResource_LandsForGroundPetEvenIfFlyingPetExists()
    {
        // 03.12: у ресурса наземные оборотни, есть и пчела, и скорпион — позвали пчелу в полёте. Мобы наземные — садимся,
        // зовём наземного
        ResourceWithAggressiveWolf(Habitat.Ground);
        _world.SetPets(null, new PetInCage(1, 1, 0) { Habitat = Habitat.Ground }, new PetInCage(2, 1, 0) { Habitat = Habitat.Air });
        _world.Replace(_world.Npcs.Single(n => n.Name == "Волк"), m => m with { Habitat = Habitat.Ground });
        _world.Position = new Position(10, 30, 0);

        for (var i = 0; i < 4; i++)
            Tick();

        Assert.DoesNotContain("summon 2", _actions.Calls);
        Assert.Contains(_log, e => e.Message.StartsWith("Железная руда: Волк в 4 м от ресурса (агр 8 м) — сажусь (не в агр и не в воду), позову наземного пета"));
    }

    [Fact]
    public void FlyingMobsAtResource_FlyingPetInAir()
    {
        ResourceWithAggressiveWolf(Habitat.Ground);
        _world.SetPets(null, new PetInCage(1, 1, 0) { Habitat = Habitat.Ground }, new PetInCage(2, 1, 0) { Habitat = Habitat.Air });
        _world.Replace(_world.Npcs.Single(n => n.Name == "Волк"), m => m with { Habitat = Habitat.Air });
        _world.Position = new Position(10, 30, 0);

        for (var i = 0; i < 4; i++)
            Tick();

        Assert.Contains("summon 2", _actions.Calls);
        Assert.DoesNotContain("fly-toggle", _actions.Calls);
    }

    [Fact]
    public void FlyingPetIsSummonedInAirNearAggroZoneOfResource()
    {
        ResourceWithAggressiveWolf(Habitat.Air);

        // Далеко от зоны (24 м по карте, край — в 9) — летим как обычно
        for (var i = 0; i < 4; i++)
            Tick();
        Assert.DoesNotContain("summon 1", _actions.Calls);
        Assert.Contains(_actions.Calls, c => c.StartsWith("drive ("));

        // В 5 м от края — встаём и зовём
        _world.Position = new Position(10, 30, 0);
        for (var i = 0; i < 4; i++)
            Tick();
        Assert.Contains("summon 1", _actions.Calls);
        Assert.Contains(_log, e => e.Message == "Железная руда: Волк в 4 м от ресурса (агр 8 м) — зову пета заранее, в полёте");

        // Пет появился, волк ушёл — к руде дальше, а пета до конца ресурса не отзываем
        _world.SetPets(1, new PetInCage(1, 1, 0) { Habitat = Habitat.Air });
        _world.Npcs.RemoveAll(n => n.Name == "Волк");
        _actions.Calls.Clear();
        for (var i = 0; i < 40; i++)
            Tick();
        Assert.Contains(_actions.Calls, c => c.StartsWith("drive (") || c.StartsWith("gather"));
        Assert.DoesNotContain("recall", _actions.Calls);
    }

    [Fact]
    public void OnlyGroundPetMakesBotLandNearAggroZoneAndSummonThere()
    {
        // Сажает водитель (остановиться, не в агр и не в воду), сели — зовём наземного
        ResourceWithAggressiveWolf(Habitat.Ground);
        _world.Position = new Position(10, 30, 0);

        Tick();
        Tick();
        Assert.Equal("drive (10,0; 0,0; h 30,0) воздух сесть — посадки", _actions.Calls.Last());
        Assert.Contains(_log, e => e.Message == "Железная руда: Волк в 4 м от ресурса (агр 8 м) — сажусь (не в агр и не в воду), позову наземного пета и пойду с ним");

        _world.Flying = false;
        _world.Position = new Position(10, 0, 0);
        Driver.Finish(DriveStatus.Arrived);
        for (var i = 0; i < 10; i++)
            Tick();
        Assert.Contains("summon 1", _actions.Calls);
    }

    [Fact]
    public void GroundPetIsSummonedOnlyAfterLandingFallEnds()
    {
        // Слез с полётника — «в полёте» уже нет, а перс ещё падает: посадку не бросаем («стоять» в воздухе) и пета не зовём (каст на
        // лету игра сбивает — «не подтвердилось за 8 с»), пока водитель не сел
        ResourceWithAggressiveWolf(Habitat.Ground);
        _world.Position = new Position(10, 30, 0);
        Tick();
        Tick();
        Assert.Equal("drive (10,0; 0,0; h 30,0) воздух сесть — посадки", _actions.Calls.Last());

        _world.Flying = false;
        _world.Position = new Position(10, 20, 0);
        for (var i = 0; i < 4; i++)
            Tick();
        Assert.DoesNotContain("summon 1", _actions.Calls);
        Assert.DoesNotContain(_actions.Calls, c => c.EndsWith("стоять"));

        _world.Position = new Position(10, 0, 0);
        Driver.Finish(DriveStatus.Arrived);
        for (var i = 0; i < 4; i++)
            Tick();
        Assert.Contains("summon 1", _actions.Calls);
    }

    [Fact]
    public void ResourceDugWithGroundPetAhead_TakeOffDoesNotSwapPet()
    {
        // 04.12: выкопали ресурс с наземным петом, позванным заранее, взлетели к следующей точке — «здесь нужен из
        // клетки 2»: отозвали скорпиона, позвали пчелу и через 3 с отозвали и её (120 раз за день). Ресурс выкопан — пет заранее
        // не нужен: в полёте не трогаем — наземного уберёт игра
        ResourceWithAggressiveWolf(Habitat.Ground);
        var ground = new PetInCage(1, 1, 0) { Habitat = Habitat.Ground };
        var air = new PetInCage(2, 1, 0) { Habitat = Habitat.Air };
        _world.SetPets(null, ground, air);
        _world.Replace(_world.Npcs.Single(n => n.Name == "Волк"), m => m with { Habitat = Habitat.Ground });
        _world.Position = new Position(10, 30, 0);
        Tick();
        Tick();
        _world.Flying = false;
        _world.Position = new Position(10, 0, 0);
        Driver.Finish(DriveStatus.Arrived);
        for (var i = 0; i < 6 && !_actions.Calls.Contains("summon 1"); i++)
            Tick();
        Assert.Contains("summon 1", _actions.Calls);

        _world.SetPets(1, ground, air);
        _world.Position = new Position(19, 0, 0);
        for (var i = 0; i < 40 && !_actions.Calls.Any(c => c.StartsWith("gather")); i++)
            Tick();
        Assert.Contains(_actions.Calls, c => c.StartsWith("gather"));

        // Выкопали (ресурс пропал) и взлетели
        _world.Ground.Clear();
        Tick();
        _world.Flying = true;
        _actions.Calls.Clear();
        for (var i = 0; i < 6; i++)
            Tick(1);

        Assert.DoesNotContain("summon 2", _actions.Calls);
        Assert.DoesNotContain("recall", _actions.Calls);
    }

    [Fact]
    public void PetNotSummonedAndPathNowFreeOfAggroMeansNoPetNeeded()
    {
        // Сели ради наземного пета, а он не призывается (мелкая вода), волк ушёл — путь свободен: пета больше не зовём, идём
        ResourceWithAggressiveWolf(Habitat.Ground);
        _world.Position = new Position(10, 30, 0);
        Tick();
        Tick();
        _world.Flying = false;
        _world.Position = new Position(10, 0, 0);
        Driver.Finish(DriveStatus.Arrived);
        for (var i = 0; i < 4; i++)
            Tick();
        Assert.Contains("summon 1", _actions.Calls);

        _world.Npcs.RemoveAll(n => n.Name == "Волк");
        for (var i = 0; i < 4; i++)
            Tick();
        Assert.Contains(_log, e => e.Message == "Железная руда: наш путь к ресурсу теперь вне агра — пет не нужен, иду без него");

        _actions.Calls.Clear();
        for (var i = 0; i < 60; i++)
            Tick();
        Assert.DoesNotContain("summon 1", _actions.Calls);
    }

    [Fact]
    public void GroundPetLandingAvoidsAggroAndWaterByDriver()
    {
        // Где сесть (не в зоне агра с запасом, не в воду), выбирает водитель: ему — «сесть» в обход агра с запасом из настроек
        ResourceWithAggressiveWolf(Habitat.Ground);
        _settings.Walk.AggroMargin = 1;
        _world.Position = new Position(10, 30, 0);

        Tick();
        Tick();

        Assert.Equal("drive (10,0; 0,0; h 30,0) воздух сесть — посадки", _actions.Calls.Last());
        Assert.True(Driver.Options!.AvoidAggro);
        Assert.Equal(1, Driver.Options.AggroMargin);
    }

    [Fact]
    public void StandingInShallowWaterBotDoesNotSummonGroundPetAhead()
    {
        // Стоим по колено в воде у ресурса с волком: наземного не призвать — идём без пета, не долбим призыв
        ResourceWithAggressiveWolf(Habitat.Ground);
        _settings.Route.Points = [RoutePoint.At("Руда", new Position(0, 0, 0))];
        _land = WaterBelow(1000);
        _world.Flying = false;
        _world.Position = new Position(10, 0, 0);

        for (var i = 0; i < 10; i++)
            Tick();

        Assert.Contains(_log, e => e.Message == "Пета заранее не зову (под ногами вода — пета здесь не призвать) — к Железная руда без него");
        Assert.DoesNotContain("summon 1", _actions.Calls);
    }

    [Fact]
    public void WadingInShallowWater_GroundPetIsNotSummonedUntilDryLand()
    {
        // 03.12: по колено в пруду память пишет «земля», а сервер пета не даёт — бот звал его каждые 8 с. В воде — не зовём;
        // вышли на сушу — зовём
        _settings.Route.Points = [RoutePoint.At("Руда", new Position(30, 0, 0))];
        _settings.Pet.Enabled = true;
        _world.Flying = false;
        _world.Position = new Position(10, 0, 0);
        _world.SetPets(null, new PetInCage(1, 1, 0) { Habitat = Habitat.Ground });
        _land = WaterBelow(15);

        for (var i = 0; i < 6; i++)
            Tick();
        Assert.DoesNotContain("summon 1", _actions.Calls);
        Assert.Contains(_log, e => e.Message.StartsWith("Вода: стоит в воде"));

        _world.Position = new Position(30, 0, 0);
        Driver.Finish(DriveStatus.Arrived);
        for (var i = 0; i < 6; i++)
            Tick();
        Assert.Contains("summon 1", _actions.Calls);
        Assert.Contains(_log, e => e.Message == "Вода: вышел на сушу");
    }

    // Перс на суше у точки (10, 0), наземный пет не призван и нужен
    private void GroundPetOnLand(Position at)
    {
        _settings.Route.Points = [RoutePoint.At("Руда", at)];
        _settings.Pet.Enabled = true;
        _world.Flying = false;
        _world.Position = at;
        _world.SetPets(null, new PetInCage(1, 1, 0) { Habitat = Habitat.Ground });
    }

    [Fact]
    public void OnShoreWaterCloserThan5m_WalksAwayFromWaterThenSummons()
    {
        // 03.12: перс на суше, вода в 1 м — пет появлялся в воде, сервер отказывал раз за разом. Сначала отойти от воды на 5 м
        GroundPetOnLand(new Position(10, 0, 0));
        _land = WaterBelow(9);

        for (var i = 0; i < 4; i++)
            Tick();
        Assert.DoesNotContain("summon 1", _actions.Calls);
        Assert.Contains(_log, e => e.Message.StartsWith("У воды (ближе 5 м) наземного пета не призвать — отхожу от неё на 5 м"));
        var away = Driver.State.Goal;
        Assert.Equal($"drive {away} — места подальше от воды", _actions.Calls.Last());
        Assert.True(away.X >= 14, $"отхожу в {away}");

        _world.Position = away;
        Driver.Finish(DriveStatus.Arrived);
        for (var i = 0; i < 4; i++)
            Tick();
        Assert.Contains("summon 1", _actions.Calls);
    }

    [Fact]
    public void PetNotSummoned_StepsAsideAndCallsThere()
    {
        // Призыв не подтвердился (рядом камень, вода, которой нет в файлах) — центра нет, с того же места звать бесполезно: отойти
        GroundPetOnLand(new Position(10, 0, 0));

        Tick();
        Assert.Contains("summon 1", _actions.Calls);
        // До 10 с — призыв не подтвердился; дальше перс идёт в сторону — водитель довёл
        for (var i = 0; i < 40 && !_actions.Calls.Any(a => a.StartsWith("drive")); i++)
            Tick(0.25);
        Assert.Contains(_log, e => e.Message.StartsWith("Пет отсюда не призывается — отхожу на 5 м и зову там"));
        Assert.Equal(1, _actions.Calls.Count(a => a == "summon 1"));

        _world.Position = Driver.State.Goal;
        Driver.Finish(DriveStatus.Arrived);
        for (var i = 0; i < 4; i++)
            Tick();
        Assert.Equal(2, _actions.Calls.Count(a => a == "summon 1"));
    }

    [Fact]
    public void ResourceWithMoreThanTwoAggressiveMobsAroundIsSkipped()
    {
        ResourceWithAggressiveWolf(Habitat.Air, wolf: false);
        AddAggressive(0x80000001, "Скорпион", 25, level: 10);
        AddAggressive(0x80000002, "Меченосец", 30, level: 10);
        AddAggressive(0x80000003, "Скорпион", 12, level: 10);

        for (var i = 0; i < 10; i++)
            Tick();

        Assert.Contains(_log, e => e.Message.StartsWith("Не копаю Железная руда: рядом 3 агрессивных моба"));
        Assert.DoesNotContain(_actions.Calls, c => c.StartsWith("gather"));
    }

    [Fact]
    public void ResourceWithTwoAggressiveMobsAroundIsNotSkipped()
    {
        ResourceWithAggressiveWolf(Habitat.Air, wolf: false);
        AddAggressive(0x80000001, "Скорпион", 25, level: 10);
        AddAggressive(0x80000002, "Меченосец", 30, level: 10);

        for (var i = 0; i < 10; i++)
            Tick();

        Assert.DoesNotContain(_log, e => e.Message.StartsWith("Не копаю Железная руда"));
    }

    [Fact]
    public void AggressiveMobsNearButAggroNotReachingResourceAreNotCrowd()
    {
        // Четыре агрессивных моба в 15–19 м от руды, агр 8 + запас 1 + дальность копания 3,5 = 12,5 м — до руды не достают: копаем
        ResourceWithAggressiveWolf(Habitat.Air, wolf: false);
        _settings.Walk.AggroMargin = 1;
        AddAggressive(0x80000001, "Меченосец", 35, level: 10);
        AddAggressive(0x80000002, "Меченосец", 36, level: 10);
        AddAggressive(0x80000003, "Меченосец", 37, level: 10);
        AddAggressive(0x80000004, "Меченосец", 39, level: 10);

        for (var i = 0; i < 40 && !_actions.Calls.Any(c => c.StartsWith("drive (") || c.StartsWith("gather")); i++)
            Tick();

        Assert.DoesNotContain(_log, e => e.Message.StartsWith("Не копаю Железная руда"));
        Assert.Contains(_actions.Calls, c => c.StartsWith("drive (") || c.StartsWith("gather"));
    }

    [Fact]
    public void ThreeMobsWhoseAggroReachesDiggingSpotAreCrowd()
    {
        // Три моба в 10–11 м от руды: вне агра с запасом (9 м), но перс копает в 3,5 м от руды — там их агр достаёт: толпа
        ResourceWithAggressiveWolf(Habitat.Air, wolf: false);
        _settings.Walk.AggroMargin = 1;
        AddAggressive(0x80000001, "Меченосец", 30, level: 10);
        AddAggressive(0x80000002, "Меченосец", 31, level: 10);
        AddAggressive(0x80000003, "Меченосец", 9.5f, level: 10);

        for (var i = 0; i < 10; i++)
            Tick();

        Assert.Contains(_log, e => e.Message == "Не копаю Железная руда: рядом 3 агрессивных моба (Меченосец ×3), их агр достаёт до ресурса — пропускаю");
        Assert.DoesNotContain(_actions.Calls, c => c.StartsWith("gather"));
    }

    [Fact]
    public void MobOnStraightLineButNotOnOurPathDoesNotNeedPet()
    {
        // Волк висит ровно на прямой к руде, но путь водителя его облетает, а руда вне его зоны — пета не зовём
        ResourceWithAggressiveWolf(Habitat.Air, wolf: false);
        AddAggressive(0x80000001, "Волк", 10, level: 10, aggro: 3, height: 15);

        for (var i = 0; i < 20; i++)
            Tick();

        Assert.DoesNotContain("summon 1", _actions.Calls);
        Assert.Contains(_actions.Calls, c => c.StartsWith("drive ("));
    }

    [Fact]
    public void WithoutAggressiveMobsPetIsNotSummonedAhead()
    {
        ResourceWithAggressiveWolf(Habitat.Air, wolf: false);
        _world.Position = new Position(10, 30, 0);

        for (var i = 0; i < 40; i++)
            Tick();

        Assert.DoesNotContain("summon 1", _actions.Calls);
        Assert.Contains(_actions.Calls, c => c.StartsWith("drive (") || c.StartsWith("gather"));
    }

    [Fact]
    public void OnGroundAtAirPointBotTakesOffWhenFlyingIsFaster()
    {
        // Точка «в воздухе», перс сел (бой), руда в 80 м: пешком 16 с, лётом 10,5 + взлёт 1,5 = 12 с (время — у водителя) — к руде лётом
        AirRoute(0);
        _world.Flying = true;
        Driver.Estimates = (_, _) => (16f, 10.5f);
        AddResource(0xC0000001, 80, "Железная руда");
        Tick();
        Tick(); // на точке, к руде лётом

        _world.Flying = false; // сели (бой)
        Tick();
        Tick();

        Assert.Contains(_log, e => e.Message == "К Железная руда: пешком 16 с, лётом 12 с — взлетаю");
        Assert.NotNull(Driver.Options!.Air);
        Assert.DoesNotContain(_actions.Calls, c => c.StartsWith("drive (80") && !c.Contains("воздух"));
    }

    [Fact]
    public void OnGroundAtAirPointBotWalksWhenFlyingIsNotMuchFaster()
    {
        // Руда в 20 м: пешком 4 с, лётом 3,6 + взлёт ≈ 5 с — идём пешком, не взлетаем
        AirRoute(0);
        _world.Flying = true;
        Driver.Estimates = (_, _) => (4f, 3.6f);
        AddResource(0xC0000001, 20, "Железная руда");
        Tick();
        Tick();

        _world.Flying = false;
        _actions.Calls.Clear();
        for (var i = 0; i < 6; i++)
            Tick();

        Assert.Contains("drive (20,0; 0,0; h 0,0) дальность 3,5 — Железная руда", _actions.Calls);
        Assert.DoesNotContain(_actions.Calls, c => c.Contains("воздух"));
        Assert.Contains(_log, e => e.Message == "К Железная руда: пешком 4 с, лётом 5 с — иду пешком");
    }

    [Fact]
    public void AlwaysFlyTakesOffToNearResourceWithoutComparing()
    {
        // «Сам выбирать» выключено: сели — к руде в 20 м всё равно лётом (при выборе пошли бы пешком)
        AirRoute(0);
        _settings.Route.ChooseTravel = false;
        _world.Flying = true;
        AddResource(0xC0000001, 20, "Железная руда");
        Tick();
        Tick();

        _world.Flying = false;
        _actions.Calls.Clear();
        Tick();
        Tick();

        Assert.DoesNotContain(_actions.Calls, c => c.StartsWith("drive (") && !c.Contains("воздух"));
        Assert.NotNull(Driver.Options!.Air);
        Assert.Contains(_log, e => e.Message == "К Железная руда — лётом (всё лётом)");
    }

    [Fact]
    public void InAirDigsOnlyAfterStoppingInReach()
    {
        // Долетел на дальность копания, а перс ещё летит по инерции — копание игра пропустила бы: ход ждём, копаем, когда встал
        AirRoute(0);
        _world.Flying = true;
        AddResource(0xC0000001, 20, "Железная руда");
        Tick();
        Tick(); // на точке, к руде лётом
        Assert.Contains(_actions.Calls, c => c.StartsWith("drive (20,0; 0,0; h 0,0) воздух дальность 3,5"));

        _world.Position = new Position(17.5f, 0, 0);
        Tick();
        Assert.DoesNotContain(_actions.Calls, c => c.StartsWith("gather"));

        Tick(Settle);
        Assert.Contains("gather C0000001", _actions.Calls);
    }

    [Fact]
    public void TakeOffToResourceDoesNotRecallPet()
    {
        // Сели (бой), пет «на время боя» остался: к руде лётом — сразу взлёт, без отзыва (наземного в полёте уберёт игра)
        AirRoute(0);
        _settings.Route.ChooseTravel = false;
        _settings.Pet.Enabled = true;
        _settings.Pet.OnlyForFight = true;
        _world.Flying = true;
        AddResource(0xC0000001, 20, "Железная руда");
        Tick();
        Tick();

        _world.Flying = false;
        _world.SetPets(2, Bee());
        for (var i = 0; i < 4; i++)
            Tick();
        Assert.Equal("drive (20,0; 0,0; h 0,0) воздух дальность 3,5 — Железная руда", _actions.Calls.Last());
        Assert.DoesNotContain("recall", _actions.Calls);
    }

    [Fact]
    public void AlwaysFlyFliesToGroundPointsToo()
    {
        Route(50);
        _settings.Route.ChooseTravel = false;
        _world.Flying = false;

        Tick();
        Tick();

        Assert.Equal(["drive (50,0; 0,0; h 0,0) воздух — точки 1"], _actions.Calls);
        Assert.Contains(_log, e => e.Message == "Точка 1 на земле, но всё лётом — взлетаю");
    }

    private static RoutePoint WithRadius(RoutePoint point, int radius)
    {
        point.Radius = radius;
        return point;
    }

    [Fact]
    public void EmptyPointInSightIsSkipped()
    {
        // Точка в 30 м радиусом 20: весь круг ближе 70 м, нужного в нём нет — сразу к следующей
        _settings.Route.Points = [WithRadius(RoutePoint.At("Пусто", new Position(30, 0, 0)), 20), RoutePoint.At("Дальше", new Position(90, 0, 0))];
        AddResource(0xC0000001, 60, "Железная руда"); // вне круга первой точки

        for (var i = 0; i < 10; i++)
            Tick();

        Assert.Contains(_log, e => e.Message.StartsWith("Точка 1 — вся видна"));
        Assert.DoesNotContain(_actions.Calls, c => c.StartsWith("drive (30"));
    }

    [Fact]
    public void FarPointIsNotSkippedBlind()
    {
        // Точка в 60 м радиусом 30: дальний край в 90 м — не видно, летим смотреть
        _settings.Route.Points = [WithRadius(RoutePoint.At("Далеко", new Position(60, 0, 0)), 30), RoutePoint.At("Дальше", new Position(-60, 0, 0))];

        for (var i = 0; i < 10; i++)
            Tick();

        Assert.DoesNotContain(_log, e => e.Message.Contains("вся видна"));
    }

    // Точка 1 радиусом 20, у неё руда в 35 м от нас, вокруг руды три агрессивных моба (агр 8 + запас 1 накрывает её) — толпа,
    // копание руду пропускает
    private void CrowdedResourceAtPoint(float point, int radius)
    {
        _settings.Walk.AggroMargin = 1;
        _settings.Route.Points = [WithRadius(RoutePoint.At("Руда", new Position(point, 0, 0)), radius), RoutePoint.At("Дальше", new Position(-60, 0, 0), radius: 20)];
        AddResource(0xC0000001, 35, "Железная руда");
        AddAggressive(0x80000001, "Меченосец", 37, level: 10);
        AddAggressive(0x80000002, "Меченосец", 39, level: 10);
        AddAggressive(0x80000003, "Меченосец", 33, level: 10);
    }

    [Fact]
    public void SkippedResourceOnTheWayWithWholePointInSightGoesToNextPoint()
    {
        // 05.12: на подлёте руду у точки пропустили (толпа), полетели на саму точку — 17 с впустую, там «здесь всё». Весь круг
        // точки на виду (30 + 20 м) — другого нужного там нет: сразу к следующей
        CrowdedResourceAtPoint(30, 20);

        for (var i = 0; i < 10; i++)
            Tick();

        Assert.Contains(_log, e => e.Message.StartsWith("Не копаю Железная руда"));
        Assert.Contains(_log, e => e.Message.StartsWith("Точка 1 — Железная руда на подлёте не взял, весь круг на виду (30 м до неё) — на точку не лечу; дальше 2/2"));
        Assert.DoesNotContain(_log, e => e.Message.Contains("лечу на саму точку"));
        Assert.DoesNotContain(_actions.Calls, c => c.Contains("— точки 1"));
    }

    [Fact]
    public void SkippedResourceOnTheWayWithPointNotWhollyInSightFliesToPoint()
    {
        // Точка в 50 м радиусом 30: дальний край в 80 м не видно — там может лежать другая руда, летим на точку, как раньше
        CrowdedResourceAtPoint(50, 30);

        for (var i = 0; i < 10; i++)
            Tick();

        Assert.Contains(_log, e => e.Message == "Точка 1: ресурс на подлёте не взял — лечу на саму точку");
        Assert.DoesNotContain(_log, e => e.Message.Contains("на точку не лечу"));
    }

    [Fact]
    public void ResourceDugByOthersOnTheWayGoesToNextPoint()
    {
        // Летим к руде у точки 1, её выкопал другой — поход к ней бросаем и сразу к точке 2
        Route(60, -60);
        AddResource(0xC0000001, 40, "Железная руда");
        // К руде — водитель на дальность копания, а не к ней самой
        Tick();
        Tick();
        Assert.Contains("drive (40,0; 0,0; h 0,0) дальность 3,5 — Железная руда", _actions.Calls);

        _world.Ground.Clear();
        for (var i = 0; i < 20 && !_actions.Calls.Any(c => c.StartsWith("drive (-60")); i++)
            Tick();

        Assert.Contains(_log, e => e.Message == "Ресурс, к которому шёл, пропал — дальше");
        Assert.Contains("drive (-60,0; 0,0; h 0,0) — точки 2", _actions.Calls);
    }

    [Fact]
    public void StartsFromChosenPoint()
    {
        Route(50, 100, 150);
        _routeStart = 2;

        Tick();

        Assert.Equal(["drive (150,0; 0,0; h 0,0) — точки 3"], _actions.Calls);
        Assert.Contains(_log, e => e.Message.StartsWith("Обход: 3 точек, начинаю с 3-й"));
    }

    [Fact]
    public void StartedInAirFliesAtPointHeightAndTakesOffAgainIfLanded()
    {
        _settings.Route.Points = [RoutePoint.At("Над рудой", new Position(50, 30, 0), flying: true), RoutePoint.At("Дальше", new Position(100, 30, 0), flying: true)];
        _world.Flying = true;
        _world.Position = new Position(0, 30, 0);

        Tick();
        Assert.Equal(["drive (50,0; 0,0; h 30,0) воздух — точки 1"], _actions.Calls);

        // Долетели, но оказались на земле — к следующей точке снова лётом (взлетит водитель)
        _world.Position = new Position(50, 0, 0);
        _world.Flying = false;
        Driver.Finish(DriveStatus.Arrived);
        Tick();
        Tick();
        Tick();
        Assert.Equal("drive (100,0; 0,0; h 30,0) воздух — точки 2", _actions.Calls.Last());
    }

    [Fact]
    public void DigsOnlyListedResourcesNearCurrentPoint()
    {
        Route(0, 300);
        _settings.Route.Points[0].Radius = 50;
        _settings.Route.Points[0].ListMode = LootListMode.OnlyListed;
        _settings.Route.Points[0].Resources = ["Железная руда"];
        AddResource(0xC0000001, 10, "Шалфей");          // не в списке
        AddResource(0xC0000002, 80, "Железная руда");   // дальше радиуса (50 м) от точки
        AddResource(0xC0000003, 30, "Железная руда");
        Driver.Teleport = true;

        Tick();
        Tick();
        Tick();
        Tick(Settle);

        Assert.Equal(["drive (30,0; 0,0; h 0,0) дальность 3,5 — Железная руда", "gather C0000003"], _actions.Calls);
        Assert.Contains(_log, e => e.Message.StartsWith("Бегу к Железная руда у точки 1/2"));
    }

    [Fact]
    public void AfterFightInterruptedDiggingBotDigsSameResourceAgain()
    {
        // Копаем у точки 1 — напал моб, убили; ресурс на месте — копаем его снова, а не летим к точке 2
        Route(0, 300);
        _settings.Combat.UseSword = true;
        AddResource(0xC0000001, 3, "Железная руда");
        Tick();
        Tick();
        Assert.Equal(["gather C0000001"], _actions.Calls);

        var wolf = _world.AddMob(0x80000002, "Волк", 4, targetWid: FakeWorld.HostWid, hp: 100);
        Tick();
        _world.TargetWid = wolf.Wid;
        Tick(1);
        Tick(1);
        _world.Replace(wolf, m => m with { State = NpcState.Dead, TargetWid = 0 });
        _world.TargetWid = 0;
        _actions.Calls.Clear();
        for (var i = 0; i < 20; i++)
            Tick(0.5);

        Assert.DoesNotContain(_log, e => e.Message.StartsWith("Точка 1 — здесь всё"));
        Assert.Equal("gather C0000001", _actions.Calls.FirstOrDefault(c => !c.StartsWith("attack") && !c.StartsWith("select") && !c.StartsWith("unselect")
                                                                         && !c.StartsWith("drive")));
    }

    [Fact]
    public void GroundMobAttackingWhileFlyingMakesBotLandBeforeFighting()
    {
        // Точка в воздухе, напал наземный волк: сначала сесть, бить — уже на земле (иначе пет над ним, волк в «возврате»)
        AirRoute(0, 300);
        _settings.Combat.UseSword = true;
        _world.Flying = true;
        Tick();
        Tick();
        var wolf = _world.AddMob(0x80000002, "Волк", 4, targetWid: FakeWorld.HostWid, hp: 100);
        _world.Replace(wolf, m => m with { Habitat = Habitat.Ground });
        _actions.Calls.Clear();

        Tick();
        // Садится водитель: остановиться, не в воду (под нами вода — к суше), «Полёт»
        Assert.Equal(["drive (0,0; 0,0; h 0,0) воздух сесть — посадки"], Acts());
        Assert.Contains(_log, e => e.Message == "Волк наземный, а я в воздухе — сажусь, чтобы драться на земле");

        _world.Flying = false;
        Driver.Finish(DriveStatus.Arrived);
        Tick();
        Tick(1);
        Assert.Contains(_actions.Calls, a => a.StartsWith("select") || a.StartsWith("attack"));
    }

    [Fact]
    public void GroundMobAttackingWhileFlying_NotLandedTwice_FightsInAir()
    {
        // Водитель дважды не посадил (агр вокруг, суши нет) — деремся как есть, в воздухе
        AirRoute(0, 300);
        _settings.Combat.UseSword = true;
        _world.Flying = true;
        Tick();
        Tick();
        var wolf = _world.AddMob(0x80000002, "Волк", 4, targetWid: FakeWorld.HostWid, hp: 100);
        _world.Replace(wolf, m => m with { Habitat = Habitat.Ground });

        for (var i = 0; i < 2; i++)
        {
            Tick();
            Assert.EndsWith("воздух сесть — посадки", _actions.Calls.Last(c => c.StartsWith("drive (")));
            Driver.Finish(DriveStatus.Failed, "садиться негде");
            Tick();
        }
        Tick(1);

        Assert.Contains(_log, e => e.Message == "Не смог сесть 2 раза (садиться негде) — дерусь как есть");
        Assert.Contains(_actions.Calls, a => a.StartsWith("select") || a.StartsWith("attack"));
    }

    [Fact]
    public void FlyingNearGroundPointBotLandsByDriverFirst()
    {
        // Точка на земле в 3 м, а мы в воздухе: «на точке» — только сев (садит водитель: не в воду, не в агр)
        _settings.Route.Points = [RoutePoint.At("Руда", new Position(20, 0, 0))];
        _world.Flying = true;
        _world.Position = new Position(17, 0, 0);

        Tick();
        Assert.Equal(["drive (20,0; 0,0; h 0,0) воздух сесть — точки 1"], _actions.Calls);
        Assert.DoesNotContain(_log, e => e.Message.StartsWith("На точке"));

        _world.Flying = false;
        Driver.Finish(DriveStatus.Arrived);
        Tick();
        Tick();
        Assert.Contains(_log, e => e.Message.StartsWith("На точке 1/1"));
    }

    [Fact]
    public void FlyingMobAttackingOnGroundMakesBotTakeOff()
    {
        Route(0, 300);
        _settings.Combat.UseSword = true;
        Tick();
        Tick();
        var bird = _world.AddMob(0x80000002, "Птица", 4, targetWid: FakeWorld.HostWid, hp: 100);
        _world.Replace(bird, m => m with { Habitat = Habitat.Air });
        _actions.Calls.Clear();

        Tick();

        Assert.Equal(["fly-toggle"], Acts());
        Assert.Contains(_log, e => e.Message == "Птица летающий, а я на земле — взлетаю, чтобы драться в воздухе");
    }

    [Fact]
    public void MobWithUnknownHabitatIsFoughtAsIs()
    {
        AirRoute(0, 300);
        _settings.Combat.UseSword = true;
        _world.Flying = true;
        Tick();
        Tick();
        _world.AddMob(0x80000002, "Волк", 4, targetWid: FakeWorld.HostWid, hp: 100);
        _actions.Calls.Clear();

        Tick();

        Assert.DoesNotContain("fly-toggle", _actions.Calls);
    }

    [Fact]
    public void ExceptListedSkipsDangerousResourceAtThisPointOnly()
    {
        // У точки 1 «Шалфей» часто у агро моба — «всё, кроме шалфея»; у точки 2 его копаем
        Route(0, 300);
        _settings.Route.Points[0].ListMode = LootListMode.ExceptListed;
        _settings.Route.Points[0].Resources = ["Шалфей"];
        AddResource(0xC0000001, 10, "Шалфей");
        AddResource(0xC0000002, 30, "Железная руда");

        Driver.Teleport = true;
        Tick();
        Tick();
        Tick();
        Tick(Settle);

        Assert.Equal(["gather C0000002"], _actions.Calls.Where(c => c.StartsWith("gather")));
        Assert.True(_settings.Route.Points[1].Wants("Шалфей"));
    }

    private NpcInfo AddAggressive(uint wid, string name, float x, int level, int aggro = 8, float height = 0)
    {
        var mob = new NpcInfo(wid, wid, NpcKind.Mob, NpcState.Standing, 0, new Position(x, height, 0), name, 0)
            { Level = level, Aggressive = true, AggroRadius = aggro };
        _world.Npcs.Add(mob);
        return mob;
    }

    [Fact]
    public void ResourceInDangerousMobZoneIsSkipped()
    {
        // Ближний шалфей у агрессивного моба 30 уровня (агро 8 + запас 1 = 9 м) — копаем дальнюю руду
        Route(0, 300);
        _settings.Walk.AggroMargin = 1;
        _settings.Route.DangerLevel = 25;
        AddResource(0xC0000001, 10, "Шалфей");
        AddResource(0xC0000002, 30, "Железная руда");
        AddAggressive(0x80000001, "Тигр", 18, level: 30);

        Driver.Teleport = true;
        Tick();
        Tick();
        Tick();
        Tick(Settle);

        Assert.Equal(["gather C0000002"], _actions.Calls.Where(c => c.StartsWith("gather")));
        Assert.Contains(_log, e => e.Message == "Не копаю Шалфей: рядом опасный Тигр (ур. 30, агро 8 м) — 8 м от ресурса");
    }

    [Fact]
    public void WeakAggressiveMobAndPassiveBossAreNotDangerous()
    {
        Route(0, 300);
        _settings.Route.DangerLevel = 25;
        _settings.Route.DangerMobs = ["Король пауков"];
        AddResource(0xC0000001, 10, "Шалфей");
        AddResource(0xC0000002, 30, "Железная руда");
        AddAggressive(0x80000001, "Волк", 12, level: 20);                       // слабее порога
        _world.Npcs.Add(new NpcInfo(0x80000002, 0x80000002, NpcKind.Mob, NpcState.Standing, 0, new Position(28, 0, 0), "Король пауков", 0)
            { Level = 40, Aggressive = false, AggroRadius = 8 });                // из списка, но пассивный

        Driver.Teleport = true;
        Tick();
        Tick();
        Tick();
        Tick(Settle);
        _world.Ground.RemoveAt(0);
        for (var i = 0; i < 4; i++)
            Tick();
        Tick(Settle);

        Assert.Equal(["gather C0000001", "gather C0000002"], _actions.Calls.Where(a => a.StartsWith("gather")));
    }

    [Fact]
    public void ListedBossIsDangerousAtAnyLevelAndOnlyWithinItsZone()
    {
        // Порог по уровню выключен; босс из списка — 10 уровня. Руда в 9,5 м от него — вне зоны (8 + 1), шалфей в 6 м — в зоне
        Route(0, 300);
        _settings.Walk.AggroMargin = 1;
        _settings.Route.DangerMobs = ["Король пауков"];
        AddResource(0xC0000001, 14, "Шалфей");
        AddResource(0xC0000002, 29.5f, "Железная руда");
        AddAggressive(0x80000001, "Король пауков", 20, level: 10);

        Driver.Teleport = true;
        Tick();
        Tick();
        Tick();
        Tick(Settle);

        Assert.Equal(["gather C0000002"], _actions.Calls.Where(c => c.StartsWith("gather")));
    }

    [Fact]
    public void MobHighAboveResourceDoesNotGuardIt()
    {
        // Зона — шар агро + запас: моб на скале в 20 м над ресурсом его не сторожит
        Route(0, 300);
        _settings.Route.DangerLevel = 25;
        AddResource(0xC0000001, 10, "Шалфей");
        AddAggressive(0x80000001, "Орёл", 12, level: 30, height: 20);

        Driver.Teleport = true;
        Tick();
        Tick();
        Tick();
        Tick(Settle);

        Assert.Equal(["gather C0000001"], _actions.Calls.Where(c => c.StartsWith("gather")));
    }

    [Fact]
    public void DangerZoneIsSphereNotCylinder()
    {
        // Моб в 6 м сбоку и 7 м выше ресурса: по прямой 9,2 м — вне шара агр 8 + запас 1 (цилиндр 9 м вширь и ввысь его бы взял)
        Route(0, 300);
        _settings.Route.DangerLevel = 25;
        _settings.Walk.AggroMargin = 1;
        AddResource(0xC0000001, 10, "Шалфей");
        AddAggressive(0x80000001, "Орёл", 16, level: 30, height: 7);

        Driver.Teleport = true;
        Tick();
        Tick();
        Tick();
        Tick(Settle);

        Assert.Equal(["gather C0000001"], _actions.Calls.Where(c => c.StartsWith("gather")));
    }

    [Fact]
    public void DangerousAttackerMakesBotRecallPetTakeOffAndClimbInsteadOfFighting()
    {
        // На земле у точки 1 напал опасный тигр (бьёт пета): отозвать пета, взлететь, подниматься шагами по 10 м — не бить
        AirRoute(0, 300);
        _settings.Route.DangerLevel = 25;
        _world.Flying = false;
        _world.SetPets(1, new PetInCage(1, 1, 0));
        Tick();
        Tick(); // на точке 1
        var tiger = AddAggressive(0x80000001, "Тигр", 5, level: 30);
        _world.Replace(tiger, m => m with { TargetWid = _world.Pet!.ActiveWid, State = NpcState.Attacking });
        _actions.Calls.Clear();

        Tick();
        Assert.Equal(["recall"], Acts());
        _world.SetPets(null, new PetInCage(1, 1, 0));
        _world.Replace(tiger, m => m with { TargetWid = FakeWorld.HostWid });
        Tick();
        Assert.Equal("fly-toggle", Acts().Last());
        _world.Flying = true;
        Tick();
        Tick();

        Assert.Equal("fly (0,0; 0,0; h 10,0)", Acts().Last());
        Assert.DoesNotContain(_actions.Calls, a => a.StartsWith("select") || a.StartsWith("attack") || a.StartsWith("apply"));
        Assert.Contains(_log, e => e.Message == "Напал опасный Тигр (ур. 30) — улетаю вверх");
    }

    // У точки 1 в воздухе (h 30) напали обычные мобы: столько на перса, столько на пета
    private List<NpcInfo> Attacked(int onHost, int onPet)
    {
        _settings.Route.Points = [RoutePoint.At("1", new Position(0, 30, 0), flying: true), RoutePoint.At("2", new Position(300, 30, 0), flying: true)];
        _world.Flying = true;
        _world.Position = new Position(0, 30, 0);
        _world.SetPets(1, new PetInCage(1, 1, 0));
        Tick();
        Tick(); // на точке 1
        var mobs = new List<NpcInfo>();
        for (var i = 0; i < onHost + onPet; i++)
        {
            var mob = AddAggressive(0x80000001u + (uint)i, i % 2 == 0 ? "Скорпион" : "Меченосец", 4 + i, level: 10, height: 30);
            _world.Replace(mob, m => m with { TargetWid = i < onHost ? FakeWorld.HostWid : _world.Pet!.ActiveWid, State = NpcState.Attacking });
            mobs.Add(mob);
        }
        _actions.Calls.Clear();
        return mobs;
    }

    [Fact]
    public void MoreThanTwoAttackersAtOnceMakeBotRecallPetAndClimb()
    {
        Attacked(onHost: 1, onPet: 2);

        Tick();
        Assert.Equal(["recall"], Acts());
        Assert.Contains(_log, e => e.Message == "Напали сразу 3 моба (Скорпион, Меченосец, Скорпион) — улетаю вверх, пока не отстанут все");

        // Пета отозвали — двое за ним потеряли цель, на перса бьёт один: всё равно вверх, пока не отстанут все
        _world.SetPets(null, new PetInCage(1, 1, 0));
        Tick();
        Tick();
        Assert.Equal("fly (0,0; 0,0; h 40,0)", Acts().Last());
        Assert.DoesNotContain(_actions.Calls, a => a.StartsWith("select") || a.StartsWith("attack"));
    }

    [Fact]
    public void TwoAttackersAreFoughtAsBefore()
    {
        Attacked(onHost: 1, onPet: 1);

        for (var i = 0; i < 4; i++)
            Tick();

        Assert.DoesNotContain("recall", _actions.Calls);
        Assert.DoesNotContain(_log, e => e.Message.Contains("улетаю вверх"));
    }

    [Fact]
    public void CrowdEscapeLastsUntilAllAttackersGiveUpThenBackToPoint()
    {
        var mobs = Attacked(onHost: 3, onPet: 0);
        _world.SetPets(null, new PetInCage(1, 1, 0));
        Tick();
        _world.Position = new Position(0, 70, 0);

        // Один отстал, двое ещё бьют — висим и ждём
        _world.Replace(mobs[0], m => m with { TargetWid = 0, State = NpcState.Standing });
        Tick();
        Assert.DoesNotContain(_log, e => e.Message.StartsWith("Мобы отстали"));

        foreach (var mob in mobs.Skip(1))
            _world.Replace(mob, m => m with { TargetWid = 0, State = NpcState.Standing });
        _actions.Calls.Clear();
        Tick();
        Tick();

        Assert.Equal(["drive (0,0; 0,0; h 30,0) воздух — точки 1"], Acts());
        Assert.Contains(_log, e => e.Message == "Мобы отстали (все) на высоте +40 м — возвращаюсь на точку");
    }

    [Fact]
    public void AfterDangerousMobGivesUpBotReturnsToLastVisitedPoint()
    {
        // Ушли от тигра вверх у точки 1, он отстал (бросил цель) — снова к точке 1 (на её высоту) и ищем ресурсы там заново
        _settings.Route.Points = [RoutePoint.At("1", new Position(0, 30, 0), flying: true), RoutePoint.At("2", new Position(300, 30, 0), flying: true)];
        _settings.Route.DangerLevel = 25;
        _world.Flying = true;
        _world.Position = new Position(0, 30, 0);
        Tick();
        Tick(); // на точке 1
        var tiger = AddAggressive(0x80000001, "Тигр", 5, level: 30);
        _world.Replace(tiger, m => m with { TargetWid = FakeWorld.HostWid, State = NpcState.Attacking });
        Tick();
        _world.Position = new Position(0, 70, 0);
        _world.Replace(tiger, m => m with { TargetWid = 0, State = NpcState.Standing });
        _actions.Calls.Clear();

        Tick();
        Tick();

        Assert.Equal(["drive (0,0; 0,0; h 30,0) воздух — точки 1"], Acts());
        Assert.Contains(_log, e => e.Message == "Тигр отстал (бросил цель) на высоте +40 м — возвращаюсь на точку");
    }

    [Fact]
    public void ReturningDangerousMobEndsEscapeAtOnce()
    {
        // Отагр виден сразу: моб «возвращается», хотя цель ещё показывает перса
        _settings.Route.Points = [RoutePoint.At("1", new Position(0, 30, 0), flying: true), RoutePoint.At("2", new Position(300, 30, 0), flying: true)];
        _settings.Route.DangerLevel = 25;
        _world.Flying = true;
        _world.Position = new Position(0, 30, 0);
        Tick();
        Tick();
        var tiger = AddAggressive(0x80000001, "Тигр", 5, level: 30);
        _world.Replace(tiger, m => m with { TargetWid = FakeWorld.HostWid, State = NpcState.Attacking });
        Tick();
        _world.Position = new Position(0, 40, 0);
        _world.Replace(tiger, m => m with { Returning = true, State = NpcState.Moving });
        _actions.Calls.Clear();

        Tick();
        Tick();

        Assert.Equal(["drive (0,0; 0,0; h 30,0) воздух — точки 1"], Acts());
        Assert.Contains(_log, e => e.Message == "Тигр отстал (возвращается) на высоте +10 м — возвращаюсь на точку");
    }

    [Fact]
    public void ClimbsOnlyWhileHitThenHovers()
    {
        // Поднялись на шаг, моб больше не бьёт (стоит внизу, цель — мы) — выше не лезем, висим
        AirRoute(0, 300);
        _settings.Route.DangerLevel = 25;
        _world.Flying = true;
        Tick();
        Tick();
        var tiger = AddAggressive(0x80000001, "Тигр", 3, level: 30);
        _world.Replace(tiger, m => m with { TargetWid = FakeWorld.HostWid, State = NpcState.Attacking });
        Tick();
        _world.Position = new Position(0, 10, 0);
        _world.Replace(tiger, m => m with { State = NpcState.Standing });
        Tick(4);
        _actions.Calls.Clear();

        Tick();
        Tick(5);

        Assert.Empty(_actions.Calls);
        Assert.StartsWith("вишу на +10 м", Brain.Part<EscapeBehavior>()!.Status);
    }

    [Fact]
    public void FarMobStuckInAttackStateDoesNotMakeBotClimbHigher()
    {
        // Поднялись на 35 м, моб внизу всё «бьёт» (состояние залипло, цель — мы), но ударов нет — выше не лезем, висим
        AirRoute(0, 300);
        _settings.Route.DangerLevel = 25;
        _world.Flying = true;
        Tick();
        Tick();
        var tiger = AddAggressive(0x80000001, "Тигр", 3, level: 30);
        _world.Replace(tiger, m => m with { TargetWid = FakeWorld.HostWid, State = NpcState.Attacking });
        Tick();
        _world.Position = new Position(0, 35, 0);
        Tick(4);
        _actions.Calls.Clear();

        Tick();
        Tick(5);

        Assert.Empty(_actions.Calls);
        Assert.StartsWith("вишу на +35 м", Brain.Part<EscapeBehavior>()!.Status);
    }

    [Fact]
    public void RealHitFromFarMobMakesBotClimbHigher()
    {
        // Моб далеко внизу, но по нам пришёл удар с уроном (дальний каст) — поднимаемся ещё
        AirRoute(0, 300);
        _settings.Route.DangerLevel = 25;
        _world.Flying = true;
        Tick();
        Tick();
        var tiger = AddAggressive(0x80000001, "Тигр", 3, level: 30);
        _world.Replace(tiger, m => m with { TargetWid = FakeWorld.HostWid, State = NpcState.Attacking });
        Tick();
        _world.Position = new Position(0, 35, 0);
        Tick(4);
        Tick();
        Tick(5); // висим
        _actions.Calls.Clear();
        _world.Attacks.Add(new AttackEvent(1, 0, tiger.Wid, 0, [new AttackHit(FakeWorld.HostWid, 200, 0)]));

        Tick();

        Assert.Equal(["fly (0,0; 0,0; h 45,0)"], _actions.Calls);
    }

    [Fact]
    public void StuckTargetWithoutHitsCountsAsShakenOff()
    {
        // Ударил, мы ушли вверх; цель застряла на нас (клиент не узнал об отагре), моб 30 с не бьёт — отстал
        AirRoute(0, 300);
        _settings.Route.DangerLevel = 25;
        _world.Flying = true;
        Tick();
        Tick();
        var tiger = AddAggressive(0x80000001, "Тигр", 3, level: 30);
        _world.Replace(tiger, m => m with { TargetWid = FakeWorld.HostWid, State = NpcState.Attacking });
        Tick();
        _world.Replace(tiger, m => m with { State = NpcState.Standing });
        _world.Position = new Position(0, 10, 0);
        for (var i = 0; i < 8; i++)
            Tick(5);

        Assert.Contains(_log, e => e.Message.StartsWith("Тигр отстал (не бьёт 30 с)"));
    }

    [Fact]
    public void AtPointWithoutFlyerBotLeavesDangerousAttackerForNextPoint()
    {
        // Стоим на точке 1, напал опасный, полётника нет — не дерёмся, бросаем точку и идём к следующей
        Route(0, 300);
        _settings.Route.DangerLevel = 25;
        _world.HasFlyer = false;
        Tick(); // на точке 1
        var tiger = AddAggressive(0x80000001, "Тигр", 3, level: 30);
        _world.Replace(tiger, m => m with { TargetWid = FakeWorld.HostWid, State = NpcState.Attacking });
        _actions.Calls.Clear();

        Tick();
        Tick();

        Assert.Equal(["drive (300,0; 0,0; h 0,0) — точки 2"], Acts());
        Assert.Contains(_log, e => e.Message == "Точка 1 — напал Тигр; дальше 2/2");
    }

    [Fact]
    public void EscapeNamesTheNearerAttackerByDirectDistanceNotByMap()
    {
        // Двое опасных бьют нас: Тигр в 5 м по карте, но на 60 м выше, Лев в 20 м по карте на нашей высоте — ближе Лев (по прямой)
        AirRoute(0, 300);
        _settings.Route.DangerLevel = 25;
        _world.Flying = true;
        Tick();
        Tick();
        var tiger = AddAggressive(0x80000001, "Тигр", 5, level: 30, height: 60);
        var lion = AddAggressive(0x80000002, "Лев", 20, level: 30);
        foreach (var mob in new[] { tiger, lion })
            _world.Replace(mob, m => m with { TargetWid = FakeWorld.HostWid, State = NpcState.Attacking });

        Tick();

        Assert.Contains(_log, e => e.Message == "Напал опасный Лев (ур. 30) — улетаю вверх");
    }

    [Fact]
    public void ShakenDangerousMobWithStuckTargetIsNotFought()
    {
        // Отстал (30 с не бьёт), а цель у него всё ещё на нас: бой не принимает его за напавшего — не берём в цель и не бьём
        AirRoute(0, 300);
        _settings.Route.DangerLevel = 25;
        _world.Flying = true;
        Tick();
        Tick();
        var tiger = AddAggressive(0x80000001, "Тигр", 3, level: 30);
        _world.Replace(tiger, m => m with { TargetWid = FakeWorld.HostWid, State = NpcState.Attacking });
        Tick();
        _world.Replace(tiger, m => m with { State = NpcState.Standing });
        _world.Position = new Position(0, 10, 0);
        for (var i = 0; i < 8; i++)
            Tick(5);
        for (var i = 0; i < 20; i++)
            Tick();

        Assert.Contains(_log, e => e.Message.StartsWith("Тигр отстал (не бьёт 30 с)"));
        Assert.DoesNotContain(_actions.Calls, a => a.StartsWith("select") || a.StartsWith("attack") || a.StartsWith("skill"));
    }

    // Толпа обычных наземных мобов напала у точки 1 в воздухе, мы ушли вверх, и 30 с они не бьют — но цель у них всё ещё «мы»
    private List<NpcInfo> CrowdShakenOffAbove()
    {
        var mobs = Attacked(onHost: 3, onPet: 0);
        _settings.Combat.UseSword = true;
        foreach (var mob in mobs)
            _world.Replace(mob, m => m with { Habitat = Habitat.Ground });
        _world.SetPets(null, new PetInCage(1, 1, 0));
        Tick();
        _world.Position = new Position(0, 70, 0);
        foreach (var mob in mobs)
            _world.Replace(mob, m => m with { State = NpcState.Standing });
        // Перс держит одного из них в цели
        _world.TargetWid = mobs[0].Wid;
        _actions.Calls.Clear();
        for (var i = 0; i < 8; i++)
            Tick(5);
        Assert.Contains(_log, e => e.Message.StartsWith("Мобы отстали (не бьёт 30 с)"));
        return mobs;
    }

    [Fact]
    public void ShakenCrowdWithStuckTargetsIsNotFoughtNoStanceAndTargetIsDropped()
    {
        // Отстали, а цель у мобов всё ещё на нас: бой не принимает их за напавших, поза не сажает перса к ним, цель с них снята
        CrowdShakenOffAbove();
        Assert.Contains("unselect", _actions.Calls);
        _world.TargetWid = 0;
        _actions.Calls.Clear();

        for (var i = 0; i < 20; i++)
            Tick();

        Assert.DoesNotContain(_actions.Calls, a => a.StartsWith("select") || a.StartsWith("attack") || a.StartsWith("skill"));
        Assert.DoesNotContain(_log, e => e.Message.StartsWith("Бой:") || e.Message.Contains("сажусь, чтобы драться на земле"));
        Assert.DoesNotContain(_actions.Calls, a => a.Contains("сесть"));
    }

    [Fact]
    public void ShakenCrowdDoesNotStopGatheringAtPoint()
    {
        // Отстали, цель у мобов всё ещё «мы» (клиент не узнал об отагре), вернулись на точку: бой их пропускает, а сбор не должен
        // уступать ход «бою», которого нет, — идёт к ресурсу
        CrowdShakenOffAbove();
        AddResource(0xC0000001, 20, "Железная руда");
        _world.TargetWid = 0;
        _world.Position = new Position(0, 30, 0);
        Driver.Finish(DriveStatus.Arrived);
        _actions.Calls.Clear();

        for (var i = 0; i < 6; i++)
            Tick();

        Assert.Contains(_actions.Calls, c => c.Contains("Железная руда"));
    }

    [Fact]
    public void ShakenMobThatHitsAgainStopsGathering()
    {
        // Отставший снова ударил — он напавший, сбор уступает ход бою, как раньше
        var mobs = CrowdShakenOffAbove();
        AddResource(0xC0000001, 20, "Железная руда");
        _world.TargetWid = 0;
        _world.Position = new Position(0, 30, 0);
        _world.Attacks.Add(new AttackEvent(1, 0, mobs[0].Wid, 0, [new AttackHit(FakeWorld.HostWid, 200, 0)]));
        Driver.Finish(DriveStatus.Arrived);
        _actions.Calls.Clear();

        for (var i = 0; i < 3; i++)
            Tick();

        Assert.DoesNotContain(_actions.Calls, c => c.Contains("Железная руда"));
        // Ход у боя: наземный напавший, а мы в воздухе — сначала сесть
        Assert.Contains(_actions.Calls, c => c.EndsWith("воздух сесть — посадки"));
    }

    [Fact]
    public void ShakenMobThatHitsAgainIsFoughtAgain()
    {
        // Отставший снова ударил — это уже не застрявшая цель: бой его берёт (остальные отставшие — по-прежнему нет)
        var mobs = CrowdShakenOffAbove();
        _world.TargetWid = 0;
        _world.Position = new Position(0, 30, 0);
        _world.Attacks.Add(new AttackEvent(1, 0, mobs[0].Wid, 0, [new AttackHit(FakeWorld.HostWid, 200, 0)]));
        _actions.Calls.Clear();

        // Наземный напавший, а мы в воздухе: сначала сесть (поза), потом бой
        Tick();
        Assert.EndsWith("воздух сесть — посадки", _actions.Calls.Last(c => c.StartsWith("drive (")));
        _world.Flying = false;
        Driver.Finish(DriveStatus.Arrived);
        for (var i = 0; i < 6; i++)
            Tick();

        Assert.Contains($"select {mobs[0].Wid:X}", _actions.Calls);
        Assert.DoesNotContain($"select {mobs[1].Wid:X}", _actions.Calls);
        Assert.DoesNotContain($"select {mobs[2].Wid:X}", _actions.Calls);
    }

    [Fact]
    public void DangerousMobWithStuckTargetDoesNotScareBot()
    {
        // Опасный с застрявшей после старого отагра целью: NpcTracker её снимает (цель 0) — не напал, уходить незачем, копаем
        AirRoute(0, 300);
        _settings.Route.DangerLevel = 25;
        _world.Flying = true;
        AddResource(0xC0000001, 30, "Железная руда");
        AddAggressive(0x80000001, "Тигр", 60, level: 30);

        Tick();
        Tick();

        Assert.Equal(["drive (30,0; 0,0; h 0,0) воздух дальность 3,5 — Железная руда"], _actions.Calls);
    }

    [Fact]
    public void WeakAttackerIsFoughtAsBefore()
    {
        Route(0, 300);
        _settings.Route.DangerLevel = 25;
        Tick();
        Tick();
        var wolf = AddAggressive(0x80000001, "Волк", 3, level: 20);
        _world.Replace(wolf, m => m with { TargetWid = FakeWorld.HostWid, State = NpcState.Attacking });
        _actions.Calls.Clear();

        Tick();

        Assert.Equal(["select 80000001"], _actions.Calls);
    }

    [Fact]
    public void AvoidFightsMakesBotFlyFromWeakPassiveAttacker()
    {
        // «Не драться»: напал пассивный слабый волк — не бьём, а улетаем вверх, как от опасного
        AirRoute(0, 300);
        _settings.Route.DangerLevel = 25;
        _settings.Route.AvoidFights = true;
        _world.Flying = true;
        Tick();
        Tick();
        _world.AddMob(0x80000001, "Волк", 3, targetWid: FakeWorld.HostWid);
        _actions.Calls.Clear();

        Tick();
        Tick();

        Assert.Equal(["fly (0,0; 0,0; h 10,0)"], Acts());
        Assert.Contains(_log, e => e.Message == "Напал Волк (ур. 0), «Не драться» — улетаю вверх");
    }

    [Fact]
    public void AvoidFightsIgnoresAttackerAlreadyInTarget()
    {
        // «Не драться»: напавший уже у нас в цели — всё равно не бьём
        AirRoute(0, 300);
        _settings.Route.AvoidFights = true;
        _world.Flying = true;
        Tick();
        Tick();
        var wolf = _world.AddMob(0x80000001, "Волк", 3, targetWid: FakeWorld.HostWid);
        _world.TargetWid = wolf.Wid;
        _actions.Calls.Clear();

        for (var i = 0; i < 8; i++)
            Tick();

        Assert.DoesNotContain(_actions.Calls, a => a.StartsWith("select") || a.StartsWith("attack") || a.StartsWith("skill"));
        Assert.Contains(_log, e => e.Message.StartsWith("Напал Волк"));
    }

    [Fact]
    public void AvoidFightsTurnedOnMidFightDropsTheFight()
    {
        // Дрались со слабым волком, включили «Не драться» — бой бросаем, от волка уходим
        AirRoute(0, 300);
        _world.Flying = true;
        Tick();
        Tick();
        var wolf = _world.AddMob(0x80000001, "Волк", 3, targetWid: FakeWorld.HostWid);
        Tick();
        _world.TargetWid = wolf.Wid;
        Tick();
        Assert.Contains(_log, e => e.Message.StartsWith("Бой: Волк"));
        _settings.Route.AvoidFights = true;
        Brain.UpdateSettings(_settings);
        _actions.Calls.Clear();

        Tick();
        Tick();

        Assert.DoesNotContain(_actions.Calls, a => a.StartsWith("select") || a.StartsWith("attack") || a.StartsWith("skill"));
        Assert.Contains("fly (0,0; 0,0; h 10,0)", _actions.Calls);
    }

    [Fact]
    public void WithoutFlightBotLeavesDangerousAttackerForNextPoint()
    {
        // Полёта нет (поле не найдено для сервера) — уйти вверх нельзя; с опасным всё равно не дерёмся — к следующей точке
        Route(0, 300);
        _settings.Route.DangerLevel = 25;
        _world.Flying = null;
        Tick();
        Tick();
        var tiger = AddAggressive(0x80000001, "Тигр", 3, level: 30);
        _world.Replace(tiger, m => m with { TargetWid = FakeWorld.HostWid, State = NpcState.Attacking });
        _actions.Calls.Clear();

        Tick();

        Assert.DoesNotContain(_actions.Calls, a => a.StartsWith("select") || a.StartsWith("attack"));
        Assert.StartsWith("иду к точке 2/2", Brain.Part<RouteBehavior>()!.Status);
        Assert.Contains(_log, e => e.Message.StartsWith("Не ушёл вверх от Тигр") && e.Message.EndsWith("не дерусь, ухожу к следующей точке"));
    }

    [Fact]
    public void WithoutFlightMountBotLeavesWhenTakeoffNeverHappens()
    {
        // Полётника нет: клиент на «Полёт» молча ничего не делает — взлёт не подтвердился за 5 с, значит, уходим к следующей
        // точке, а не жмём «Полёт» снова минуту, пока моб бьёт; не дерёмся
        Route(0, 300);
        _settings.Route.DangerLevel = 25;
        Tick();
        Tick();
        var tiger = AddAggressive(0x80000001, "Тигр", 3, level: 30);
        _world.Replace(tiger, m => m with { TargetWid = FakeWorld.HostWid, State = NpcState.Attacking });
        _actions.Calls.Clear();

        for (var i = 0; i < 24; i++) // 6 с: взлёт ждёт подтверждения 5 с
            Tick();

        Assert.Equal("fly-toggle", Acts().First());
        Assert.DoesNotContain(_actions.Calls, a => a.StartsWith("select") || a.StartsWith("attack"));
        Assert.Contains(_log, e => e.Message.StartsWith("Не ушёл вверх от Тигр"));
    }

    [Fact]
    public void KnownNoFlyerBotLeavesWithoutPressingFly()
    {
        // Знаем, что полётника нет: «Полёт» не жмём совсем — сразу к следующей точке, не ждём 5 с под ударами
        Route(0, 300);
        _settings.Route.DangerLevel = 25;
        _world.HasFlyer = false;
        Tick();
        Tick();
        var tiger = AddAggressive(0x80000001, "Тигр", 3, level: 30);
        _world.Replace(tiger, m => m with { TargetWid = FakeWorld.HostWid, State = NpcState.Attacking });
        _actions.Calls.Clear();

        Tick();
        Tick();

        Assert.DoesNotContain(_actions.Calls, a => a.StartsWith("select") || a.StartsWith("attack"));
        Assert.StartsWith("иду к точке 2/2", Brain.Part<RouteBehavior>()!.Status);
        Assert.Contains(_log, e => e.Message.Contains("полётника нет"));
    }

    [Fact]
    public void FlyerLostBotGoesToGroundPointsOnFoot()
    {
        // Точки на земле, летели к ним (сесть у точки); полётник пропал — дальше пешком
        _settings.Route.Points = [RoutePoint.At("Над рудой", new Position(50, 30, 0)), RoutePoint.At("Дальше", new Position(100, 30, 0))];
        _world.Flying = true;
        Tick();
        Assert.Equal(["drive (50,0; 0,0; h 30,0) воздух сесть — точки 1"], _actions.Calls);

        // Оказались на земле, а полётника больше нет — по земле
        _world.Position = new Position(50, 0, 0);
        _world.Flying = false;
        _world.HasFlyer = false;
        Driver.Finish(DriveStatus.Arrived);
        Tick();
        Tick();
        Tick();

        Assert.Equal("drive (100,0; 0,0; h 30,0) — точки 2", _actions.Calls.Last());
    }

    [Fact]
    public void TakeoffNotSentBotLeavesAtOnce()
    {
        // Взлёт не отправился вовсе (клиент отказал) — сразу к следующей точке, не ждём
        Route(0, 300);
        _settings.Route.DangerLevel = 25;
        _actions.Refuse.Add("fly-toggle");
        Tick();
        Tick();
        var tiger = AddAggressive(0x80000001, "Тигр", 3, level: 30);
        _world.Replace(tiger, m => m with { TargetWid = FakeWorld.HostWid, State = NpcState.Attacking });
        _actions.Calls.Clear();

        Tick();
        Tick();

        Assert.Equal("fly-toggle", Acts().First());
        Assert.DoesNotContain(_actions.Calls, a => a.StartsWith("select") || a.StartsWith("attack"));
        Assert.Contains(_log, e => e.Message.StartsWith("Не ушёл вверх от Тигр"));
    }

    [Fact]
    public void OtherRouteChosenOnTheGoStartsFromFirstPoint()
    {
        // Шли ко 2-й точке маршрута «a»; в окне выбрали маршрут «b» — к его 1-й точке
        _routeStart = 1;
        Route(0, 100, 200);
        _settings.Route.RouteId = "a";
        Tick();
        Assert.Equal(["drive (100,0; 0,0; h 0,0) — точки 2"], _actions.Calls);

        Route(50, 300);
        _settings.Route.RouteId = "b";
        Brain.UpdateSettings(_settings);
        Tick();

        Assert.Equal("drive (50,0; 0,0; h 0,0) — точки 1", _actions.Calls.Last());
        Assert.Contains(_log, e => e.Message == "Маршрут сменился: 2 точек, начинаю с 1-й");
    }

    [Fact]
    public void DiggingThatDoesNotStartIsTriedThreeTimesThenSkipped()
    {
        // Дошли и стоим, полоски нет — игра не начала копать: ещё раз, и ещё; на третий — бросаем ресурс на минуту
        Route(0, 300);
        AddResource(0xC0000001, 10, "Черное железо");
        _world.Gather = new GatherProgress(false, 0, 0);
        Driver.Teleport = true;

        for (var i = 0; i < 80; i++)
            Tick();

        Assert.Equal(3, _actions.Calls.Count(c => c == "gather C0000001"));
        Assert.Contains(_log, e => e.Message == "Черное железо: стоим 4 с, а копание не началось — пробую ещё раз (2/3)");
        Assert.Contains(_log, e => e.Message == "Черное железо: стоим 4 с, а копание не началось — пробую ещё раз (3/3)");
        Assert.Contains(_log, e => e.Message == "Черное железо: стоим 4 с, а копание не началось (3 раза подряд) — не копаю 1 мин");
    }

    [Fact]
    public void InAirOneTripToPointWhileRising()
    {
        // Ниже точки: подъём и путь к ней — один поход водителя, не шлём его заново каждый снимок
        _settings.Route.Points = [RoutePoint.At("1", new Position(100, 40, 0), flying: true)];
        _world.Flying = true;
        _world.Position = new Position(0, 0, 0);

        Tick();
        _world.Position = new Position(0, 10, 0);
        Tick();
        _world.Position = new Position(0, 20, 0);
        Tick();

        Assert.Equal(["drive (100,0; 0,0; h 40,0) воздух — точки 1"], _actions.Calls);
    }


    [Fact]
    public void EmptyListDigsAnyRegularResource()
    {
        Route(0, 300);
        AddResource(0xC0000001, 10, "Шалфей");

        Driver.Teleport = true;
        Tick();
        Tick();
        Tick();
        Tick(Settle);

        Assert.Equal(["gather C0000001"], _actions.Calls.Where(c => c.StartsWith("gather")));
    }

    [Fact]
    public void ArrivedOnlyWhenTripToPointEnds()
    {
        // Над точкой по горизонтали, но ниже на 20 м — поход ещё идёт: «на точке» — только когда водитель довёл
        _settings.Route.Points = [RoutePoint.At("1", new Position(50, 40, 0), flying: true), RoutePoint.At("2", new Position(200, 40, 0), flying: true)];
        _world.Flying = true;
        _world.Position = new Position(0, 40, 0);
        Tick();
        _world.Position = new Position(50, 20, 0);
        Tick();
        Tick();
        Assert.Equal(["drive (50,0; 0,0; h 40,0) воздух — точки 1"], _actions.Calls);
        Assert.DoesNotContain(_log, e => e.Message.StartsWith("На точке"));

        _world.Position = new Position(50, 40, 0);
        Driver.Finish(DriveStatus.Arrived);
        Tick();
        Tick();
        Assert.Contains(_log, e => e.Message.StartsWith("На точке 1/2"));
    }

    [Fact]
    public void OnlyDefendsAgainstAttackers()
    {
        Route(0, 300);
        _world.Position = new Position(0, 0, 0);
        _world.AddMob(0x80000001, "Волк", 10);                                     // мирно стоит — не трогаем
        Tick();
        Assert.DoesNotContain(_actions.Calls, c => c.StartsWith("select"));

        _world.AddMob(0x80000002, "Кабан", 5, targetWid: FakeWorld.HostWid);     // напал
        Tick();
        Assert.Contains("select 80000002", _actions.Calls);
    }

    [Fact]
    public void DefendsEvenWhenFarmSettingSaysNotToPreferAttackers()
    {
        // «Сначала тех, кто бьёт меня» — настройка фарма; обход отбивается всегда
        _settings.Target.PreferAggressive = false;
        Route(0, 300);
        _world.AddMob(0x80000002, "Кабан", 5, targetWid: FakeWorld.HostWid);

        Tick();

        Assert.Contains("select 80000002", _actions.Calls);
    }

    [Fact]
    public void UnreachablePointIsSkipped()
    {
        Route(50, 100);

        // Водитель дважды не довёл — к следующей точке
        for (var i = 0; i < 2; i++)
        {
            Tick();
            Driver.Finish(DriveStatus.Failed, "не дойти: упёрся");
            Tick();
        }
        Tick();

        Assert.Equal("drive (100,0; 0,0; h 0,0) — точки 2", _actions.Calls.Last());
        Assert.Contains(_log, e => e.Message == "Не дойти до точки 1: не дойти: упёрся");
        Assert.Contains(_log, e => e.Message.Contains("не дошли 2 раза подряд, пропускаю"));
    }

    [Fact]
    public void GatheringSummonsFlyingPetOnlyForFightInAir()
    {
        // Пет общий с фармом мобов; в перелёте боя нет — летающего не зовём (на посадке его сразу меняли бы), напал летающий — зовём
        _settings.Pet.Enabled = true;
        AirRoute(0, 300);
        _world.Flying = true;
        _world.SetPets(null, new PetInCage(1, 1, 0) { Name = "Скорпион", Habitat = Habitat.Ground },
            new PetInCage(2, 1, 0) { Name = "Пчела", Habitat = Habitat.Air });

        for (var i = 0; i < 8; i++)
            Tick();
        Assert.DoesNotContain(_actions.Calls, c => c.StartsWith("summon"));

        _world.Replace(_world.AddMob(0x80000002, "Ястреб", 5, targetWid: FakeWorld.HostWid), m => m with { Habitat = Habitat.Air });
        Tick();
        Assert.Contains("summon 2", _actions.Calls);
    }

    private static PetInCage Bee() => new(2, 1, 0) { Name = "Пчела", Habitat = Habitat.Ground | Habitat.Air };

    private void PetOnlyForFight()
    {
        _settings.Pet.Enabled = true;
        _settings.Pet.OnlyForFight = true;
        Route(0, 300);
    }

    [Fact]
    public void PetOnlyForFightIsNotSummonedWithoutFight()
    {
        PetOnlyForFight();
        _world.SetPets(null, Bee());

        for (var i = 0; i < 8; i++)
            Tick();

        Assert.DoesNotContain(_actions.Calls, c => c.StartsWith("summon"));
    }

    [Fact]
    public void AttackedSummonsPetThenRecallsItAfterMinuteOfCalmWhenStanding()
    {
        PetOnlyForFight();
        _world.SetPets(null, Bee());
        var boar = _world.AddMob(0x80000002, "Кабан", 5, targetWid: FakeWorld.HostWid);

        Tick();
        Assert.Equal(["summon 2"], _actions.Calls);

        // Пет пришёл, кабан убит и исчез; обход пошёл дальше. На 50-й секунде напал другой — минута считается заново
        _world.SetPets(2, Bee());
        _world.Npcs.Remove(boar);
        Tick();
        for (var i = 0; i < 50; i++)
            Tick(1);
        boar = _world.AddMob(0x80000003, "Кабан", 5, targetWid: FakeWorld.HostWid);
        Tick();
        _world.Npcs.Remove(boar);
        _world.TargetWid = 0;
        for (var i = 0; i < 50; i++)
            Tick(1);
        Assert.DoesNotContain("recall", _actions.Calls);

        // Минута вышла, а перс идёт: отзыв — каст, перс на нём встаёт — ждём остановки
        for (var i = 0; i < 30; i++)
        {
            _world.Position = new Position(_world.Position.X + 1, 0, 0);
            Tick(1);
        }
        Assert.DoesNotContain("recall", _actions.Calls);

        Tick();
        Tick();
        Assert.Contains("recall", _actions.Calls);
        Assert.Contains(_log, e => e.Message == "Боя нет 60 с — отзываю пета");
    }

    [Fact]
    public void TakeOffWithPet_NoRecallUntilFlightEnds()
    {
        // Отзыв в полёте сбил бы его (05.12: перс висел 1,5–2 с), а перед взлётом он не нужен: минута вышла в полёте — отзываем, когда
        // долетел и завис
        _settings.Pet.Enabled = true;
        _settings.Pet.OnlyForFight = true;
        AirRoute(0, 300);
        _world.Flying = false;
        _world.SetPets(2, Bee());

        for (var i = 0; i < 3; i++)
            Tick();
        Assert.Equal("drive (300,0; 0,0; h 0,0) воздух — точки 2", _actions.Calls.Last());
        _world.Flying = true;
        for (var i = 0; i < 70; i++)
            Tick(1); // и на миг не сдвинулся — поход идёт, не сбиваем
        Assert.DoesNotContain("recall", _actions.Calls);

        _world.Position = new Position(300, 0, 0);
        Driver.Finish(DriveStatus.Arrived);
        for (var i = 0; i < 40 && !_actions.Calls.Contains("recall"); i++)
            Tick();
        Assert.Contains("recall", _actions.Calls);
    }

    [Fact]
    public void WoundedPetIsHealedBeforeRecall()
    {
        PetOnlyForFight();
        var heal = Skills.HealPet;
        _world.AddSkill(heal);
        _world.SetPets(2, new PetInCage(2, 0.3f, 0) { Name = "Пчела", Habitat = Habitat.Ground | Habitat.Air });
        for (var i = 0; i < 70; i++)
            Tick(1);
        Assert.Contains(_actions.Calls, c => c.StartsWith($"apply {heal} "));
        Assert.DoesNotContain("recall", _actions.Calls);

        _world.SetPets(2, Bee());
        for (var i = 0; i < 5; i++)
            Tick(1);
        Assert.Contains("recall", _actions.Calls);
    }

    [Fact]
    public void SummonedPetIsKeptForGuardedResource()
    {
        // 05.12: пет остался после боя, а у следующего ресурса волк-сторож — через 3 с без боя пета отозвали, тут же захотели снова
        // и к волку пошли без пета. Пет уже здесь — он нужен: не отзываем до конца ресурса
        _settings.Pet.Enabled = true;
        _settings.Pet.OnlyForFight = true;
        Route(0);
        _world.SetPets(1, new PetInCage(1, 1, 0) { Habitat = Habitat.Ground });
        AddResource(0xC0000001, 40, "Железная руда");
        AddAggressive(0x80000001, "Волк", 44, level: 10);

        for (var i = 0; i < 40; i++)
            Tick();

        Assert.DoesNotContain("recall", _actions.Calls);
        Assert.Contains(_log, e => e.Message == "Железная руда: Волк в 4 м от ресурса (агр 8 м) — пет уже призван, не отзываю");
    }

    // Пет уже призван (остался после боя), мы висим на 30 м, у руды в 20 м — волк-сторож (его агр 8 м + запас) с такой средой обитания
    private void SummonedPetAndGuardedResource(Habitat petLives, Habitat wolfLives)
    {
        ResourceWithAggressiveWolf(petLives);
        _world.SetPets(1, new PetInCage(1, 1, 0) { Habitat = petLives });
        _world.Replace(_world.Npcs.Single(n => n.Name == "Волк"), m => m with { Habitat = wolfLives });
    }

    [Fact]
    public void SummonedGroundPetAndGroundGuardMakeFlyingBotLandAtAggroEdge()
    {
        // 16.12: пет призван, у руды наземный сторож, мы в полёте — сбор летел прямо к руде, в агр. Далеко от края — летим как обычно,
        // у края агра — садимся той же посадкой (не в агр и не в воду) и идём пешком с петом
        SummonedPetAndGuardedResource(Habitat.Ground, Habitat.Ground);
        for (var i = 0; i < 3; i++)
            Tick();
        Assert.Contains("drive (20,0; 0,0; h 0,0) воздух дальность 3,5 — Железная руда", _actions.Calls);
        Assert.DoesNotContain(_actions.Calls, c => c.EndsWith("воздух сесть — посадки"));

        _world.Position = new Position(10, 30, 0);
        _actions.Calls.Clear();
        Tick();
        Tick();

        Assert.Equal("drive (10,0; 0,0; h 30,0) воздух сесть — посадки", _actions.Calls.Last());
        Assert.DoesNotContain(_actions.Calls, c => c.Contains("Железная руда"));
        Assert.Contains(_log, e => e.Message == "Железная руда: Волк в 4 м от ресурса (агр 8 м) — сажусь у края агра, пойду с петом");
        Assert.DoesNotContain("recall", _actions.Calls);

        // Сели — сторожа берёт бой по просьбе сбора (к руде пока не идём), пета не зовём заново и не отзываем
        _world.Flying = false;
        _world.Position = new Position(10, 0, 0);
        Driver.Finish(DriveStatus.Arrived);
        _actions.Calls.Clear();
        for (var i = 0; i < 4; i++)
            Tick();
        Assert.Contains("select 80000001", _actions.Calls);
        Assert.DoesNotContain(_actions.Calls, c => c.Contains("Железная руда") || c.StartsWith("summon") || c == "recall");

        // Сторож убит — к руде пешком
        _world.Npcs.RemoveAll(n => n.Name == "Волк");
        _actions.Calls.Clear();
        for (var i = 0; i < 4; i++)
            Tick();
        Assert.Contains("drive (20,0; 0,0; h 0,0) дальность 3,5 — Железная руда", _actions.Calls);
        Assert.DoesNotContain(_actions.Calls, c => c.StartsWith("summon") || c == "recall");
    }

    [Fact]
    public void SummonedPetWithFlyingGuardKeepsFlyingToResource()
    {
        // Сторож летающий — сажаться незачем: драться с ним в воздухе
        SummonedPetAndGuardedResource(Habitat.Ground, Habitat.Air);
        _world.Position = new Position(10, 30, 0);

        for (var i = 0; i < 3; i++)
            Tick();

        Assert.DoesNotContain(_actions.Calls, c => c.EndsWith("воздух сесть — посадки"));
        Assert.Contains("drive (20,0; 0,0; h 0,0) воздух дальность 3,5 — Железная руда", _actions.Calls);
    }

    [Fact]
    public void SummonedFlyingPetWithGroundGuardKeepsFlyingToResource()
    {
        // Пет летающий — наземному сторожу он и в воздухе подойдёт: как раньше, без посадки
        SummonedPetAndGuardedResource(Habitat.Air, Habitat.Ground);
        _world.Position = new Position(10, 30, 0);

        for (var i = 0; i < 3; i++)
            Tick();

        Assert.DoesNotContain(_actions.Calls, c => c.EndsWith("воздух сесть — посадки"));
        Assert.Contains("drive (20,0; 0,0; h 0,0) воздух дальность 3,5 — Железная руда", _actions.Calls);
    }

    // 17.12: у руды наземный волк, пет живёт и на земле, и в воздухе (справочник). Сели у края агра ради волка, позвали пета; пешком до
    // руды дольше, чем лётом (estimates)
    private void LandAndSummonPetForGroundGuard(float? ground = 20f, float? air = 5f)
    {
        ResourceWithAggressiveWolf(Habitat.Ground | Habitat.Air);
        _world.Replace(_world.Npcs.Single(n => n.Name == "Волк"), m => m with { Habitat = Habitat.Ground });
        Driver.Estimates = (_, _) => (ground, air);
        _world.Position = new Position(10, 30, 0);
        Tick();
        Tick();
        Assert.Equal("drive (10,0; 0,0; h 30,0) воздух сесть — посадки", _actions.Calls.Last());

        _world.Flying = false;
        _world.Position = new Position(10, 0, 0);
        Driver.Finish(DriveStatus.Arrived);
        for (var i = 0; i < 6 && !_actions.Calls.Contains("summon 1"); i++)
            Tick();
        Assert.Contains("summon 1", _actions.Calls);
        _world.SetPets(1, new PetInCage(1, 1, 0) { Habitat = Habitat.Ground | Habitat.Air });
    }

    // То же, и бой не берётся за волка (в тесте цель не выбирается) — через минуту просьба снята, волк по-прежнему сторожит руду
    private void LandedForGroundGuardWithPet(float? ground, float? air)
    {
        LandAndSummonPetForGroundGuard(ground, air);
        for (var i = 0; i < 65; i++)
            Tick(1);
    }

    [Fact]
    public void LandedForGroundGuard_WalksToResourceEvenIfFlyingIsFaster()
    {
        LandedForGroundGuardWithPet(20f, 5f);

        Assert.DoesNotContain(_actions.Calls, c => c.Contains("воздух") && c.Contains("Железная руда"));
        Assert.Contains("drive (20,0; 0,0; h 0,0) дальность 3,5 — Железная руда", _actions.Calls);
        Assert.Contains(_log, e => e.Message == "К Железная руда: пешком 20 с, лётом 7 с — иду пешком (сели ради сторожа)");
    }

    [Fact]
    public void LandedForGroundGuard_NoWalkingPathMeansFlight()
    {
        LandedForGroundGuardWithPet(null, 5f);

        Assert.Contains(_log, e => e.Message == "К Железная руда: пешком пути нет, лётом 7 с — взлетаю");
        Assert.Contains("drive (20,0; 0,0; h 0,0) воздух дальность 3,5 — Железная руда", _actions.Calls);
    }

    [Fact]
    public void LandedForGroundGuard_GuardGoneBeforeTakeOffMeansChoiceByTime()
    {
        // Сторож ушёл, пока садились и звали пета, — выбор «пешком или лётом» по времени, как без сторожа
        ResourceWithAggressiveWolf(Habitat.Ground | Habitat.Air);
        _world.Replace(_world.Npcs.Single(n => n.Name == "Волк"), m => m with { Habitat = Habitat.Ground });
        Driver.Estimates = (_, _) => (20f, 5f);
        _world.Position = new Position(10, 30, 0);
        Tick();
        Tick();
        _world.Flying = false;
        _world.Position = new Position(10, 0, 0);
        Driver.Finish(DriveStatus.Arrived);
        for (var i = 0; i < 6 && !_actions.Calls.Contains("summon 1"); i++)
            Tick();
        _world.SetPets(1, new PetInCage(1, 1, 0) { Habitat = Habitat.Ground | Habitat.Air });
        _world.Npcs.RemoveAll(n => n.Name == "Волк");
        _actions.Calls.Clear();
        for (var i = 0; i < 4; i++)
            Tick();

        Assert.Contains(_log, e => e.Message == "К Железная руда: пешком 20 с, лётом 7 с — взлетаю");
    }

    [Fact]
    public void LandedForGroundGuard_AsksFightToKillGuardBeforeGoingToResource()
    {
        // Сели ради волка, пет призван: бой просят убить волка (выбирает цель), к руде не идём; волк убит — к руде пешком
        LandAndSummonPetForGroundGuard();
        _actions.Calls.Clear();
        for (var i = 0; i < 4; i++)
            Tick();

        Assert.Contains("select 80000001", _actions.Calls);
        Assert.DoesNotContain(_actions.Calls, c => c.Contains("Железная руда"));
        Assert.Contains(_log, e => e.Message.StartsWith("Железная руда: сторож Волк в 4 м от ресурса — прошу бой убить его с петом"));

        _world.Npcs.RemoveAll(n => n.Name == "Волк");
        _actions.Calls.Clear();
        for (var i = 0; i < 4; i++)
            Tick();
        Assert.Contains(_actions.Calls, c => c.StartsWith("drive (20,0; 0,0; h 0,0)") && c.Contains("Железная руда"));
        Assert.DoesNotContain("select 80000001", _actions.Calls);
    }

    [Fact]
    public void LandedForGroundGuard_DeadGuardCorpseReleasesRequestAtOnce()
    {
        // Волка убили, труп лежит в мире: бой его уже не бьёт, но в списке мобов он ещё есть — это не «бой не взялся»
        LandAndSummonPetForGroundGuard(4f, 5f);
        for (var i = 0; i < 3; i++)
            Tick();
        Assert.Contains("select 80000001", _actions.Calls);

        _world.Replace(_world.Npcs.Single(n => n.Name == "Волк"), m => m with { State = NpcState.Dead });
        _actions.Calls.Clear();
        for (var i = 0; i < 4; i++)
            Tick();
        Assert.Contains(_actions.Calls, c => c.StartsWith("drive (20,0; 0,0; h 0,0)") && c.Contains("Железная руда"));

        for (var i = 0; i < 65; i++)
            Tick(1);
        Assert.DoesNotContain(_log, e => e.Message.Contains("бой не взялся"));
    }

    [Fact]
    public void LandedForGroundGuard_PetLeadsAndPersonStaysOutsideAggro()
    {
        // Бой по просьбе сбора: приказ пету сразу, перс к волку не идёт и не бьёт, пока тот не взял пета
        _settings.Combat.UseSword = true;
        LandAndSummonPetForGroundGuard();
        _world.Npcs.Add(new NpcInfo(1, FakeWorld.PetWid, NpcKind.Pet, NpcState.Standing, 0, new Position(11, 0, 0), "Пет", 0));
        for (var i = 0; i < 3; i++)
            Tick();
        Assert.Contains("select 80000001", _actions.Calls);

        _world.TargetWid = 0x80000001;
        _actions.Calls.Clear();
        for (var i = 0; i < 3; i++)
            Tick();

        Assert.Contains("pet-attack 80000001", _actions.Calls);
        Assert.DoesNotContain(_actions.Calls, c => c.StartsWith("attack") || c.StartsWith("cast") || c.Contains("Волк"));
        Assert.Equal(10, _world.Position.X);
    }

    [Fact]
    public void LandedForGroundGuard_RequestIsReleasedWhenResourceIsGone()
    {
        LandAndSummonPetForGroundGuard();
        for (var i = 0; i < 3; i++)
            Tick();
        Assert.Contains("select 80000001", _actions.Calls);

        // Руду выкопали другие — бой больше не просят: волка не выбираем
        _world.Ground.Clear();
        Tick();
        _actions.Calls.Clear();
        for (var i = 0; i < 4; i++)
            Tick();
        Assert.DoesNotContain("select 80000001", _actions.Calls);
    }

    [Fact]
    public void LandedForFleeGuard_NoRequest()
    {
        // «Не драться»: с волком не дерёмся — бой его не просят, к руде идём сами
        _settings.Route.AvoidFights = true;
        LandAndSummonPetForGroundGuard();
        _actions.Calls.Clear();
        for (var i = 0; i < 4; i++)
            Tick();

        Assert.DoesNotContain("select 80000001", _actions.Calls);
        Assert.DoesNotContain(_log, e => e.Message.Contains("прошу бой убить"));
        Assert.Contains(_actions.Calls, c => c.StartsWith("drive (20,0; 0,0; h 0,0)") && c.Contains("Железная руда"));
    }

    [Fact]
    public void NoGuardAtResource_NoRequest()
    {
        // Пет призван и руда чистая — как всегда: к ней, просьбы бою нет
        ResourceWithAggressiveWolf(Habitat.Ground, wolf: false);
        _world.SetPets(1, new PetInCage(1, 1, 0) { Habitat = Habitat.Ground });
        for (var i = 0; i < 4; i++)
            Tick();

        Assert.Contains(_actions.Calls, c => c.Contains("Железная руда"));
        Assert.DoesNotContain(_actions.Calls, c => c.StartsWith("select"));
        Assert.DoesNotContain(_log, e => e.Message.Contains("прошу бой убить"));
    }

    [Fact]
    public void PetWaitCountsOnlyOwnWaiting()
    {
        // 05.12: ждать пета (20 с) начали ещё до боя с големом — после боя через секунду «пет не появился за 20 с», и к волку пошли
        // без пета. Время, пока ход был у боя, не считаем
        ResourceWithAggressiveWolf(Habitat.Air);
        _world.Position = new Position(10, 30, 0);
        for (var i = 0; i < 4; i++)
            Tick();
        Assert.Contains("summon 1", _actions.Calls);

        var boar = _world.AddMob(0x80000002, "Кабан", 12, targetWid: FakeWorld.HostWid);
        for (var i = 0; i < 25; i++)
            Tick(1); // бой 25 с
        _world.Npcs.Remove(boar);
        Tick();
        Tick();

        Assert.DoesNotContain(_log, e => e.Message.StartsWith("Пета заранее не зову (пет не появился"));
    }

    [Fact]
    public void PetIsNotRecalledWhileDigging()
    {
        PetOnlyForFight();
        _world.SetPets(2, Bee());
        _world.Gather = new GatherProgress(true, 1000, 8000);

        for (var i = 0; i < 20; i++)
            Tick();

        Assert.DoesNotContain("recall", _actions.Calls);
    }

    [Fact]
    public void PointInAirMakesBotTakeOffFromGround()
    {
        // Точка помечена «в воздухе», а перс на земле: к ней лётом на её высоте (взлетит водитель), пешком не бежит
        _settings.Route.Points = [RoutePoint.At("В воздухе", new Position(100, 30, 0), flying: true)];
        _world.HasFlyer = true;

        Tick();
        _world.Flying = true;
        _world.Position = new Position(0, 30, 0);
        Tick();

        Assert.Equal(["drive (100,0; 0,0; h 30,0) воздух — точки 1"], _actions.Calls);
        Assert.Contains(_log, e => e.Message == "Точка 1 в воздухе — взлетаю");
    }

    [Fact]
    public void FlyingToGroundPointBotLandsThereAndDigsOnFoot()
    {
        // Летим, а точка на земле: водитель долетает и садит, копаем пешком
        _settings.Route.Points = [RoutePoint.At("На земле", new Position(100, 0, 0))];
        _world.HasFlyer = true;
        _world.Flying = true;
        _world.Position = new Position(0, 30, 0);
        AddResource(0xC0000001, 120, "Железная руда");

        Tick();
        Assert.Equal(["drive (100,0; 0,0; h 0,0) воздух сесть — точки 1"], _actions.Calls);

        _world.Position = new Position(100, 0, 0);
        _world.Flying = false;
        Driver.Finish(DriveStatus.Arrived);
        for (var i = 0; i < 6; i++)
            Tick();

        Assert.Equal("drive (120,0; 0,0; h 0,0) дальность 3,5 — Железная руда", _actions.Calls.Last());
        Assert.Contains(_log, e => e.Message == "Точка 1 на земле — дальше пешком");
    }

    [Fact]
    public void FromGroundPointToGroundPointBotWalks()
    {
        // Обе точки на земле, перс на земле: пешком, без полёта
        Route(50, 100);
        _world.HasFlyer = true;
        Driver.Teleport = true;

        for (var i = 0; i < 5; i++)
            Tick();

        Assert.Equal(["drive (50,0; 0,0; h 0,0) — точки 1", "drive (100,0; 0,0; h 0,0) — точки 2"], _actions.Calls);
    }

    [Fact]
    public void FromGroundPointToAirPointBotTakesOff()
    {
        // Отработали точку на земле, следующая в воздухе — к ней лётом на её высоте (взлетит водитель)
        _settings.Route.Points = [RoutePoint.At("На земле", new Position(50, 0, 0)), RoutePoint.At("В воздухе", new Position(100, 30, 0), flying: true)];
        _world.HasFlyer = true;
        Driver.Teleport = true;

        for (var i = 0; i < 4; i++)
            Tick();

        Assert.Equal(["drive (50,0; 0,0; h 0,0) — точки 1", "drive (100,0; 0,0; h 30,0) воздух — точки 2"], _actions.Calls);
        Assert.Contains(_log, e => e.Message == "Точка 2 в воздухе — взлетаю");
    }

    [Fact]
    public void AirPointWithoutFlyerStopsInsteadOfWalking()
    {
        _settings.Route.Points = [RoutePoint.At("В воздухе", new Position(100, 30, 0), flying: true)];
        _world.HasFlyer = false;

        Tick();

        Assert.StartsWith("точка 1 в воздухе, а полётника нет", _stopped);
        Assert.Empty(_actions.Calls);
    }

    [Fact]
    public void RadiusIsSetPerPoint()
    {
        // У точки 1 радиус 20: шалфей в 30 м не копаем; у точки 2 радиус 40: руда в 30 м — копаем
        Route(0, 300);
        _settings.Route.Points[0].Radius = 20;
        _settings.Route.Points[1].Radius = 40;
        AddResource(0xC0000001, 30, "Шалфей");
        AddResource(0xC0000002, 330, "Железная руда");
        Driver.Teleport = true;

        Tick(); // на точке 1
        Tick(); // шалфей за радиусом — к следующей (руду у неё видно издалека — сразу к руде)
        Assert.DoesNotContain("gather C0000001", _actions.Calls);
        Assert.Contains(_log, e => e.Message.StartsWith("Точка 1 — здесь всё; дальше 2/2"));

        for (var i = 0; i < 5; i++) // на точке 2, руда в радиусе: подход, копать
            Tick();
        Assert.Contains("gather C0000002", _actions.Calls);
        Assert.DoesNotContain("gather C0000001", _actions.Calls);
    }

    [Fact]
    public void InWaterAirPointDriverTakesOffItself()
    {
        // В воде, точка в воздухе: всплыть и взлететь — дело водителя; обходу — лётом к точке
        _settings.Route.Points = [RoutePoint.At("В воздухе", new Position(100, 30, 0), flying: true)];
        _world.HasFlyer = true;
        _world.InWater = true;

        Tick();

        Assert.Equal(["drive (100,0; 0,0; h 30,0) воздух — точки 1"], _actions.Calls);
    }

    [Fact]
    public void StopsWhenCannotTakeOffToAirPoint()
    {
        // Водитель не взлетел (из воды, полётник не держит) — к точке в воздухе не попасть: бот останавливается
        _settings.Route.Points = [RoutePoint.At("В воздухе", new Position(100, 30, 0), flying: true)];
        _world.HasFlyer = true;
        _world.InWater = true;

        Tick();
        Driver.Finish(DriveStatus.Failed, "не взлетел из воды");
        Tick();

        Assert.Equal("точка 1 в воздухе, а взлететь не вышло: не взлетел из воды", _stopped);
    }

    [Theory]
    [InlineData(false, "маршрут пуст")]
    [InlineData(true, "нет кирки в сумке")]
    public void StopsWithReason(bool withPoints, string reason)
    {
        if (withPoints)
        {
            Route(50);
            _world.Bag.Clear();
        }

        Tick();

        Assert.StartsWith(reason, _stopped);
        Assert.Empty(_actions.Calls);
    }
}
