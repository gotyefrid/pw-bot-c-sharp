using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Notes.Core.Brain;
using Notes.Core.Brain.Group;
using Notes.Core.Settings;
using Xunit;

namespace Notes.Tests.Brain.Group;

/// <summary>Своя очередь персонажа между запусками: каждый запуск — новая книга и новые очереди на том же groups.json.</summary>
public class CharacterQueueSaveTests : IDisposable
{
    private const string Server = "comeback146";
    private const string Nick = "Альфа";
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "notes-own-queue-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_folder))
            Directory.Delete(_folder, recursive: true);
    }

    private string FilePath => new GroupFile(_folder).Path;

    private (GroupBook Book, QuestQueues Queues) Launch()
    {
        var book = new GroupBook(new GroupFile(_folder));
        var queues = new QuestQueues();
        queues.Keep(book);
        return (book, queues);
    }

    private QuestQueue Own(string nick = Nick, string server = Server) => Launch().Queues.OfCharacter(server, nick);

    private static void Add(QuestQueue queue, params int[] ids)
    {
        foreach (var id in ids)
            queue.Add(id, chain: false, Links, Title);
    }

    private static IReadOnlyList<int> Links(QuestQueueRow row) => [row.Id];

    private static string Title(int id) => $"«{id}»";

    private static int[] Ids(QuestQueue queue) => queue.State.Rows.Select(r => r.Id).ToArray();

    private static QuestPick Pick(int id) => new(Nick, 20, id) { Part = true, Options = [21, 22] };

    [Fact]
    public void Rows_order_and_picks_survive_restart()
    {
        var queue = Own();
        Add(queue, 10);
        queue.Add(20, chain: true, Links, Title);
        queue.Move(20, 10, Links, Title);
        queue.Choose(Pick(22), Title);

        // Ник другим регистром — тот же персонаж
        var again = Own(" альфа ");

        Assert.Equal([new QuestQueueRow(20, true), new QuestQueueRow(10, false)], again.State.Rows);
        Assert.Equal([Pick(22)], again.State.Picks);
        Assert.Equal((0, false), (again.DoneCount, again.EmptiedByPlayer));
        Assert.Empty(again.Stuck);
    }

    [Theory]
    [InlineData("remove")]
    [InlineData("clear")]
    [InlineData("complete")]
    public void Empty_queue_stays_empty(string how)
    {
        Add(Own(), 10);
        var queue = Own();
        switch (how)
        {
            case "remove": queue.Remove(10, Links, Title); break;
            case "clear": queue.Clear(); break;
            default: queue.Complete(new QuestQueueRow(10, false)); break;
        }

        Assert.Empty(Own().State.Rows);
        Assert.Empty(new GroupFile(_folder).Load(out _).Characters);
    }

    // Ник ещё не прочитан, персонаж не подключён, очередь только посмотрели — в файле всё как было
    [Fact]
    public void Looking_without_edits_does_not_touch_the_file()
    {
        Add(Own(), 10);
        var before = File.ReadAllText(FilePath);

        var queues = Launch().Queues;
        Assert.Empty(queues.OfCharacter(Server, "").State.Rows);
        Assert.Equal([10], Ids(queues.OfCharacter(Server, Nick)));

        Assert.Equal(before, File.ReadAllText(FilePath));
    }

    [Fact]
    public void Same_nick_on_two_servers_has_two_queues()
    {
        var queues = Launch().Queues;
        Add(queues.OfCharacter(Server, Nick), 10);
        Add(queues.OfCharacter("comeback136", Nick), 30);
        Add(queues.OfCharacter(Server, "Бета"), 40);

        queues.OfCharacter("comeback136", Nick).Clear();

        Assert.Equal([10], Ids(Own()));
        Assert.Empty(Own(server: "comeback136").State.Rows);
        Assert.Equal([40], Ids(Own("Бета")));
    }

    // Вошёл в группу, сменились состав и лидер, вышел, группу распустили — обе очереди сами по себе, с перезапуском на каждом шаге
    [Fact]
    public void Group_and_own_queue_do_not_mix()
    {
        Add(Own(), 10);
        var (book, queues) = Launch();
        book.Create(Server, [Nick, "Бета", "Гамма"]);
        Assert.Empty(queues.OfGroup("1").State.Rows);
        Add(queues.OfGroup("1"), 50, 51);

        (book, queues) = Launch();
        book.MakeLeader("Бета");
        queues.OfGroup("1").Complete(new QuestQueueRow(50, false));
        Add(queues.OfCharacter(Server, Nick), 11);
        book.Remove(Nick);
        book.Add(1, Server, "Дельта");

        (book, queues) = Launch();
        Assert.Equal([51], Ids(queues.OfGroup("1")));
        Assert.Equal([10, 11], Ids(queues.OfCharacter(Server, Nick)));

        queues.OfCharacter(Server, Nick).Remove(10, Links, Title);
        book.Disband(1);

        (book, queues) = Launch();
        Assert.Empty(book.Groups);
        Assert.Equal([11], Ids(queues.OfCharacter(Server, Nick)));
    }

    // Два окна из одной папки: правки одной очереди складываются, правка группы в другом окне своих очередей не затирает
    [Fact]
    public void Edits_of_two_windows_add_up()
    {
        var first = Launch();
        var second = Launch();
        var own = second.Queues.OfCharacter(Server, Nick);
        Add(first.Queues.OfCharacter(Server, Nick), 10, 11);
        second.Book.Create(Server, ["Бета", "Гамма"]);
        first.Queues.OfCharacter(Server, Nick).Remove(10, Links, Title);

        Add(own, 12);

        Assert.Equal([11, 12], Ids(own));
        Assert.Equal([11, 12], Ids(Own()));
        Assert.Single(Launch().Book.Groups);
    }

    // Файл занят: правка группы и строка не записались — уходят со следующей правкой, чужое цело
    [Fact]
    public void Failed_save_goes_with_the_next_edit()
    {
        var (book, queues) = Launch();
        book.Create(Server, ["Бета", "Гамма"]);
        var queue = queues.OfCharacter(Server, Nick);
        Add(queue, 10);
        using (new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            book.SetWait(1, 15);
            Add(queue, 11);
            queue.Remove(10, Links, Title);
        }
        Assert.Equal([10], Ids(Own()));
        Add(Own("Бета"), 40);

        Add(queue, 12);

        Assert.Equal([11, 12], Ids(Own()));
        Assert.Equal([40], Ids(Own("Бета")));
        Assert.Equal(15, Launch().Book.ById(1)!.WaitMinutes);
    }

    // Негодная запись — мимо, остальные очереди и группы целы; поля нет (файл прошлой версии) — очередь пустая
    [Theory]
    [InlineData(", \"Characters\": [ 7, null, { \"Nick\": [1] }, { \"Nick\": \"Гамма\" }, { \"Server\": \"comeback146\", \"Nick\": \"Альфа\", \"Queue\": [ { \"Id\": 10 }, 5 ], \"Picks\": 3 } ]", 1)]
    [InlineData(", \"Characters\": \"мусор\"", 0)]
    [InlineData(", \"Characters\": null", 0)]
    [InlineData("", 0)]
    public void Bad_and_old_files_are_read(string characters, int rows)
    {
        Directory.CreateDirectory(_folder);
        File.WriteAllText(FilePath, "{ \"Groups\": [ { \"Id\": 1, \"Server\": \"s\", \"Members\": [\"Бета\", \"Дельта\"], \"Queue\": [ { \"Id\": 5 } ] } ]" + characters + " }");

        var (book, queues) = Launch();

        Assert.Null(book.Problem);
        Assert.Equal([5], Ids(queues.OfGroup("1")));
        Assert.Equal(rows, queues.OfCharacter(Server, Nick).State.Rows.Count);
        Add(queues.OfCharacter(Server, Nick), 77);
        Assert.Equal(rows + 1, Own().State.Rows.Count);
    }

    [Fact]
    public void Broken_file_does_not_stop_the_launch()
    {
        Directory.CreateDirectory(_folder);
        File.WriteAllText(FilePath, "{ это не json");

        var (book, queues) = Launch();
        Assert.NotNull(book.Problem);
        Add(queues.OfCharacter(Server, Nick), 10);

        Assert.Equal([10], Ids(Own()));
        Assert.True(File.Exists(FilePath + ".bad"));
    }

    // В клиент под работающим ботом вошёл другой персонаж — его очередь, а не прежнего; ник не прочитан — прежняя
    [Fact]
    public void Bot_takes_the_queue_of_the_character_in_game()
    {
        var queues = Launch().Queues;
        var mine = queues.OfCharacter(Server, Nick);
        var guide = new QuestGuide(Notes.Core.GameFiles.GuidePoints.Empty) { Queue = mine, OwnQueue = nick => queues.OfCharacter(Server, nick) };

        Assert.Same(mine, guide.QueueOf(Nick));
        Assert.Same(mine, guide.QueueOf(""));
        Assert.Same(queues.OfCharacter(Server, "Бета"), guide.QueueOf("Бета"));
    }
}
