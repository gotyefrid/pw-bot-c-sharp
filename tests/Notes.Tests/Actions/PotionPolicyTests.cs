using Notes.Core.Actions;
using Notes.Tests.Fakes;
using Xunit;

namespace Notes.Tests.Actions;

public class PotionPolicyTests
{
    private readonly FakeWorld _world = new();
    private readonly PotionPolicy _policy = new();

    [Fact]
    public void WeakestSuitableByLevel()
    {
        _world.Level = 4;
        _world.AddPotion(1, 8618, 25, hp: 80, level: 5); // не по уровню
        _world.AddPotion(2, 8617, 2, hp: 30);
        _world.AddPotion(3, 8616, 5, hp: 50);
        _world.AddPotion(4, 8647, 1, mp: 40);

        Assert.Equal(8617u, _policy.Choose(_world.Snapshot(), PotionKind.Hp, out _)!.Tid);
        Assert.Equal(8647u, _policy.Choose(_world.Snapshot(), PotionKind.Mp, out _)!.Tid);
    }

    [Fact]
    public void SameKindNotDrunkWhileActive()
    {
        var hp = _world.AddPotion(2, 8617, 2, hp: 30, seconds: 10);
        _world.AddPotion(4, 8647, 1, mp: 40);

        _policy.Drunk(hp, PotionKind.Hp, _world.Time);

        Assert.Null(_policy.Choose(_world.Wait(9).Snapshot(), PotionKind.Hp, out var why));
        Assert.Contains("действует", why);
        Assert.NotNull(_policy.Choose(_world.Snapshot(), PotionKind.Mp, out _));
        Assert.NotNull(_policy.Choose(_world.Wait(1.5).Snapshot(), PotionKind.Hp, out _));
    }

    [Fact]
    public void FoodCooldownDoesNotBlockPotions()
    {
        // Старый бот путал перезарядку корма с перезарядкой банки HP и минуту после кормления не пил банки
        _world.AddPotion(2, 8617, 2, hp: 30);
        _world.PetFoodCooldownMs = 45_000;

        Assert.NotNull(_policy.Choose(_world.Snapshot(), PotionKind.Hp, out _));
    }

    [Fact]
    public void NoPotions()
    {
        Assert.Null(_policy.Choose(_world.Snapshot(), PotionKind.Mp, out var why));
        Assert.Equal("нет банок Mp", why);
    }
}
