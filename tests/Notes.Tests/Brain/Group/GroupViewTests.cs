using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Brain.Group;
using Notes.Core.Settings;
using Notes.Core.World;
using Notes.Tests.Fakes;
using Xunit;

namespace Notes.Tests.Brain.Group;

/// <summary>«Что показать» про группу: тексты и цвета состояний участников, итог, строка «что будет при Старт».</summary>
public class GroupViewTests
{
    private static readonly DateTime Now = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
    private readonly GroupBoard _board = new();
    private readonly Dictionary<string, WorldState> _worlds = [];
    private readonly Dictionary<string, TabState> _tabs = [];
    private readonly GroupInfo _group = new() { Id = 1, Server = "s", Members = ["Альфа", "Бета"], WaitMinutes = 10 };
    private bool _canParty = true, _canLeader = true;
    private DateTime _now = Now;

    private static readonly Dictionary<string, uint> Wids = new() { ["Альфа"] = 0x100, ["Бета"] = 0x200, ["Гамма"] = 0x300 };

    public GroupViewTests() => Reset();

    private void Reset()
    {
        _board.SetGroups([_group]);
        foreach (var nick in _group.Members)
        {
            _tabs[nick] = new TabState(true, true);
            _board.Seen(nick, Wids[nick]);
            _board.Report(nick, true);
            Put(nick, 0);
        }
    }

    // Снимок вкладки; leader == 0 — вне пати; party — кто в пати
    private void Put(string nick, uint leader, params string[] party)
    {
        var world = new FakeWorld { Name = nick, Wid = Wids[nick] };
        world.Party = leader == 0 ? PartyInfo.None
            : new PartyInfo(leader, party.Select(n => new PartyMember(Wids[n], n, 1, 1, 1, 1, 1, null)).ToList()) { FreeLoot = true };
        _worlds[nick] = world.Snapshot() with { Time = _now };
    }

    private GroupViewModel View()
        => GroupView.Build(_group, _board, n => _worlds.TryGetValue(n, out var w) ? w : null, n => _tabs.TryGetValue(n, out var t) ? t : new TabState(false, false), _now, _canParty, _canLeader);

    private (GroupTone Tone, string Text) State(string nick)
    {
        var m = View().Members.First(x => x.Nick == nick);
        return (m.Tone, m.Text);
    }

    private void Stop(string nick)
    {
        _board.Report(nick, false);
        _board.Seen(nick, Wids[nick]);
    }

    [Fact]
    public void Group_without_connected_clients_says_the_party_gathers_itself_when_they_connect()
    {
        Stop("Альфа");
        Stop("Бета");
        _tabs["Альфа"] = new TabState(true, false);
        _tabs["Бета"] = new TabState(true, false);

        var view = View();

        Assert.False(view.Started);
        Assert.Equal((GroupTone.Gray, "клиенты не подключены"), (view.Tone, view.Summary));
        Assert.Equal("Пати соберётся сама, как только подключены клиенты двух персонажей группы (бот запускать не нужно): Альфа создаст пати со свободным лутом и позовёт остальных — они примут сами. Вылетевшего позовёт снова.", view.Hint);
        Assert.Equal((GroupTone.Gray, "клиент не подключён"), State("Бета"));
        Assert.True(view.Members[0].Chosen);
        Assert.False(view.Members[1].Chosen);
    }

