using System.Collections.Generic;
using System.Linq;
using Notes.Core.Travel;
using Notes.Core.World;
using Xunit;

namespace Notes.Tests.Brain.Team;

/// <summary>
/// У NPC два места: ближнее по прямой далеко от точек телепорта, у дальнего точка рядом. Группа идёт к одному месту — к тому, куда
/// быстрее; NPC там не оказалось — вся к другому.
/// </summary>
public partial class QuestBehaviorTeamTests
{
    private static readonly Position NearByLine = new(2300, 0, 0), ByTeleport = new(3000, 0, 0);

    // Открытые точки у участников разные: у Беты точки рядом с ближним местом нет
    private List<Member> TwoPlaces()
    {
        const uint giver = 2974;
        var talk = new QuestInfo(7656, "Поручение", 0, QuestGoals.Talk, giver, [], []);
        _cardOf = id => id == 7656 ? new QuestCard(talk) { ByNpc = true } : null;
        _morePlaces[(int)giver] = [NearByLine, ByTeleport];
        _masters = [new TeleportMaster(4000, "Мастер", new Position(20, 0, 0),
            [new TeleportPoint(1, 6, "Порт", new Position(1830, 0, 0), 200), new TeleportPoint(2, 7, "Печь", new Position(2970, 0, 0), 200)])];
        _walk = true;
        foreach (var (nick, wid, open) in new[] { ("Альфа", 0x100u, new[] { 6, 7 }), ("Бета", 0x200u, new[] { 7 }) })
        {
            var m = Add(nick, wid, new Position(0, 0, 0));
            (m.World.Quests, m.World.OpenWaypoints) = ([talk], [.. open]);
        }
        return _members;
    }

    [Fact]
    public void NpcOfTwoPlaces_GroupGoesToOne_QuickestByWay()
    {
        TwoPlaces();
        for (var i = 0; i < 4; i++)
            Round();

        Assert.True(_team.Current("1") is { Placed: true });
        Assert.Equal(ByTeleport, _team.Current("1")!.At);
        // Альфа, хоть у него и открыт «Порт», и Бета — оба через мастера к «Печи»
        Assert.All(_members, m => Assert.Contains(m.Log, e => e.Message.Contains("точка «Печь»")));
        // По дороге оказались ближе к другому месту — место прежнее
        foreach (var m in _members)
            m.World.Position = new Position(2200, 0, 0);
        for (var i = 0; i < 8; i++)
            Round();
        Assert.Equal(ByTeleport, _team.Current("1")!.At);
        Assert.DoesNotContain(_members.SelectMany(m => m.Actions.Calls), c => c.StartsWith("drive (2300"));
    }

    [Fact]
    public void NpcNotAtPlace_WholeGroupGoesToAnother()
    {
        TwoPlaces();
        Round();
        foreach (var m in _members)
            m.World.Position = ByTeleport;
        for (var i = 0; i < 14; i++)
            Round(1);

        Assert.Equal(NearByLine, _team.Current("1")!.At);
        Assert.All(_members, m => Assert.Contains(m.Actions.Calls, c => c.StartsWith("drive (2300")));
    }
}
