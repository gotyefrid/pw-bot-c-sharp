using System.Collections.Generic;
using Notes.Core.Brain.Quests;
using Notes.Core.Settings;
using Notes.Core.World;
using Xunit;

namespace Notes.Tests.Brain.Quests;

/// <summary>Правило «какие задания можно брать и сдавать»: полная сборка — любые, публичная — подготовленные и их подзадания.</summary>
public class QuestGateTests
{
    private const int Jade = 7345, Part = 7346, Inner = 7347, Other = 1179;

    private readonly Dictionary<int, QuestCard> _cards = new()
    {
        [Jade] = Card(Jade, 0),
        [Part] = Card(Part, Jade),
        [Inner] = Card(Inner, Part),
        [Other] = Card(Other, 0),
    };

    private static QuestCard Card(int id, int parent) => new(new QuestInfo(id, $"Задание {id}", parent, QuestGoals.Talk, 1, [], []));

    private QuestCard? Read(int id) => _cards.TryGetValue(id, out var card) ? card : null;

    [Fact]
    public void Open_AllowsAnything_EvenWithoutCard()
    {
        Assert.False(QuestGate.Open.Limited);
        Assert.True(QuestGate.Open.Allows(Other, null));
        Assert.True(QuestGate.Open.Allows(99999, _ => null));
    }

    [Fact]
    public void Only_AllowsListedAndItsParts_RefusesOthers()
    {
        var gate = QuestGate.Only([Jade]);

        Assert.True(gate.Limited);
        Assert.True(gate.Allows(Jade, null));
        Assert.True(gate.Allows(Part, Read));
        Assert.True(gate.Allows(Inner, Read));
        Assert.Equal($"задание {Other} не из списка подготовленных квестов", gate.Refusal(Other, Read));
    }

    [Fact]
    public void Only_UnreadCard_Refuses()
    {
        var gate = QuestGate.Only([Jade]);

        Assert.Contains("карточка не прочиталась", gate.Refusal(Part, null));
        Assert.Contains("карточка не прочиталась", gate.Refusal(Part, _ => null));
        // Родитель не прочитался — тоже отказ, а не «можно»
        Assert.Contains("карточка не прочиталась", gate.Refusal(Inner, id => id == Inner ? _cards[Inner] : null));
    }

    [Fact]
    public void Follow_IgnoresList_OtherModesKeepIt()
    {
        var gate = QuestGate.Only([Jade]);

        Assert.Same(QuestGate.Open, gate.For(BotMode.Follow));
        Assert.Same(gate, gate.For(BotMode.LevelUp));
        Assert.Same(gate, gate.For(BotMode.FarmMobs));
    }

    [Fact]
    public void Edition_PublicTakesCatalogOfServer_FullTakesAll()
    {
        var pub = QuestGate.Edition(true, "comeback146");
        Assert.True(pub.Limited);
        Assert.True(pub.Allows(7320, null));
        Assert.True(pub.Allows(7518, null));
        Assert.False(pub.Allows(Other, Read));
        // Морай (25960) в каталог пока не входит
        Assert.False(pub.Allows(25960, null));

        // Сервер без подготовленных квестов: публичная берёт ничего, полная — всё
        Assert.False(QuestGate.Edition(true, "pwclassic136").Allows(Jade, null));
        Assert.Same(QuestGate.Open, QuestGate.Edition(false, "comeback146"));
    }

    [Fact]
    public void ForServer_FollowsBuildEdition()
        => Assert.Equal(QuestGate.PublicEdition, QuestGate.ForServer("comeback146").Limited);
}