    [Fact]
    public void Hint_never_speaks_about_modes()
    {
        Stop("Альфа");
        Stop("Бета");

        Assert.DoesNotContain("режим", View().Hint!, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Выполнение квестов", View().Hint!);
    }

    [Fact]
    public void The_party_gathers_without_a_started_bot_and_the_card_is_not_started_until_a_bot_runs()
    {
        var view = View();

        Assert.False(view.Started);
        Assert.Equal((GroupTone.Blue, "собираю пати: 0 из 2"), (view.Tone, view.Summary));
        Assert.Null(view.Hint);
        Assert.Equal((GroupTone.Blue, "собирает пати"), State("Альфа"));

        _tabs["Бета"] = new TabState(true, true, Running: true);
        Assert.True(View().Started);
        Assert.Equal([false, true], View().Members.Select(m => m.Started));
    }

    [Fact]
    public void Existing_party_with_another_leader_is_not_broken_and_leadership_goes_to_the_chosen_one()
    {
        Put("Бета", 0x200, "Бета", "Альфа");
        Put("Альфа", 0x200, "Бета", "Альфа");

        var view = View();

        Assert.Equal((GroupTone.Ok, "в пати"), State("Альфа"));
        Assert.Equal((GroupTone.Blue, "в пати · лидер пати сейчас — передаёт лидерство персонажу Альфа…"), State("Бета"));
        Assert.Null(view.Hint);
    }

    [Fact]
    public void Caller_is_gathering_others_wait_for_the_invitation_then_are_called()
    {
        var view = View();
        Assert.Equal((GroupTone.Blue, "собираю пати: 0 из 2"), (view.Tone, view.Summary));
        Assert.Equal((GroupTone.Blue, "собирает пати"), State("Альфа"));
        Assert.Equal((GroupTone.Gray, "жду очереди на приглашение"), State("Бета"));

        _board.Invited("Альфа", "Бета", _now - TimeSpan.FromSeconds(5));
        Assert.Equal((GroupTone.Blue, "зову в пати…"), State("Бета"));
        _board.Invited("Альфа", "Бета", _now - TimeSpan.FromSeconds(40));
        Assert.Equal((GroupTone.Gray, "жду очереди на приглашение"), State("Бета"));
    }

    [Fact]
    public void Member_on_another_map_waits_for_the_caller_map()
    {
        _worlds["Бета"] = _worlds["Бета"] with { Map = new MapInfo(2, "m2", null) };
        _worlds["Альфа"] = _worlds["Альфа"] with { Map = new MapInfo(1, "m1", null) };

        Assert.Equal((GroupTone.Warn, "на другой карте — позову, когда вернётся"), State("Бета"));
    }

    [Fact]
    public void Assembled_party_is_green_with_loot_and_leader()
    {
        Put("Альфа", 0x100, "Альфа", "Бета");
        Put("Бета", 0x100, "Альфа", "Бета");

        var view = View();

        Assert.Equal((GroupTone.Ok, "пати собрана · лут свободный"), (view.Tone, view.Summary));
        Assert.Equal((GroupTone.Ok, "в пати · лидер"), State("Альфа"));
        Assert.Equal((GroupTone.Ok, "в пати"), State("Бета"));
        Assert.Null(view.Hint);
        Assert.False(view.Attention);
    }

    [Fact]
    public void Party_leader_who_is_not_the_chosen_one_is_giving_the_leadership_away()
    {
        Put("Альфа", 0x200, "Альфа", "Бета");
        Put("Бета", 0x200, "Альфа", "Бета");

        Assert.Equal((GroupTone.Blue, "в пати · лидер пати сейчас — передаёт лидерство персонажу Альфа…"), State("Бета"));

        _canLeader = false;
        Assert.Equal((GroupTone.Warn, "в пати · лидер пати сейчас — на этом сервере передавать лидерство не умею"), State("Бета"));
        _canLeader = true;

        Stop("Альфа");
        Assert.Equal((GroupTone.Gray, "в пати · лидер пати сейчас — передам лидерство персонажу Альфа, когда он будет на связи"), State("Бета"));
        _board.Report("Альфа", true);

        _worlds.Remove("Альфа");
        _board.Report("Альфа", true);
        Put("Бета", 0x200, "Бета", "Гамма");
        Assert.Equal((GroupTone.Gray, "в пати · лидер пати сейчас — передам лидерство, когда Альфа войдёт"), State("Бета"));
    }

    [Fact]
    public void Member_in_a_foreign_party_leaves_it_by_himself_whether_the_bot_runs_or_not()
    {
        var foreign = new FakeWorld { Name = "Бета", Wid = 0x200 };
        foreign.Party = new PartyInfo(0x999, [new PartyMember(0x999, "Чужой", 1, 1, 1, 1, 1, null), new PartyMember(0x200, "Бета", 1, 1, 1, 1, 1, null)]);
        _worlds["Бета"] = foreign.Snapshot() with { Time = _now };

        Assert.Equal((GroupTone.Warn, "в чужой пати (Чужой) — выходит"), State("Бета"));
    }

    [Fact]
    public void Missing_member_is_red_with_minutes_then_with_telegram_note_and_the_group_summary_waits_for_him()
    {
        _worlds.Remove("Бета");
        _board.Observe("1", _now, n => n != "Бета");

        _now += TimeSpan.FromMinutes(3);
        Put("Альфа", 0);
        _board.Observe("1", _now, n => n != "Бета");
        var view = View();

        Assert.Equal((GroupTone.Red, "нет на связи · 3 из 10 мин"), State("Бета"));
        Assert.Equal((GroupTone.Red, "ждём Бета: 3 из 10 мин"), (view.Tone, view.Summary));
        Assert.Equal("Бета вылетел: его вкладка перезаходит в игру. Вернётся — Альфа позовёт его снова. Через 10 мин придёт сообщение в Telegram.", view.Hint);
        Assert.True(view.Attention);

        _now += TimeSpan.FromMinutes(9);
        Put("Альфа", 0);
        _board.Observe("1", _now, n => n != "Бета");
        Assert.Equal((GroupTone.Red, "нет на связи 12 мин — сообщил в Telegram"), State("Бета"));
    }

    [Fact]
    public void Closed_tab_and_disconnected_client_are_gray()
    {
        _tabs.Remove("Бета");
        Assert.Equal((GroupTone.Gray, "вкладка закрыта"), State("Бета"));

        _tabs["Бета"] = new TabState(true, false);
        Assert.Equal((GroupTone.Gray, "клиент не подключён"), State("Бета"));
    }

    [Fact]
    public void Profile_without_party_commands_replaces_states_with_one_line()
    {
        _canParty = false;

        var view = View();

        Assert.Equal((GroupTone.Warn, "на этом сервере пати собирать не умею"), (view.Tone, view.Summary));
        Assert.All(view.Members, m => Assert.Equal(GroupTone.Gray, m.Tone));
        Assert.Null(view.Hint);
    }

    [Fact]
    public void Keeper_warning_is_shown_and_raises_attention()
    {
        _board.SetStatus("Альфа", new GroupStatus("1", "жду", "раздел лута у пати случайный, в ней посторонние — оставляю как есть", []));

        var view = View();

        Assert.Equal("раздел лута у пати случайный, в ней посторонние — оставляю как есть", view.Warning);
        Assert.True(view.Attention);
    }

    [Fact]
    public void Chosen_leader_and_started_flag_follow_the_book_and_the_board()
    {
        _group.Members = ["Бета", "Альфа"];
        _board.SetGroups([_group]);
        _tabs["Альфа"] = new TabState(true, true, Running: true);

        var view = View();

        Assert.Equal(["Бета", "Альфа"], view.Members.Select(m => m.Nick));
        Assert.Equal([true, false], view.Members.Select(m => m.Chosen));
        Assert.Equal([false, true], view.Members.Select(m => m.Started));
        Assert.True(view.Started);
    }
}
