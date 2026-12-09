using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.Brain;
using Notes.Core.Logging;
using Notes.Core.Profiles;
using Notes.Core.Resources;
using Notes.Core.Settings;
using Notes.Core.Travel;
using Notes.Core.World;
using Notes.Tests.Fakes;
using Xunit;

namespace Notes.Tests.Brain;

/// <summary>Обход: у точки нужного нет, а ресурс вот-вот появится (знаем, когда он здесь пропал) — ждём у точки.</summary>
public class RouteRespawnWaitTests
{
    private const uint Pickaxe = 3073;
    private const string Ore = "Железная руда";
    private static readonly ClassSkills Skills = new() { HealPet = 330, RevivePet = 329, DefaultAttack = 299, NotAttack = [167, 329, 330] };

    private readonly FakeWorld _world = new();
    private readonly FakeActions _actions = new();
    private readonly List<LogEntry> _log = [];
    private readonly BotSettings _settings = new();
    private readonly Gone _gone = new();
    private IBotRunner? _brain;
    private FakeDriver? _driver;

    /// <summary>Водитель-подделка (<see cref="FakeDriver"/>): походы — «drive …» в журнале вызовов, итог задаёт тест.</summary>
    private FakeDriver Driver => _driver ??= new(_actions, _world);

    /// <summary>Местность нового пути (<see cref="FakeLand"/>): своя — до первого хода мозга.</summary>
    private Land? _land = FakeLand.Flat();

    private Notes.Core.Navigation.PathPlanner? _planner;

    private sealed class ListSink(List<LogEntry> entries) : ILogSink
    {
        public void Write(LogEntry entry) => entries.Add(entry);
    }

    // Блокнот ресурсов: что пропало у нас на глазах
    private sealed class Gone : IGoneResources
    {
        public List<GoneResource> Items { get; } = [];

        public IReadOnlyList<GoneResource> GoneNear(Position center, float radius)
            => Items.Where(g => g.At.HorizontalDistanceTo(center) <= radius).ToList();
    }

    private sealed class OpenSpace : Notes.Core.Navigation.IAirSpace, Notes.Core.Navigation.IWaterSpace
    {
        public float? Ground(float x, float y) => 0;
        public bool Blocked(float x, float h, float y, float radius) => false;
        public float? WaterSurface(float x, float y) => null;
    }

    public RouteRespawnWaitTests()
    {
        _settings.Mode = BotMode.GatherResources;
        _settings.Pet.Enabled = false;
        _settings.Potions.MpPercent = 0;
        _world.Bag.Add(new InventoryItem(5, Pickaxe, 0, 1, null, null));
    }

    private IBotRunner Brain
        => _brain ??= BotModes.Create(BotMode.GatherResources, new ActionRunner(new GameControl(_actions, driver: Driver), NullLogger.Instance), Skills, _settings,
            new Logger { MinLevel = LogLevel.Debug }.AddSink(new ListSink(_log)).For("мозг"), [Pickaxe], 0, new Random(1), planner: _planner,
            gone: _gone, land: _land);

    private void Tick(double seconds = 0.25) => Brain.Tick(_world.Wait(seconds).Snapshot());

    private void Route(params float[] xs)
        => _settings.Route.Points = xs.Select((x, i) => RoutePoint.At($"Точка {i + 1}", new Position(x, 0, 0))).ToList();

    // Руда у точки пропала столько назад (по часам мира)
    private void OreGone(TimeSpan ago, string who = "мы", float x = 2)
        => _gone.Items.Add(new GoneResource(Ore, new Position(x, 0, 0), _world.Time - ago, who));

    private GroundItem AddOre(float x)
    {
        var item = new GroundItem(0, 0xC0000001, 3079, GroundItemKind.Resource, new Position(x, 0, 0), Ore);
        _world.Ground.Add(item);
        return item;
    }

    private bool Waiting => _log.Any(e => e.Message.Contains("жду появления"));

