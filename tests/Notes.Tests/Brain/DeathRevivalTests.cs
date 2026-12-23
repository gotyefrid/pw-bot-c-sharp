using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.Brain;
using Notes.Core.Brain.Follow;
using Notes.Core.Brain.Team;
using Notes.Core.Logging;
using Notes.Core.Profiles;
using Notes.Core.Settings;
using Notes.Core.World;
using Notes.Tests.Fakes;
using Xunit;

namespace Notes.Tests.Brain;

/// <summary>
/// Смерть в заданиях группой (этап 4б): прежде «Ближнего города» — дать лекарю пати воскресить. Воскрешают — принять и встать на
/// месте; кто-то берётся — ждать «Ждать воскрешения» группы; некому 3 с, он пропал или время вышло — город.
/// </summary>
public class DeathRevivalTests
{
    private const int Prayer = 18;
    private const uint PriestWid = 0x200;
    private static readonly MapInfo World = new(1, "world", null), Dungeon = new(8, "a08", null);

    private readonly FakeWorld _world = new() { Name = "Гамма", Wid = 0x300, Position = new Position(50, 0, 0) };
    private readonly FakeActions _actions = new();
    private readonly LeaderBoard _leaders = new();
    private readonly TeamBoard _team = new();
    private readonly List<LogEntry> _log = [];
    private TimeSpan _wait = TimeSpan.FromSeconds(60);
    private bool _inGroup = true;
    private string? _stop;
    private IBotRunner? _brain;

    private sealed class ListSink(List<LogEntry> entries) : ILogSink
    {
        public void Write(LogEntry entry) => entries.Add(entry);
    }

    private IBotRunner Brain
    {
        get
        {
            if (_brain is not null)
                return _brain;
            var context = new BrainContext(new ActionRunner(new GameControl(_actions), NullLogger.Instance), new ClassSkills { Revive = [Prayer] },
                new Logger { MinLevel = LogLevel.Debug }.AddSink(new ListSink(_log)).For("мозг"), new Random(1)) { Settings = new BotSettings() };
            var afterDeath = new DeathReturnBehavior(reviveOnly: _ => _inGroup, revival: new Revival(_leaders, _team, _ => _wait));
            _brain = new BotBrain(context, [afterDeath], afterDeath);
            _brain.StopRequested += reason => _stop = reason;
            return _brain;
        }
    }

    // Жрец в пати и на табло окна: живой, скилл воскрешения выучен, рядом
    private void PriestNear(bool alive = true, float distance = 20, bool? revives = null, bool knows = true, MapInfo? map = null, bool skillsRead = true)
    {
        _world.Party = new PartyInfo(_world.Wid, [new PartyMember(_world.Wid, "", 10, 0, 500, 0, 500, null),
            new PartyMember(PriestWid, "Бета", 10, 400, 500, 300, 500, new Position(50 + distance, 0, 0))]);
        var priest = new FakeWorld { Name = "Бета", Wid = PriestWid, Position = new Position(50 + distance, 0, 0), Hp = alive ? 400 : 0 };
        priest.Wait((_world.Time - priest.Time).TotalSeconds);
        if (skillsRead)
            priest.AddSkill(knows ? Prayer : 1);
        priest.Map = map;
        var w = priest.Snapshot();
        _leaders.Publish(w);
        // Бот жреца в заданиях: воскрешает он или нет; null — бота нет
        if (revives is not null)
            _team.Publish(new QuestFacts("Бета", _world.Time, 10, null, w.Host.Position, alive, [], [], new Dictionary<int, uint>(), [], null) { Revives = revives });
    }

    private void Tick(double seconds = 0.5) => Brain.Tick(_world.Wait(seconds).Snapshot());

    private void Die()
    {
        Tick();
        _world.Hp = 0;
    }

    private bool Logged(string text) => _log.Any(e => e.Message.Contains(text));

    [Fact]
    public void Offer_IsAccepted_RevivedOnSpot_BotGoesOn()
    {
        Die();
        _leaders.PromiseRevive("Бета", "Гамма", _world.Time);
        Tick();
        Tick();
        Assert.Contains("жду воскрешения от Бета", Brain.Status);

        _world.ReviveOffered = true;
        Tick();
        Assert.Equal(["revive-accept"], _actions.Calls);

        (_world.Hp, _world.ReviveOffered) = (100, false);
        for (var i = 0; i < 8; i++)
            Tick();

        Assert.DoesNotContain("revive-town", _actions.Calls);
        Assert.True(Logged("Воскрешён на месте"));
        Assert.True(Logged("Воскрешён на месте — дальше ведут задания"));
        Assert.Null(_stop);
    }

    [Fact]
    public void Promise_Waits_NoTown_UntilTimeIsOut()
    {
        _wait = TimeSpan.FromSeconds(20);
        Die();
        for (var i = 0; i < 30; i++)
        {
            _leaders.PromiseRevive("Бета", "Гамма", _world.Time);
            Tick();
        }
        Assert.DoesNotContain("revive-town", _actions.Calls);

        for (var i = 0; i < 12; i++)
        {
            _leaders.PromiseRevive("Бета", "Гамма", _world.Time);
            Tick();
        }
        Assert.Contains("revive-town", _actions.Calls);
        Assert.True(Logged("Бета не воскресил за 20 с — встаю в ближнем городе"));
    }

    [Fact]
    public void PromiseGone_GoesToTown()
    {
        Die();
        for (var i = 0; i < 4; i++)
        {
            _leaders.PromiseRevive("Бета", "Гамма", _world.Time);
            Tick();
        }
        Assert.DoesNotContain("revive-town", _actions.Calls);

        // Лекарь погиб или ушёл: обещание прожило свои 5 с и пропало, ещё 3 с — вдруг вернётся
        for (var i = 0; i < 20; i++)
            Tick();

        Assert.Contains("revive-town", _actions.Calls);
        Assert.True(Logged("Бета больше не воскрешает — встаю в ближнем городе"));
    }

