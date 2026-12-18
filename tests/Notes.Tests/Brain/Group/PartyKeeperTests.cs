using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.Brain.Group;
using Notes.Core.Settings;
using Notes.Core.World;
using Notes.Tests.Fakes;
using Xunit;

namespace Notes.Tests.Brain.Group;

/// <summary>
/// Сторож пати на трёх подделках вкладок: маленький «сервер» (<see cref="Sim"/>) применяет команды к пати так, как это делает игра
/// 1.4.6 (проверено в игре: приглашение живёт 20 с, ответ со старым номером теряется, повторное приглашение — не раньше 30 с,
/// пати из двух при выходе распадается, раздел лута берётся при создании пати).
/// </summary>
public class PartyKeeperTests
{
    // Ключ группы на табло — её номер
    private const string Group = "1";

    /// <summary>Подделка мира: вкладки группы, пати на «сервере», приглашения у каждой вкладки.</summary>
    private sealed class Sim
    {
        public sealed class Tab(string nick, uint wid)
        {
            public string Nick { get; } = nick;
            public uint Wid { get; } = wid;
            public bool Started { get; set; } = true;
            public bool Online { get; set; } = true;
            public MapInfo? Map { get; set; }
            public bool InGroup { get; set; } = true;
            public string Key { get; set; } = Group;
            public KeeperMemory Memory { get; } = new();
            public bool FreeLootNext { get; set; }
            public List<(uint Leader, uint Id, DateTime At)> Invites { get; } = [];
            public bool IgnoresAccepts { get; set; }
            /// <summary>Снимок, который остальные видят после выхода из игры, пока он не устарел (на табло он живёт 3 с).</summary>
            public WorldState? Frozen { get; set; }
            public DateTime FrozenUntil { get; set; }
            /// <summary>Остальные видят снимок этой вкладки на тик старше.</summary>
            public bool Lag { get; set; }
            public WorldState? Prev { get; set; }
        }

        public sealed class Party(uint leader)
        {
            public uint Leader { get; set; } = leader;
            public List<uint> Members { get; } = [leader];
            public bool Free { get; set; }
        }

        public readonly GroupBoard Board = new();
        private readonly List<string> _book = [];

        /// <summary>Персонаж — в группе 1 (по порядку записи; первый — выбранный лидер), его бот запущен.</summary>
        public void Book(string nick)
        {
            if (!_book.Contains(nick))
                _book.Add(nick);
            Board.SetGroups([new GroupInfo { Id = 1, Server = "s", Members = [.. _book] }]);
            Board.Report(nick, true);
        }

        public DateTime Now = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
        public readonly List<Tab> Tabs = [];
        public readonly List<string> Sent = [];
        public readonly List<KeeperDecision> Decisions = [];
        private readonly Dictionary<uint, Party> _parties = [];
        private readonly Dictionary<uint, uint> _seq = [];
        private readonly Dictionary<(uint From, uint To), DateTime> _lastInvite = [];

        public Tab Add(string nick, uint wid, bool inGroup = true)
        {
            var tab = new Tab(nick, wid) { InGroup = inGroup };
            tab.Memory.Since = Now - TimeSpan.FromMinutes(1); // обжились: на «осматриваюсь» после запуска тесты не ждут
            Tabs.Add(tab);
            return tab;
        }

        /// <summary>Персонаж из группы с ключом <paramref name="key"/> (состав задан <c>Board.SetGroups</c>), бот запущен.</summary>
        public void Assign(string nick, string key)
        {
            By(nick).Key = key;
            Board.Report(nick, true);
        }

        public Tab By(string nick) => Tabs.First(t => t.Nick == nick);
        private Tab ByWid(uint wid) => Tabs.First(t => t.Wid == wid);

        public Party? PartyOf(uint wid) => _parties.Values.FirstOrDefault(p => p.Members.Contains(wid));
        public bool InSameParty(params string[] nicks)
            => PartyOf(By(nicks[0]).Wid) is { } p && nicks.All(n => p.Members.Contains(By(n).Wid));

        private uint Seq(uint leader) => _seq.TryGetValue(leader, out var s) ? s : 1797596000;

        /// <summary>Свой Wid лидера в чужой пати (посторонний игрок) — вне вкладок группы.</summary>
        public void ForeignParty(uint foreignLeader, params string[] nicks)
        {
            var party = new Party(foreignLeader) { Free = true };
            foreach (var n in nicks)
                party.Members.Add(By(n).Wid);
            _parties[foreignLeader] = party;
        }

        public void Join(uint leader, uint wid, bool free = true)
        {
            if (!_parties.TryGetValue(leader, out var party))
                _parties[leader] = party = new Party(leader) { Free = free };
            if (!party.Members.Contains(wid))
                party.Members.Add(wid);
        }