    [Fact]
    public void DugByUsShortlyBeforeRespawn_WaitsAtPointThenDigsWhenItAppears()
    {
        // 05.12: выкопали в 15:20:56, на следующем круге в 15:30:44 ушли дальше — не хватило ~12 с
        Route(0, 100);
        OreGone(TimeSpan.FromMinutes(10) + TimeSpan.FromSeconds(6));

        Tick(0); // на точке 1
        Tick(0); // нужного нет — а руда вот-вот появится
        Assert.Contains(_log, e => e.Message == "Точка 1: Железная руда выкопали мы 10 мин 6 с назад — жду появления ~12 с");
        Assert.Equal("жду Железная руда у точки 1/2, ~12 с", Brain.Status);

        for (var i = 0; i < 20; i++)
            Tick(0.5);
        Assert.DoesNotContain(_actions.Calls, c => c.StartsWith("move (100"));
        Assert.Single(_log, e => e.Message.Contains("жду появления"));

        AddOre(2);
        for (var i = 0; i < 4 && !_actions.Calls.Any(c => c.StartsWith("gather")); i++)
            Tick();

        Assert.Contains(_log, e => e.Message == "Точка 1: Железная руда появился (ждал 10 с) — копаю");
        Assert.Equal("gather C0000001", _actions.Calls.Last());
    }

    [Fact]
    public void GoneOnOurEyesByOtherPlayer_AlsoWaits()
    {
        Route(0, 100);
        OreGone(TimeSpan.FromMinutes(10.05), who: "другой");

        Tick(0);
        Tick(0);

        Assert.Contains(_log, e => e.Message == "Точка 1: Железная руда выкопал кто-то другой 10 мин 3 с назад — жду появления ~15 с");
    }

    [Fact]
    public void RespawnFurtherThan30s_GoesOn()
    {
        Route(0, 100);
        OreGone(TimeSpan.FromMinutes(9) + TimeSpan.FromSeconds(47));

        Tick(0);
        Tick(0);

        Assert.False(Waiting);
        Assert.Contains(_log, e => e.Message == "Точка 1 — здесь всё; дальше 2/2");
    }

    [Fact]
    public void LongerWaitSetting_WaitsLongerAndGivesUpAfterItPlusSpread()
    {
        // Круг короче респауна: прилетаем за ~2 мин до появления — с настройкой 120 с ждём, а не теряем ресурс на круг
        _settings.Route.RespawnWaitSeconds = 120;
        Route(0, 100);
        OreGone(TimeSpan.FromMinutes(8.5));

        Tick(0);
        Tick(0);
        Assert.Contains(_log, e => e.Message == "Точка 1: Железная руда выкопали мы 8 мин 30 с назад — жду появления ~108 с");

        for (var i = 0; i < 134; i++)
            Tick(1);
        Assert.DoesNotContain(_actions.Calls, c => c.StartsWith("move (100"));

        Tick(1);
        Tick(0);
        Assert.Contains(_log, e => e.Message == "Точка 1 — Железная руда не появился за 135 с; дальше 2/2");
    }

    [Fact]
    public void WaitSettingZero_NeverWaits()
    {
        _settings.Route.RespawnWaitSeconds = 0;
        Route(0, 100);
        OreGone(TimeSpan.FromMinutes(10) + TimeSpan.FromSeconds(6));

        Tick(0);
        Tick(0);

        Assert.False(Waiting);
        Assert.Contains(_log, e => e.Message == "Точка 1 — здесь всё; дальше 2/2");
    }

    [Fact]
    public void GoneTimeUnknown_GoesOn()
    {
        // Не мы и не на глазах: блокнот ничего не знает о руде у точки (её время из общего файла сюда не идёт) — не ждём
        Route(0, 100);
        _gone.Items.Add(new GoneResource(Ore, new Position(500, 0, 0), _world.Time - TimeSpan.FromMinutes(10.1), "мы")); // у другого места

        Tick(0);
        Tick(0);

        Assert.False(Waiting);
        Assert.Contains(_log, e => e.Message == "Точка 1 — здесь всё; дальше 2/2");
    }

