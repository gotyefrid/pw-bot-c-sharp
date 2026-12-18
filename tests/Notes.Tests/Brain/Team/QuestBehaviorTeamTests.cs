using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.Brain;
using Notes.Core.Brain.Group;
using Notes.Core.Brain.Team;
using Notes.Core.GameFiles;
using Notes.Core.Logging;
using Notes.Core.Profiles;
using Notes.Core.Settings;
using Notes.Core.World;
using Notes.Tests.Fakes;
using Xunit;

namespace Notes.Tests.Brain.Team;

/// <summary>
/// Бот заданий в группе (часть 3а): кладёт свои факты на табло каждый ход, а общий шаг только прикидывает — в лог; ходит, как одиночка.
/// </summary>
public class QuestBehaviorTeamTests
{
    private const uint Elder = 2206, Moth = 1000;

    private readonly FakeWorld _world = new() { Name = "Альфа", Quests = [KillMoths()], AvailableQuests = [] };
    private readonly FakeActions _actions = new();
    private readonly BotSettings _settings = new();
    private readonly List<LogEntry> _log = [];
    private readonly TeamBoard _team = new();
    private readonly GroupBoard _groups = new();
    private IBotRunner? _brain;

    private sealed class ListSink(List<LogEntry> entries) : ILogSink
    {
        public void Write(LogEntry entry) => entries.Add(entry);
    }

    public QuestBehaviorTeamTests()
    {
        _settings.Pet.Enabled = false;
        _settings.Potions.MpPercent = 0;
        _world.AddSkill(_settings.Combat.AttackSkillId);
        _world.Npcs.Add(new NpcInfo(0x80103F91, 0x80103F91, NpcKind.Npc, NpcState.Standing, 0, new Position(30, 0, 0), "Старейшина", 0) { Tid = (int)Elder });
        _world.Npcs.Add(new NpcInfo(0x80200001, 0x80200001, NpcKind.Mob, NpcState.Standing, 0, new Position(10, 0, 0), "Мотылёк", 0) { Tid = (int)Moth });
        _groups.SetGroups([new GroupInfo { Id = 1, Server = "comeback146", Members = ["Альфа", "Бета"] }]);
    }

    private static QuestInfo KillMoths() => new(1204, "Мотыльки", 0, QuestGoals.Kill, Elder, [new QuestTarget(Moth, 10, 3)], []);

    private IBotRunner Brain => _brain ??= BotModes.Create(BotMode.LevelUp,
        new ActionRunner(new GameControl(_actions, driver: new FakeDriver(_actions, _world)), NullLogger.Instance), new ClassSkills(), _settings,
        new Logger { MinLevel = LogLevel.Debug }.AddSink(new ListSink(_log)).For("мозг"), random: new Random(1),
        quests: new QuestGuide(GuidePoints.Empty), groups: _groups, team: _team, land: FakeLand.Flat());

    private void Tick(double seconds = 0.25) => Brain.Tick(_world.Wait(seconds).Snapshot());

    // Бета: задание у неё не взято, игра его даёт — шаг «взять»
    private void Beta() => _team.Publish(new QuestFacts("Бета", _world.Time, 10, null, new Position(0, 0, 0), true,
        [new TeamStep(QuestStepKind.Take, 1204, "«Мотыльки»", 1204, null, false, null)], [], new Dictionary<int, uint>(), [], null));

    [Fact]
    public void PublishesFacts_LogsGuess_WalksAlone()
    {
        Tick();
        Tick();
        var mine = Assert.Single(_team.Of(["Альфа"], _world.Time));
        Assert.Equal([(QuestStepKind.Do, 1204)], mine.Steps.Select(s => (s.Kind, s.Quest)));
        Assert.DoesNotContain(_log, e => e.Message.Contains("общий шаг"));

        Beta();
        Tick();

        Assert.Contains(_log, e => e.Message == "Группа 1: общий шаг был бы — взять «Мотыльки» (нужно: Бета) — Альфа сделал, Бета нужен");
        // Ходит сам: бьёт своих мотыльков, к NPC за Бетой не идёт
        Assert.Contains(_actions.Calls, c => c.StartsWith("select"));
        Assert.DoesNotContain(_actions.Calls, c => c.StartsWith("npc-hello"));
    }

    [Fact]
    public void SameGuess_LoggedEvery30Seconds()
    {
        Tick();
        for (var i = 0; i < 20; i++)
        {
            Beta();
            Tick(1);
        }

        Assert.Single(_log, e => e.Message.StartsWith("Группа 1: общий шаг"));
        for (var i = 0; i < 12; i++)
        {
            Beta();
            Tick(1);
        }
        Assert.Equal(2, _log.Count(e => e.Message.StartsWith("Группа 1: общий шаг")));
    }
}
