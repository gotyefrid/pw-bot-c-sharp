using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.Brain.Group;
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
    private const string Group = "Тест";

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
            public KeeperMemory Memory { get; } = new();
            public bool FreeLootNext { get; set; }
            public List<(uint Leader, uint Id, DateTime At)> Invites { get; } = [];
            public bool IgnoresAccepts { get; set; }
        }

        public sealed class Party(uint leader)
        {
            public uint Leader { get; set; } = leader;
            public List<uint> Members { get; } = [leader];
            public bool Free { get; set; }
        }

        public readonly GroupBoard Board = new();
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

        public void LogOut(string nick)
        {
            var tab = By(nick);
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

        private IReadOnlyList<KeeperMate> Mates(Tab me)
            => Tabs.Where(t => t.InGroup).Select(t => new KeeperMate(t.Nick, t.Started, t == me || t.Online ? Snapshot(t) : null)).ToList();

        /// <summary>Один шаг: каждая запущенная вкладка на связи решает по своему снимку и отправляет команду; потом проходит 250 мс.</summary>
        public void Step()
        {
            foreach (var tab in Tabs.Where(t => t.InGroup && t.Started && t.Online).ToList())
            {
                PartyKeeper.Settle(Snapshot(tab), Mates(tab), Board);
                var decision = PartyKeeper.Decide(Snapshot(tab), Group, Mates(tab), Board, tab.Memory, Now, busy: false);
                Decisions.Add(decision);
                if (decision.Action is null)
                    continue;

                Sent.Add($"{tab.Nick}: {decision.Action.Name}");
                PartyKeeper.Sent(decision, tab.Nick, Board, tab.Memory, Now);
                Apply(tab, decision);
                if (tab.Memory is { } m && PartyOf(tab.Wid) is not null)
                    m.LootSent = false;
            }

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
                    var (leader, id) = decision.Invite!.Value;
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
            sim.Board.Report(t.Nick, Group, true);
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
    public void Leader_lost_new_leader_calls_the_returned_one_and_there_is_no_fixed_chief()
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

        Assert.True(sim.InSameParty("Альфа", "Бета", "Гамма"));
        Assert.Equal(0x200u, sim.PartyOf(0x100)!.Leader);
        Assert.Contains("Бета: пригласить в пати Альфа", sim.Sent);
        Assert.DoesNotContain(sim.Sent, s => s.StartsWith("Бета: выйти") || s.StartsWith("Гамма: выйти"));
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
        sim.Board.Report("Альфа", Group, true);
        sim.Board.Report("Бета", Group, true);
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
        sim.Board.Report("Дельта", Group, true);
        // Гамма с Дельтой — две пати по два, ничья: остаётся та, чей лидер раньше по списку (Альфа)
        sim.Run(40);

        Assert.True(sim.InSameParty("Альфа", "Бета", "Гамма", "Дельта"));
        Assert.Equal(0x100u, sim.PartyOf(0x300)!.Leader);
        Assert.Contains("Гамма: выйти из пати", sim.Sent);
    }

    [Fact]
    public void Smaller_party_loses_to_bigger_one()
    {
        var sim = Three(out _, out _, out _);
        sim.Join(0x200, 0x200);
        sim.Join(0x200, 0x300);
        sim.Run(1);

        // Пати Беты с Гаммой (2) больше, чем пати Альфы без пати (0) — Альфа не звал бы: он сам не зовущий
        Assert.Equal(0x200u, sim.PartyOf(0x300)!.Leader);
        sim.Run(40);

        Assert.True(sim.InSameParty("Альфа", "Бета", "Гамма"));
        Assert.Equal(0x200u, sim.PartyOf(0x100)!.Leader);
        Assert.Contains("Бета: пригласить в пати Альфа", sim.Sent);
    }

    [Fact]
    public void Old_invite_before_our_send_is_not_accepted()
    {
        var sim = new Sim();
        var a = sim.Add("Альфа", 0x100);
        var b = sim.Add("Бета", 0x200);
        sim.Board.Report("Альфа", Group, true);
        sim.Board.Report("Бета", Group, true);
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
        sim.Board.Report("Альфа", Group, true);
        sim.Board.Report("Бета", Group, true);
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
        sim.Board.Report("Альфа", Group, true);
        sim.Board.Report("Бета", Group, true);
        b.IgnoresAccepts = true; // не принимает — зовущий пробует снова, но не чаще

        sim.Run(100);

        var invites = sim.Sent.Count(s => s == "Альфа: пригласить в пати Бета");
        Assert.InRange(invites, 3, 4);
    }

    [Theory]
    [InlineData("stopped", "бот не запущен")]
    [InlineData("offline", "жду вернувшихся")]
    [InlineData("map", "на другой карте")]
    [InlineData("party", "ещё в другой пати")]
    public void Guest_who_cannot_be_invited_is_waited_for_with_a_reason(string why, string text)
    {
        var sim = new Sim();
        sim.Add("Альфа", 0x100);
        var b = sim.Add("Бета", 0x200);
        sim.Board.Report("Альфа", Group, true);
        sim.Board.Report("Бета", Group, true);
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
        sim.Board.Report("Альфа", Group, true);
        sim.Board.Report("Бета", Group, true);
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
        sim.Board.Report("Альфа", Group, true);
        sim.Board.Report("Бета", Group, true);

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
            sim.Run(2);
            rebuilt.Add(sim.Sent.Any(s => s.Contains("выйти")));
            sim.Now += TimeSpan.FromMinutes(1);
        }

        Assert.Equal([true, true, false, false], rebuilt);
    }

    [Fact]
    public void Without_group_name_there_are_no_members()
        => Assert.Empty(new GroupBoard().Members("  "));
}
