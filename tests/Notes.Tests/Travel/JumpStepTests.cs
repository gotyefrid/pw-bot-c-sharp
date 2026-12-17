using System;
using Notes.Core.Travel;
using Notes.Core.World;
using Xunit;

namespace Notes.Tests.Travel;

public class JumpStepTests
{
    private static readonly DateTime T0 = new(2026, 1, 1);

    // Ровная земля 0 и плита 1,4 м: x 10…20
    private static readonly Land Ground = Bricks.Flat(0, Bricks.Box(10, -5, -1, 20, 5, 1.4f));

    private static Position At(float x, float y, float h = 0) => new(x, h, y);

    private static DateTime T(float seconds) => T0.AddSeconds(seconds);

    private static DriveHost Host(Position at, int jumps = 0, float rise = 0) => new(at, Jumps: jumps, RiseSpeed: rise);

    [Fact]
    public void SingleJumpPressesRunsAfterTakeoffStandsOverPlaceAndLands()
    {
        var step = new JumpStep(NavLinkKind.Jump, At(7, 0), At(12, 0, 1.4f), T0);
        Assert.Equal(DriveMove.Jump, step.Tick(T(0), Host(At(7, 0)), Ground)?.Move);
        // Ещё на земле — ждём, бег не шлём: вместе с прыжком игра его не берёт
        Assert.Null(step.Tick(T(0.1f), Host(At(7, 0)), Ground));
        Assert.Equal(new DriveCommand(DriveMove.Run, At(12, 0, 1.4f)), step.Tick(T(0.2f), Host(At(7, 0, 0.9f), 1, 8), Ground));
        Assert.Null(step.Tick(T(0.6f), Host(At(9, 0, 2.6f), 1, 4), Ground));
        var stand = step.Tick(T(1), Host(At(11.5f, 0, 3), 1, -1), Ground);
        Assert.Equal(DriveMove.Stand, stand?.Move);
        Assert.Equal(11.5f, stand!.Value.To.X);
        Assert.Null(step.Tick(T(1.2f), Host(At(11.5f, 0, 2), 1, -3), Ground));
        Assert.False(step.Done);
        Assert.Null(step.Tick(T(1.4f), Host(At(11.5f, 0, 1.4f)), Ground));
        Assert.True(step.Done);
        Assert.False(step.NoTakeoff);
    }

    [Fact]
    public void DescentJumpNeverStandsOverPlaceAndEndsOnLanding()
    {
        // Плита 1,4 м x 10…20: с её края вниз прыжком на 0 в 12 м (x = 20 → 32), «стоять» над местом не даётся — ход вперёд не гасится
        var step = new JumpStep(NavLinkKind.DescentJump, At(19, 0, 1.4f), At(31, 0), T0);
        Assert.Equal(DriveMove.Jump, step.Tick(T(0), Host(At(19, 0, 1.4f)), Ground)?.Move);
        Assert.Equal(new DriveCommand(DriveMove.Run, At(31, 0)), step.Tick(T(0.2f), Host(At(19.5f, 0, 2.6f), 1, 8), Ground));
        Assert.Null(step.Tick(T(1), Host(At(24, 0, 5), 1, 0), Ground));
        // Над местом и ближе его «стоять» нет
        Assert.Null(step.Tick(T(2), Host(At(30.5f, 0, 1.2f), 1, -10), Ground));
        Assert.Null(step.Tick(T(2.1f), Host(At(31, 0, 0.5f), 1, -10), Ground));
        Assert.False(step.Done);
        // Сел: счётчик прыжков 0 и опора под ногами — шаг кончен, следующая точка пути сразу
        Assert.Null(step.Tick(T(2.2f), Host(At(31, 0, 0)), Ground));
        Assert.True(step.Done);
        Assert.False(step.NoTakeoff);
    }

    [Fact]
    public void DescentJumpTurnsBeforePressLikeJump()
    {
        var step = new JumpStep(NavLinkKind.DescentJump, At(19, 0, 1.4f), At(31, 0), T0, turn: true);
        Assert.Equal(DriveMove.Stand, step.Tick(T(0), Host(At(19, 0.3f, 1.4f)), Ground)?.Move);
        Assert.Equal(DriveMove.Jump, step.Tick(T(0.1f), Host(At(19, 0.3f, 1.4f)), Ground)?.Move);
    }

    [Fact]
    public void DoubleJumpPressesSecondAtSecondSpeedAndStandsOnlyAfterIt()
    {
        var step = new JumpStep(NavLinkKind.Jump2, At(0, 0), At(1, 0, 8), T0);
        Assert.Equal(DriveMove.Jump, step.Tick(T(0), Host(At(0, 0)), Ground)?.Move);
        Assert.Equal(DriveMove.Run, step.Tick(T(0.1f), Host(At(0, 0, 1), 1, 9), Ground)?.Move);
        // Над местом, а второго нажатия ещё не было — не «стоять»: высота второго нужна до самого места
        Assert.Null(step.Tick(T(0.3f), Host(At(0.5f, 0, 2.5f), 1, 6), Ground));
        Assert.Equal(DriveMove.Jump, step.Tick(T(0.6f), Host(At(0.8f, 0, 4.2f), 1, JumpArc.SecondAt), Ground)?.Move);
        Assert.Equal(DriveMove.Stand, step.Tick(T(0.7f), Host(At(0.9f, 0, 5.1f), 2, 9), Ground)?.Move);
        Assert.Null(step.Tick(T(1.5f), Host(At(0.9f, 0, 8.5f), 2, 1), Ground));
        Assert.False(step.Done);
    }

