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

/// <summary>Бой по заявке (<see cref="FightState.Orders"/>) с признаком «первым идёт пет» (<see cref="FightOrder.PetFirst"/>) и без него.</summary>
public class PetLeadsFightTests
{
    private const uint WolfWid = 0x80000001;
    private static readonly ClassSkills Skills = new() { HealPet = 330, RevivePet = 329, DefaultAttack = 299, NotAttack = [167, 329, 330] };

    private readonly FakeWorld _world = new();
    private readonly FakeActions _actions = new();
    private readonly BotSettings _settings = new();
    private readonly List<LogEntry> _log = [];
    private readonly Asker _asker = new();
    private readonly IBotRunner _brain;

    private sealed class ListSink(List<LogEntry> entries) : ILogSink
    {
        public void Write(LogEntry entry) => entries.Add(entry);
    }

    // Просит бой убить моба — как сбор, ассист или задания; petLeads — как сбор
    private sealed class Asker : IBehavior
    {
        public bool PetLeads { get; set; }
        public string Name => "просьба";
        public string? Status => null;

        public bool Tick(BrainContext c)
        {
            c.Fight.Orders.Ask(new FightOrder(this, WolfWid, FightRank.Own, PetLeads));
            return false;
        }

        public void OnOutcome(BrainContext c, ActionOutcome outcome) { }
        public void Reset() { }
    }

    public PetLeadsFightTests()
    {
        _settings.Pet.Enabled = true;
        _settings.Combat.UseSword = true;
        _settings.Potions.MpPercent = 0;
        // Сторож в 14 м, агр 9 м: перс стоит вне агра
        _world.Npcs.Add(new NpcInfo(WolfWid, WolfWid, NpcKind.Mob, NpcState.Standing, 0, new Position(14, 0, 0), "Волк", 0)
            { Level = 10, Aggressive = true, AggroRadius = 9 });
        _world.SetPets(1, new PetInCage(1, 1, 0) { Habitat = Habitat.Ground });
        _world.Npcs.Add(new NpcInfo(1, FakeWorld.PetWid, NpcKind.Pet, NpcState.Standing, 0, new Position(2, 0, 0), "Пет", 0));

        var driver = new FakeDriver(_actions, _world);
        var runner = new ActionRunner(new GameControl(_actions, driver: driver), NullLogger.Instance);
        var context = new BrainContext(runner, Skills, new Logger { MinLevel = LogLevel.Debug }.AddSink(new ListSink(_log)).For("мозг"), new Random(1))
            { Settings = _settings.Clone(), Land = FakeLand.Flat() };
        var combat = new CombatBehavior(defendOnly: true);
        _brain = new BotBrain(context, [_asker, combat], combat);
    }

    private void Tick(double seconds = 0.25) => _brain.Tick(_world.Wait(seconds).Snapshot());

    // Цель взята (игра приняла выбор), бой начался
    private void StartFight()
    {
        for (var i = 0; i < 3; i++)
            Tick();
        Assert.Contains($"select {WolfWid:X}", _actions.Calls);
        _world.TargetWid = WolfWid;
        _actions.Calls.Clear();
    }

    private bool PersonBusy => _actions.Calls.Any(c => c.StartsWith("attack") || c.StartsWith("cast") || c.Contains("Волк"));

    [Fact]
    public void PetLeads_PetIsOrderedAtOnceAndPersonWaitsUntilMobTakesPet()
    {
        _asker.PetLeads = true;
        StartFight();

        for (var i = 0; i < 6; i++)
            Tick();
        Assert.Contains($"pet-attack {WolfWid:X}", _actions.Calls);
        Assert.False(PersonBusy, string.Join(" | ", _actions.Calls));

        // Моб взял в цель пета — дальше обычный бой: перс идёт и бьёт
        _world.Replace(_world.Npcs.Single(n => n.Wid == WolfWid), m => m with { TargetWid = FakeWorld.PetWid });
        for (var i = 0; i < 6; i++)
            Tick();
        Assert.True(PersonBusy);
    }

    [Fact]
    public void PetLeads_PetDidNotTakeAggroInTimeMeansOrdinaryFight()
    {
        _asker.PetLeads = true;
        StartFight();

        for (var i = 0; i < 17; i++)
            Tick(1);
        Assert.False(PersonBusy, string.Join(" | ", _actions.Calls));

        for (var i = 0; i < 6; i++)
            Tick(1);
        Assert.True(PersonBusy);
    }

    [Fact]
    public void PreyWithoutPetLeads_FightsAsBefore()
    {
        // Ассист и задания: перс идёт и бьёт сразу, приказ пету — через секунду, как прежде
        _asker.PetLeads = false;
        StartFight();

        Tick();
        Assert.True(PersonBusy);
        Assert.DoesNotContain(_actions.Calls, c => c.StartsWith("pet-attack"));
    }
}
