using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using Notes.Core.Brain;
using Notes.Core.Control;
using Xunit;

namespace Notes.Tests.Control;

/// <summary>Команда очереди заданий: разбор запроса, действия и ответ.</summary>
public class QuestQueueCommandTests
{
    private static readonly DateTime Now = new(2026, 12, 22, 12, 0, 0, DateTimeKind.Utc);
    private readonly QuestQueue _queue = new();

    // Цепочка 1 → 2 → 3; задания 1–3 и 10, 20 есть в игре
    private static IReadOnlyList<int> Links(QuestQueueRow row) => row.Chain && row.Id is >= 1 and <= 3 ? [1, 2, 3] : [row.Id];

    private JObject Run(string json)
        => QuestQueueCommand.Run(JObject.Parse(json), _queue, Links, id => $"«{id}»", id => id is (>= 1 and <= 3) or 10 or 20, Now);

    [Fact]
    public void Add_is_chain_by_default_and_reply_shows_rows()
    {
        var reply = Run("""{"do":"add","id":2}""");

        Assert.StartsWith("В очередь: цепочка «2» (3 звена)", (string?)reply["done"]);
        var row = (JObject)reply["rows"]![0]!;
        Assert.Equal((1, 2, true), ((int)row["n"]!, (int)row["id"]!, (bool)row["chain"]!));
        Assert.Equal([1, 2, 3], row["links"]!.Select(l => (int)l["id"]!));
    }

    [Fact]
    public void Only_this_quest_and_move_before()
    {
        Run("""{"do":"add","id":10,"chain":false}""");
        Run("""{"do":"add","id":20,"chain":false}""");

        var reply = Run("""{"do":"move","id":20,"before":10}""");

        Assert.Equal([20, 10], reply["rows"]!.Select(r => (int)r["id"]!));
    }

    [Fact]
    public void Stuck_link_is_shown_and_retry_releases_it()
    {
        Run("""{"do":"add","id":10}""");
        _queue.MarkStuck(10, "не дойти", Now);

        Assert.StartsWith("не дойти — повтор в", (string?)Run("{}")["rows"]![0]!["links"]![0]!["stuck"]);
        Assert.Null(Run("""{"do":"retry","id":10}""")["rows"]![0]!["links"]![0]!["stuck"]);
    }

    [Fact]
    public void Without_do_nothing_changes_and_bad_requests_are_refused()
    {
        Assert.Empty((JArray)Run("{}")["rows"]!);
        Assert.Throws<ControlException>(() => Run("""{"do":"add","id":99}"""));
        Assert.Throws<ControlException>(() => Run("""{"do":"add"}"""));
        Assert.Throws<ControlException>(() => Run("""{"do":"jump","id":10}"""));
        Assert.Equal(0, _queue.State.Version);
    }

    [Fact]
    public void Clear_empties_queue()
    {
        Run("""{"do":"add","id":10}""");

        Assert.Equal("Очередь очищена", (string?)Run("""{"do":"clear"}""")["done"]);
        Assert.Empty(_queue.State.Rows);
    }

    [Fact]
    public void Gather_and_auto_go_to_their_handlers_and_reply_shows_last_gather()
    {
        var asked = new List<string>();
        JObject Go(string json) => QuestQueueCommand.Run(JObject.Parse(json), _queue, Links, id => $"«{id}»", _ => true, Now,
            () => { asked.Add("gather"); _queue.Gathered = new QuestGather(Now, 0, [new QuestSkip(20, "«20»", "место неизвестно")]); return "Собрать нечего"; },
            on => { asked.Add("auto " + on); return "ok"; });

        var reply = Go("""{"do":"gather"}""");
        Go("""{"do":"auto","on":true}""");

        Assert.Equal(["gather", "auto True"], asked);
        Assert.Equal("Собрать нечего", (string?)reply["done"]);
        Assert.Equal("место неизвестно", (string?)reply["gathered"]!["skipped"]![0]!["why"]);
        Assert.DoesNotContain("устареть", (string?)reply["gathered"]!["text"]);
        _queue.Gathered = _queue.Gathered! with { Stale = true };
        Assert.StartsWith("Собрать нечего; игра не ответила, список мог устареть; не взяты", (string?)Go("""{"do":"auto","on":true}""")["gathered"]!["text"]);
        Assert.Throws<ControlException>(() => Run("""{"do":"gather"}"""));
        Assert.Throws<ControlException>(() => Go("""{"do":"auto"}"""));
    }

    // «Сделать первым» (вместо «пройти сейчас»): в очереди — строка наверх; нет в очереди — добавить первым (цепочкой по умолчанию); нет в
    // игре — отказ
    [Fact]
    public void First_moves_row_up_or_adds_it_first()
    {
        Run("""{"do":"add","id":10,"chain":false}""");
        Run("""{"do":"add","id":20,"chain":false}""");

        Assert.Equal([20, 10], Run("""{"do":"first","id":20}""")["rows"]!.Select(r => (int)r["id"]!));

        var added = Run("""{"do":"first","id":2}""");
        Assert.Equal("Первым в очередь: «2»", (string?)added["done"]);
        Assert.Equal([2, 20, 10], added["rows"]!.Select(r => (int)r["id"]!));
        Assert.True((bool)added["rows"]![0]!["chain"]!);
        // Звено цепочки, которая уже стоит, — её строка наверх, новой строки нет
        Run("""{"do":"first","id":10}""");
        Assert.Equal([2, 10, 20], Run("""{"do":"first","id":3}""")["rows"]!.Select(r => (int)r["id"]!));
        Assert.Throws<ControlException>(() => Run("""{"do":"first","id":99}"""));
    }
}