        public void Leave(uint wid)
        {
            if (PartyOf(wid) is not { } party)
                return;
            party.Members.Remove(wid);
            if (party.Members.Count <= 1)
            {
                _parties.Remove(party.Leader);
                _seq[party.Leader] = Seq(party.Leader) + 1;
                return;
            }

            if (party.Leader == wid)
            {
                _parties.Remove(wid);
                party.Leader = party.Members[0];
                _parties[party.Leader] = party;
                _seq[wid] = Seq(wid) + 1;
            }
        }

        /// <param name="staleSeconds">Сколько секунд остальные ещё видят последний снимок вышедшего (в игре — до 3 с).</param>
        public void LogOut(string nick, double staleSeconds = 0)
        {
            var tab = By(nick);
            if (staleSeconds > 0)
            {
                tab.Frozen = Snapshot(tab);
                tab.FrozenUntil = Now + TimeSpan.FromSeconds(staleSeconds);
            }

            tab.Online = false;
            Leave(tab.Wid);
        }

        public WorldState Snapshot(Tab tab)
        {
            var world = new FakeWorld { Name = tab.Nick, Wid = tab.Wid };
            var party = PartyOf(tab.Wid);
            world.Party = party is null
                ? PartyInfo.None with
                {
                    Invites = tab.Invites.Where(i => Now - i.At < TimeSpan.FromSeconds(20))
                        .Select(i => new PartyInvite(i.Leader, i.Id, Now - i.At, TimeSpan.FromSeconds(20))).ToList(),
                }
                : new PartyInfo(party.Leader, party.Members.Select(w => new PartyMember(w, Tabs.FirstOrDefault(t => t.Wid == w)?.Nick ?? "Чужой", 1, 1, 1, 1, 1, null)).ToList())
                    { FreeLoot = party.Free };
            return world.Snapshot() with { Time = Now, Map = tab.Map };
        }

        public IReadOnlyList<KeeperMate> Mates(Tab me)
            => Board.Members(me.Key).Select(m => By(m.Nick)).Where(t => t.InGroup).Select(t => new KeeperMate(t.Nick, t.Started, SeenBy(me, t))).ToList();

        private WorldState? SeenBy(Tab me, Tab t)
        {
            if (t == me)
                return Snapshot(t);
            if (!t.Online)
                return t.Frozen is { } frozen && Now < t.FrozenUntil ? frozen : null;
            return t.Lag && t.Prev is { } prev ? prev : Snapshot(t);
        }

        /// <summary>Один шаг: каждая запущенная вкладка на связи решает по своему снимку и отправляет команду; потом проходит 250 мс.</summary>
        public void Step()
        {
            var starts = Tabs.Where(t => t.Online).ToDictionary(t => t, Snapshot);
            foreach (var tab in Tabs.Where(t => t.InGroup && t.Started && t.Online).ToList())
            {
                PartyKeeper.Settle(Snapshot(tab), Mates(tab), Board);
                var decision = PartyKeeper.Decide(Snapshot(tab), tab.Key, Mates(tab), Board, tab.Memory, Now, busy: false);
                Decisions.Add(decision);
                if (decision.Action is null)
                    continue;

                Sent.Add($"{tab.Nick}: {decision.Action.Name}");
                PartyKeeper.Sent(decision, tab.Nick, Board, tab.Memory, Now);
                Apply(tab, decision);
                if (tab.Memory is { } m && PartyOf(tab.Wid) is not null)
                    m.LootSent = false;
            }

            foreach (var start in starts)
                start.Key.Prev = start.Value;
            Now += TimeSpan.FromMilliseconds(250);
        }

        public void Run(double seconds)
        {
            for (var i = 0; i < seconds * 4; i++)
                Step();
        }

        private void Apply(Tab tab, KeeperDecision decision)
        {
            switch (decision.Action)
            {
                case PartyLootAction loot:
                    tab.FreeLootNext = loot.Name.Contains("свободный");
                    break;
                case PartyLeaderAction:
                    var heir = By(decision.Mate!);
                    if (PartyOf(tab.Wid) is { } led && led.Leader == tab.Wid && led.Members.Contains(heir.Wid))
                    {
                        _parties.Remove(led.Leader);
                        led.Leader = heir.Wid;
                        _parties[heir.Wid] = led;
                    }

                    break;
                case PartyLeaveAction:
                    Leave(tab.Wid);
                    break;
                case PartyInviteAction:
                    var target = By(decision.Mate!);
                    var inviter = PartyOf(tab.Wid);
                    if (inviter is not null && inviter.Leader != tab.Wid || PartyOf(target.Wid) is not null || !target.Online || target.Map != tab.Map)
                        break;
                    if (_lastInvite.TryGetValue((tab.Wid, target.Wid), out var last) && Now - last < TimeSpan.FromSeconds(30))
                        break;
                    _lastInvite[(tab.Wid, target.Wid)] = Now;
                    target.Invites.Add((tab.Wid, Seq(tab.Wid), Now));
                    break;
                case PartyAcceptAction:
                    var (leader, id, _) = decision.Invite!.Value;
                    if (tab.IgnoresAccepts || PartyOf(tab.Wid) is not null || !tab.Invites.Any(i => i.Leader == leader && i.Id == id && Now - i.At < TimeSpan.FromSeconds(20)))
                        break;
                    if (Seq(leader) != id)
                        break; // ответ со старым номером молча теряется
                    Join(leader, leader, ByWid(leader).FreeLootNext);
                    Join(leader, tab.Wid);
                    _lastInvite.Remove((leader, tab.Wid)); // сервер забывает приглашение, когда его приняли
                    break;
            }
        }
    }

