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

/// <summary>Скиллы пета по строкам: бафф, когда бьют пета, атака на моба, скилла нет у пета, повтор не раньше подтверждения.</summary>
public class PetSkillBehaviorTests
{
    private const int IceBolt = 749, Taunt = 753, ToughHide = 759;

    private readonly FakeWorld _world = new() { Hp = 500, MaxHp = 500 };
    private readonly FakeActions _actions = new();
    private readonly BotSettings _settings = new();
    private IBotRunner? _brain;

    private IBotRunner Brain => _brain ??= BotModes.Create(BotMode.FarmMobs,
        new ActionRunner(new GameControl(_actions), NullLogger.Instance), new ClassSkills { DefaultAttack = 299 }, _settings,
        NullLogger.Instance, random: new Random(1));

    public PetSkillBehaviorTests()
    {
        _settings.Target.KillMobs = false;
        _settings.Target.NoStartTrip = true;
        _settings.Potions.UseHp = false;
        _settings.Potions.UseMp = false;
        _settings.Pet.Feed = false;
        _settings.Pet.UseSkills = true;
        _world.SetPet(1);
        SetPetSkills(Skill(IceBolt, SkillKind.Attack), Skill(Taunt, SkillKind.Curse), Skill(ToughHide, SkillKind.PetBless));
    }

    private static SkillInfo Skill(int id, SkillKind kind, int cooldownMs = 0)
        => new(id, 1, cooldownMs, 8000, 0, $"с{id}") { Kind = kind };

    private void SetPetSkills(params SkillInfo[] skills)
    {
        var pet = _world.Pet!;
        _world.Pet = pet with { Cages = [pet.Cages[0] with { Skills = skills }] };
    }

    private static ComboRow Row(int skill, params ComboCondition[] conditions)
        => new() { SkillId = skill, SkillName = $"с{skill}", Conditions = conditions.ToList() };

    private static ComboCondition Num(ComboCheck check, bool below, int value) => new() { Check = check, Below = below, Value = value };

    private string[] PetSkillCalls() => _actions.Calls.Where(c => c.StartsWith("pet-skill")).ToArray();

    private void Tick(double seconds = 0.25) => Brain.Tick(_world.Wait(seconds).Snapshot());

    [Fact]
    public void BuffWhenMoreThanTwoMobsHitPet()
    {
        // «Прочная шкура», когда пета бьют больше двух мобов: бафф — на самого пета
        _settings.Pet.Skills = [Row(ToughHide, Num(ComboCheck.PetAttackers, below: false, 2))];
        _world.AddMob(0x80000001, "Волк", 10, targetWid: FakeWorld.PetWid);
        _world.AddMob(0x80000002, "Волк", 11, targetWid: FakeWorld.PetWid);
        Tick();
        Assert.Empty(PetSkillCalls());

        _world.AddMob(0x80000003, "Волк", 12, targetWid: FakeWorld.PetWid);
        Tick();

        Assert.Equal([$"pet-skill {ToughHide} {FakeWorld.PetWid:X}"], PetSkillCalls());
    }

    [Fact]
    public void AttackAndCurseGoToMob()
    {
        // Моб для условий и цели — кто бьёт пета (бот не в бою)
        _settings.Pet.Skills = [Row(IceBolt, Num(ComboCheck.MobHp, below: true, 60)), Row(Taunt)];
        var mob = _world.AddMob(0x80000001, "Волк", 10, targetWid: FakeWorld.PetWid, hp: 50, maxHp: 100);

        Tick();

        Assert.Equal([$"pet-skill {IceBolt} {mob.Wid:X}"], PetSkillCalls());
    }

    [Fact]
    public void SkillMissingOnPetIsSkipped()
    {
        // Строки годятся для разных петов: скилла нет у призванного — следующая строка
        _settings.Pet.Skills = [Row(687), Row(ToughHide)];

        Tick();

        Assert.Equal([$"pet-skill {ToughHide} {FakeWorld.PetWid:X}"], PetSkillCalls());
    }

    [Fact]
    public void AttackSkillWaitsForMob()
    {
        // Атаку жать не на кого — не жмём; бафф на пета — можно и без моба
        _settings.Pet.Skills = [Row(IceBolt)];
        Tick();
        Assert.Empty(PetSkillCalls());

        _world.AddMob(0x80000001, "Волк", 10, targetWid: FakeWorld.HostWid);
        Tick();
        Assert.Equal([$"pet-skill {IceBolt} 80000001"], PetSkillCalls());
    }

    [Fact]
    public void MobConditionWithoutMobIsNotMet()
    {
        _settings.Pet.Skills = [Row(ToughHide, Num(ComboCheck.MobHp, below: true, 50))];

        Tick();

        Assert.Empty(PetSkillCalls());
    }

    [Fact]
    public void PetHpCondition()
    {
        _settings.Pet.Skills = [Row(ToughHide, Num(ComboCheck.PetHp, below: true, 50))];
        Tick();
        Assert.Empty(PetSkillCalls());

        var pet = _world.Pet!;
        _world.Pet = pet with { Cages = [pet.Cages[0] with { HpRatio = 0.4f }] };
        _settings.Pet.HealPercent = 0;
        Tick();

        Assert.Single(PetSkillCalls());
    }

    [Fact]
    public void NotPressedAgainUntilConfirmed()
    {
        // Ждёт подтверждения (перезарядки) — тот же скилл снова не шлём; ушёл на перезарядку и откатился — снова можно
        _settings.Pet.Skills = [Row(ToughHide)];
        Tick();
        Tick();
        Assert.Single(PetSkillCalls());

        SetPetSkills(Skill(ToughHide, SkillKind.PetBless, cooldownMs: 5000));
        Tick();
        Tick();
        Assert.Single(PetSkillCalls());

        SetPetSkills(Skill(ToughHide, SkillKind.PetBless));
        Tick();
        Assert.Equal(2, PetSkillCalls().Length);
    }

    [Fact]
    public void WithoutConfirmPressedAgainNextTurn()
    {
        // «Ждать подтверждения» выключено: приказ ушёл — не ждём перезарядки, на следующем ходу (после ограничителя игры) снова
        var row = Row(ToughHide);
        row.WaitConfirm = false;
        _settings.Pet.Skills = [row];
        Tick();
        Tick(0.5);

        Assert.Equal(2, PetSkillCalls().Length);
    }

    [Fact]
    public void OffWithoutSwitch()
    {
        _settings.Pet.UseSkills = false;
        _settings.Pet.Skills = [Row(ToughHide)];

        Tick();

        Assert.Empty(PetSkillCalls());
    }
}
