using System.Linq;
using Notes.Core.Brain.Quests;
using Xunit;

namespace Notes.Tests.Brain;

/// <summary>Подсказки к заданиям (<see cref="QuestHints"/>): вшитый файл, разбор, испорченный файл не роняет бота.</summary>
public class QuestHintsTests
{
    [Fact]
    public void Embedded_HasBoxOnBridgeFor146()
    {
        var hints = QuestHints.Load(null);

        Assert.Null(hints.Problem);
        var box = Assert.Single(hints.For("comeback146"), h => h.Quest == 3430);
        Assert.Equal(11116u, box.Target);
        Assert.Equal(284.2f, box.At!.Value.Height, 1);
        Assert.Empty(hints.For("pwclassic136"));
    }

    [Fact]
    public void Parse_PointIsXYHeight()
    {
        var hints = QuestHints.Parse("""
            [ // комментарий
              { "server": "s", "quest": 7, "at": [1, 2, 3], "via": [[4, 5, 6]], "flightOnly": true }
            ]
            """);

        var hint = Assert.Single(hints.All);
        Assert.Equal((1f, 2f, 3f), (hint.At!.Value.X, hint.At.Value.Y, hint.At.Value.Height));
        Assert.Equal((4f, 5f, 6f), (hint.Via[0].X, hint.Via[0].Y, hint.Via[0].Height));
        Assert.True(hint.FlightOnly);
        Assert.Null(hint.Target);
    }

    [Theory]
    [InlineData("[ { \"server\": \"s\", \"quest\": 7, \"at\": [1, 2] } ]", "[x, y, h]")]
    [InlineData("[ { \"server\": \"s\", \"quest\": 7 } ]", "пустая")]
    [InlineData("[ { \"quest\": 7, \"at\": [1, 2, 3] } ]", "server")]
    [InlineData("[ { \"server\": \"s\", \"at\": [1, 2, 3] } ]", "quest")]
    [InlineData("[ { \"server\": \"s\", \"quest\": 7, \"at\": [1, 2, 3] }, { \"server\": \"s\", \"quest\": 7, \"at\": [1, 2, 3] } ]", "дважды")]
    [InlineData("[ { \"server\": ", "quest-hints.jsonc")]
    public void Broken_NoHintsAndReason(string json, string reason)
    {
        var hints = QuestHints.Parse(json);

        Assert.Empty(hints.All);
        Assert.Contains(reason, hints.Problem);
        Assert.StartsWith(QuestHints.FileName, hints.Problem);
    }
}