    private static Sim Three(out Sim.Tab a, out Sim.Tab b, out Sim.Tab c)
    {
        var sim = new Sim();
        a = sim.Add("Альфа", 0x100);
        b = sim.Add("Бета", 0x200);
        c = sim.Add("Гамма", 0x300);
        foreach (var t in sim.Tabs)
            sim.Book(t.Nick);
        return sim;
    }

    [Fact]
    public void Nobody_in_party_first_tab_sets_free_loot_then_invites_and_all_three_gather()
    {
        var sim = Three(out _, out _, out _);

        sim.Run(15);

        Assert.True(sim.InSameParty("Альфа", "Бета", "Гамма"));
        Assert.Equal(0x100u, sim.PartyOf(0x200)!.Leader);
        Assert.True(sim.PartyOf(0x100)!.Free);
        // Раздел лута — до первого приглашения; звал только первый по списку; повторно в той же пати — никого
        Assert.Equal(["Альфа: раздел лута пати: свободный", "Альфа: пригласить в пати Бета"], sim.Sent.Take(2));
        Assert.DoesNotContain(sim.Sent, s => s.StartsWith("Бета: пригласить") || s.StartsWith("Гамма: пригласить"));
        Assert.Equal(1, sim.Sent.Count(s => s.Contains("раздел лута")));
        Assert.Equal(2, sim.Sent.Count(s => s.Contains("принять")));
        Assert.Contains("пати собрана", sim.Decisions.Last().Status);
    }

    [Fact]
    public void Member_logged_out_and_back_is_invited_again_by_leader()
    {
        var sim = Three(out _, out var b, out _);
        sim.Run(15);
        Assert.True(sim.InSameParty("Альфа", "Бета", "Гамма"));

        sim.LogOut("Бета");
        sim.Run(5);
        Assert.False(sim.InSameParty("Альфа", "Бета"));
        Assert.True(sim.InSameParty("Альфа", "Гамма"));
        b.Online = true;
        sim.Run(40);

        Assert.True(sim.InSameParty("Альфа", "Бета", "Гамма"));
        Assert.Equal(0x100u, sim.PartyOf(0x200)!.Leader);
    }

    [Fact]
    public void Leader_lost_new_leader_calls_the_returned_one_and_gives_the_leadership_back()
    {
        var sim = Three(out _, out _, out _);
        sim.Run(15);

        sim.LogOut("Альфа");
        sim.Run(2);
        // Лидерство перешло к следующему по списку пати; целую пати сторож не разбирает
        Assert.True(sim.InSameParty("Бета", "Гамма"));
        Assert.Equal(0x200u, sim.PartyOf(0x300)!.Leader);

        sim.By("Альфа").Online = true;
        sim.Run(40);

        // Выбранный лидер (Альфа) снова в пати — Бета отдаёт ему лидерство, пати та же
        Assert.True(sim.InSameParty("Альфа", "Бета", "Гамма"));
        Assert.Equal(0x100u, sim.PartyOf(0x100)!.Leader);
        Assert.Contains("Бета: пригласить в пати Альфа", sim.Sent);
        Assert.Single(sim.Sent, s => s.StartsWith("Бета: передать лидерство"));
        Assert.DoesNotContain(sim.Sent, s => s.StartsWith("Бета: выйти") || s.StartsWith("Гамма: выйти"));
    }

    [Fact]
    public void Chosen_leader_is_not_the_party_leader_leadership_is_given_once_after_two_seconds_and_the_party_stays()
    {
        var sim = Three(out _, out _, out _);
        sim.Join(0x200, 0x200);
        sim.Join(0x200, 0x100);
        sim.Join(0x200, 0x300);

        sim.Step();
        Assert.DoesNotContain(sim.Sent, s => s.Contains("лидерство"));
        Assert.Contains(sim.Decisions, d => d.Status.Contains("сверяю лидера пати"));
        sim.Run(6);

        Assert.Equal(["Бета: передать лидерство в пати: Альфа"], sim.Sent);
        Assert.Equal(0x100u, sim.PartyOf(0x300)!.Leader);
        Assert.True(sim.InSameParty("Альфа", "Бета", "Гамма"));
        Assert.True(sim.PartyOf(0x100)!.Free);
    }

