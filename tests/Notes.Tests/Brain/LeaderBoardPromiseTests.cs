using System;
using Notes.Core.Brain.Follow;
using Xunit;

namespace Notes.Tests.Brain;

/// <summary>Обещание «иду воскрешать» на табло снимков окна: ставит лекарь каждый ход, живёт 5 с, чужое не перебивается.</summary>
public class LeaderBoardPromiseTests
{
    private static readonly DateTime T0 = new(2026, 12, 19, 12, 0, 0);

    [Fact]
    public void Promise_LivesFiveSeconds()
    {
        var board = new LeaderBoard();
        Assert.Null(board.Reviver("Гамма", T0));

        Assert.True(board.PromiseRevive("Бета", "Гамма", T0));

        Assert.Equal("Бета", board.Reviver("гамма", T0 + LeaderBoard.PromiseLife));
        Assert.Null(board.Reviver("Гамма", T0 + LeaderBoard.PromiseLife + TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public void FreshPromise_OfAnother_IsKept_OldOneIsTaken()
    {
        var board = new LeaderBoard();
        board.PromiseRevive("Бета", "Гамма", T0);

        Assert.False(board.PromiseRevive("Дельта", "Гамма", T0.AddSeconds(2)));
        Assert.Equal("Бета", board.Reviver("Гамма", T0.AddSeconds(2)));
        Assert.True(board.PromiseRevive("Бета", "Гамма", T0.AddSeconds(3)));

        Assert.True(board.PromiseRevive("Дельта", "Гамма", T0.AddSeconds(9)));
        Assert.Equal("Дельта", board.Reviver("Гамма", T0.AddSeconds(9)));
    }

    [Fact]
    public void Drop_OnlyOwnPromise()
    {
        var board = new LeaderBoard();
        board.PromiseRevive("Бета", "Гамма", T0);

        board.DropPromise("Дельта", "Гамма");
        Assert.Equal("Бета", board.Reviver("Гамма", T0));

        board.DropPromise("Бета", "Гамма");
        Assert.Null(board.Reviver("Гамма", T0));
    }
}
