using System.Collections.Generic;
using Notes.Core.Brain;
using Notes.Core.Profiles;
using Notes.Core.Settings;
using Notes.Core.World;
using Notes.Tests.Fakes;
using Xunit;

namespace Notes.Tests.Brain;

/// <summary>Решение лекаря пати (этап 4в, 4г): кого лечить и чем, когда подойти, кого воскрешать — по своему снимку.</summary>
public class PartyHealTests
{
    private const int Fast = 115, Slow = 113, Prayer = 18;

    private static readonly ClassSkills Skills = new()
    {
        Heal = [new HealDefault { Skill = Fast, Below = 50 }, new HealDefault { Skill = Slow, Below = 70 }],
        Revive = [Prayer],
    };

    private readonly FakeWorld _world = new() { Name = "Жрец", Wid = 0x100, Position = new Position(0, 0, 0), Hp = 500, MaxHp = 500 };
    private readonly PartyHealSettings _settings = new();
    private readonly Dictionary<string, string> _promises = [];
    private readonly List<PartyMember> _mates = [];

    public PartyHealTests()
    {
        Learn(Fast, 20);
        Learn(Slow, 20);
    }

    private void Learn(int id, float range, int cooldownMs = 0, float? mana = null)
    {
        var skill = _world.AddSkill(id, cooldownMs, mana: mana);
        _world.Skills[_world.Skills.Count - 1] = skill with { Range = range };
    }

    private void Mate(string nick, uint wid, int hp, float x, int maxHp = 1000)
    {
        _mates.Add(new PartyMember(wid, nick, 10, hp, maxHp, 100, 100, new Position(x, 0, 0)));
        _world.Party = new PartyInfo(_world.Wid, [new PartyMember(_world.Wid, "", 10, 0, 0, 0, 0, null), .. _mates]);
    }

    private readonly HashSet<(int, uint)> _failed = [];
    private readonly HashSet<string> _away = [];

    private HealPlan Decide(bool attacked = false)
        => PartyHeal.Decide(_world.Snapshot(), _settings, Skills, attacked, nick => _promises.TryGetValue(nick, out var by) ? by : null,
            (skill, wid) => _failed.Contains((skill, wid)), _away.Contains);

    // Скилл по участнику недавно не прошёл — по нему другой строкой; по другому участнику — тем же; воскрешение так же
    [Fact]
    public void FailedSkillOnMate_IsSkipped()
    {
        Mate("Бета", 0x200, 300, 10);
        Mate("Гамма", 0x300, 400, 10);
        _failed.Add((Fast, 0x200));

        var act = Decide().Act!;
        Assert.Equal(("Гамма", Fast), (act.Nick, act.Skill));

        _failed.Add((Fast, 0x300));
        act = Decide().Act!;
        Assert.Equal(("Бета", Slow), (act.Nick, act.Skill));

        _failed.Add((Slow, 0x200));
        _failed.Add((Slow, 0x300));
        Assert.Null(Decide().Act);
    }

    [Fact]
    public void FailedRevive_IsSkipped()
    {
        Learn(Prayer, 25);
        Mate("Гамма", 0x300, 0, 10);
        _failed.Add((Prayer, 0x300));

        Assert.Equal(HealPlan.None, Decide());
    }

    // Участник на другой карте (подземелье): его координаты не наши — ни лечения, ни воскрешения
    [Fact]
    public void MateOnOtherMap_IsNotHealedNorRevived()
    {
        Learn(Prayer, 25);
        Mate("Бета", 0x200, 300, 10);
        Mate("Гамма", 0x300, 0, 10);
        _away.UnionWith(["Бета", "Гамма"]);

        Assert.Equal(HealPlan.None, Decide());
    }

    // Атаку поставили в строку лечения — по своему её не жмём
    [Fact]
    public void AttackSkillInRow_IsNotCast()
    {
        Mate("Бета", 0x200, 300, 10);
        _world.Skills.Clear();
        var bolt = _world.AddSkill(Fast, kind: SkillKind.Attack);
        _world.Skills[0] = bolt with { Range = 20 };

        Assert.Null(Decide().Act);
    }

    [Fact]
    public void BelowThreshold_HealsTheMostWounded_ByFirstMatchingRow()
    {
        Mate("Бета", 0x200, 600, 10);
        Mate("Гамма", 0x300, 300, 12);

        var act = Decide().Act!;

        Assert.Equal((HealKind.Heal, "Гамма", 0x300u, Fast, 30), (act.Kind, act.Nick, act.Wid, act.Skill, act.Percent));
    }

    [Fact]
    public void AboveThresholds_Nothing()
    {
        Mate("Бета", 0x200, 800, 10);

        Assert.Null(Decide().Act);
    }