    [Fact]
    public void RespawnTimeAlreadyPassed_GoesOn()
    {
        Route(0, 100);
        OreGone(TimeSpan.FromMinutes(10) + TimeSpan.FromSeconds(23));

        Tick(0);
        Tick(0);

        Assert.False(Waiting);
        Assert.Contains(_log, e => e.Message == "Точка 1 — здесь всё; дальше 2/2");
    }

    [Fact]
    public void NotWantedAtPoint_GoesOn()
    {
        Route(0, 100);
        _settings.Route.Points[0].ListMode = LootListMode.OnlyListed;
        _settings.Route.Points[0].Resources = ["Медная руда"];
        OreGone(TimeSpan.FromMinutes(10.1));

        Tick(0);
        Tick(0);

        Assert.False(Waiting);
    }

    [Fact]
    public void NotAppearedWithinLimit_GoesToNextPointAndDoesNotWaitAgain()
    {
        Route(0, 100);
        OreGone(TimeSpan.FromMinutes(10.1));

        Tick(0);
        Tick(0);
        Assert.True(Waiting);

        for (var i = 0; i < 44; i++)
            Tick(1);
        Assert.DoesNotContain(_actions.Calls, c => c.StartsWith("move (100"));

        Tick(1);
        Tick(0);
        Assert.Contains(_log, e => e.Message == "Точка 1 — Железная руда не появился за 45 с; дальше 2/2");
        Assert.Contains("move (100,0; 0,0; h 0,0) автопуть", _actions.Calls);
        Assert.Single(_log, e => e.Message.Contains("жду появления"));
    }

    [Fact]
    public void FightWorksWhileWaiting()
    {
        // Ждём «ходом» обхода: напали — бой как обычно
        Route(0, 100);
        _settings.Combat.UseSword = true;
        OreGone(TimeSpan.FromMinutes(10.1));
        Tick(0);
        Tick(0);
        Assert.True(Waiting);

        _world.AddMob(0x80000002, "Волк", 4, targetWid: FakeWorld.HostWid, hp: 100);
        for (var i = 0; i < 4; i++)
            Tick();

        Assert.Contains(_actions.Calls, c => c.StartsWith("select") || c.StartsWith("attack"));
        Assert.DoesNotContain(_actions.Calls, c => c.StartsWith("move (100"));
    }

    [Fact]
    public void InAirWaitsHoveringAtPointHeight()
    {
        // Копали внизу, а ждём у самой точки — на её высоте
        _settings.Route.Points = [RoutePoint.At("Руда", new Position(0, 30, 0), flying: true), RoutePoint.At("Дальше", new Position(100, 30, 0), flying: true)];
        _world.HasFlyer = true;
        _world.Flying = true;
        _world.Position = new Position(0, 30, 0);
        OreGone(TimeSpan.FromMinutes(10.1));

        Tick(0);
        Tick(0);
        Assert.True(Waiting);
        Assert.DoesNotContain(_actions.Calls, c => c.StartsWith("fly"));

        _world.Position = new Position(3, 10, 0);
        Tick();
        Assert.Equal("fly (0,0; 0,0; h 30,0)", _actions.Calls.Last());
    }

    [Fact]
    public void WholePointInSightButResourceDue_FliesToPointToWait()
    {
        // Весь круг точки на виду, нужного нет — обычно сразу к следующей; руда вот-вот появится — летим на точку ждать
        _planner = new Notes.Core.Navigation.PathPlanner((_, _, _, _) => new OpenSpace());
        _planner.SpaceAround(new Position(0, 0, 0), new Position(100, 0, 0));
        _settings.Route.Points = [RoutePoint.At("Руда", new Position(30, 0, 0), radius: 20), RoutePoint.At("Дальше", new Position(-60, 0, 0), radius: 20)];
        OreGone(TimeSpan.FromMinutes(10.1), x: 32);

        for (var i = 0; i < 10; i++)
            Tick();

        Assert.DoesNotContain(_log, e => e.Message.Contains("вся видна"));
        Assert.Contains(_log, e => e.Message.StartsWith("Точка 1: Железная руда выкопали мы 10 мин ") && e.Message.Contains("жду появления"));
        Assert.Contains(_actions.MovePoints, p => p.X > 0);
    }
}
