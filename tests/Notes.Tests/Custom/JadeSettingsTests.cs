using System;
using Notes.Core.Actions;
using Notes.Core.Brain;
using Notes.Core.Custom.Jade;
using Notes.Core.Logging;
using Notes.Core.Profiles;
using Notes.Core.Settings;
using Notes.Tests.Fakes;
using Xunit;

namespace Notes.Tests.Custom;

public class JadeSettingsTests
{
    [Fact]
    public void OnlyDebugStageMaskRemains()
    {
        var jade = new BotSettings().Jade;

        Assert.Equal(unchecked((int)0xFFFFFFFF), jade.StageMask);
    }

    [Fact]
    public void SettingsAreSavedAndLoaded()
    {
        var settings = new BotSettings { Mode = BotMode.GatherResources };
        settings.Jade.StageMask = 7;

        var json = SettingsJson.Serialize(settings);
        var copy = SettingsJson.Parse(json);

        Assert.Contains("\"jade\"", json);
        Assert.Equal(BotMode.GatherResources, copy.Mode);
        Assert.Equal(7, copy.Jade.StageMask);
    }

    [Fact]
    public void OldJadeFieldsAreIgnored()
    {
        var copy = SettingsJson.Parse(
            "{\"mode\":\"Jade\",\"jade\":{\"buyFromCats\":false,\"green\":false,\"claimReward\":false," +
            "\"maxPrice3\":1,\"refreshMarketMinutes\":1}}");

        // «Автояшма» запускается только с вкладки «Квесты» и в списке режимов её нет: старый режим — «Бить мобов»
        Assert.Equal(BotMode.FarmMobs, copy.Mode);
        Assert.Equal(unchecked((int)0xFFFFFFFF), copy.Jade.StageMask);
    }

    [Fact]
    public void ModeHasTitleAndBrain()
    {
        Assert.Equal("Автояшма", BotModes.Title(BotMode.Jade));

        var brain = BotModes.Create(BotMode.Jade, new ActionRunner(new GameControl(new FakeActions()), NullLogger.Instance),
            new ClassSkills(), new BotSettings(), NullLogger.Instance);

        Assert.IsType<BotBrain>(brain);
    }

    [Fact]
    public void WithoutRuntimeStopsOnFirstTick()
    {
        var context = new BrainContext(new ActionRunner(new GameControl(new FakeActions()), NullLogger.Instance),
            new ClassSkills(), NullLogger.Instance, new Random(1))
        {
            Settings = new BotSettings(),
            World = new FakeWorld().Snapshot(),
        };
        var jade = new JadeBehavior(new JadeSettings());

        Assert.True(jade.Tick(context));
        Assert.Contains("нет подключения", context.StopReason);
        Assert.Equal("ожидание", jade.Status);
    }
}
