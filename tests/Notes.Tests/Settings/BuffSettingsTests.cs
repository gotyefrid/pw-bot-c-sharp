using Newtonsoft.Json;
using Notes.Core.Settings;
using Xunit;

namespace Notes.Tests.Settings;

public class BuffSettingsTests
{
    [Fact]
    public void OldSettings_BuffsAreOffAndEmpty()
    {
        var s = JsonConvert.DeserializeObject<BotSettings>("{}")!.Clone();
        Assert.False(s.Buffs.Enabled);
        Assert.Empty(s.Buffs.Rows);
        Assert.Equal((20, 25), (s.Buffs.ManaFloor, s.Buffs.PartyRadius));
    }

    [Fact]
    public void Rows_SurviveCopy_RepeatsAndEmptyAreDropped_NumbersAreClamped()
    {
        var s = new BotSettings();
        s.Buffs.Rows =
        [
            new BuffRow { SkillId = 120, SkillName = "Аура", Buff = 65, BuffName = "Аура стали", Where = BuffWhere.Each, Enabled = false },
            new BuffRow(),
            new BuffRow { SkillId = 120, Buff = 1 },
        ];
        (s.Buffs.ManaFloor, s.Buffs.PartyRadius) = (500, 1);
        s.Normalize();
        var copy = s.Clone().Buffs;
        var row = Assert.Single(copy.Rows);
        Assert.Equal((65, "Аура стали", BuffWhere.Each, false), (row.Buff, row.BuffName, row.Where, row.Enabled));
        Assert.Equal((100, 5), (copy.ManaFloor, copy.PartyRadius));
    }
}
