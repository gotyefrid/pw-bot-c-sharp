using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.Brain;
using Notes.Core.Brain.Follow;
using Notes.Core.Brain.Group;
using Notes.Core.Logging;
using Notes.Core.Profiles;
using Notes.Core.Settings;
using Notes.Core.World;
using Notes.Tests.Fakes;
using Xunit;

namespace Notes.Tests.Brain.Group;

/// <summary>Табло группы и сторож пати в мозге: молчит без группы, хода не занимает, «нет на связи» — статус и один Telegram.</summary>
public class PartyKeeperBehaviorTests
{
    private const string Group = "1";
    private readonly FakeWorld _me = new() { Name = "Альфа", Wid = 0x100, Quests = [], QuestCandidates = [] };
    private readonly FakeWorld _mate = new() { Name = "Бета", Wid = 0x200 };
    private readonly LeaderBoard _leaders = new();
    private readonly GroupBoard _groups = new();
    private readonly FakeActions _actions = new();
    private readonly BotSettings _settings = new() { Mode = BotMode.LevelUp };
    private readonly List<string> _alerts = [];
    private IBotRunner? _brain;

    public PartyKeeperBehaviorTests()
    {
        _settings.Pet.Enabled = false;
        _groups.SetGroups([new GroupInfo { Id = 1, Server = "s", Members = ["Альфа", "Бета"], WaitMinutes = 10 }]);
        _groups.Report("Альфа", true);
        _groups.Report("Бета", true);
    }

    private IBotRunner Brain => _brain ??= BotModes.Create(BotMode.LevelUp,
        new ActionRunner(new GameControl(_actions, driver: new FakeDriver(_actions, _me)), NullLogger.Instance), new ClassSkills(), _settings,
        NullLogger.Instance, random: new Random(1), leaders: _leaders, groups: _groups, alert: _alerts.Add, land: FakeLand.Flat());

    private void Tick(double seconds = 0.25, bool mateOnLink = true)
    {
        _mate.Wait(seconds);
        if (mateOnLink)
            _leaders.Publish(_mate.Snapshot());
        Brain.Tick(_me.Wait(seconds).Snapshot());
    }

    [Fact]
    public void Silent_when_the_nick_is_not_in_any_group()
    {
        _groups.SetGroups([]);

        for (var i = 0; i < 8; i++)
            Tick();

        Assert.DoesNotContain(_actions.Calls, c => c.StartsWith("party"));
        Assert.Null(_groups.StatusOf("Альфа"));
    }

    [Fact]
    public void Gathers_without_taking_the_turn()
    {

        Tick();
        Tick();
        Tick();

        // Сначала свободный лут, потом приглашение; сторож хода не занимал — мозг дошёл до заданий (статус — их, а не «приглашаю»)
        Assert.Equal(["party-loot free", $"party-invite {_mate.Wid:X}"], _actions.Calls.Where(c => c.StartsWith("party")).ToList());
        Assert.Contains("Бета", _groups.StatusOf("Альфа")!.Line);
        Assert.NotNull(_groups.InvitedAt("Альфа", "Бета"));
    }

    [Fact]
    public void Server_without_party_commands_is_told_once_and_stays_silent()
    {
        _actions.Capabilities = Capabilities.All.Without(Capability.Party, "команда «пригласить» не найдена");

        for (var i = 0; i < 6; i++)
            Tick();

        Assert.DoesNotContain(_actions.Calls, c => c.StartsWith("party"));
        var status = _groups.StatusOf("Альфа")!;
        Assert.Contains("не умею", status.Line);
        Assert.Contains("пригласить", status.Warning);
    }

    [Fact]
    public void Missing_mate_gets_timer_status_and_one_telegram_then_reset_on_return()
    {
        _groups.SetGroups([new GroupInfo { Id = 1, Server = "s", Members = ["Альфа", "Бета"], WaitMinutes = 2 }]);
        Tick();

        // Бета пропал (снимок устарел): статус с минутами, через 2 минуты — одно сообщение, не повторяется
        for (var i = 0; i < 4 * 70; i++)
            Tick(mateOnLink: false);
        Assert.Contains("нет на связи: Бета (1 из 2 мин)", _groups.StatusOf("Альфа")!.Line);
        Assert.Empty(_alerts);

        for (var i = 0; i < 4 * 70; i++)
            Tick(mateOnLink: false);
        Assert.Single(_alerts);
        Assert.Contains("Бета не вернулся за 2 мин", _alerts[0]);

        for (var i = 0; i < 4 * 10; i++)
            Tick(mateOnLink: false);
        Assert.Single(_alerts);

        // Вернулся — таймер сброшен, о новом отсутствии сообщат снова
        Tick();
        Assert.Empty(_groups.StatusOf("Альфа")!.Missing);
        for (var i = 0; i < 4 * 130; i++)
            Tick(mateOnLink: false);
        Assert.Equal(2, _alerts.Count);
    }

