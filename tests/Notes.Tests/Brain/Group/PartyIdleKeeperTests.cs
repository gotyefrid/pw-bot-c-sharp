using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Notes.Core.Actions;
using Notes.Core.Brain.Follow;
using Notes.Core.Brain.Group;
using Notes.Core.Logging;
using Notes.Core.Profiles;
using Notes.Core.Session;
using Notes.Core.Settings;
using Notes.Tests.Fakes;
using Xunit;

namespace Notes.Tests.Brain.Group;

/// <summary>Сторож пати вкладки при стоящем боте: группа собирается без «Старт», команды уходят по одной, в фоне.</summary>
public class PartyIdleKeeperTests
{
    private readonly FakeWorld _me = new() { Name = "Альфа", Wid = 0x100 };
    private readonly FakeWorld _mate = new() { Name = "Бета", Wid = 0x200 };
    private readonly LeaderBoard _leaders = new();
    private readonly GroupBoard _groups = new();
    private readonly List<string> _sent = [];
    private readonly ManualResetEventSlim _release = new(true);
    private readonly PartyIdleKeeper _keeper;

    public PartyIdleKeeperTests()
    {
        // Команда уходит через пул потоков; в полном прогоне его занимают другие тесты, а пул добавляет потоки медленно
        TestThreads.Enough();
        _groups.SetGroups([new GroupInfo { Id = 1, Server = "s", Members = ["Альфа", "Бета"] }]);
        _groups.Report("Альфа", true);
        _groups.Report("Бета", true);
        _keeper = new PartyIdleKeeper(_leaders, _groups, NullLogger.Instance, Capabilities.All, action =>
        {
            lock (_sent)
                _sent.Add(action.Name);
            _release.Wait(TimeSpan.FromSeconds(5));
            return new AgentResult(true, "ок");
        });
    }

    private void Tick()
    {
        _mate.Wait(0.25);
        _leaders.Publish(_mate.Snapshot());
        _keeper.Tick(_me.Wait(0.25).Snapshot());
    }

    private void WaitSent(int count)
    {
        for (var i = 0; i < 1000; i++)
        {
            lock (_sent)
                if (_sent.Count >= count)
                    return;
            Thread.Sleep(10);
        }
    }

    private void WaitFree()
    {
        for (var i = 0; i < 1000 && _keeper.Busy; i++)
            Thread.Sleep(10);
    }

    [Fact]
    public void Gathers_the_party_without_a_running_bot_loot_first_then_the_invitation()
    {
        Tick();
        WaitSent(1);
        WaitFree();
        Tick();
        WaitSent(2);
        WaitFree();

        lock (_sent)
            Assert.Equal(["раздел лута пати: свободный", "пригласить в пати Бета"], _sent);
        Assert.NotNull(_groups.InvitedAt("Альфа", "Бета"));
        Assert.Contains("Бета", _groups.StatusOf("Альфа")!.Line);
    }

    [Fact]
    public void Sends_one_command_at_a_time_while_the_game_has_not_answered()
    {
        _release.Reset();

        for (var i = 0; i < 6; i++)
            Tick();
        // Команда уходит в фоне: дождаться, что она дошла до «игры», и убедиться, что вторая не пошла
        WaitSent(1);
        Thread.Sleep(100);

        lock (_sent)
            Assert.Single(_sent);
        Assert.True(_keeper.Busy);
        _release.Set();
        WaitFree();
        Tick();
        WaitSent(2);
        WaitFree();
        lock (_sent)
            Assert.Equal(2, _sent.Count);
    }

    [Fact]
    public void Silent_for_a_character_outside_of_any_group_and_executes_the_leave_order()
    {
        _groups.SetGroups([]);
        Tick();
        Tick();
        WaitFree();
        lock (_sent)
            Assert.Empty(_sent);

        _me.Party = new Notes.Core.World.PartyInfo(0x200, [new Notes.Core.World.PartyMember(0x200, "Бета", 1, 1, 1, 1, 1, null), new Notes.Core.World.PartyMember(0x100, "Альфа", 1, 1, 1, 1, 1, null)]);
        _groups.OrderLeave("Альфа", DateTime.UtcNow);
        _keeper.Tick(_me.Wait(0.25).Snapshot() with { Time = DateTime.UtcNow });
        WaitSent(1);
        WaitFree();

        lock (_sent)
            Assert.Equal(["выйти из пати"], _sent);
        Assert.False(_groups.HasLeaveOrder("Альфа", DateTime.UtcNow));
    }
}
