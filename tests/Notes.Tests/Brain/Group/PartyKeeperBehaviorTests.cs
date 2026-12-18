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
    private const string Group = "Тест";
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
        _groups.Report("Альфа", Group, true);
        _groups.Report("Бета", Group, true);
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
    public void Silent_without_group_name()
    {
        _settings.Group.Name = "";

        for (var i = 0; i < 8; i++)
            Tick();

        Assert.DoesNotContain(_actions.Calls, c => c.StartsWith("party"));
        Assert.Null(_groups.StatusOf("Альфа"));
    }

    [Fact]
    public void Gathers_without_taking_the_turn()
    {
        _settings.Group.Name = Group;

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
        _settings.Group.Name = Group;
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
        _settings.Group.Name = Group;
        _settings.Group.WaitMinutes = 2;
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
    public void Board_keeps_tab_order_group_and_started_flag()
    {
        var board = new GroupBoard();
        board.Report("Б", "Один", false);
        board.Report("А", "один", true);
        board.Report("В", "Два", true);
        board.Report("Б", "Один", true);

        Assert.Equal(["Б", "А"], board.Members(" ОДИН ").Select(t => t.Nick));
        Assert.All(board.Members("один"), t => Assert.True(t.Started));
        Assert.Empty(board.Members(""));
        Assert.Equal(["В"], board.Members("два").Select(t => t.Nick));
    }

    [Fact]
    public void Stopped_tab_loses_status_and_closed_tab_leaves_the_board()
    {
        var board = new GroupBoard();
        board.Report("Альфа", Group, true);
        board.Report("Бета", Group, true);
        board.SetStatus("Альфа", new GroupStatus(Group, "пати собрана", null, []));

        board.Report("Альфа", Group, false);
        Assert.Null(board.StatusOf("Альфа"));

        board.Remove("бета");
        Assert.Equal(["Альфа"], board.Members(Group).Select(t => t.Nick));
    }

    [Fact]
    public void Stop_of_the_keeper_clears_its_status()
    {
        _settings.Group.Name = Group;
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
    public void Settings_group_is_saved_and_normalized()
    {
        var settings = SettingsJson.Parse("""{ "group": { "name": "  Звезда ", "waitMinutes": 0 } }""").Normalize();

        Assert.Equal("Звезда", settings.Group.Name);
        Assert.Equal(1, settings.Group.WaitMinutes);
        Assert.Contains("\"waitMinutes\": 1", SettingsJson.Serialize(settings));
        Assert.Equal((string.Empty, 10), (new BotSettings().Group.Name, new BotSettings().Group.WaitMinutes));
    }
}
