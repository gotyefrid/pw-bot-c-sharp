using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Notes.Core.Actions;
using Notes.Core.Brain;
using Notes.Core.Logging;
using Notes.Core.Profiles;
using Notes.Core.World;
using Notes.Tests.Fakes;
using Xunit;

namespace Notes.Tests.Brain;

/// <summary>Хозяин пета: пауза после неудачи, спор двух просьб, когда не звать.</summary>
public class PetKeeperTests
{
    private static readonly PetInCage Wolf = new(1, 1, 0) { Habitat = Habitat.Ground };

    private readonly FakeWorld _world = new();
    private readonly FakeActions _actions = new();
    private readonly BrainContext _c;

    public PetKeeperTests()
    {
        _c = new BrainContext(new ActionRunner(new GameControl(_actions), NullLogger.Instance), new ClassSkills(), NullLogger.Instance, new Random(1))
            { Owner = new PetBehavior() };
        _world.SetPets(null, Wolf);
        See(0);
    }

    // Новый снимок, как у мозга: итоги действий — хозяину пета, потом его взгляд на мир
    private void See(double seconds)
    {
        _c.World = _world.Wait(seconds).Snapshot();
        foreach (var outcome in _c.Executor.Update(_c.World))
            _c.Pet.OnOutcome(_c, outcome);
        _c.Pet.Watch(_c);
    }

    private SubmitStatus Bring() => _c.Pet.Bring(_c, Wolf);

    // Призыв ушёл и не подтвердился; сколько после этого не зовём, с
    private int FailAndPause()
    {
        Assert.Equal(SubmitStatus.Sent, Bring());
        See(6);
        var pause = 0;
        while (Bring() == SubmitStatus.Failed)
        {
            See(1);
            pause++;
        }
        return pause;
    }

    [Fact]
    public void PauseGrowsWithEachFailure()
    {
        Assert.Equal(30, FailAndPause());
        See(6);
        Assert.Equal(SubmitStatus.Failed, Bring());
        See(59);
        Assert.Equal(SubmitStatus.Failed, Bring());
        See(1);
        foreach (var pause in new[] { 120, 300, 300 })
        {
            Assert.Equal(SubmitStatus.Sent, Bring());
            See(6);
            See(pause - 1);
            Assert.Equal(SubmitStatus.Failed, Bring());
            See(1);
        }
        Assert.Equal(SubmitStatus.Sent, Bring());
    }

    [Fact]
    public void NeededForFight_PauseIsNeverLongerThanHalfMinute()
    {
        // Четыре случайных срыва — и пять минут без пета в бою: в бою дольше 30 с не ждём, долгие паузы — для спокойного времени
        for (var i = 0; i < 4; i++)
        {
            Assert.Equal(SubmitStatus.Sent, Bring());
            See(6);
            See(300);
        }
        Assert.Equal(SubmitStatus.Sent, Bring());
        See(6);
        See(20);
        _world.AddMob(0x80000002, "Кабан", 5, targetWid: FakeWorld.HostWid);
        See(1);
        Assert.Equal(SubmitStatus.Failed, Bring());
        See(9);
        Assert.Equal(30, FailAndPause());
        See(6);
        See(29);
        Assert.Equal(SubmitStatus.Failed, Bring());
        See(1);
        Assert.Equal(SubmitStatus.Sent, Bring());
    }

    [Fact]
    public void GatherWaitsOnlyForPet_TriesAgainSoon()
    {
        // Сбор ждёт пета у ресурса не дольше 20 с: пауза в 30 с оставила бы одну попытку
        _c.PetAheadUntil = _c.Now.AddMinutes(1);
        Assert.Equal(3, FailAndPause());
        See(6);
        See(2);
        Assert.Equal(SubmitStatus.Failed, Bring());
        See(1);
        Assert.Equal(SubmitStatus.Sent, Bring());
    }

    [Fact]
    public void FailureOfOnePetDoesNotHoldAnother()
    {
        // В полёте не призвался летающий, сели — наземного зовём сразу; у летающего пауза осталась
        var bee = new PetInCage(2, 1, 0) { Habitat = Habitat.Air };
        _world.SetPets(null, Wolf, bee);
        See(1);
        Assert.Equal(SubmitStatus.Sent, _c.Pet.Bring(_c, bee));
        See(6);
        Assert.Equal(SubmitStatus.Failed, _c.Pet.Bring(_c, bee));
        Assert.Equal(SubmitStatus.Sent, Bring());
        See(6);
        Assert.Equal(SubmitStatus.Failed, Bring());
        Assert.Equal(SubmitStatus.Failed, _c.Pet.Bring(_c, bee));
    }

