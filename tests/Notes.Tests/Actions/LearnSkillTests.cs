using Notes.Core.Actions;
using Notes.Core.World;
using Notes.Tests.Fakes;
using Xunit;

namespace Notes.Tests.Actions;

/// <summary>Выучить скилл: когда обучение считается сделанным — и для активных, и для пассивных скиллов.</summary>
public class LearnSkillTests
{
    private readonly FakeWorld _world = new();

    private static SkillInfo Skill(int id, int level, bool passive = false)
        => new(id, level, 0, 0, 0, null) { Passive = passive };

    [Fact]
    public void Active_skill_appeared()
    {
        var learn = new LearnSkillAction(195);
        var start = _world.Snapshot();
        Assert.Equal(VerdictKind.Pending, learn.Check(start, _world.Snapshot()).Kind);

        _world.Skills.Add(Skill(195, 1));
        var verdict = learn.Check(start, _world.Snapshot());

        Assert.Equal(VerdictKind.Confirmed, verdict.Kind);
        Assert.Equal("уровень 0 → 1", verdict.Details);
    }

    [Fact]
    public void Passive_skill_appeared()
    {
        // 109 «Сила зверя» у оборотня — пассивный: в списке активных его нет никогда
        var learn = new LearnSkillAction(109);
        var start = _world.Snapshot();

        _world.PassiveSkills.Add(Skill(109, 1, passive: true));

        Assert.Equal(VerdictKind.Confirmed, learn.Check(start, _world.Snapshot()).Kind);
    }

    [Fact]
    public void Passive_skill_level_grew()
    {
        _world.PassiveSkills.Add(Skill(109, 1, passive: true));
        var learn = new LearnSkillAction(109);
        var start = _world.Snapshot();
        Assert.Equal(VerdictKind.Pending, learn.Check(start, _world.Snapshot()).Kind);

        _world.PassiveSkills[0] = Skill(109, 2, passive: true);
        var verdict = learn.Check(start, _world.Snapshot());

        Assert.Equal(VerdictKind.Confirmed, verdict.Kind);
        Assert.Equal("уровень 1 → 2", verdict.Details);
    }
}
