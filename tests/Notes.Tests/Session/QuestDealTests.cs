using System;
using System.Collections.Generic;
using Notes.Core.Actions;
using Notes.Core.Session;
using Notes.Core.World;
using Notes.Tests.Fakes;
using Xunit;

namespace Notes.Tests.Session;

/// <summary>Разговор с NPC и задания (как у агента): «✓» только по снимку — на подставном мире.</summary>
public class QuestDealTests
{
    private const uint ElderWid = 0x80100001;

    private readonly FakeWorld _world = new() { NpcDialogOpen = false, Quests = [] };
    private readonly List<string> _acted = [];
    private int _pauses;

    /// <summary>Что «игра» делает в ответ на действие; по умолчанию — ничего.</summary>
    private Action<GameAction> _game = _ => { };

    /// <summary>Что меняется в мире, пока ждём (номер паузы с 1).</summary>
    private Action<int> _meanwhile = _ => { };

    private AgentResult Act(GameAction action)
    {
        _acted.Add(action.Name);
        _game(action);
        return new AgentResult(true, action.Name + ": ✓");
    }

    private QuestDeal Deal() => new(Act, _world.Snapshot, _ =>
    {
        _world.Wait(QuestDeal.Poll.TotalSeconds);
        _meanwhile(++_pauses);
    });

    private NpcInfo Elder()
    {
        var npc = new NpcInfo(1, ElderWid, NpcKind.Npc, NpcState.Standing, 0, new Position(3, 0, 0), "Старейшина", 0) { Tid = 3518 };
        _world.Npcs.Add(npc);
        return _world.Snapshot().Npcs[0];
    }

    [Fact]
    public void Talk_confirmed_only_when_window_opens()
    {
        var elder = Elder();
        // Игра подводит перса: окно открывается не сразу
        _meanwhile = n => _world.NpcDialogOpen = n >= 3 ? true : _world.NpcDialogOpen;

        var result = Deal().Talk(elder);

        Assert.True(result.Ok, result.Text);
        Assert.Equal(["подойти и заговорить"], _acted);
        Assert.Equal(3, _pauses);
    }

    [Fact]
    public void Talk_without_window_is_failure()
    {
        var result = Deal().Talk(Elder());

        Assert.False(result.Ok);
        Assert.Contains("не открылось", result.Text);
    }

    [Fact]
    public void Talk_closes_other_window_first()
    {
        _world.NpcDialogOpen = true;
        _game = a => _world.NpcDialogOpen = a is NpcDialogCloseAction ? false : a is TalkToAction ? true : _world.NpcDialogOpen;

        var result = Deal().Talk(Elder());

        Assert.True(result.Ok, result.Text);
        Assert.Equal(["закрыть окно NPC", "подойти и заговорить"], _acted);
    }

    [Fact]
    public void Talk_where_window_is_not_read_does_not_say_done()
    {
        _world.NpcDialogOpen = null;

        var result = Deal().Talk(Elder());

        Assert.False(result.Ok);
        Assert.Empty(_acted);
    }
}
