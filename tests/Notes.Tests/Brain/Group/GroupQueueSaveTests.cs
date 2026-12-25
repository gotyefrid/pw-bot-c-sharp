using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Notes.Core.Brain;
using Notes.Core.Brain.Group;
using Notes.Core.Settings;
using Xunit;

namespace Notes.Tests.Brain.Group;

/// <summary>Очередь группы между запусками: каждый запуск — новая книга и новые очереди на том же groups.json.</summary>
public class GroupQueueSaveTests : IDisposable
{
    private const string Server = "comeback146";
    private static readonly QuestQueueRow[] Two = [new(20, true), new(10, false)];
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "notes-group-queue-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_folder))
            Directory.Delete(_folder, recursive: true);
    }

    private (GroupBook Book, QuestQueues Queues) Launch()
    {
        var book = new GroupBook(new GroupFile(_folder));
        var queues = new QuestQueues();
        queues.Keep(book);
        return (book, queues);
    }

    private static void Add(QuestQueue queue, int id, bool chain = false) => queue.Add(id, chain, Links, Title);

    private static IReadOnlyList<int> Links(QuestQueueRow row) => [row.Id];

    private static string Title(int id) => $"«{id}»";

    // Первый запуск: группа из двух, строки 20 (цепочка) и 10
    private (GroupBook Book, QuestQueues Queues) Saved()
    {
        var (book, queues) = Launch();
        book.Create(Server, ["Альфа", "Бета"]);
        var queue = queues.OfGroup("1");
        Add(queue, 10);
        Add(queue, 20, chain: true);
        queue.Move(20, 10, Links, Title);
        return (book, queues);
    }

    // Окно не закрывали: сохранено самой правкой. Смена лидера — та же группа
    [Fact]
    public void Same_group_gets_its_rows_back_in_order()
    {
        Saved().Book.MakeLeader("Бета");

        var queue = Launch().Queues.OfGroup("1");

        Assert.Equal(Two, queue.State.Rows);
        Assert.Equal((0, false), (queue.DoneCount, queue.EmptiedByPlayer));
        Assert.Empty(queue.Stuck);
    }

    // Группа помнит персонажей, а не вкладки: пока участники подключаются по одному, запуск за запуском, очередь на месте
    [Fact]
    public void Launches_and_settings_edits_without_anyone_connected_keep_rows()
    {
        Saved();
        Launch();
        Launch().Book.SetWait(1, 15);

        Assert.Equal(Two, Launch().Queues.OfGroup("1").State.Rows);
    }

    [Fact]
    public void Rows_removed_completed_or_cleared_do_not_return()
    {
        var queue = Saved().Queues.OfGroup("1");
        queue.Remove(10, Links, Title);
        Assert.Equal([Two[0]], Launch().Queues.OfGroup("1").State.Rows);

        Add(queue, 30);
        queue.Complete(Two[0]);
        Assert.Equal([new QuestQueueRow(30, false)], Launch().Queues.OfGroup("1").State.Rows);

        queue.Clear();
        Assert.Empty(Launch().Queues.OfGroup("1").State.Rows);
    }

    // Группу распустили и собрали другую (или ту же) под тем же номером — очередь пустая, и старая, которую ещё держит бот, в неё не пишет
    [Theory]
    [InlineData("Бета")]
    [InlineData("Гамма")]
    public void Disbanded_group_leaves_no_queue_to_the_next_one(string second)
    {
        var (book, queues) = Saved();
        var old = queues.OfGroup("1");
        book.Disband(1);
        Assert.Empty(queues.OfGroup("1").State.Rows);

        book.Create(Server, ["Альфа", second]);
        old.Complete(Two[0]);

        Assert.Empty(queues.OfGroup("1").State.Rows);
        Assert.Empty(Launch().Queues.OfGroup("1").State.Rows);

        Add(queues.OfGroup("1"), 40);
        Assert.Equal([new QuestQueueRow(40, false)], Launch().Queues.OfGroup("1").State.Rows);
    }

    [Fact]
    public void Each_group_has_its_own_rows()
    {
        var (book, queues) = Saved();
        book.Create("comeback136", ["Гамма", "Дельта"]);
        Add(queues.OfGroup("2"), 50);

        var again = Launch().Queues;

        Assert.Equal(Two, again.OfGroup("1").State.Rows);
        Assert.Equal([new QuestQueueRow(50, false)], again.OfGroup("2").State.Rows);
    }

    // Негодные строки — мимо, остальные строки, группа и файл целы; поля нет (файл прошлой версии) — очередь пустая
    [Theory]
    [InlineData("\"Queue\": [ { \"Id\": 10, \"Chain\": false }, 7, null, { \"Id\": \"x\" }, { \"Id\": -1 }, { \"Id\": 99999999999 }, { \"Id\": 10 }, { \"Id\": 20 } ],", "10-,20+")]
    [InlineData("\"Queue\": \"мусор\",", "")]
    [InlineData("\"Queue\": null,", "")]
    [InlineData("", "")]
    public void Bad_rows_are_skipped_and_the_group_stays(string queue, string expected)
    {
        Directory.CreateDirectory(_folder);
        File.WriteAllText(new GroupFile(_folder).Path,
            "{ \"Groups\": [ { \"Id\": 1, \"Server\": \"s\", " + queue + " \"Members\": [\"Альфа\", \"Бета\"], \"WaitMinutes\": 15 } ] }");

        var (book, queues) = Launch();

        Assert.Null(book.Problem);
        Assert.Equal(15, book.ById(1)!.WaitMinutes);
        Assert.Equal(expected, string.Join(",", queues.OfGroup("1").State.Rows.Select(r => $"{r.Id}{(r.Chain ? "+" : "-")}")));
    }

    [Fact]
    public void Broken_file_does_not_stop_the_launch()
    {
        Directory.CreateDirectory(_folder);
        File.WriteAllText(new GroupFile(_folder).Path, "{ это не json");

        var (book, queues) = Launch();
        Assert.NotNull(book.Problem);
        book.Create(Server, ["Альфа", "Бета"]);
        Add(queues.OfGroup("1"), 10);

        Assert.Equal([Two[1]], Launch().Queues.OfGroup("1").State.Rows);
    }
}