    [Fact]
    public void Leadership_is_not_given_to_a_member_who_is_not_in_the_party_or_whose_bot_is_stopped_or_gone()
    {
        var sim = Three(out var a, out _, out _);
        // Альфа (выбранный) не в пати, лидер — Бета
        sim.Join(0x200, 0x200);
        sim.Join(0x200, 0x300);
        sim.Run(1);
        a.Started = false;
        sim.Join(0x200, 0x100);
        sim.Run(6);
        Assert.DoesNotContain(sim.Sent, s => s.Contains("лидерство"));

        a.Started = true;
        a.Online = false;
        sim.Run(6);
        Assert.DoesNotContain(sim.Sent, s => s.Contains("лидерство"));
    }

    [Fact]
    public void Leadership_is_given_to_the_chosen_leader_not_more_often_than_every_30_seconds()
    {
        var sim = Three(out _, out _, out _);
        sim.Join(0x200, 0x200);
        sim.Join(0x200, 0x100);
        sim.Join(0x200, 0x300);
        sim.Board.LeaderGiven(Group, sim.Now - TimeSpan.FromSeconds(10));

        sim.Run(15);
        Assert.DoesNotContain(sim.Sent, s => s.Contains("лидерство"));
        Assert.Contains(sim.Decisions, d => d.Status.Contains("жду 30 с между передачами"));

        sim.Run(15);
        Assert.Single(sim.Sent, s => s.Contains("лидерство"));
    }

    [Fact]
    public void Server_without_the_leader_command_warns_and_does_not_give_leadership()
    {
        var sim = Three(out _, out var b, out _);
        sim.Join(0x200, 0x200);
        sim.Join(0x200, 0x100);
        sim.Join(0x200, 0x300);

        var decision = PartyKeeper.Decide(sim.Snapshot(b), Group, sim.Mates(b), sim.Board, b.Memory, sim.Now, busy: false, canGiveLeader: false);

        Assert.Null(decision.Action);
        Assert.Contains("передавать лидерство не умею", decision.Warning);
    }

    [Fact]
    public void Two_groups_of_two_build_two_separate_parties_and_do_not_invite_strangers()
    {
        var sim = new Sim();
        sim.Add("Альфа", 0x100);
        sim.Add("Бета", 0x200);
        sim.Add("Гамма", 0x300);
        sim.Add("Дельта", 0x400);
        // Две группы по два: у каждой свой лидер и свой ключ
        sim.Board.SetGroups([
            new GroupInfo { Id = 1, Server = "s", Members = ["Альфа", "Бета"] },
            new GroupInfo { Id = 2, Server = "s", Members = ["Дельта", "Гамма"] },
        ]);
        sim.Assign("Альфа", "1");
        sim.Assign("Бета", "1");
        sim.Assign("Гамма", "2");
        sim.Assign("Дельта", "2");

        sim.Run(20);

        Assert.True(sim.InSameParty("Альфа", "Бета"));
        Assert.True(sim.InSameParty("Дельта", "Гамма"));
        Assert.False(sim.InSameParty("Альфа", "Гамма"));
        Assert.Equal(0x100u, sim.PartyOf(0x200)!.Leader);
        Assert.Equal(0x400u, sim.PartyOf(0x300)!.Leader);
        Assert.DoesNotContain(sim.Sent, s => s.StartsWith("Альфа: пригласить в пати Гамма") || s.StartsWith("Дельта: пригласить в пати Бета"));
    }


    [Fact]
    public void Member_who_left_soon_after_joining_is_invited_again_without_waiting_31_seconds()
    {
        var sim = Three(out _, out _, out _);
        sim.Run(8);
        Assert.True(sim.InSameParty("Альфа", "Бета", "Гамма"));

        sim.Leave(0x300);
        var before = sim.Sent.Count;
        sim.Run(3);

        Assert.Contains("Альфа: пригласить в пати Гамма", sim.Sent.Skip(before));
        Assert.True(sim.InSameParty("Альфа", "Бета", "Гамма"));
    }

    [Fact]
    public void Party_of_two_dissolved_is_gathered_again()
    {
        var sim = new Sim();
        sim.Add("Альфа", 0x100);
        sim.Add("Бета", 0x200);
        sim.Book("Альфа");
        sim.Book("Бета");
        sim.Run(10);
        Assert.True(sim.InSameParty("Альфа", "Бета"));

        sim.LogOut("Бета");
        sim.Run(1);
        Assert.Null(sim.PartyOf(0x100));
        sim.By("Бета").Online = true;
        sim.Run(40);

        Assert.True(sim.InSameParty("Альфа", "Бета"));
    }

