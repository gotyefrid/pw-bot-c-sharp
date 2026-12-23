using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Brain;
using Notes.Core.Control;
using Notes.Core.World;
using Xunit;

namespace Notes.Tests.Brain;

/// <summary>Очередь заданий: добавить, повтор, поглощение цепочкой, перенос, версия, застрявшее.</summary>
public class QuestQueueTests
{
    private readonly QuestQueue _queue = new();

    // Цепочка 1 → 2 → 3; остальные задания — одиночные
    private static IReadOnlyList<int> Links(QuestQueueRow row) => row.Chain && row.Id is >= 1 and <= 3 ? [1, 2, 3] : [row.Id];

    private static string Title(int id) => $"«{id}»";

    private int[] Rows => _queue.State.Rows.Select(r => r.Id).ToArray();

    [Fact]
    public void Add_appends_and_raises_version()
    {
        _queue.Add(10, false, Links, Title);
        var version = _queue.State.Version;
        _queue.Add(20, false, Links, Title);

        Assert.Equal([10, 20], Rows);
        Assert.True(_queue.State.Version > version);
    }

    [Fact]
    public void Same_quest_twice_is_refused_with_its_row()
    {
        _queue.Add(10, false, Links, Title);
        _queue.Add(1, true, Links, Title);

        Assert.Contains("строка 1", Assert.Throws<ControlException>(() => _queue.Add(10, false, Links, Title)).Message);
        // Звено цепочки отдельной строкой — тоже уже в очереди
        Assert.Contains("строка 2", Assert.Throws<ControlException>(() => _queue.Add(2, false, Links, Title)).Message);
    }

    [Fact]
    public void Chain_absorbs_rows_of_its_links()
    {
        _queue.Add(2, false, Links, Title);
        _queue.Add(10, false, Links, Title);

        var done = _queue.Add(3, true, Links, Title);

        Assert.Equal([10, 3], Rows);
        Assert.Contains("убраны строки: «2»", done);
    }

    // Цепочка 31 → 32 другого класса, чем персонаж страницы: звенья строки — по всем участникам, иначе «Повторить», «Сделать первым»
    // и «уже в очереди» второе звено не видят
    [Fact]
    public void Group_links_are_of_all_members()
    {
        var now = new DateTime(2026, 12, 22, 12, 0, 0, DateTimeKind.Utc);
        var chains = new QuestChains([new QuestLink(31, 0, [], 0, [4]), new QuestLink(32, 0, [31], 0, [4])]);
        var links = QuestQueue.LinksOf(chains, [(3, new HashSet<int>()), (4, new HashSet<int>())]);
        Assert.Contains("2 звена", _queue.Add(31, true, links, Title));
        _queue.Add(10, false, links, Title);

        Assert.Contains("строка 1", Assert.Throws<ControlException>(() => _queue.Add(32, false, links, Title)).Message);
        _queue.MarkStuck(32, "не дойти", now);
        _queue.Retry(31, links, Title);
        Assert.False(_queue.IsStuck(32, now));
        _queue.MarkStuck(32, "не дойти", now);
        _queue.Move(10, 31, links, Title);
        _queue.MakeFirst(32, false, links, Title);
        Assert.Equal([31, 10], Rows);
        Assert.False(_queue.IsStuck(32, now));
    }

    [Fact]
    public void Move_puts_row_before_other_or_to_end()
    {
        foreach (var id in new[] { 10, 20, 30 })
            _queue.Add(id, false, Links, Title);

        _queue.Move(30, 10, Links, Title);
        Assert.Equal([30, 10, 20], Rows);
        _queue.Move(30, null, Links, Title);
        Assert.Equal([10, 20, 30], Rows);
    }

    [Fact]
    public void Link_of_chain_is_not_a_row()
    {
        _queue.Add(1, true, Links, Title);

        Assert.Contains("звено строки 1", Assert.Throws<ControlException>(() => _queue.Remove(2, Links, Title)).Message);
        Assert.Contains("нет в очереди", Assert.Throws<ControlException>(() => _queue.Remove(99, Links, Title)).Message);
    }

