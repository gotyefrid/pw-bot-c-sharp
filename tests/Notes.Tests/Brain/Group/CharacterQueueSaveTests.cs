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

    // Что просили и чем кончилось — со строками, у своей очереди и у группы; «Повторить» забывает неясное, строк нет — забыто сделанное
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Asked_survives_restart(bool group)
    {
        QuestQueue Open()
        {
            var queues = Launch().Queues;
            return group ? queues.OfGroup("1") : queues.OfCharacter(Server, Nick);
        }
        if (group)
            Launch().Book.Create(Server, [Nick, "Бета"]);
        var queue = Open();
        Add(queue, 10, 20, 30);
        queue.MarkAsked(Nick, 10, done: false);
        queue.MarkAsked(Nick, 20, done: true);
        queue.MarkAsked("Бета", 30, done: false);
        queue.MarkAsked("Бета", 30, done: null);

        var again = Open();
        Assert.Equal((false, true, null, null), (again.Asked(Nick, 10), again.Asked(Nick, 20), again.Asked("Бета", 20), again.Asked("Бета", 30)));

        again.MarkStuck(10, "не видно", DateTime.UtcNow, forever: true);
        again.Retry(10, Links, Title);
        Assert.Null(Open().Asked(Nick, 10));
        Assert.True(Open().Asked(Nick, 20));

        // Неясное переживает и «убрать строку»: второй раз платим только по «Повторить»
        again.MarkAsked(Nick, 10, done: false);
        foreach (var id in new[] { 10, 20, 30 })
            again.Remove(id, Links, Title);
        Assert.Equal([new QuestAsked(Nick, 10, false)], Open().State.Asked);
        again.Clear();
        Assert.Empty(Open().State.Asked);
    }

    // Последняя правка не записалась (файл занят), окно закрыли — дописывает при закрытии
    [Theory]
    [InlineData("clear")]
    [InlineData("complete")]
    public void Last_failed_edit_is_written_on_close(string how)
    {
        var queues = Launch().Queues;
        var queue = queues.OfCharacter(Server, Nick);
        Add(queue, 10);
        using (Busy())
        {
            if (how == "clear")
                queue.Clear();
            else
                queue.Complete(new QuestQueueRow(10, false));
        }
        Assert.Equal([10], Ids(Own()));

        queues.Flush();

        Assert.Empty(Own().State.Rows);
    }

    // Файл держали миг — правка ушла сама
    [Fact]
    public async System.Threading.Tasks.Task Save_is_tried_again_when_the_file_is_busy_for_a_moment()
    {
        var (book, queues) = Launch();
        var queue = queues.OfCharacter(Server, Nick);
        Add(queue, 10);
        var failed = 0;
        book.SaveFailed += _ => failed++;
        var busy = Busy();
        var free = System.Threading.Tasks.Task.Run(() =>
        {
            System.Threading.Thread.Sleep(20);
            busy.Dispose();
        });

        Add(queue, 11);
        await free;

        Assert.Equal(0, failed);
        Assert.Equal([10, 11], Ids(Own()));
    }

    // Другое окно доделало очередь, пока вкладка стояла; у нас есть незаписанное — «Старт» берёт чужое и дописывает своё. Очередь группы — тоже
    [Fact]
    public void Refresh_takes_other_window_edits_and_keeps_unsaved_ones()
    {
        Launch().Book.Create(Server, [Nick, "Бета"]);
        Add(Own(), 10, 11);
        var first = Launch().Queues;
        var queue = first.OfCharacter(Server, Nick);
        Assert.Equal([10, 11], Ids(queue));
        var second = Launch().Queues;
        second.OfCharacter(Server, Nick).Complete(new QuestQueueRow(10, false));
        Add(second.OfGroup("1"), 50);
        using (Busy())
            Add(queue, 12);

        first.Refresh(Server, Nick);

        Assert.Equal([11, 12], Ids(queue));
        Assert.Equal([11, 12], Ids(Own()));
        Assert.Equal([50], Ids(first.OfGroup("1")));

        second.OfCharacter(Server, Nick).Clear();
        first.Refresh(Server, Nick);
        Assert.Equal([12], Ids(queue));
    }

    // Файл на миг не читается при запуске — строки не теряются
    [Fact]
    public void Unreadable_file_at_launch_keeps_rows()
    {
        Add(Own(), 10);
        QuestQueue queue;
        using (new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.None))
            queue = Own();
        Add(queue, 11);

        Assert.Equal([10, 11], Ids(Own()));
    }

    [Fact]
    public void Null_groups_do_not_stop_the_launch()
    {
        Directory.CreateDirectory(_folder);
        File.WriteAllText(FilePath, "{ \"Groups\": null, \"Characters\": [ { \"Server\": \"comeback146\", \"Nick\": \"Альфа\", \"Queue\": [ { \"Id\": 10 } ], \"Asked\": [ 7, { \"Nick\": \"Альфа\", \"Id\": 10 }, { \"Id\": 5 } ] } ] }");

        var queue = Own();

        Assert.Equal([10], Ids(queue));
        Assert.Equal([new QuestAsked(Nick, 10, false)], queue.State.Asked);
    }

    // Файл занят другой программой: прочитать можно, записать — нет
    private FileStream Busy() => new(FilePath, FileMode.Open, FileAccess.Read, FileShare.Read);

    // Другое окно зависло с занятым файлом: ждём его один раз на все очереди, недописанное всё равно уходит
    [Fact]
    public void Closing_waits_for_a_hung_window_only_once()
    {
        var queues = Launch().Queues;
        var nicks = new[] { Nick, "Бета", "Гамма" };
        foreach (var nick in nicks)
            Add(queues.OfCharacter(Server, nick), 10);
        using (Busy())
            queues.OfCharacter(Server, "Гамма").Clear();
        using var taken = new System.Threading.ManualResetEventSlim();
        using var free = new System.Threading.ManualResetEventSlim();
        var other = new System.Threading.Thread(() =>
        {
            using (new GroupFile(_folder).Lock())
            {
                taken.Set();
                free.Wait();
            }
        });
        other.Start();
        taken.Wait();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        queues.Flush();
        var seconds = clock.Elapsed.TotalSeconds;
        free.Set();
        other.Join();

        Assert.InRange(seconds, 1, 4);
        Assert.Empty(Launch().Queues.OfCharacter(Server, "Гамма").State.Rows);
    }
}
