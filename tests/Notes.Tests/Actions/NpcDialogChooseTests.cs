using Notes.Core.Actions;
using Notes.Core.World;
using Notes.Tests.Fakes;
using Xunit;

namespace Notes.Tests.Actions;

/// <summary>Ответ вариантом окна NPC: когда отправляется и когда считается сделанным.</summary>
public class NpcDialogChooseTests
{
    private readonly FakeWorld _world = new() { NpcDialogOpen = true, NpcTalk = new NpcTalk("Поздравляем!", ["Отлично!"]) };
    private readonly FakeActions _calls = new();

    [Fact]
    public void Sends_option_index_from_zero()
    {
        var choose = new NpcDialogChooseAction(0, "Отлично!");

        Assert.Null(choose.Precondition(_world.Snapshot()));
        Assert.True(choose.Send(new GameControl(_calls), _world.Snapshot()).Ok);
        Assert.Equal(["npc-choose 0"], _calls.Calls);
        Assert.Equal("ответ 1 «Отлично!»", choose.Name);
    }

    [Fact]
    public void Refused_when_window_closed_or_no_such_option()
    {
        Assert.Equal("в окне нет варианта 2", new NpcDialogChooseAction(1).Precondition(_world.Snapshot()));

        _world.NpcDialogOpen = false;
        Assert.Equal("окно NPC закрыто", new NpcDialogChooseAction(0).Precondition(_world.Snapshot()));
    }

    [Fact]
    public void Open_window_without_read_content_leaves_bounds_to_game()
    {
        // Содержимое окна на этом сервере не читается — номер проверит сама игра (вне списка она ничего не делает)
        _world.NpcTalk = null;

        Assert.Null(new NpcDialogChooseAction(3).Precondition(_world.Snapshot()));
    }

    [Fact]
    public void Done_when_window_closes()
    {
        var choose = new NpcDialogChooseAction(0);
        var start = _world.Snapshot();
        Assert.Equal(VerdictKind.Pending, choose.Check(start, _world.Snapshot()).Kind);

        _world.NpcDialogOpen = false;
        _world.NpcTalk = null;

        Assert.Equal(VerdictKind.Confirmed, choose.Check(start, _world.Snapshot()).Kind);
    }

    [Fact]
    public void Done_when_window_shows_something_else()
    {
        // После ответа сервер сразу открыл следующее сообщение (или разговор перешёл к другой реплике) — окно не закрывалось
        var choose = new NpcDialogChooseAction(0);
        var start = _world.Snapshot();

        _world.NpcTalk = new NpcTalk("Возьмите награду.", ["Спасибо"]);

        var verdict = choose.Check(start, _world.Snapshot());
        Assert.Equal(VerdictKind.Confirmed, verdict.Kind);
        Assert.Contains("Возьмите награду.", verdict.Details);
    }
}
