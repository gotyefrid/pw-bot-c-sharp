using System;
using System.IO;
using Notes.Core.Logging;
using Notes.Core.Settings;
using Xunit;

namespace Notes.Tests.Settings;

/// <summary>Общие настройки и настройки персонажа на диске: смена персонажа, новый — копия общих, что куда сохраняется.</summary>
public class SettingsServiceTests : IDisposable
{
    private const string Server = "pwclassic136";

    private readonly string _folder = Path.Combine(Path.GetTempPath(), "notes-settings-" + Guid.NewGuid().ToString("N"));

    public SettingsServiceTests() => Directory.CreateDirectory(_folder);

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private SettingsService Service() => new(_folder, NullLogger.Instance);

    [Fact]
    public void UntilCharacterIsKnownCurrentAreAppSettings()
    {
        var config = Service();

        Assert.Null(config.Character);
        Assert.Same(config.App, config.Current);
    }

    [Fact]
    public void NewCharacterStartsAsCopyOfAppSettingsAndIsRemembered()
    {
        var config = Service();
        config.App.Target.FarmRadius = 77;

        Assert.True(config.SwitchTo(Server, "Ромашка"));

        Assert.Equal("Ромашка", config.Character);
        Assert.NotSame(config.App, config.Current);
        Assert.Equal(77, config.Current.Target.FarmRadius);
        Assert.Equal("Ромашка", Service().App.Connection.LastCharacter);
    }

    [Fact]
    public void NewCharacterAttacksWithNormalAttack()
    {
        var config = Service();
        config.App.Combat.UseSkill = false;
        config.App.Combat.UseCombo = true;
        config.App.Combat.AttackSkillId = 299;
        config.App.Combat.UseSword = true;

        config.SwitchTo(Server, "Ромашка");

        Assert.True(config.Current.Combat.UseSkill);
        Assert.False(config.Current.Combat.UseCombo);
        Assert.Equal(CombatSettings.NormalAttack, config.Current.Combat.AttackSkillId);
        Assert.False(config.Current.Combat.UseSword);
    }

    [Fact]
    public void OldCharacterKeepsItsAttackSkill()
    {
        var config = Service();
        config.SwitchTo(Server, "Ромашка");
        config.Current.Combat.AttackSkillId = 299;
        config.SaveCurrent();

        var again = Service();
        again.SwitchTo(Server, "Ромашка");

        Assert.Equal(299, again.Current.Combat.AttackSkillId);
    }

    [Fact]
    public void SameCharacterAgainChangesNothing()
    {
        var config = Service();
        config.SwitchTo(Server, "Ромашка");
        var current = config.Current;

        Assert.False(config.SwitchTo(Server, "Ромашка"));
        Assert.Same(current, config.Current);
    }

    [Fact]
    public void CharacterSettingsGoToTheirOwnFile()
    {
        var config = Service();
        config.SwitchTo(Server, "Ромашка");
        config.Current.Target.FarmRadius = 33;
        config.SaveCurrent();

        var again = Service();
        again.SwitchTo(Server, "Ромашка");

        Assert.Equal(33, again.Current.Target.FarmRadius);
        Assert.NotEqual(33, again.App.Target.FarmRadius);
    }

    [Fact]
    public void BeforeCharacterIsKnownSaveGoesToAppSettings()
    {
        var config = Service();
        config.Current.Target.FarmRadius = 44;

        config.SaveCurrent();

        Assert.Equal(44, Service().App.Target.FarmRadius);
    }

    [Fact]
    public void GroupOfReadsGroupFromCharacterFileWithoutSwitching()
    {
        var first = new SettingsService(new AppSettings(_folder), NullLogger.Instance);
        first.SwitchTo(Server, "Ромашка");
        first.Current.Group.Name = "Звезда";
        first.SaveCurrent();

        var other = new SettingsService(new AppSettings(_folder), NullLogger.Instance);

        Assert.Equal("Звезда", other.GroupOf(Server, "Ромашка"));
        Assert.Equal("", other.GroupOf(Server, "Нет такого"));
        Assert.Null(other.Character);
    }

    [Fact]
    public void TabsShareAppSettingsButNotCharacters()
    {
        var app = new AppSettings(_folder);
        var first = new SettingsService(app, NullLogger.Instance, owner: "первая");
        var second = new SettingsService(app, NullLogger.Instance, owner: "вторая");
        var savedBy = new System.Collections.Generic.List<object?>();
        app.Saved += by => savedBy.Add(by);

        first.App.ChatNotify.Token = "123:abc";
        first.SaveApp();
        first.SwitchTo(Server, "Ромашка");
        second.SwitchTo(Server, "Ёжик");

        Assert.Equal("123:abc", second.App.ChatNotify.Token);
        Assert.NotSame(first.Current, second.Current);
        Assert.Equal("первая", savedBy[0]);
        Assert.Equal("123:abc", new AppSettings(_folder).Value.ChatNotify.Token);
    }

    [Fact]
    public void SameNickOnOtherServerSwitchesSettings()
    {
        var config = Service();
        config.SwitchTo(Server, "Ромашка");
        config.Current.Target.FarmRadius = 33;
        config.SaveCurrent();

        Assert.True(config.SwitchTo("comeback146", "Ромашка"));

        Assert.Equal("comeback146", config.Server);
        Assert.NotEqual(33, config.Current.Target.FarmRadius);
    }
}