    [Fact]
    public void Stop_of_the_keeper_clears_its_status()
    {
        Tick();
        Tick();
        Assert.NotNull(_groups.StatusOf("Альфа"));

        Brain.Reset();

        Assert.Null(_groups.StatusOf("Альфа"));
    }

    [Fact]
    public void Board_remembers_invites_and_wids_per_nick_ignoring_case()
    {
        var board = new GroupBoard();
        var at = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
        board.Invited("Альфа", "Бета", at);
        board.Seen("Бета", 0x200);

        Assert.Equal(at, board.InvitedAt("АЛЬФА", "бета"));
        Assert.Null(board.InvitedAt("Бета", "Альфа"));
        Assert.Equal(0x200u, board.WidOf("бета"));
        Assert.Null(board.WidOf("Гамма"));
    }
    [Fact]
    public void Old_group_key_in_settings_file_is_ignored()
    {
        // Раньше группа была настройкой персонажа; теперь её состав — в groups.json, ключ «group» в файле персонажа просто пропускается
        var settings = SettingsJson.Parse("""{ "group": { "name": "Звезда", "waitMinutes": 3 } }""").Normalize();

        Assert.DoesNotContain("Звезда", SettingsJson.Serialize(settings));
    }

    [Fact]
    public void Board_gives_members_in_book_order_with_started_flag_and_group_by_nick()
    {
        var board = new GroupBoard();
        board.SetGroups([
            new GroupInfo { Id = 1, Server = "s", Members = ["Б", "А"], WaitMinutes = 7 },
            new GroupInfo { Id = 2, Server = "s", Members = ["В", "Г"] },
        ]);
        board.Report("А", true);

        Assert.Equal(["Б", "А"], board.Members(" 1 ").Select(t => t.Nick));
        Assert.Equal([false, true], board.Members("1").Select(t => t.Started));
        Assert.Equal(["В", "Г"], board.Members("2").Select(t => t.Nick));
        Assert.Equal("1", board.GroupOf("а"));
        Assert.Equal("", board.GroupOf("Д"));
        Assert.Empty(board.Members(""));
        Assert.Empty(board.Members("5"));
        Assert.Equal(7, board.WaitMinutesOf("1"));
        Assert.Equal(GroupBook.DefaultWait, board.WaitMinutesOf("2"));
    }

    [Fact]
    public void Closed_tab_stays_in_the_group_but_loses_started_flag_and_timers()
    {
        var board = new GroupBoard();
        board.SetGroups([new GroupInfo { Id = 1, Server = "s", Members = ["Альфа", "Бета"] }]);
        board.Report("Альфа", true);
        board.Report("Бета", true);
        board.SetStatus("Альфа", new GroupStatus("1", "пати собрана", null, []));

        board.Report("Альфа", false);
        Assert.Null(board.StatusOf("Альфа"));

        board.Remove("бета");
        Assert.Equal(["Альфа", "Бета"], board.Members("1").Select(t => t.Nick));
        Assert.All(board.Members("1"), t => Assert.False(t.Started));
    }

    [Fact]
    public void Changing_the_book_keeps_invites_and_timers_of_those_who_stay()
    {
        var board = new GroupBoard();
        var at = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
        board.SetGroups([new GroupInfo { Id = 1, Server = "s", Members = ["Альфа", "Бета", "Гамма"] }]);
        board.Report("Альфа", true);
        board.Report("Бета", true);
        board.Invited("Альфа", "Бета", at);
        board.Observe("1", at, _ => false);

        board.SetGroups([new GroupInfo { Id = 1, Server = "s", Members = ["Бета", "Альфа"] }]);

        Assert.Equal(at, board.InvitedAt("Альфа", "Бета"));
        Assert.Equal(2, board.Missing("1", at + TimeSpan.FromMinutes(1)).Count);
        Assert.Equal("", board.GroupOf("Гамма"));
    }

