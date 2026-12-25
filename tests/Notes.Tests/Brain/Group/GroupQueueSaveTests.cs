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

    private int[] InFile(string group = "1") => Launch().Queues.OfGroup(group).State.Rows.Select(r => r.Id).ToArray();

    // Два окна из одной папки, у каждого своя группа: бот второго закрыл свою строку — правки первого целы, группа 3 на месте
    [Fact]
    public void Other_window_saving_its_queue_keeps_our_edits()
    {
        var (book, queues) = Saved();
        book.Create(Server, ["Гамма", "Дельта"]);
        Add(queues.OfGroup("2"), 50);
        var other = Launch();

        Add(queues.OfGroup("1"), 11);
        queues.OfGroup("1").Remove(10, Links, Title);
        book.Create(Server, ["Эпсилон", "Дзета"]);
        other.Queues.OfGroup("2").Complete(new QuestQueueRow(50, false));

        Assert.Equal([20, 11], InFile());
        Assert.Empty(InFile("2"));
        Assert.Equal([1, 2, 3], Launch().Book.Groups.Select(g => g.Id));
    }

    // Группу распустили в одном окне: правка очереди и настроек в другом её не возвращает, а в новую с тем же номером старое не попадает
    [Fact]
    public void Group_disbanded_in_other_window_does_not_return()
    {
        var (book, _) = Saved();
        var other = Launch();
        var changes = 0;
        other.Book.Changed += () => changes++;
        book.Disband(1);

        Add(other.Queues.OfGroup("1"), 60);
        Assert.Empty(Launch().Book.Groups);

        book.Create(Server, ["Альфа", "Гамма"]);
        Add(other.Queues.OfGroup("1"), 61);
        Assert.Empty(InFile());

        // Окно узнаёт о чужих правках со своей: группа другая — и очередь другая
        Assert.False(other.Book.SetWait(9, 15).Ok);
        Assert.Equal(1, changes);
        Assert.Equal(["Альфа", "Гамма"], other.Book.ById(1)!.Members);
        Assert.Empty(other.Queues.OfGroup("1").State.Rows);
    }

    // Правки групп в двух окнах складываются: номера не совпадают, персонаж — в одной группе
    [Fact]
    public void Groups_edited_in_two_windows_add_up()
    {
        var first = Launch().Book;
        var second = Launch().Book;
        first.Create(Server, ["Альфа", "Бета"]);

        Assert.Equal(2, second.Create(Server, ["Гамма", "Дельта"]).GroupId);
        Assert.False(second.Create(Server, ["Альфа", "Эпсилон"]).Ok);
        first.SetWait(1, 15);
        second.SetGather(1, 30);

        var groups = Launch().Book.Groups;
        Assert.Equal([1, 2], groups.Select(g => g.Id));
        Assert.Equal((15, 30), (groups[0].WaitMinutes, groups[0].GatherRadius));
    }

    // Одну очередь правят оба окна: чужие строки приходят со своей правкой, убранные не возвращаются
    [Fact]
    public void Same_queue_edited_in_two_windows_merges()
    {
        var first = Saved().Queues.OfGroup("1");
        var second = Launch().Queues.OfGroup("1");
        first.Remove(10, Links, Title);
        Add(first, 11);

        Add(second, 12);

        Assert.Equal([20, 11, 12], second.State.Rows.Select(r => r.Id));
        Assert.Equal([20, 11, 12], InFile());
    }

    [Theory]
    [InlineData("1,2,3", "1,2,3", "3,1,2", "3,1,2")] // переставили мы
    [InlineData("3,1,2", "1,2,3", "1,3", "3,1")] // переставили там, мы убрали
    [InlineData("3,1,2", "1,2,3", "1,2,3,4", "3,1,2,4")]
    [InlineData("1,3,5", "1,2,3", "3,2,1", "3,1,5")] // там убрали 2 и добавили 5, мы переставили
    [InlineData("1,4", "1", "1,4", "1,4")] // одно и то же добавили оба
    public void Queue_edit_is_applied_over_the_file(string disk, string was, string now, string expected)
    {
        static List<QuestQueueRow> Rows(string ids) => ids.Split(',').Select(i => new QuestQueueRow(int.Parse(i), true)).ToList();

        Assert.Equal(Rows(expected), GroupBook.MergeQueue(Rows(disk), Rows(was), Rows(now)));
    }

    // Не записалось (файл занят) — правка не теряется: уходит в файл со следующей
    [Fact]
    public void Failed_save_goes_with_the_next_edit()
    {
        var (book, queues) = Saved();
        var failed = 0;
        book.SaveFailed += _ => failed++;
        using (Busy())
        {
            Add(queues.OfGroup("1"), 11);
            queues.OfGroup("1").Remove(10, Links, Title);
            book.SetWait(1, 15);
        }
        Assert.Equal(3, failed);
        Assert.Equal([20, 11], queues.OfGroup("1").State.Rows.Select(r => r.Id));

        Add(queues.OfGroup("1"), 12);

        Assert.Equal([20, 11, 12], InFile());
        Assert.Equal(15, Launch().Book.ById(1)!.WaitMinutes);
    }

    // Настройка группы не записалась, а очередь потом — да: дальше снова пишем поверх файла, строки другого окна целы
    [Fact]
    public void After_failed_group_edit_saved_queue_does_not_overwrite_other_window()
    {
        var (book, queues) = Saved();
        var other = Launch().Queues.OfGroup("1");
        using (Busy())
            book.SetWait(1, 15);
        Add(queues.OfGroup("1"), 11);
        Assert.Equal(15, Launch().Book.ById(1)!.WaitMinutes);

        Add(other, 12);
        Add(queues.OfGroup("1"), 13);

        Assert.Equal([20, 10, 11, 12, 13], InFile());
    }

    // Строку добавили, пока файл был занят, и убрали — со следующей правкой она не возвращается
    [Fact]
    public void Row_added_while_file_was_busy_and_removed_does_not_return()
    {
        var (book, queues) = Saved();
        var queue = queues.OfGroup("1");
        using (Busy())
        {
            book.SetWait(1, 15);
            Add(queue, 11);
        }
        queue.Remove(11, Links, Title);

        Add(queue, 12);

        Assert.Equal([20, 10, 12], queue.State.Rows.Select(r => r.Id));
        Assert.Equal([20, 10, 12], InFile());
    }

    // Файл групп занят другой программой: прочитать можно, записать — нет
    private FileStream Busy() => new(new GroupFile(_folder).Path, FileMode.Open, FileAccess.Read, FileShare.Read);

    private static QuestPick Pick(string nick, int id) => new(nick, 20, id) { Part = true, Options = [21, 22] };

    // Выбор игрока переживает перезапуск вместе со строками, у каждого участника — свой; строки не стало — и выбора нет
    [Fact]
    public void Picks_survive_restart_with_rows()
    {
        var queue = Saved().Queues.OfGroup("1");
        queue.Choose(Pick("Альфа", 21), Title);
        queue.Choose(Pick("Бета", 21), Title);
        queue.Choose(Pick("Бета", 22), Title);

        var after = Launch().Queues.OfGroup("1");
        Assert.Equal([Pick("Альфа", 21), Pick("Бета", 22)], after.State.Picks);
        Assert.True(after.State.Picks[1].Part);
        Assert.Equal([21, 22], after.State.Picks[1].Options);

        after.Clear();
        Assert.Empty(Launch().Queues.OfGroup("1").State.Picks);
    }

    // Два окна: каждое пишет только свою разницу; негодная запись в файле — мимо, группа и строки на месте
    [Fact]
    public void Picks_of_two_windows_are_merged_and_bad_ones_skipped()
    {
        var one = Saved().Queues.OfGroup("1");
        var two = Launch().Queues.OfGroup("1");
        one.Choose(Pick("Альфа", 21), Title);
        two.Choose(Pick("Бета", 22), Title);
        Assert.Equal([Pick("Альфа", 21), Pick("Бета", 22)], Launch().Queues.OfGroup("1").State.Picks);

        var path = new GroupFile(_folder).Path;
        File.WriteAllText(path, File.ReadAllText(path).Replace("\"Picks\": [", "\"Picks\": [ 7, {\"Nick\":\"Гамма\",\"Quest\":\"x\"}, "));
        var read = Launch().Queues.OfGroup("1");
        Assert.Equal((2, 2), (read.State.Rows.Count, read.State.Picks.Count));
    }

    // Строку поставили заново — выбирать заново
    [Fact]
    public void Adding_the_row_again_forgets_the_pick()
    {
        var queue = Saved().Queues.OfGroup("1");
        queue.Choose(Pick("Альфа", 21), Title);
        queue.Remove(20, Links, Title);
        Add(queue, 20);

        Assert.Empty(queue.State.Picks);
    }

    [Fact]
    public void Many_edits_together_are_saved_once()
    {
        var rows = new List<int>();
        var queue = new QuestQueue(null, (_, now, picks) => { rows.Add(now.Count); return (now, picks); });

        queue.Together(() => { Add(queue, 1); Add(queue, 2); });
        queue.Together(() => { });

        Assert.Equal([2], rows);
    }
}
