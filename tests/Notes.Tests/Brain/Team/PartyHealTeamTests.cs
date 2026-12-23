using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.Brain;
using Notes.Core.Brain.Follow;
using Notes.Core.Brain.Group;
using Notes.Core.Brain.Team;
using Notes.Core.GameFiles;
using Notes.Core.Logging;
using Notes.Core.Profiles;
using Notes.Core.Settings;
using Notes.Core.Travel;
using Notes.Core.World;
using Notes.Tests.Fakes;
using Xunit;

namespace Notes.Tests.Brain.Team;

/// <summary>
/// Лекарь в заданиях группой (этап 4г), три мозга «Выполнения квестов» на одном табло окна: лекарь лечит раненого посреди боя;
/// погибшего воскрешает — тот принимает и встаёт на месте; лекарь сам мёртв — погибший встаёт в ближнем городе.
/// </summary>
public class PartyHealTeamTests
{
    private const int Heal = 115, Prayer = 18;
    private const uint Elder = 2206, Moth = 1000;

    private static readonly ClassSkills Skills = new() { Heal = [new HealDefault { Skill = Heal, Below = 50 }], Revive = [Prayer] };

    private readonly TeamBoard _team = new();
    private readonly GroupBoard _groups = new();
    private readonly LeaderBoard _leaders = new();
    private readonly List<Member> _members = [];
    // false — скилл лекаря не проходит (сервер молча отклонил каст по чужому): ни перезарядки, ни лечения
    private bool _lands = true;

    private sealed class ListSink(List<LogEntry> entries) : ILogSink
    {
        public void Write(LogEntry entry) => entries.Add(entry);
    }

    private sealed record Member(FakeWorld World, FakeActions Actions, IBotRunner Brain, List<LogEntry> Log)
    {
        public bool Logged(string text) => Log.Any(e => e.Message.Contains(text));
    }

    public PartyHealTeamTests()
        => _groups.SetGroups([new GroupInfo { Id = 1, Server = "comeback146", Members = ["Альфа", "Бета", "Гамма"] }]);

    private static QuestInfo KillMoths() => new(1204, "Мотыльки", 0, QuestGoals.Kill, Elder, [new QuestTarget(Moth, 10, 3)], []);

    private Member Add(string nick, uint wid, Position at, bool healer = false, bool revives = true)
    {
        var world = new FakeWorld { Name = nick, Wid = wid, Position = at, Hp = 1000, MaxHp = 1000, Quests = [KillMoths()], AvailableQuests = [] };
        var actions = new FakeActions();
        var settings = new BotSettings();
        settings.Pet.Enabled = false;
        settings.PartyHeal.Revive = revives;
        settings.Potions.UseHp = false;
        settings.Potions.MpPercent = 0;
        world.AddSkill(settings.Combat.AttackSkillId);
        if (healer)
        {
            world.AddSkill(Heal);
            world.AddSkill(Prayer);
        }
        world.Npcs.Add(new NpcInfo(0x80103F91, 0x80103F91, NpcKind.Npc, NpcState.Standing, 0, new Position(-30, 0, 0), "Старейшина", 0) { Tid = (int)Elder });
        var log = new List<LogEntry>();
        var guide = new QuestGuide(new GuidePoints(new Dictionary<int, List<Position>> { [(int)Moth] = [new Position(50, 0, 0)] }));
        var member = new Member(world, actions,
            BotModes.Create(BotMode.LevelUp,
                new ActionRunner(new GameControl(actions, driver: new FakeDriver(actions, world) { Teleport = true }), NullLogger.Instance), Skills,
                settings, new Logger { MinLevel = LogLevel.Debug }.AddSink(new ListSink(log)).For("мозг"), random: new Random(1),
                quests: guide, leaders: _leaders, groups: _groups, team: _team, land: FakeLand.Flat()), log);
        _members.Add(member);
        return member;
    }

    // Ход всех по очереди: пати у всех — все трое с HP и местом, табло окна — свежие снимки. Скилл лекаря «долетает»:
    // лечение поднимает HP цели, воскрешение даёт ей «вас воскрешают»
    private void Round(double seconds = 0.5)
    {
        foreach (var m in _members)
        {
            m.World.Party = new PartyInfo(_members[0].World.Wid, _members.Select(o => o == m
                ? new PartyMember(o.World.Wid, "", 10, 0, 0, 0, 0, null)
                : new PartyMember(o.World.Wid, o.World.Name, 10, o.World.Hp, o.World.MaxHp, 100, 100, o.World.Position)).ToList());
            var w = m.World.Wait(seconds).Snapshot();
            _leaders.Publish(w);
            var calls = m.Actions.Calls.Count;
            m.Brain.Tick(w);
            foreach (var call in m.Actions.Calls.Skip(calls).Where(c => c.StartsWith("select ")))
                m.World.TargetWid = Convert.ToUInt32(call.Split(' ')[1], 16);
            if (m.Actions.Calls.Skip(calls).Contains("unselect"))
                m.World.TargetWid = 0;
            foreach (var call in m.Actions.Calls.Skip(calls).Where(c => c.StartsWith("cast ")))
            {
                var parts = call.Split(' ');
                var (skill, wid) = (int.Parse(parts[1]), Convert.ToUInt32(parts[2], 16));
                // По участнику не в цели сервер каст молча не принимает
                if (skill != Heal && skill != Prayer || !_lands || wid != m.World.Wid && wid != m.World.TargetWid)
                    continue;
                m.World.SetCooldown(skill, 3000);
                var target = _members.Single(o => o.World.Wid == wid).World;
                if (skill == Heal)
                    target.Hp = target.MaxHp;
                else
                    target.ReviveOffered = true;
            }
        }
    }