    [Fact]
    public void UrgentRecallIsNotHeldByPauseOfOrdinaryOne()
    {
        // Обычный отзыв не прошёл, и тут напал опасный: улетая, пета забираем; не вышло и срочно — не держим взлёт
        _world.SetPets(1, Wolf);
        See(1);
        Assert.Equal(SubmitStatus.Sent, _c.Pet.Recall(_c));
        See(5);
        Assert.Equal(SubmitStatus.Failed, _c.Pet.Recall(_c));
        Assert.Equal(SubmitStatus.Sent, _c.Pet.Dismiss(_c, ActionPriority.Urgent));
        See(5);
        Assert.Equal(SubmitStatus.Failed, _c.Pet.Dismiss(_c, ActionPriority.Urgent));
    }

    [Fact]
    public void MovedAwayOrSummoned_PauseIsOver()
    {
        Bring();
        See(6);
        _world.Position = new Position(19, 0, 0);
        See(1);
        Assert.Equal(SubmitStatus.Failed, Bring());
        _world.Position = new Position(21, 0, 0);
        See(1);
        Assert.Equal(SubmitStatus.Sent, Bring());

        See(6);
        Assert.Equal(SubmitStatus.Failed, Bring());
        _world.SetPets(1, Wolf);
        See(1);
        _world.SetPets(null, Wolf);
        See(1);
        Assert.Equal(SubmitStatus.Sent, Bring());
    }

    [Fact]
    public void WentToBetterPlace_CallsAtOnce()
    {
        Bring();
        See(6);
        _c.Pet.TryHere();
        Assert.Equal(SubmitStatus.Sent, Bring());
    }

    [Fact]
    public void DismissIsStrongerThanBring()
    {
        // Слив опыта просит убрать, а кто-то ещё — позвать: пока просят убрать, не зовём
        _world.SetPets(1, Wolf);
        See(1);
        Assert.Equal(SubmitStatus.Sent, _c.Pet.Dismiss(_c));
        _world.SetPets(null, Wolf);
        See(0.25);
        Assert.Equal(SubmitStatus.Failed, _c.Pet.Dismiss(_c));
        Assert.Equal(SubmitStatus.Busy, Bring());
        See(1);
        Assert.Equal(SubmitStatus.Sent, Bring());
    }

    [Fact]
    public void RecallNotConfirmed_GivesUpForAWhile()
    {
        _world.SetPets(1, Wolf);
        See(1);
        Assert.Equal(SubmitStatus.Sent, _c.Pet.Dismiss(_c));
        See(5);
        Assert.Equal(SubmitStatus.Failed, _c.Pet.Dismiss(_c));
        See(30);
        Assert.Equal(SubmitStatus.Sent, _c.Pet.Dismiss(_c));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AfterTeleportOrOtherMap_WaitsFiveSeconds(bool map)
    {
        // Игра может вернуть пета сама
        _world.Map = new MapInfo(1, "world", null);
        See(1);
        if (map)
            _world.Map = new MapInfo(2, "a08", null);
        else
            _world.Position = new Position(500, 0, 0);
        See(1);
        Assert.Equal(SubmitStatus.Busy, Bring());
        See(4.5);
        Assert.Equal(SubmitStatus.Busy, Bring());
        See(0.5);
        Assert.Equal(SubmitStatus.Sent, Bring());
    }

    [Fact]
    public void DiggingOrTalkingHoldsPet_UntilAttacked()
    {
        _world.Gather = new GatherProgress(true, 1000, 5000);
        See(1);
        Assert.Equal(SubmitStatus.Busy, Bring());
        _world.Gather = null;
        _world.NpcDialogOpen = true;
        See(1);
        Assert.Equal(SubmitStatus.Busy, Bring());
        Assert.Empty(_actions.Calls);

        _world.AddMob(0x80000002, "Кабан", 5, targetWid: FakeWorld.HostWid);
        See(1);
        Assert.Equal(SubmitStatus.Sent, Bring());
    }

    // Сторож: пета зовёт и отзывает только хозяин, иначе снова разъедутся правила «когда можно»
    [Fact]
    public void OnlyKeeperCreatesPetCasts()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PwBot.sln")))
            root = root.Parent;
        Assert.NotNull(root);

        var users = new[] { "Notes.Core", "Notes.App" }
            .SelectMany(p => Directory.EnumerateFiles(Path.Combine(root!.FullName, "src", p), "*.cs", SearchOption.AllDirectories))
            .Where(f => Regex.IsMatch(File.ReadAllText(f), @"new (Summon|Recall|Revive)PetAction\b"))
            .Select(Path.GetFileName);
        Assert.Equal(["PetKeeper.cs"], users);
    }
}