    [Fact]
    public void Leave_order_is_taken_once_and_expires()
    {
        var board = new GroupBoard();
        var at = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
        board.OrderLeave("Бета", at);

        Assert.True(board.HasLeaveOrder("бета", at + TimeSpan.FromSeconds(5)));
        board.ClearLeaveOrder("Бета");
        Assert.False(board.HasLeaveOrder("Бета", at + TimeSpan.FromSeconds(5)));

        board.OrderLeave("Бета", at);
        Assert.False(board.HasLeaveOrder("Бета", at + GroupBoard.LeaveOrderLife + TimeSpan.FromSeconds(1)));
        board.TakeExpiredLeaves(at + GroupBoard.LeaveOrderLife + TimeSpan.FromSeconds(1));
        Assert.False(board.HasLeaveOrder("Бета", at));
    }

    [Fact]
    public void Leave_order_is_executed_without_a_group_and_only_while_in_party()
    {
        _groups.SetGroups([]);
        _me.Party = new PartyInfo(_me.Wid, [new PartyMember(_me.Wid, "Альфа", 1, 1, 1, 1, 1, null), new PartyMember(0x200, "Бета", 1, 1, 1, 1, 1, null)]);
        _groups.OrderLeave("Альфа", DateTime.UtcNow);

        Tick();
        Tick();

        // Группы у Альфы уже нет, но приказ «выйти» исполнен один раз; другого сторож не делает
        Assert.Equal(["party-leave"], _actions.Calls.Where(c => c.StartsWith("party")).ToList());
        Assert.False(_groups.HasLeaveOrder("Альфа", DateTime.UtcNow));
    }

    [Fact]
    public void Leave_order_of_a_character_outside_the_party_is_just_dropped()
    {
        _groups.SetGroups([]);
        _groups.OrderLeave("Альфа", DateTime.UtcNow);

        Tick();

        Assert.DoesNotContain(_actions.Calls, c => c.StartsWith("party"));
        Assert.False(_groups.HasLeaveOrder("Альфа", DateTime.UtcNow));
    }

    [Theory]
    [InlineData(BotMode.FarmMobs)]
    [InlineData(BotMode.GatherResources)]
    [InlineData(BotMode.Follow)]
    [InlineData(BotMode.Clicker)]
    public void Party_is_kept_in_any_mode_of_the_started_bot(BotMode mode)
    {
        var brain = BotModes.Create(mode, new ActionRunner(new GameControl(_actions, driver: new FakeDriver(_actions, _me)), NullLogger.Instance),
            new ClassSkills(), new BotSettings { Mode = mode }, NullLogger.Instance, random: new Random(1), leaders: _leaders, groups: _groups,
            alert: _alerts.Add, land: FakeLand.Flat());

        for (var i = 0; i < 4; i++)
        {
            _mate.Wait(0.25);
            _leaders.Publish(_mate.Snapshot());
            brain.Tick(_me.Wait(0.25).Snapshot());
        }

        Assert.Equal(["party-loot free", $"party-invite {_mate.Wid:X}"], _actions.Calls.Where(c => c.StartsWith("party")).ToList());
    }

    [Fact]
    public void Expired_leave_orders_are_reported_once_and_dropped()
    {
        var board = new GroupBoard();
        var at = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
        board.OrderLeave("Бета", at);

        Assert.Empty(board.TakeExpiredLeaves(at + TimeSpan.FromSeconds(5)));
        Assert.Equal(["Бета"], board.TakeExpiredLeaves(at + GroupBoard.LeaveOrderLife + TimeSpan.FromSeconds(1)));
        Assert.Empty(board.TakeExpiredLeaves(at + TimeSpan.FromMinutes(1)));
    }

    [Fact]
    public void Leader_request_lives_two_minutes_and_is_cleared()
    {
        var board = new GroupBoard();
        var at = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
        board.SetGroups([new GroupInfo { Id = 1, Server = "s", Members = ["А", "Б"], KeepLeader = false }]);

        Assert.False(board.KeepLeaderOf("1"));
        board.RequestLeader("1", at);
        Assert.True(board.LeaderRequested("1", at + TimeSpan.FromMinutes(1)));
        Assert.False(board.LeaderRequested("1", at + TimeSpan.FromMinutes(3)));
        board.RequestLeader("1", at);
        board.ClearLeaderRequest("1");
        Assert.False(board.LeaderRequested("1", at));
        Assert.True(board.KeepLeaderOf("5"));
    }
}
