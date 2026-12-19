using System;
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

/// <summary>Отказ водителя (<see cref="DriveRefusals"/>): тот же поход через <see cref="DriveWalk.To"/> не повторяется каждый ход.</summary>
public sealed class DriveRefusalsTests
{
    private readonly FakeWorld _world = new() { Name = "Персонаж" };
    private readonly FakeActions _actions = new();
    private readonly FakeDriver _driver;
    private readonly Walker _walker = new();
    private readonly BotBrain _brain;

    // Идёт водителем к мобу, каждый ход
    private sealed class Walker : IBehavior
    {
        public Position Goal = new(30, 0, 0);
        public string Name => "ходок";
        public string? Status => null;
        public bool Tick(BrainContext c) => DriveWalk.To(c, Goal, new DriveOptions { What = "Черепаха" });
        public void OnOutcome(BrainContext c, ActionOutcome outcome) { }
        public void Reset() { }
    }

    public DriveRefusalsTests()
    {
        _driver = new FakeDriver(_actions, _world);
        var runner = new ActionRunner(new GameControl(_actions, driver: _driver), NullLogger.Instance);
        var context = new BrainContext(runner, new ClassSkills(), NullLogger.Instance, new Random(1)) { Settings = new BotSettings(), Land = FakeLand.Flat() };
        _brain = new BotBrain(context, [_walker], _walker);
    }

    private void Tick(double seconds = 0.25) => _brain.Tick(_world.Wait(seconds).Snapshot());

    private int Drives => _actions.Calls.Count(c => c.StartsWith("drive ("));

    [Fact]
    public void Refused_SameGoalNotResentEveryTick_AfterPauseAgain()
    {
        Tick();
        Assert.Equal(1, Drives);

        // Водитель отказал («цель в теле»), моб чуть сдвинулся — ходы идут, а нового похода нет
        _driver.Finish(DriveStatus.Failed, "не долететь: цель в теле");
        for (var i = 0; i < 20; i++)
        {
            _walker.Goal = new Position(30 + i * 0.2f, 0, 0);
            Tick();
        }
        Assert.Equal(1, Drives);

        // Пауза прошла — снова
        Tick(DriveRefusals.Pause.TotalSeconds);
        Assert.Equal(2, Drives);
    }

    [Fact]
    public void ArrivedNearest_SameGoalNotResentEveryTick()
    {
        // «Дошёл, ближе нельзя» (цель на модели, куда не залезть) — новый такой же поход тоже сразу «дошёл»: не слать каждый ход
        Tick();
        _driver.Finish(DriveStatus.Arrived, "ближе нельзя: цель в теле");
        for (var i = 0; i < 20; i++)
            Tick();
        Assert.Equal(1, Drives);
    }

    [Fact]
    public void FlightRefused_WhileFlying_LandsThenWalks()
    {
        // Летит к мобу, полёт отказал («цель в теле») — не лететь снова через паузу, а сесть здесь и идти пешком по сетке
        _world.Flying = true;
        Tick();
        Assert.EndsWith("воздух — Черепаха", _actions.Calls.Last(c => c.StartsWith("drive (")));

        _driver.Finish(DriveStatus.Failed, "не долететь: цель в теле");
        Tick();
        Assert.EndsWith("воздух сесть — посадке (Черепаха)", _actions.Calls.Last(c => c.StartsWith("drive (")));
        Tick();
        Assert.Equal(2, Drives);

        _world.Flying = false;
        _driver.Finish(DriveStatus.Arrived);
        Tick();
        var walk = _actions.Calls.Last(c => c.StartsWith("drive ("));
        Assert.EndsWith("— Черепаха", walk);
        Assert.DoesNotContain("воздух", walk);
    }

    [Fact]
    public void Refused_OtherGoal_GoesAtOnce()
    {
        Tick();
        _driver.Finish(DriveStatus.Failed, "не долететь: цель в теле");
        Tick();
        _walker.Goal = new Position(-40, 0, 20);
        Tick();
        Assert.Equal(2, Drives);
    }
}
