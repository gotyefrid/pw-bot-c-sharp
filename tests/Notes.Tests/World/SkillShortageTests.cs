using Notes.Tests.Fakes;
using Xunit;

namespace Notes.Tests.World;

/// <summary>Чего не хватает персу на скилл: ярости или маны. Не знаем стоимость или ярость перса — не мешаем, решит игра.</summary>
public class SkillShortageTests
{
    private readonly FakeWorld _world = new() { Chi = 30, Mp = 40 };

    [Fact]
    public void EnoughOfEverything()
    {
        _world.AddSkill(1, chi: 30, mana: 40);

        Assert.Null(_world.Snapshot().SkillShortage(1));
    }

    [Fact]
    public void ChiIsCheckedFirst()
    {
        _world.AddSkill(1, chi: 100, mana: 400);

        Assert.Equal("мало ярости: 30 из 100", _world.Snapshot().SkillShortage(1));
    }

    [Fact]
    public void ManaWithFraction()
    {
        // Мана скилла дробная: 40,6 — сорока не хватает
        _world.AddSkill(1, mana: 40.6f);

        Assert.Equal("мало маны: 40 из 41", _world.Snapshot().SkillShortage(1));
    }

    [Fact]
    public void UnknownIsNotShortage()
    {
        _world.Chi = null;
        _world.AddSkill(1, chi: 100);
        _world.AddSkill(2);

        var w = _world.Snapshot();
        Assert.Null(w.SkillShortage(1));
        Assert.Null(w.SkillShortage(2));
        Assert.Null(w.SkillShortage(3)); // не изучен — это не про ярость и ману
    }
}