    // Каст по участнику не проходит — лекарь не держит ход вечно: 20 с его не лечит, потом снова
    [Fact]
    public void HealThatDoesNotLand_IsPaused()
    {
        _lands = false;
        var alpha = Add("Альфа", 0x100, new Position(50, 0, 0), healer: true);
        var beta = Add("Бета", 0x200, new Position(55, 0, 0));
        Add("Гамма", 0x300, new Position(52, 0, 0));
        Round();
        beta.World.Hp = 300;

        // 8 с ждём подтверждения каста, дальше пауза
        for (var i = 0; i < 20; i++)
            Round();
        Assert.True(alpha.Logged("не прошло"));
        Assert.True(alpha.Logged("20 с его не лечу"));
        var casts = alpha.Actions.Calls.Count(c => c == $"cast {Heal} 200");
        Assert.Equal(1, casts);
        Assert.DoesNotContain("лечу", alpha.Brain.Status);

        // Пауза кончилась (каст ~0,5 с + 8 с ожидания + 20 с) — пробует снова
        for (var i = 0; i < 20; i++)
            Round();
        Assert.Equal(1, alpha.Actions.Calls.Count(c => c == $"cast {Heal} 200"));
        for (var i = 0; i < 20; i++)
            Round();
        Assert.Equal(2, alpha.Actions.Calls.Count(c => c == $"cast {Heal} 200"));
    }

    [Fact]
    public void Wounded_InFight_IsHealed()
    {
        var alpha = Add("Альфа", 0x100, new Position(50, 0, 0), healer: true);
        var beta = Add("Бета", 0x200, new Position(55, 0, 0));
        Add("Гамма", 0x300, new Position(52, 0, 0));
        beta.World.Npcs.Add(new NpcInfo(0x80200001, 0x80200001, NpcKind.Mob, NpcState.Attacking, 0x200, new Position(57, 0, 0), "Мотылёк", 0) { Tid = (int)Moth });
        Round();
        beta.World.Hp = 300;

        for (var i = 0; i < 4 && beta.World.Hp < 1000; i++)
            Round();

        Assert.Contains($"cast {Heal} 200", alpha.Actions.Calls);
        Assert.True(alpha.Logged("Лечу Бета (HP 30 %)"));
        Assert.Equal(1000, beta.World.Hp);
    }

    [Fact]
    public void Dead_IsRevivedByHealer_AcceptsAndGoesOn()
    {
        var alpha = Add("Альфа", 0x100, new Position(50, 0, 0), healer: true);
        var beta = Add("Бета", 0x200, new Position(60, 0, 0));
        Add("Гамма", 0x300, new Position(52, 0, 0));
        Round();
        beta.World.Hp = 0;

        for (var i = 0; i < 10 && !beta.Actions.Calls.Contains("revive-accept"); i++)
            Round();
        Assert.True(alpha.Logged("Воскрешу Бета: обещание на табло"));
        Assert.Contains($"cast {Prayer} 200", alpha.Actions.Calls);
        Assert.Contains("revive-accept", beta.Actions.Calls);

        (beta.World.Hp, beta.World.ReviveOffered) = (100, false);
        for (var i = 0; i < 8; i++)
            Round();
        Assert.True(beta.Logged("Воскрешён на месте — дальше ведут задания"));
        Assert.DoesNotContain("revive-town", beta.Actions.Calls);
    }

    // «Воскрешать» у лекаря выключено — погибший это знает с табло заданий и не ждёт
    [Fact]
    public void HealerSwitchedOff_TheDeadGoesToTownAtOnce()
    {
        Add("Альфа", 0x100, new Position(50, 0, 0), healer: true, revives: false);
        var beta = Add("Бета", 0x200, new Position(60, 0, 0));
        Add("Гамма", 0x300, new Position(52, 0, 0));
        Round();
        beta.World.Hp = 0;

        for (var i = 0; i < 6; i++)
            Round();

        Assert.Contains("revive-town", beta.Actions.Calls);
    }

    // Обе попытки не прошли (по 10 с и 20 с паузы между ними) — погибший не ждёт до конца срока (60 с)
    [Fact]
    public void HealerGaveUp_TheDeadGoesToTown()
    {
        _lands = false;
        var alpha = Add("Альфа", 0x100, new Position(50, 0, 0), healer: true);
        var beta = Add("Бета", 0x200, new Position(60, 0, 0));
        Add("Гамма", 0x300, new Position(52, 0, 0));
        Round();
        beta.World.Hp = 0;

        for (var i = 0; i < 70; i++)
            Round();
        Assert.DoesNotContain("revive-town", beta.Actions.Calls);
        for (var i = 0; i < 36; i++)
            Round();

        Assert.Equal(2, alpha.Actions.Calls.Count(c => c == $"cast {Prayer} 200"));
        Assert.Contains("revive-town", beta.Actions.Calls);
        Assert.True(beta.Logged("Альфа больше не воскрешает"));
    }

    [Fact]
    public void HealerDead_TheDeadGoesToTown()
    {
        var alpha = Add("Альфа", 0x100, new Position(50, 0, 0), healer: true);
        var beta = Add("Бета", 0x200, new Position(60, 0, 0));
        Add("Гамма", 0x300, new Position(52, 0, 0));
        Round();
        alpha.World.Hp = 0;
        beta.World.Hp = 0;

        for (var i = 0; i < 10; i++)
            Round();

        Assert.DoesNotContain(alpha.Actions.Calls, c => c.StartsWith($"cast {Prayer}"));
        Assert.Contains("revive-town", beta.Actions.Calls);
        Assert.True(beta.Logged("Воскресить некому — встаю в ближнем городе"));
    }
}