    [Fact]
    public void In_strangers_party_leaves_then_accepts_own()
    {
        var sim = Three(out _, out _, out _);
        sim.ForeignParty(0x999, "Бета");

        sim.Run(20);

        Assert.Contains("Бета: выйти из пати", sim.Sent);
        Assert.True(sim.InSameParty("Альфа", "Бета", "Гамма"));
        Assert.Equal(0x100u, sim.PartyOf(0x200)!.Leader);
    }

    [Fact]
    public void Two_own_parties_smaller_one_leaves_and_bigger_invites()
    {
        var sim = Three(out _, out _, out _);
        sim.Join(0x100, 0x100);
        sim.Join(0x100, 0x200);
        sim.Join(0x300, 0x300);
        sim.Join(0x300, 0x400, true);
        sim.Add("Дельта", 0x400);
        sim.Book("Дельта");
        // Гамма с Дельтой — две пати по два, ничья: остаётся та, чей лидер раньше по списку (Альфа)
        sim.Run(40);

        Assert.True(sim.InSameParty("Альфа", "Бета", "Гамма", "Дельта"));
        Assert.Equal(0x100u, sim.PartyOf(0x300)!.Leader);
        Assert.Contains("Гамма: выйти из пати", sim.Sent);
    }

    [Fact]
    public void Smaller_party_loses_to_bigger_one_and_the_chosen_leader_gets_the_leadership()
    {
        var sim = Three(out _, out _, out _);
        sim.Join(0x200, 0x200);
        sim.Join(0x200, 0x300);
        sim.Run(1);

        // Пати Беты с Гаммой (2) больше, чем пати Альфы без пати (0) — Альфа не звал бы: он сам не зовущий
        Assert.Equal(0x200u, sim.PartyOf(0x300)!.Leader);
        sim.Run(40);

        Assert.True(sim.InSameParty("Альфа", "Бета", "Гамма"));

        // Пати Беты приняла Альфу, и лидерство вернулось выбранному лидеру группы (первому в составе)
        Assert.Equal(0x100u, sim.PartyOf(0x100)!.Leader);
        Assert.Contains("Бета: пригласить в пати Альфа", sim.Sent);
    }

    [Fact]
    public void Old_invite_before_our_send_is_not_accepted()
    {
        var sim = new Sim();
        var a = sim.Add("Альфа", 0x100);
        var b = sim.Add("Бета", 0x200);
        sim.Book("Альфа");
        sim.Book("Бета");
        // У Беты висит приглашение от Альфы, но Альфа сейчас ещё не звал (отметки нет)
        b.Invites.Add((a.Wid, 1797596000, sim.Now - TimeSpan.FromSeconds(3)));
        a.Started = false;

        sim.Run(2);

        Assert.DoesNotContain(sim.Sent, s => s.Contains("принять"));
    }

    [Fact]
    public void Invite_from_non_caller_is_not_accepted()
    {
        var sim = Three(out _, out var b, out var c);
        // Гамма зовёт Бету сама — но зовущий Альфа: приглашение от Гаммы не принимаем и не отклоняем
        b.Invites.Add((c.Wid, 5, sim.Now));
        sim.Board.Invited("Гамма", "Бета", sim.Now);

        sim.Step();

        Assert.DoesNotContain(sim.Sent, s => s.StartsWith("Бета: принять"));
    }

    [Fact]
    public void Expired_invite_is_not_accepted()
    {
        var sim = new Sim();
        var a = sim.Add("Альфа", 0x100);
        var b = sim.Add("Бета", 0x200);
        sim.Book("Альфа");
        sim.Book("Бета");
        sim.Board.Invited("Альфа", "Бета", sim.Now - TimeSpan.FromSeconds(30));
        var invite = new PartyInvite(a.Wid, 1, TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(20));
        Assert.True(invite.Expired);
        var snapshot = sim.Snapshot(b);
        snapshot = snapshot with { Party = snapshot.Party with { Invites = [invite] } };

        var decision = PartyKeeper.Decide(snapshot, Group, [new KeeperMate("Альфа", true, sim.Snapshot(a)), new KeeperMate("Бета", true, snapshot)],
            sim.Board, new KeeperMemory(), sim.Now, busy: false);

        Assert.Equal(KeeperKind.None, decision.Kind);
        Assert.Contains("жду приглашение", decision.Status);
    }

    [Fact]
    public void Same_guest_is_not_invited_more_often_than_every_31_seconds()
    {
        var sim = new Sim();
        sim.Add("Альфа", 0x100);
        var b = sim.Add("Бета", 0x200);
        sim.Book("Альфа");
        sim.Book("Бета");
        b.IgnoresAccepts = true; // не принимает — зовущий пробует снова, но не чаще

        sim.Run(100);

        var invites = sim.Sent.Count(s => s == "Альфа: пригласить в пати Бета");
        Assert.InRange(invites, 3, 4);
    }