    [Fact]
    public void NoReviver_TownAfterThreeSeconds()
    {
        Die();
        Tick();
        Tick();
        Assert.DoesNotContain("revive-town", _actions.Calls);
        Assert.Equal("смотрю, воскресит ли кто", Brain.Status);

        for (var i = 0; i < 6; i++)
            Tick();

        Assert.Contains("revive-town", _actions.Calls);
        Assert.True(Logged("Воскресить некому — встаю в ближнем городе"));
    }

    // Обещания нет, но рядом живой жрец своей пати с воскрешением (его бот стоит — жрецом воскрешает игрок): ждём его
    [Fact]
    public void PriestNearWithoutPromise_IsWaited_DeadOrFarPriestIsNot()
    {
        Die();
        for (var i = 0; i < 10; i++)
        {
            PriestNear();
            Tick();
        }
        Assert.DoesNotContain("revive-town", _actions.Calls);
        Assert.Contains("жду воскрешения от Бета", Brain.Status);

        for (var i = 0; i < 10; i++)
        {
            PriestNear(distance: Revival.Range + 10);
            Tick();
        }
        Assert.Contains("revive-town", _actions.Calls);
    }

    // Точно некому — в город сразу (2 с — пока появится окно смерти), а не через 3 с и не через 60
    [Theory]
    [InlineData("выключено")]
    [InlineData("мёртв")]
    [InlineData("далеко")]
    [InlineData("не выучен")]
    [InlineData("другая карта")]
    public void PriestCannot_TownAtOnce(string why)
    {
        _world.Map = World;
        Die();
        for (var i = 0; i < 6; i++)
        {
            PriestNear(alive: why != "мёртв", distance: why == "далеко" ? Revival.Range + 10 : 20, revives: why != "выключено", knows: why != "не выучен",
                map: why == "другая карта" ? Dungeon : World);
            Tick();
            if (i < 3)
                Assert.DoesNotContain("revive-town", _actions.Calls);
        }
        Assert.Contains("revive-town", _actions.Calls);
        Assert.True(Logged("Воскресить некому — встаю в ближнем городе"));
    }

    // Обещал и ждём, а он погиб или выключил «Воскрешать»: обещание на табло ещё живо, но больше не ждём
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void PriestStopsReviving_WhileWaited_TownAtOnce(bool alive, bool revives)
    {
        Die();
        for (var i = 0; i < 10; i++)
        {
            _leaders.PromiseRevive("Бета", "Гамма", _world.Time);
            PriestNear(revives: true);
            Tick();
        }
        Assert.DoesNotContain("revive-town", _actions.Calls);

        PriestNear(alive, revives: revives);
        Tick();
        Assert.Contains("revive-town", _actions.Calls);
        Assert.True(Logged("Бета больше не воскрешает — встаю в ближнем городе"));
    }

    // Обещания нет (пауза между попытками), а данные о лекаре пропали ненадолго — ждём дальше: из города уже не вернуться
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PriestDataGapWhileWaited_StillWaits(bool snapshots)
    {
        Die();
        for (var i = 0; i < 10; i++)
        {
            PriestNear(revives: true);
            Tick();
        }
        // Снимков нет 5 с (последний живёт 3 с) или они есть, но скиллы не прочитаны
        for (var i = 0; i < (snapshots ? 4 : 10); i++)
        {
            if (snapshots)
                PriestNear(revives: true, skillsRead: false);
            Tick();
        }
        PriestNear(revives: true);
        Tick();
        Assert.DoesNotContain("revive-town", _actions.Calls);
        Assert.Contains("жду воскрешения от Бета", Brain.Status);
    }

    // Лекарь сдался: 5 с погибшему на «принять», потом город. Бот лекаря остановлен — может воскресить игрок, ждём; новое обещание и
    // новая жизнь отметку снимают
    [Theory]
    [InlineData("сдался", true)]
    [InlineData("бот остановлен", false)]
    [InlineData("обещал снова", false)]
    [InlineData("вставал", false)]
    public void PriestGaveUp_TownAfterFiveSeconds(string what, bool town)
    {
        bool? revives = what == "бот остановлен" ? null : true;
        Die();
        PriestNear(revives: revives);
        Tick();
        _leaders.GiveUpRevive("Бета", "Гамма", _world.Time);
        if (what == "обещал снова")
            _leaders.PromiseRevive("Бета", "Гамма", _world.Time);
        if (what == "вставал")
            _leaders.Publish(new FakeWorld { Name = "Гамма", Hp = 100 }.Snapshot());
        for (var i = 0; i < 16; i++)
        {
            PriestNear(revives: revives);
            Tick();
            if (i < 8)
                Assert.DoesNotContain("revive-town", _actions.Calls);
        }
        Assert.Equal(town, _actions.Calls.Contains("revive-town"));
    }

    [Theory]
    [InlineData(false, 60)]
    [InlineData(true, 0)]
    public void NotAllowedOrZeroWait_TownAsBefore(bool inGroup, int seconds)
    {
        (_inGroup, _wait) = (inGroup, TimeSpan.FromSeconds(seconds));
        Die();
        _leaders.PromiseRevive("Бета", "Гамма", _world.Time);
        _world.ReviveOffered = true;
        for (var i = 0; i < 6; i++)
            Tick();

        Assert.DoesNotContain("revive-accept", _actions.Calls);
        if (inGroup)
            Assert.Contains("revive-town", _actions.Calls);
        else
            Assert.NotNull(_stop);
    }
}
