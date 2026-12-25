using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Brain;
using Notes.Core.Calls;
using Notes.Core.World;
using Notes.Tests.Fakes;
using Xunit;

namespace Notes.Tests.Brain;

/// <summary>«Доступные» страницы — по проверке игры в фоне: новое появляется, сделанное сегодня пропадает, пока ответа нет — прежний список.</summary>
public class PageOffersTests
{
    private readonly FakeWorld _world = new();
    private readonly List<Action> _background = [];
    private readonly Dictionary<int, uint> _codes = [];
    private readonly HashSet<int> _again = [];
    private readonly PageOffers _offers;
    private DateTime _now = new(2026, 12, 25, 12, 0, 0, DateTimeKind.Utc);
    private bool _fails;
    private readonly List<string> _told = [];
    private string _why = "персонаж не в мире";

    public PageOffersTests()
    {
        _offers = new PageOffers((_, ids) =>
        {
            return _fails ? CallResult.Refused(_why)
                : CallResult.Done with { Values = ids.Select(id => _codes.TryGetValue(id, out var code) ? code : 0u).ToList() };
        }, _again.Contains, q => q with { TimeLimitInside = q.Id }, () => _now, _background.Add, _told.Add);
        _world.Quests = [];
        _world.QuestsDone = [];
        // Список игры отстал: 1 сегодня уже сделано, 3 только что открылось
        _world.AvailableQuests = [Q(1), Q(2)];
        _world.QuestCandidates = [Q(1), Q(2), Q(3)];
        _codes[1] = 6;
    }

    private static QuestInfo Q(int id) => new(id, $"Задание {id}", 0, QuestGoals.Talk, 100, [], []) { GiverNpc = 100 };

    private int[] Shown() => _offers.Of(_world.Snapshot())!.Select(q => q.Id).ToArray();

    private void Answer()
    {
        var asks = _background.ToList();
        _background.Clear();
        foreach (var ask in asks)
            ask();
    }

    [Fact]
    public void Old_list_until_game_answers_then_new_appears_and_done_today_leaves()
    {
        Assert.Equal([1, 2], Shown());
        Assert.Equal([1, 2], Shown());
        Assert.Single(_background);

        Answer();

        Assert.Equal([2, 3], Shown());
        // Лимит времени подзаданий — дочитан: у кандидатов его нет
        Assert.Equal(3, _offers.Of(_world.Snapshot())![1].TimeLimitInside);
    }

    [Fact]
    public void Asked_rarely_sooner_when_journal_changes()
    {
        Shown();
        Answer();
        _now += PageOffers.Gap;
        Shown();
        Assert.Empty(_background);

        _world.Quests = [Q(2)];
        Shown();
        Assert.Single(_background);
        Answer();
        _world.Quests = [];
        _now += PageOffers.Gap - TimeSpan.FromSeconds(1);
        Shown();
        Assert.Empty(_background);
        _now += TimeSpan.FromSeconds(1);
        Shown();
        Assert.Single(_background);
        Answer();

        // Ничего не менялось — всё равно раз в минуту: новый день, расписание
        _codes.Remove(1);
        _now += PageOffers.Again;
        Shown();
        Answer();
        Assert.Equal([1, 2, 3], Shown());
    }

    // Дневное в сданные не пишется: взял и сдал — до следующей проверки в списке мелькнуть не должно
    [Fact]
    public void Daily_taken_and_turned_in_does_not_come_back_before_check()
    {
        Shown();
        Answer();
        _world.Quests = [Q(2)];
        Assert.Equal([3], Shown());
        _world.Quests = [];
        _codes[2] = 6;
        Assert.Equal([3], Shown());
        _now += PageOffers.Gap;
        Shown();
        Answer();
        Assert.Equal([3], Shown());
    }

    [Fact]
    public void Done_leaves_at_once_repeatable_stays()
    {
        Shown();
        Answer();
        _again.Add(3);
        _world.QuestsDone = [new QuestDone(2, false), new QuestDone(3, false)];
        Assert.Equal([3], Shown());
    }

    [Fact]
    public void Failed_check_keeps_list_and_is_repeated()
    {
        Shown();
        Answer();
        (_fails, _now) = (true, _now + PageOffers.Again);
        Shown();
        Answer();
        Assert.Equal([2, 3], Shown());
        Assert.Empty(_background);

        (_fails, _now) = (false, _now + PageOffers.Gap);
        _codes[2] = 6;
        Shown();
        Answer();
        Assert.Equal([3], Shown());
    }

    // Причина отказа — в лог один раз, а не при каждом повторе; другая причина или отказ после удачи — снова
    [Fact]
    public void Failure_reason_is_told_once_until_check_succeeds()
    {
        void Check(bool fails, string why)
        {
            (_fails, _why, _now) = (fails, why, _now + PageOffers.Again);
            Shown();
            Answer();
        }

        Check(true, "нет окна");
        Check(true, "нет окна");
        Check(true, "не в мире");
        Check(true, "нет окна");
        Assert.Equal(["нет окна", "не в мире"], _told);
        Check(false, "");
        Check(true, "нет окна");
        Assert.Equal(["нет окна", "не в мире", "нет окна"], _told);
    }

    [Fact]
    public void Answer_about_previous_character_is_dropped()
    {
        Shown();
        _world.Name = "Другой";
        _world.AvailableQuests = [Q(2)];
        Assert.Equal([2], Shown());
        Answer();
        Assert.Equal([2], Shown());
        // Свой ответ — сразу, не ждёт паузы прежнего персонажа
        Assert.Single(_background);
        Answer();
        Assert.Equal([2, 3], Shown());
    }

    [Fact]
    public void Without_candidates_game_list_is_shown_and_game_is_not_asked()
    {
        _world.QuestCandidates = null;
        Assert.Equal([1, 2], Shown());
        _world.Quests = null;
        _world.QuestCandidates = [Q(3)];
        Assert.Equal([1, 2], Shown());
        Assert.Empty(_background);
    }

    [Fact]
    public void Check_goes_in_parts_and_stops_when_character_leaves()
    {
        var parts = new List<int>();
        var (pauses, left) = (0, 99);
        CallResult Ask() => QuestOffers.InParts(Enumerable.Range(1, 120).ToList(), 50, ids =>
        {
            parts.Add(ids.Count);
            return CallResult.Done with { Values = ids.Select(id => (uint)id).ToList() };
        }, () => left-- > 0, () => pauses++);

        var all = Ask();
        Assert.True(all.Ok);
        Assert.Equal(Enumerable.Range(1, 120).Select(i => (uint)i), all.Values!);
        Assert.Equal([50, 50, 20], parts);
        Assert.Equal(2, pauses);

        parts.Clear();
        left = 1;
        Assert.False(Ask().Ok);
        Assert.Equal([50], parts);
    }

    [Fact]
    public void Refused_part_refuses_whole_check()
    {
        var calls = 0;
        var answer = QuestOffers.InParts([1, 2, 3], 2, ids => ++calls == 1 ? CallResult.Done with { Values = ids.Select(_ => 0u).ToList() } : CallResult.Refused("окно"), () => true, () => { });
        Assert.Equal((false, 2), (answer.Ok, calls));
    }
}