    [Theory]
    [InlineData("stopped", "в группе больше никого нет")]
    [InlineData("offline", "жду вернувшихся")]
    [InlineData("map", "на другой карте")]
    [InlineData("party", "ещё в другой пати")]
    public void Guest_who_cannot_be_invited_is_waited_for_with_a_reason(string why, string text)
    {
        var sim = new Sim();
        sim.Add("Альфа", 0x100);
        var b = sim.Add("Бета", 0x200);
        sim.Book("Альфа");
        sim.Book("Бета");
        switch (why)
        {
            case "stopped": b.Started = false; break;
            case "offline": b.Online = false; break;
            case "map": b.Map = new MapInfo(8, "a08", null); break;
            case "party": sim.ForeignParty(0x999, "Бета"); b.Started = false; b.Started = true; break;
        }

        var decision = PartyKeeper.Decide(sim.Snapshot(sim.By("Альфа")), Group,
            sim.Tabs.Select(t => new KeeperMate(t.Nick, t.Started, t.Online || t == sim.By("Альфа") ? sim.Snapshot(t) : null)).ToList(),
            sim.Board, new KeeperMemory(), sim.Now, busy: false);

        Assert.Equal(KeeperKind.None, decision.Kind);
        Assert.Contains(text, decision.Status);
    }

    [Fact]
    public void Accept_not_taken_is_retried_after_five_seconds_three_times_then_waits_for_new_invite()
    {
        var sim = new Sim();
        sim.Add("Альфа", 0x100);
        var b = sim.Add("Бета", 0x200);
        sim.Book("Альфа");
        sim.Book("Бета");
        b.IgnoresAccepts = true;

        sim.Run(19);

        var accepts = sim.Sent.Where(s => s.StartsWith("Бета: принять")).ToList();
        Assert.Equal(3, accepts.Count);
    }

    [Fact]
    public void Leader_tab_with_stopped_bot_nobody_leaves_and_hint_is_given()
    {
        var sim = Three(out var a, out _, out _);
        sim.Run(15);
        Assert.True(sim.InSameParty("Альфа", "Бета", "Гамма"));

        a.Started = false;
        sim.Run(5);

        Assert.DoesNotContain(sim.Sent, s => s.Contains("выйти"));
        Assert.True(sim.InSameParty("Альфа", "Бета", "Гамма"));
        var last = sim.Decisions.Last();
        Assert.Contains("не запущен", last.Warning);
        Assert.Contains("Альфа", last.Status);
    }

    [Fact]
    public void Full_party_of_ten_invites_nobody()
    {
        var sim = new Sim();
        sim.Add("Альфа", 0x100);
        sim.Add("Бета", 0x200);
        for (uint i = 0; i < 9; i++)
            sim.Join(0x100, 0x1000 + i);
        sim.Book("Альфа");
        sim.Book("Бета");

        var decision = PartyKeeper.Decide(sim.Snapshot(sim.By("Альфа")), Group,
            sim.Tabs.Select(t => new KeeperMate(t.Nick, true, sim.Snapshot(t))).ToList(), sim.Board,
            new KeeperMemory { Since = sim.Now - TimeSpan.FromMinutes(1) }, sim.Now, false);

        Assert.Equal(KeeperKind.None, decision.Kind);
        Assert.Contains("пати полная", decision.Status);
    }

    [Fact]
    public void Right_after_start_party_is_not_left_until_tabs_have_connected()
    {
        var sim = Three(out var a, out _, out _);
        sim.ForeignParty(0x999, "Бета");
        var b = sim.By("Бета");
        b.Memory.Since = null;

        sim.Step();
        Assert.DoesNotContain(sim.Sent, s => s.Contains("выйти"));
        Assert.Contains("осматриваюсь", sim.Decisions[1].Status); // решение Беты — второе за шаг

        sim.Run(9);
        Assert.Contains("Бета: выйти из пати", sim.Sent);
        _ = a;
    }

    [Fact]
    public void Command_in_flight_means_wait()
    {
        var sim = Three(out var a, out _, out _);

        var decision = PartyKeeper.Decide(sim.Snapshot(a), Group, sim.Tabs.Select(t => new KeeperMate(t.Nick, true, sim.Snapshot(t))).ToList(),
            sim.Board, new KeeperMemory(), sim.Now, busy: true);

        Assert.Null(decision.Action);
    }

    [Fact]
    public void Random_loot_party_of_own_is_rebuilt_once_with_free_loot()
    {
        var sim = Three(out _, out _, out _);
        sim.Join(0x100, 0x100, free: false);
        sim.Join(0x100, 0x200, free: false);
        sim.Join(0x100, 0x300, free: false);

        sim.Run(60);

        Assert.True(sim.InSameParty("Альфа", "Бета", "Гамма"));
        Assert.True(sim.PartyOf(0x100)!.Free);
        Assert.Equal(2, sim.Sent.Count(s => s.Contains("выйти из пати"))); // третий остаётся один — выходить не из чего
    }

