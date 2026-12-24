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

    // На 1.3.6 скиллы учат только у NPC: просьба уходит, лишь пока разговор — с учителем этого скилла
    [Theory]
    [InlineData(null, true)]
    [InlineData(0u, false)]
    [InlineData(1u, false)]
    [InlineData(2u, true)]
    [InlineData(3u, false)]
    public void Only_the_teacher_in_talk_is_asked(uint? talkNpc, bool asks)
    {
        _world.Npcs.Add(new NpcInfo(0, 1, NpcKind.Npc, NpcState.Standing, 0, default, "Торговец", 0));
        _world.Npcs.Add(new NpcInfo(0, 2, NpcKind.Npc, NpcState.Standing, 0, default, "Учитель", 0) { Teaches = [329, 330] });
        _world.Npcs.Add(new NpcInfo(0, 3, NpcKind.Npc, NpcState.Standing, 0, default, "Другой учитель", 0) { Teaches = [1] });
        _world.TalkNpc = talkNpc;
        // Окно открыто и у торговца: одного окна мало
        _world.NpcDialogOpen = true;

        foreach (GameAction learn in new GameAction[] { new LearnSkillAction(330), new NpcLearnSkillAction(330) })
        {
            var why = learn.Precondition(_world.Snapshot());
            if (asks)
                Assert.Null(why);
            else
                Assert.Contains("только у учителя", why);
        }
    }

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