    [Fact]
    public void RowAboveFirstThreshold_TakesNextRow()
    {
        Mate("Бета", 0x200, 600, 10);

        Assert.Equal(Slow, Decide().Act!.Skill);
    }

    [Theory]
    [InlineData("cooldown")]
    [InlineData("mana")]
    [InlineData("unknown")]
    public void SkillNotUsable_NextRow_NoneLeft_Nothing(string why)
    {
        Mate("Бета", 0x200, 300, 10);
        _world.Skills.RemoveAll(s => s.Id == Fast);
        if (why == "cooldown")
            Learn(Fast, 20, cooldownMs: 3000);
        else if (why == "mana")
            Learn(Fast, 20, mana: 9999);

        Assert.Equal(Slow, Decide().Act!.Skill);

        _world.Skills.RemoveAll(s => s.Id == Slow);
        Assert.Null(Decide().Act);
    }

    [Fact]
    public void BeyondSkillRange_Approach_BeyondReach_Nothing()
    {
        Mate("Бета", 0x200, 300, 30);
        var act = Decide().Act!;
        Assert.Equal((HealKind.ApproachWounded, 20f), (act.Kind, act.Range));

        _mates.Clear();
        Mate("Бета", 0x200, 300, PartyHeal.HealReach + 5);
        Assert.Null(Decide().Act);
    }

    [Fact]
    public void UnknownPlace_IsNotHealed()
    {
        _world.Party = new PartyInfo(_world.Wid, [new PartyMember(0x200, "Бета", 10, 100, 1000, 0, 0, null)]);

        Assert.Null(Decide().Act);
    }

    [Fact]
    public void Self_IsHealedToo()
    {
        _world.Hp = 200;

        var act = Decide().Act!;

        Assert.Equal(("Жрец", HealKind.Heal, Fast), (act.Nick, act.Kind, act.Skill));
    }

    [Fact]
    public void Disabled_Nothing_OwnRowsReplaceDefaults()
    {
        Mate("Бета", 0x200, 300, 10);
        _settings.Enabled = false;
        Assert.Null(Decide().Act);

        _settings.Enabled = true;
        _settings.Rows = [new HealRow { SkillId = Slow, Below = 40 }];
        Assert.Equal(Slow, Decide().Act!.Skill);
        _settings.Rows[0].Enabled = false;
        Assert.Null(Decide().Act);
    }

    // ── Воскрешение (4г) ──

    [Fact]
    public void Dead_CanRevive_PromiseAndCast_FarAway_Approach()
    {
        Learn(Prayer, 25);
        Mate("Гамма", 0x300, 0, 10);
        var plan = Decide();
        Assert.Equal(("Гамма", HealKind.Revive, Prayer, 0x300u), (plan.Corpse, plan.Act!.Kind, plan.Act.Skill, plan.Act.Wid));

        _mates.Clear();
        Mate("Гамма", 0x300, 0, 60);
        plan = Decide();
        Assert.Equal(("Гамма", HealKind.ApproachDead), (plan.Corpse, plan.Act!.Kind));
    }

    [Fact]
    public void Attacked_PromiseKept_NoCast()
    {
        Learn(Prayer, 25);
        Mate("Гамма", 0x300, 0, 10);

        var plan = Decide(attacked: true);

        Assert.Equal("Гамма", plan.Corpse);
        Assert.Null(plan.Act);
    }

    [Fact]
    public void WoundedAlive_BeforeDead()
    {
        Learn(Prayer, 25);
        Mate("Гамма", 0x300, 0, 10);
        Mate("Бета", 0x200, 300, 10);

        var plan = Decide();

        Assert.Equal(("Гамма", HealKind.Heal, "Бета"), (plan.Corpse, plan.Act!.Kind, plan.Act.Nick));
    }

    [Fact]
    public void PromisedByAnother_NotTaken_OwnPromiseKept()
    {
        Learn(Prayer, 25);
        Mate("Гамма", 0x300, 0, 10);
        _promises["Гамма"] = "Дельта";
        Assert.Equal(HealPlan.None, Decide());

        _promises["Гамма"] = "Жрец";
        Assert.Equal("Гамма", Decide().Corpse);
    }

    [Fact]
    public void TooFar_CannotRevive_OrSwitchedOff_Nothing()
    {
        Mate("Гамма", 0x300, 0, 10);
        Assert.Equal(HealPlan.None, Decide());

        Learn(Prayer, 25);
        _settings.Revive = false;
        Assert.Equal(HealPlan.None, Decide());

        _settings.Revive = true;
        _mates.Clear();
        Mate("Гамма", 0x300, 0, Revival.Range + 10);
        Assert.Equal(HealPlan.None, Decide());
    }
}
