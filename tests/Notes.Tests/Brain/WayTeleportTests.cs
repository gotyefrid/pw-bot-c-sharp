using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.Brain;
using Notes.Core.Logging;
using Notes.Core.Profiles;
using Notes.Core.Settings;
using Notes.Core.Travel;
using Notes.Core.World;
using Notes.Tests.Fakes;
using Xunit;

namespace Notes.Tests.Brain;

/// <summary>Телепорт в автопути (<see cref="WayTeleport"/>): поведение только говорит, куда идти (<see cref="DriveWalk.To"/>).</summary>
public sealed class WayTeleportTests
{
    private const string ToMaster = "drive (60,0; 0,0; h 0,0) дальность 3 — Мастер";

    private readonly FakeWorld _world = new() { Name = "Персонаж", OpenWaypoints = [7] };
    private readonly FakeActions _actions = new();
    private readonly List<LogEntry> _log = [];
    private readonly Walker _walker = new();
    private readonly BrainContext _context;
    private readonly BotBrain _brain;

    private sealed class ListSink(List<LogEntry> entries) : ILogSink
    {
        public void Write(LogEntry entry) => entries.Add(entry);
    }

    // Идёт водителем, куда скажут
    private sealed class Walker : IBehavior
    {
        public Position Goal = new(2000, 0, 0);
        public string Name => "ходок";
        public string? Status => null;
        public bool Tick(BrainContext c) => DriveWalk.To(c, Goal, new DriveOptions { What = "цели" });
        public void OnOutcome(BrainContext c, ActionOutcome outcome) { }
        public void Reset() { }
    }

    public WayTeleportTests()
    {
        // Мастер по файлу клиента в 60 м (снимок его не видит), его точка 7 — у цели
        var masters = new List<TeleportMaster> { new(4000, "Мастер", new Position(60, 0, 0), [new TeleportPoint(2, 7, "У цели", new Position(1980, 0, 0), 200)]) };
        var runner = new ActionRunner(new GameControl(_actions, driver: new FakeDriver(_actions, _world)), NullLogger.Instance);
        _context = new BrainContext(runner, new ClassSkills(), new Logger { MinLevel = LogLevel.Debug }.AddSink(new ListSink(_log)).For("мозг"), new Random(1))
            { Settings = new BotSettings(), Land = FakeLand.Flat(), Masters = _ => masters };
        _brain = new BotBrain(_context, [_walker], _walker);
    }

    private void Tick() => _brain.Tick(_world.Wait(0.25).Snapshot());

    private string LastDrive => _actions.Calls.Last(c => c.StartsWith("drive ("));

    [Fact]
    public void RideAbandonedForOtherGoal_SameFarGoalAgain_DecidesAgain()
    {
        Tick();
        Assert.Equal(ToMaster, LastDrive);

        // По дороге к мастеру — ближняя цель (моб): поездка брошена
        _walker.Goal = new Position(100, 0, 0);
        Tick();
        Assert.StartsWith("drive (100,0", LastDrive);

        // Снова дальняя цель — решить заново, а не идти пешком через всю карту
        _walker.Goal = new Position(2000, 0, 0);
        Tick();
        Assert.Equal(ToMaster, LastDrive);
    }

    [Fact]
    public void MasterMissingAtFilePlace_OtherBrainsOfServerNoLongerRideThroughHim()
    {
        // Дошли до места мастера из файла, а его в игре нет: в общий список сервера — другая вкладка (и следующий запуск) через него
        // путь не строит, идёт своим ходом
        var missing = new MissingMasters();
        var masters = new List<TeleportMaster> { new(4000, "Мастер", new Position(60, 0, 0), [new TeleportPoint(2, 7, "У цели", new Position(1980, 0, 0), 200)]) };
        (BotBrain Brain, FakeWorld World, FakeActions Actions) Make()
        {
            var world = new FakeWorld { Name = "Персонаж", OpenWaypoints = [7] };
            var actions = new FakeActions();
            var runner = new ActionRunner(new GameControl(actions, driver: new FakeDriver(actions, world) { Teleport = true }), NullLogger.Instance);
            var context = new BrainContext(runner, new ClassSkills(), new Logger { MinLevel = LogLevel.Debug }.AddSink(new ListSink(_log)).For("мозг"), new Random(1))
                { Settings = new BotSettings(), Land = FakeLand.Flat(), Masters = _ => masters, MissingMasters = missing };
            var walker = new Walker();
            return (new BotBrain(context, [walker], walker), world, actions);
        }

        var first = Make();
        for (var i = 0; i < 4; i++)
            first.Brain.Tick(first.World.Wait(0.25).Snapshot());
        Assert.Contains(_log, e => e.Message.Contains("Мастер у места из файла клиента нет"));
        Assert.True(missing.Has(4000, new Position(60, 0, 0), first.World.Time));

        var second = Make();
        second.Brain.Tick(second.World.Wait(0.25).Snapshot());
        second.Brain.Tick(second.World.Wait(0.25).Snapshot());
        Assert.DoesNotContain(second.Actions.Calls, c => c.Contains("— Мастер"));
        Assert.Contains(second.Actions.Calls, c => c.StartsWith("drive (2000,0"));
    }

    [Fact]
    public void ForeignDriveFails_NotCountedAsMasterUnreachable()
    {
        Tick();
        Assert.Equal(ToMaster, LastDrive);

        // Чужой поход (посадка боя) не удался трижды — к мастеру идём дальше
        for (var i = 0; i < 3; i++)
            _context.Teleport.OnOutcome(new ActionOutcome(new DriveAction(new Position(5, 0, 0), new DriveOptions()), ActionStatus.Rejected, "посадка", TimeSpan.Zero));
        Tick();
        Assert.DoesNotContain(_log, e => e.Message.Contains("не дойти"));

        // Поход к самому мастеру не удался трижды — мастера для нас нет
        for (var i = 0; i < 3; i++)
            _context.Teleport.OnOutcome(new ActionOutcome(new DriveAction(new Position(60, 0, 0), new DriveOptions()), ActionStatus.Rejected, "нет пути", TimeSpan.Zero));
        Tick();
        Assert.Contains(_log, e => e.Message.Contains("к Мастер не дойти"));
    }
}
