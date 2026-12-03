using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.Brain;
using Notes.Core.Logging;
using Notes.Core.Profiles;
using Notes.Core.Settings;
using Notes.Core.World;
using Notes.Tests.Fakes;
using Xunit;

namespace Notes.Tests.Brain;

/// <summary>«Открывать счастливые билеты»: предмет группы из сумки — использовать, по одному, не в бою.</summary>
public class TicketBehaviorTests
{
    private readonly FakeWorld _world = new() { BagSlots = 32 };
    private readonly FakeActions _actions = new();
    private readonly List<LogEntry> _log = [];
    private readonly BotSettings _settings = new();
    private IBotRunner? _brain;

    private sealed class ListSink(List<LogEntry> entries) : ILogSink
    {
        public void Write(LogEntry entry) => entries.Add(entry);
    }

    public TicketBehaviorTests()
    {
        _settings.Target.KillMobs = false;
        _settings.Target.NoStartTrip = true;
        _settings.Pet.Enabled = false;
        _settings.Potions.MpPercent = 0;
        _settings.Loot.OpenTickets = true;
    }

    private IBotRunner Brain => _brain ??= BotModes.Create(BotMode.FarmMobs,
        new ActionRunner(new GameControl(_actions), NullLogger.Instance), new ClassSkills(), _settings,
        new Logger { MinLevel = LogLevel.Debug }.AddSink(new ListSink(_log)).For("мозг"), random: new Random(1));

    private void Tick(double seconds = 0.25) => Brain.Tick(_world.Wait(seconds).Snapshot());

    private void Put(int slot, uint tid, string name, string? group = null, int count = 1)
        => _world.Bag.Add(new InventoryItem(slot, tid, 8, count, null, null) { Name = name, Group = group });

    [Fact]
    public void Off_DoesNotOpen()
    {
        _settings.Loot.OpenTickets = false;
        Put(5, 11098, "Счастливая коробка", TicketBehavior.Group);

        Tick();
        Tick(1);

        Assert.Empty(_actions.Calls);
    }

    [Fact]
    public void OpensTicketsOneByOne_OtherItemsUntouched()
    {
        Put(2, 805, "Гравий");
        Put(5, 11098, "Счастливая коробка", TicketBehavior.Group);
        Put(7, 11094, "Счастливый билет", TicketBehavior.Group);

        Tick();
        Assert.Equal(["use 5"], _actions.Calls);

        // Пока ждём подтверждения — второй не жмём
        Tick();
        Assert.Equal(["use 5"], _actions.Calls);

        _world.Consume(5);
        Tick();
        Tick(1.1);
        Assert.Equal(["use 5", "use 7"], _actions.Calls);
        Assert.Contains(_log, e => e.Message.Contains("Открыл «Счастливая коробка»"));
    }

    [Fact]
    public void Attacked_WaitsUntilFree()
    {
        Put(5, 11098, "Счастливая коробка", TicketBehavior.Group);
        _world.AddMob(0x80100001, "Волк", 3, targetWid: FakeWorld.HostWid);

        Tick();

        Assert.DoesNotContain("use 5", _actions.Calls);
    }

    [Fact]
    public void Refused_TriesAgainAfter30Seconds()
    {
        Put(5, 11098, "Счастливая коробка", TicketBehavior.Group);

        Tick();
        Assert.Equal(["use 5"], _actions.Calls);

        // Стопка не уменьшилась за 3 с — игра не взяла
        Tick(3.5);
        Tick(10);
        Assert.Equal(["use 5"], _actions.Calls);
        Assert.Contains(_log, e => e.Level == LogLevel.Warning && e.Message.Contains("не открывается"));

        Tick(21);
        Assert.Equal(["use 5", "use 5"], _actions.Calls);
    }
}
