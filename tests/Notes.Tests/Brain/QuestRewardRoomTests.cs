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

namespace Notes.Tests.Brain;

/// <summary>
/// Место под награду перед сдачей: хватает — сдаёт; нет — просит банк и продажу освободить и ждёт; всё равно нет — откладывает
/// задание «нет места в сумке под награду», один раз в Telegram; в группе остальные сдают.
/// </summary>
public sealed class QuestRewardRoomTests
{
    private const uint Elder = 2206, Moth = 1000, Reward = 5000;

    private readonly FakeWorld _world = new() { Name = "Альфа", AvailableQuests = [] };
    private readonly FakeActions _actions = new() { Capabilities = Capabilities.All.Without(Capability.RemoteSell, "тест") };
    private readonly BotSettings _settings = NewSettings();
    private readonly List<LogEntry> _log = [];
    private readonly List<string> _alerts = [];
    private IBotRunner? _brain;

    private sealed class ListSink(List<LogEntry> entries) : ILogSink
    {
        public void Write(LogEntry entry) => entries.Add(entry);
    }

    public QuestRewardRoomTests() => Prepare(_world, _settings);

    private static BotSettings NewSettings()
    {
        var settings = new BotSettings();
        settings.Pet.Enabled = false;
        settings.Potions.MpPercent = 0;
        return settings;
    }

    // Мотыльки убиты, Старейшина рядом
    private static void Prepare(FakeWorld world, BotSettings settings)
    {
        world.Quests = [KillMoths(rewards: 1)];
        world.AddSkill(settings.Combat.AttackSkillId);
        world.Npcs.Add(new NpcInfo(0x801000FD, 0x801000FD, NpcKind.Npc, NpcState.Standing, 0, new Position(2, 0, 0), "Старейшина", 0) { Tid = (int)Elder });
    }

    private static QuestInfo KillMoths(int rewards)
        => new(1204, "Мотыльки", 0, QuestGoals.Kill, Elder, [new QuestTarget(Moth, 10, 10)], [])
        {
            RewardChoices = [Enumerable.Range(0, rewards).Select(i => new RewardItem(Reward + (uint)i, 1)).ToList()],
        };

    private IBotRunner Brain => _brain ??= BotModes.Create(BotMode.LevelUp,
        new ActionRunner(new GameControl(_actions), NullLogger.Instance), new ClassSkills(), _settings,
        new Logger { MinLevel = LogLevel.Debug }.AddSink(new ListSink(_log)).For("мозг"), random: new Random(1),
        quests: new QuestGuide(new GuidePoints(new Dictionary<int, List<Position>>())), alert: _alerts.Add,
        catalog: () => new GearCatalog(_ => null, _ => [], _ => 0));

    private void Tick(double seconds = 0.25) => Brain.Tick(_world.Wait(seconds).Snapshot());

    private static InventoryItem Item(int slot, uint tid, string name, string? group = null)
        => new(slot, tid, 8, 1, null, null) { Name = name, Group = group, Price = 10, MaxCount = 1 };

    // Сумка на 12 ячеек, занято столько (гравий не из списков)
    private void Fill(int taken, params InventoryItem[] first)
    {
        _world.BagSlots = 12;
        _world.Bag.AddRange(first);
        for (var slot = first.Length; _world.Bag.Count < taken; slot++)
            _world.Bag.Add(Item(slot, 805, "Гравий"));
    }

    private bool Returned => _actions.Calls.Contains("return-task 1204");

    [Fact]
    public void EnoughRoom_HandsIn()
    {
        Fill(11);

        Tick();
        Tick(1.1);

        Assert.True(Returned);
        Assert.Empty(_alerts);
    }

    // Награда — 5 вещей, свободно 4 (порог «почти полна» не сработал бы): продажа освобождает место у торговца рядом — сдаёт
    [Fact]
    public void ShortOfRoom_SellsJunkThenHandsIn()
    {
        _world.Quests = [KillMoths(rewards: 5)];
        _world.Npcs.Add(new NpcInfo(0x5000, 0x5000, NpcKind.Npc, NpcState.Standing, 0, new Position(3, 0, 0), "Торговец", 0) { Tid = 2192, Shop = [] });
        _settings.Loot.SellNames = ["Предметы ДК"];
        Fill(8, Item(0, 8137, "Мягкое сухожилие", "Предметы ДК"));

        for (var i = 0; i < 4; i++)
            Tick(0.5);
        Assert.False(Returned);
        Assert.Contains("sell 0x1", _actions.Calls);

        _world.Bag.RemoveAt(0);
        for (var i = 0; i < 4; i++)
            Tick(0.5);

        Assert.True(Returned);
        Assert.Empty(_alerts);
    }

    // Освободить нечем — задание отложено, Telegram один раз; и после — не ждёт заново и не сдаёт
    [Fact]
    public void StillNoRoom_DefersQuestAndAlertsOnce()
    {
        Fill(12);

        for (var i = 0; i < 8; i++)
            Tick(1);

        Assert.False(Returned);
        Assert.Single(_alerts);
        Assert.Contains("нет места в сумке под награду", _alerts[0]);
        var report = Brain.Part<IQuestReport>()!.Report!;
        Assert.Contains(report.Deferred, h => h.Id == 1204 && h.Why == "нет места в сумке под награду" && h.Until is not null);

        for (var i = 0; i < 30; i++)
            Tick(1);
        Assert.False(Returned);
        Assert.Single(_alerts);
        Assert.Single(_log, e => e.Message.Contains("под награду нужно свободных ячеек"));
    }

    // Место освободилось игроком — после отсрочки сдаёт
    [Fact]
    public void RoomFreedLater_HandsInAfterDeferral()
    {
        Fill(12);
        for (var i = 0; i < 8; i++)
            Tick(1);
        Assert.False(Returned);

        _world.Bag.RemoveAt(0);
        Tick(301);
        Tick(1.1);

        Assert.True(Returned);
    }

    // В группе: у Альфы нет места — она «не может», Бета сдаёт
    [Fact]
    public void Group_NoRoomMemberCannot_OthersHandIn()
    {
        var team = new TeamBoard();
        var groups = new GroupBoard();
        groups.SetGroups([new GroupInfo { Id = 1, Server = "comeback146", Members = ["Альфа", "Бета"], WaitMinutes = 10 }]);
        var beta = new FakeWorld { Name = "Бета", Wid = 0x200, AvailableQuests = [] };
        var betaSettings = NewSettings();
        Prepare(beta, betaSettings);
        var betaActions = new FakeActions();
        var betaBrain = BotModes.Create(BotMode.LevelUp, new ActionRunner(new GameControl(betaActions), NullLogger.Instance), new ClassSkills(),
            betaSettings, NullLogger.Instance, random: new Random(1), quests: new QuestGuide(new GuidePoints(new Dictionary<int, List<Position>>())),
            groups: groups, team: team);
        _brain = BotModes.Create(BotMode.LevelUp, new ActionRunner(new GameControl(_actions), NullLogger.Instance), new ClassSkills(), _settings,
            new Logger { MinLevel = LogLevel.Debug }.AddSink(new ListSink(_log)).For("мозг"), random: new Random(1),
            quests: new QuestGuide(new GuidePoints(new Dictionary<int, List<Position>>())), alert: _alerts.Add, groups: groups, team: team);
        Fill(12);

        for (var i = 0; i < 12; i++)
        {
            Tick(1);
            betaBrain.Tick(beta.Wait(1).Snapshot());
        }

        Assert.False(Returned);
        Assert.Contains("return-task 1204", betaActions.Calls);
        Assert.Single(_alerts);
    }
}