    [Fact]
    public void Stuck_retries_in_five_minutes_and_after_third_time_only_by_retry()
    {
        var now = new DateTime(2026, 12, 22, 12, 0, 0, DateTimeKind.Utc);
        _queue.Add(10, false, Links, Title);

        _queue.MarkStuck(10, "не дойти", now);
        Assert.True(_queue.IsStuck(10, now.AddMinutes(4)));
        Assert.False(_queue.IsStuck(10, now.AddMinutes(5)));
        _queue.MarkStuck(10, "не дойти", now);
        var third = _queue.MarkStuck(10, "не дойти", now);
        Assert.Null(third.Until);
        Assert.True(_queue.IsStuck(10, now.AddHours(1)));

        _queue.Retry(10, Links, Title);
        Assert.False(_queue.IsStuck(10, now));
        Assert.Equal([10], _queue.Retried.Ids);
    }

    [Fact]
    public void First_moves_up_and_releases_links()
    {
        var now = DateTime.UtcNow;
        _queue.Add(10, false, Links, Title);
        _queue.Add(1, true, Links, Title);
        _queue.MarkStuck(2, "NPC не дал", now);

        _queue.First(1, Links, Title);

        Assert.Equal([1, 10], Rows);
        Assert.False(_queue.IsStuck(2, now));
        Assert.Equal([1, 2, 3], _queue.Retried.Ids);
    }

    [Fact]
    public void Complete_removes_row_and_counts()
    {
        _queue.Add(10, false, Links, Title);
        _queue.Add(20, false, Links, Title);

        _queue.Complete(new QuestQueueRow(10, false));

        Assert.Equal([20], Rows);
        Assert.Equal(1, _queue.DoneCount);
    }

    [Fact]
    public void Same_nick_on_other_server_has_its_own_queue()
    {
        var queues = new QuestQueues();

        Assert.Same(queues.OfCharacter("comeback146", "Персонаж"), queues.OfCharacter("comeback146", "персонаж "));
        Assert.NotSame(queues.OfCharacter("comeback146", "Персонаж"), queues.OfCharacter("comeback136", "Персонаж"));
    }

    [Fact]
    public void Public_queue_takes_only_prepared_and_only_this_quest()
    {
        var queues = new QuestQueues(isPublic: true);
        var own = queues.OfCharacter("comeback146", "Персонаж");

        Assert.Contains("не из списка подготовленных квестов", Assert.Throws<ControlException>(() => own.Add(1179, false, Links, Title)).Message);
        Assert.Throws<ControlException>(() => own.MakeFirst(1179, true, Links, Title));
        // Номер из списка — строкой «только это», даже если просили цепочку
        own.Add(7345, true, Links, Title);
        Assert.Equal([new QuestQueueRow(7345, false)], own.State.Rows);
        // У группы в публичной сборке квестов нет
        Assert.Throws<ControlException>(() => queues.OfGroup("1").Add(7345, false, Links, Title));
        // Полная — любые
        new QuestQueues().OfCharacter("comeback146", "Персонаж").Add(1179, true, Links, Title);
    }

    // Правки игрока считаются отдельно: строку, которую бот сделал и закрыл сам, группа не примет за правку
    [Fact]
    public void Edits_count_player_changes_not_completed_rows()
    {
        Func<QuestQueueRow, IReadOnlyList<int>> self = r => [r.Id];
        Func<int, string> title = n => $"задание {n}";
        var queue = new QuestQueue();
        var was = queue.State.Edits;
        void Edited(Action edit)
        {
            edit();
            Assert.Equal(++was, queue.State.Edits);
        }
        foreach (var id in new[] { 1, 2, 3 })
            Edited(() => queue.Add(id, chain: false, self, title));
        Edited(() => queue.Move(3, 1, self, title));
        Edited(() => queue.First(2, self, title));
        Edited(() => queue.Retry(2, self, title));
        Edited(() => queue.Remove(3, self, title));

        var version = queue.State.Version;
        queue.Complete(new QuestQueueRow(2, false));

        Assert.Equal((was, version + 1), (queue.State.Edits, queue.State.Version));
        Edited(() => queue.Clear());
    }
}
