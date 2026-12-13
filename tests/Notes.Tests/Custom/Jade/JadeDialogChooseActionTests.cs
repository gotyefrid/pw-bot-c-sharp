using Notes.Core.Actions;
using Notes.Core.Custom.Jade;
using Notes.Core.World;
using Notes.Tests.Fakes;
using Xunit;

namespace Notes.Tests.Custom.Jade;

/// <summary>
/// Клик автояшмы по окну NPC: в профиле pwclassic136 нет npcTalk, поэтому действие
/// подтверждается сразу, а смену окна проверяет оркестратор по отпечатку CDlgNPC.
/// </summary>
public class JadeDialogChooseActionTests
{
    private readonly FakeWorld _world = new()
    {
        NpcDialogOpen = true,
        NpcTalk = null,
    };

    private readonly FakeActions _calls = new();

    [Fact]
    public void SendsOptionIndexAndConfirmsWithoutNpcTalk()
    {
        var choose = new JadeDialogChooseAction(0, "Ценный камень");

        Assert.True(choose.Send(new GameControl(_calls), _world.Snapshot()).Ok);
        Assert.Equal(["npc-choose 0"], _calls.Calls);
        Assert.Equal("ответ 1 «Ценный камень»", choose.Name);

        WorldState start = _world.Snapshot();
        Assert.Equal(VerdictKind.Confirmed, choose.Check(start, start).Kind);
    }

    [Fact]
    public void ConfirmsEvenWhenDialogStaysOpenWithSameOptions()
    {
        // Смену окна сторожит оркестратор; действие не должно ждать NpcTalk.
        var choose = new JadeDialogChooseAction(1, "Хорошо");
        WorldState start = _world.Snapshot();

        Assert.Equal(VerdictKind.Confirmed, choose.Check(start, _world.Snapshot()).Kind);
    }
}