    [Fact]
    public void Random_loot_party_with_a_stranger_is_left_alone_with_a_warning()
    {
        var sim = Three(out _, out _, out _);
        sim.Join(0x100, 0x100, free: false);
        sim.Join(0x100, 0x200, free: false);
        sim.Join(0x100, 0x300, free: false);
        sim.Join(0x100, 0x999, free: false);

        sim.Run(10);

        Assert.DoesNotContain(sim.Sent, s => s.Contains("выйти"));
        Assert.Contains(sim.Decisions, d => d.Warning is { } w && w.Contains("посторонние"));
    }

    [Fact]
    public void Random_loot_rebuild_is_not_repeated_endlessly()
    {
        var sim = Three(out _, out _, out _);
        var rebuilt = new List<bool>();
        for (var i = 0; i < 4; i++)
        {
            // Каждый раз пати снова со случайным лутом («команда не помогла»)
            foreach (var t in sim.Tabs)
                sim.Leave(t.Wid);
            sim.Join(0x100, 0x100, free: false);
            sim.Join(0x100, 0x200, free: false);
            sim.Join(0x100, 0x300, free: false);
            sim.Sent.Clear();
            sim.Run(4);
            rebuilt.Add(sim.Sent.Any(s => s.Contains("выйти")));
            sim.Now += TimeSpan.FromMinutes(1);
        }

        Assert.Equal([true, true, false, false], rebuilt);
    }

    [Fact]
    public void Leader_logged_out_old_snapshot_and_lagging_tab_do_not_break_the_party()
    {
        var sim = Three(out _, out _, out var c);
        sim.Run(10);
        Assert.True(sim.InSameParty("Альфа", "Бета", "Гамма"));
        c.Lag = true; // снимок Гаммы у остальных запаздывает на тик

        // Альфа закрыл клиент: сервер передал лидерство Бете, а снимок Альфы у остальных ещё 3 с «в пати, лидер Альфа»
        sim.LogOut("Альфа", staleSeconds: 3);
        var before = sim.Sent.Count;
        sim.Run(8);

        Assert.DoesNotContain(sim.Sent.Skip(before), s => s.Contains("выйти"));
        Assert.True(sim.InSameParty("Бета", "Гамма"));
        Assert.Equal(0x200u, sim.PartyOf(0x300)!.Leader);
    }

    [Fact]
    public void Smaller_party_is_left_only_when_it_stays_smaller_for_two_seconds()
    {
        var sim = Three(out _, out _, out _);
        sim.Join(0x100, 0x100);
        sim.Join(0x100, 0x200);
        sim.Join(0x300, 0x300);
        sim.Join(0x300, 0x400, true);
        sim.Add("Дельта", 0x400);
        sim.Book("Дельта");

        sim.Step();
        Assert.DoesNotContain(sim.Sent, s => s.Contains("выйти"));
        Assert.Contains(sim.Decisions, d => d.Status.Contains("сверяю составы"));
        sim.Run(3);
        Assert.Contains("Гамма: выйти из пати", sim.Sent);
    }

    [Fact]
    public void Invite_resent_with_same_number_after_three_failures_is_accepted_when_the_guest_recovers()
    {
        var sim = new Sim();
        sim.Add("Альфа", 0x100);
        var b = sim.Add("Бета", 0x200);
        sim.Book("Альфа");
        sim.Book("Бета");
        b.IgnoresAccepts = true;

        sim.Run(15);
        Assert.Equal(3, sim.Sent.Count(s => s.StartsWith("Бета: принять")));
        b.IgnoresAccepts = false;
        sim.Run(40);

        // Номер приглашения тот же (пати у лидера не распадалась), но это уже другое приглашение: три попытки — заново
        Assert.True(sim.InSameParty("Альфа", "Бета"));
        Assert.Equal(4, sim.Sent.Count(s => s.StartsWith("Бета: принять")));
    }

    [Fact]
    public void Random_loot_rebuild_that_did_not_help_is_not_repeated_in_the_same_episode()
    {
        var sim = Three(out _, out _, out _);
        for (var circle = 0; circle < 3; circle++)
        {
            foreach (var t in sim.Tabs)
                sim.Leave(t.Wid);
            sim.Join(0x100, 0x100, free: false);
            sim.Join(0x100, 0x200, free: false);
            sim.Join(0x100, 0x300, free: false);
            sim.Sent.Clear();
            sim.Run(4);

            // Первый круг — пересборка; следующие без паузы — команда лута «не помогла», выходить больше нельзя
            Assert.Equal(circle == 0, sim.Sent.Any(s => s.Contains("выйти")));
        }
    }