    [Fact]
    public void NoTakeoffPressesAgainThenGivesUp()
    {
        var step = new JumpStep(NavLinkKind.Jump, At(7, 0), At(12, 0, 1.4f), T0);
        var host = Host(At(7, 0));
        Assert.Equal(DriveMove.Jump, step.Tick(T(0), host, Ground)?.Move);
        Assert.Null(step.Tick(T(0.5f), host, Ground));
        Assert.Equal(DriveMove.Jump, step.Tick(T(0.6f), host, Ground)?.Move);
        Assert.Null(step.Tick(T(1.1f), host, Ground));
        Assert.Null(step.Tick(T(1.2f), host, Ground));
        Assert.True(step.Done);
        Assert.True(step.NoTakeoff);
    }

    [Fact]
    public void UnknownJumpCounterIsNoTakeoff()
    {
        var step = new JumpStep(NavLinkKind.Jump, At(7, 0), At(12, 0, 1.4f), T0);
        var host = new DriveHost(At(7, 0));
        for (var t = 0f; t < 1.3f && !step.Done; t += 0.1f)
            step.Tick(T(t), host, Ground);
        Assert.True(step.NoTakeoff);
    }

    [Fact]
    public void LongerThanSixSecondsInAirEnds()
    {
        var step = new JumpStep(NavLinkKind.Jump, At(7, 0), At(12, 0, 1.4f), T0);
        step.Tick(T(0), Host(At(7, 0)), Ground);
        step.Tick(T(0.1f), Host(At(7, 0, 1), 1, 9), Ground);
        Assert.Null(step.Tick(T(5.9f), Host(At(30, 0, 5), 1, -5), Ground));
        Assert.False(step.Done);
        step.Tick(T(6), Host(At(30, 0, 5), 1, -5), Ground);
        Assert.True(step.Done);
        Assert.False(step.NoTakeoff);
    }

    [Fact]
    public void TurnStandsBeforePressButDescentDoesNot()
    {
        var jump = new JumpStep(NavLinkKind.Jump, At(7, 0), At(12, 0, 1.4f), T0, turn: true);
        Assert.Equal(DriveMove.Stand, jump.Tick(T(0), Host(At(7, 0.3f)), Ground)?.Move);
        Assert.Equal(DriveMove.Jump, jump.Tick(T(0.1f), Host(At(7, 0.3f)), Ground)?.Move);

        var descent = new JumpStep(NavLinkKind.Descent, At(19.5f, 0, 1.4f), At(22, 0), T0, turn: true);
        Assert.Equal(DriveMove.Run, descent.Tick(T(0), Host(At(19.5f, 0, 1.4f)), Ground)?.Move);
    }

    [Fact]
    public void DescentRunsStandsOverPlaceAndLandsWhenStill()
    {
        var step = new JumpStep(NavLinkKind.Descent, At(19.5f, 0, 1.4f), At(22, 0), T0);
        Assert.Equal(new DriveCommand(DriveMove.Run, At(22, 0)), step.Tick(T(0), Host(At(19.5f, 0, 1.4f)), Ground));
        Assert.Null(step.Tick(T(0.1f), Host(At(20, 0, 1.4f)), Ground));
        Assert.Equal(DriveMove.Stand, step.Tick(T(0.5f), Host(At(21.3f, 0, 0.8f)), Ground)?.Move);
        // Падает — высота меняется
        step.Tick(T(0.6f), Host(At(21.3f, 0, 0.3f)), Ground);
        step.Tick(T(0.7f), Host(At(21.3f, 0, 0)), Ground);
        step.Tick(T(0.8f), Host(At(21.3f, 0, 0)), Ground);
        Assert.False(step.Done);
        step.Tick(T(0.9f), Host(At(21.3f, 0, 0)), Ground);
        Assert.True(step.Done);
    }

    [Fact]
    public void DescentStuckAtEdgeEndsAfterOneSecondNotAfterWholeLimit()
    {
        // Предел — бег 2,5 м (0,5 с) + падение 1,4 м (0,53 с) + 3 с; перс упёрся на бегу и стоит — конец через секунду, «упёрся»
        var step = new JumpStep(NavLinkKind.Descent, At(19.5f, 0, 1.4f), At(22, 0), T0);
        var host = Host(At(19.8f, 0, 1.4f));
        step.Tick(T(0), host, Ground);
        step.Tick(T(0.9f), host, Ground);
        Assert.False(step.Done);
        step.Tick(T(1.1f), host, Ground);
        Assert.True(step.Done);
        Assert.True(step.Blocked);
        Assert.False(step.NoTakeoff);
    }

    [Fact]
    public void DescentSlowRunIsNotBlocked()
    {
        // Сдвиг на 0,3 м и больше раз в секунду — не «упёрся» (качка, подъём на склон)
        var step = new JumpStep(NavLinkKind.Descent, At(10, 0, 1.4f), At(22, 0), T0);
        step.Tick(T(0), Host(At(10, 0, 1.4f)), Ground);
        for (var i = 1; i <= 30; i++)
            step.Tick(T(i * 0.1f), Host(At(10 + i * 0.1f, 0, 1.4f)), Ground);
        Assert.False(step.Done);
        Assert.False(step.Blocked);
    }
}
