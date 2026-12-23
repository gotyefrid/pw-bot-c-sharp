using System;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.Brain;
using Notes.Core.Logging;
using Notes.Core.Profiles;
using Notes.Core.Settings;
using Notes.Core.World;
using Notes.Tests.Fakes;
using Xunit;

namespace Notes.Tests.Brain;

public class BotModesTests
{
    private readonly FakeActions _actions = new();

    private IBotRunner Create(BotMode mode)
        => BotModes.Create(mode, new ActionRunner(new GameControl(_actions), NullLogger.Instance), new ClassSkills(), new BotSettings(), NullLogger.Instance);

    [Fact]
    public void FarmModeIsTheBrain()
    {
        Assert.IsType<BotBrain>(Create(BotMode.FarmMobs));
        Assert.IsType<BotBrain>(Create(BotMode.GatherResources));
    }

    [Fact]
    public void OnlyGatheringReportsRouteProgress()
    {
        // Окно подсвечивает текущую точку маршрута, спрашивая возможность, а не класс режима
        Assert.Equal(0, Create(BotMode.GatherResources).Part<IRouteProgress>()?.Index);
        Assert.Null(Create(BotMode.FarmMobs).Part<IRouteProgress>());
        Assert.Null(Create(BotMode.Clicker).Part<IRouteProgress>());
    }

    // Точка старта и центр фарма — только у «Бить мобов»: в остальных режимах спросить её не у кого
    // Ремонт и банк — в фарме и в заданиях (там ремонт только из сумки); в «Следовать» и кликере нет. Продажа и «надеть лучшее» — только
    // в фарме мобов и заданиях; там же покупка банок и очки по сценарию
    [Fact]
    public void QuestsRepairAndStash()
    {
        foreach (var mode in new[] { BotMode.LevelUp, BotMode.FarmMobs })
        {
            Assert.NotNull(Create(mode).Part<RepairBehavior>());
            Assert.NotNull(Create(mode).Part<StashBehavior>());
            Assert.NotNull(Create(mode).Part<SellBehavior>());
            Assert.NotNull(Create(mode).Part<WearBestBehavior>());
            Assert.NotNull(Create(mode).Part<PotionStockBehavior>());
            Assert.NotNull(Create(mode).Part<DevelopBehavior>());
        }
        foreach (var mode in new[] { BotMode.Follow, BotMode.Clicker, BotMode.GatherResources })
        {
            Assert.Null(Create(mode).Part<SellBehavior>());
            Assert.Null(Create(mode).Part<WearBestBehavior>());
            Assert.Null(Create(mode).Part<PotionStockBehavior>());
            Assert.Null(Create(mode).Part<DevelopBehavior>());
        }
        foreach (var mode in new[] { BotMode.Follow, BotMode.Clicker })
            Assert.Null(Create(mode).Part<StashBehavior>());
    }

    // Бафы — везде, кроме кликера, и сразу после лечения: оно важнее
    [Fact]
    public void BuffsInAllModesButClicker()
    {
        foreach (var mode in new[] { BotMode.LevelUp, BotMode.FarmMobs, BotMode.GatherResources, BotMode.Follow })
            Assert.NotNull(Create(mode).Part<IBuffKeeper>());
        Assert.Null(Create(BotMode.Clicker).Part<IBuffKeeper>());
    }

    [Fact]
    public void OnlyQuestsHealTheParty()
    {
        Assert.NotNull(Create(BotMode.LevelUp).Part<PartyHealBehavior>());
        foreach (var mode in new[] { BotMode.FarmMobs, BotMode.GatherResources, BotMode.Follow, BotMode.Clicker })
            Assert.Null(Create(mode).Part<PartyHealBehavior>());
    }

    [Fact]
    public void OnlyFarmMobsHasFarmHome()
    {
        Assert.NotNull(Create(BotMode.FarmMobs).Part<FarmHome>());
        foreach (var mode in new[] { BotMode.LevelUp, BotMode.GatherResources, BotMode.Follow, BotMode.Clicker })
            Assert.Null(Create(mode).Part<FarmHome>());
    }

    private sealed class Owner : IBehavior
    {
        public string Name => "тест";
        public string? Status => null;
        public bool Tick(BrainContext c) => false;
        public void OnOutcome(BrainContext c, ActionOutcome outcome) { }
        public void Reset() { }
    }

    // «Стоп»: доска заявок пустеет в любом режиме — чужая заявка в новый запуск не переходит
    [Fact]
    public void StopClearsFightOrdersInEveryMode()
    {
        foreach (var mode in new[] { BotMode.FarmMobs, BotMode.LevelUp, BotMode.GatherResources, BotMode.Follow, BotMode.Clicker })
        {
            var brain = (BotBrain)Create(mode);
            brain.Fight.Orders.Ask(new FightOrder(new Owner(), 0x80000001, FightRank.Own));

            brain.Reset();

            Assert.False(brain.Fight.Orders.Any, mode.ToString());
        }
    }

    // «Бить мобов» и «Кликер» просителей не имеют: доска пуста весь прогон (фарм ищет мобов сам, по радиусу)
    [Theory]
    [InlineData(BotMode.FarmMobs)]
    [InlineData(BotMode.Clicker)]
    public void ModesWithoutAskersKeepFightOrdersEmpty(BotMode mode)
    {
        var world = new FakeWorld();
        world.AddMob(0x80000001, "Волк", 6);
        world.AddMob(0x80000002, "Кабан", 9, targetWid: FakeWorld.HostWid);
        var settings = new BotSettings { Mode = mode };
        settings.Pet.Enabled = false;
        var brain = (BotBrain)BotModes.Create(mode, new ActionRunner(new GameControl(_actions, driver: new FakeDriver(_actions, world)), NullLogger.Instance),
            new ClassSkills(), settings, NullLogger.Instance, random: new Random(1), land: FakeLand.Flat());

        for (var i = 0; i < 80; i++)
        {
            if (i == 20)
                world.Npcs.RemoveAll(n => n.Wid == 0x80000002);
            brain.Tick(world.Wait(0.25).Snapshot());
            Assert.False(brain.Fight.Orders.Any);
        }

        if (mode == BotMode.FarmMobs)
            Assert.Contains(_actions.Calls, c => c.StartsWith("select"));
    }

    [Fact]
    public void ClickerIsTheBrainToo() => Assert.IsType<BotBrain>(Create(BotMode.Clicker));

    [Fact]
    public void ModeIsSavedPerCharacterSettings()
    {
        var settings = SettingsJson.Parse("""{ "mode": "Clicker" }""");

        Assert.Equal(BotMode.Clicker, settings.Mode);
        Assert.Contains("\"mode\": \"Clicker\"", SettingsJson.Serialize(settings));
        Assert.Equal(BotMode.FarmMobs, new BotSettings().Mode);
    }

    [Fact]
    public void EveryModeHasTitle()
    {
        Assert.Equal(["Бить мобов", "Собирать ресурсы", "Следовать", "Кликер"],
            new[] { BotMode.FarmMobs, BotMode.GatherResources, BotMode.Follow, BotMode.Clicker }.Select(BotModes.Title));
    }
}
