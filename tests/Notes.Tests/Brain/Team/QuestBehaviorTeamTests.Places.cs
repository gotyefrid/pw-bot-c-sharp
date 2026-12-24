using System;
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

    // Группа с заданием у NPC, места — по списку; ходы по секунде, «дошёл» — сразу. Какие места по очереди выбирала
    private List<float> Walk(int seconds, Position[] places, Func<Member, Position, bool>? reach = null, bool queue = false)
    {
        const uint giver = 2974;
        var talk = new QuestInfo(7656, "Поручение", 0, QuestGoals.Talk, giver, [], []);
        _cardOf = id => id == 7656 ? new QuestCard(talk) { ByNpc = true } : null;
        _morePlaces[(int)giver] = [.. places];
        _walk = true;
        if (queue)
            GroupQueue(7656);
        foreach (var (nick, wid) in new[] { ("Альфа", 0x100u), ("Бета", 0x200u) })
            Add(nick, wid, new Position(0, 0, 0)).World.Quests = [talk];
        var went = new List<float>();
        for (var i = 0; i < seconds; i++)
        {
            Round(1);
            if (_team.Current("1")?.At is { } at && (went.Count == 0 || went[went.Count - 1] != at.X))
                went.Add(at.X);
            foreach (var m in _members)
                if (_drivers[m.World.Name].State is { Done: false, Goal: { } goal })
                    if (reach?.Invoke(m, goal) == false)
                        _drivers[m.World.Name].Finish(DriveStatus.Failed, "пути нет");
                    else
                        m.World.Position = goal;
        }
        return went;
    }

    // NPC нет нигде: каждое место — один раз, потом задание отложено у обоих с причиной, а не хождение по кругу
    [Theory]
    [InlineData(2, false)]
    [InlineData(3, false)]
    [InlineData(4, false)]
    [InlineData(3, true)]
    public void NpcNowhere_EachPlaceOnce_ThenDeferredForAll(int places, bool queue)
    {
        var went = Walk(120, Enumerable.Range(1, places).Select(i => new Position(300 * i, 0, 0)).ToArray(), queue: queue);

        Assert.Equal(Enumerable.Range(1, places).Select(i => 300f * i), went.Take(places));
        Assert.True(went.Count == places, string.Join(" ", went));
        Assert.Contains(_members.SelectMany(m => m.Log), e => e.Message.Contains($"NPC 2974: пробовал все места ({places}) — на месте нет"));
        Assert.Null(_team.Current("1"));
        if (queue)
            Assert.Contains("пробовал все места", Assert.Single(_team.Blocked("1")).Why);
    }

    // Одному не дойти до первого места, другому — до второго: тоже не по кругу
    [Fact]
    public void EachCannotReachOther_DeferredForAll()
    {
        var went = Walk(120, [new Position(300, 0, 0), new Position(600, 0, 0)], (m, goal) => goal.X != (m.World.Name == "Альфа" ? 300 : 600));

        Assert.Equal([300f, 600f], went);
        Assert.Contains(_members.SelectMany(m => m.Log), e => e.Message.Contains("пробовал все места (2) — не дойти"));
        Assert.Null(_team.Current("1"));
    }
}