    [Fact]
    public void Random_loot_is_not_rebuilt_when_it_is_seen_for_less_than_two_seconds()
    {
        var sim = Three(out _, out _, out _);
        sim.Join(0x100, 0x100, free: false);
        sim.Join(0x100, 0x200, free: false);
        sim.Join(0x100, 0x300, free: false);

        sim.Run(1);
        sim.PartyOf(0x100)!.Free = true; // у только что созданной пати поле лута на миг было нулевым
        sim.Run(6);

        Assert.DoesNotContain(sim.Sent, s => s.Contains("выйти"));
    }

    [Fact]
    public void Random_loot_party_led_by_a_stopped_tab_is_not_rebuilt_only_warned()
    {
        var sim = Three(out var a, out _, out _);
        sim.Join(0x100, 0x100, free: false);
        sim.Join(0x100, 0x200, free: false);
        sim.Join(0x100, 0x300, free: false);
        a.Started = false;

        sim.Run(10);

        Assert.DoesNotContain(sim.Sent, s => s.Contains("выйти"));
        Assert.True(sim.InSameParty("Альфа", "Бета", "Гамма"));
        Assert.Contains(sim.Decisions, d => d.Warning is { } w && w.Contains("не запущен"));
    }

    [Fact]
    public void Stopped_tabs_are_not_a_reason_to_wait_and_party_counts_as_assembled()
    {
        var sim = Three(out _, out _, out var c);
        sim.Run(10);
        c.Started = false;

        sim.Run(1);

        // Решают двое запущенных: решение Альфы — предпоследнее
        Assert.Equal("пати собрана", sim.Decisions[sim.Decisions.Count - 2].Status);
    }

    [Fact]
    public void Old_accept_records_are_dropped()
    {
        var sim = Three(out var a, out _, out _);
        a.Memory.Accepts[(0x1, 1, sim.Now)] = (1, sim.Now - TimeSpan.FromMinutes(3));
        a.Memory.Accepts[(0x1, 2, sim.Now)] = (1, sim.Now);

        sim.Step();

        Assert.Single(a.Memory.Accepts);
    }

    [Fact]
    public void Without_group_name_there_are_no_members()
        => Assert.Empty(new GroupBoard().Members("  "));

    [Fact]
    public void Removing_the_party_leader_from_the_group_does_not_break_the_party_of_the_others()
    {
        var sim = Three(out _, out _, out _);
        sim.Run(15);
        Assert.True(sim.InSameParty("Альфа", "Бета", "Гамма"));

        // Убрали лидера пати: книга уже без него, а в игре он выйдет через миг — игра отдаст лидерство следующему
        sim.Board.SetGroups([new GroupInfo { Id = 1, Server = "s", Members = ["Бета", "Гамма"] }]);
        sim.By("Альфа").InGroup = false;
        sim.Step();
        sim.Leave(0x100);
        sim.Run(8);

        Assert.DoesNotContain(sim.Sent, s => s.StartsWith("Бета: выйти") || s.StartsWith("Гамма: выйти"));
        Assert.True(sim.InSameParty("Бета", "Гамма"));
        Assert.Equal(0x200u, sim.PartyOf(0x300)!.Leader);
    }

    [Fact]
    public void A_foreign_party_with_own_members_is_still_left_when_the_leader_does_not_change()
    {
        var sim = Three(out _, out _, out _);
        sim.Run(15);
        sim.Board.SetGroups([new GroupInfo { Id = 1, Server = "s", Members = ["Бета", "Гамма"] }]);
        sim.By("Альфа").InGroup = false;
        sim.By("Альфа").Started = false;

        sim.Run(8);

        // Альфа остался лидером чужой для них пати, и она не распалась: спустя 2 с оба выходят
        Assert.Contains("Бета: выйти из пати", sim.Sent);
    }

    [Fact]
    public void Leadership_is_not_returned_when_the_switch_is_off_but_an_explicit_request_still_passes()
    {
        var sim = Three(out _, out _, out _);
        sim.Board.SetGroups([new GroupInfo { Id = 1, Server = "s", Members = ["Альфа", "Бета", "Гамма"], KeepLeader = false }]);
        sim.Join(0x200, 0x200);
        sim.Join(0x200, 0x100);
        sim.Join(0x200, 0x300);

        sim.Run(8);
        Assert.DoesNotContain(sim.Sent, s => s.Contains("лидерство"));

        sim.Board.RequestLeader(Group, sim.Now);
        sim.Run(5);

        Assert.Single(sim.Sent, s => s.Contains("лидерство"));
        Assert.Equal(0x100u, sim.PartyOf(0x300)!.Leader);
        Assert.False(sim.Board.LeaderRequested(Group, sim.Now));
    }
}
