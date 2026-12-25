using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using Notes.Core.Brain;
using Notes.Core.Brain.Quests;
using Notes.Core.Control;
using Notes.Core.World;
using Xunit;

namespace Notes.Tests.Control;

/// <summary>Строка «Гео» на вкладке «Очередь»: том и сколько осталось, что сейчас и дальше, клетки участников, выбор награды.</summary>
public class CircleJsonTests
{
    private static readonly PreparedQuest Geo = PreparedQuests.Embedded.For("comeback146").Single(q => q.Key == "geo");
    private readonly QuestQueue _queue = new();

    public CircleJsonTests() => _queue.Add(8397, false, r => [r.Id], i => $"{i}");

    private QueueFacts Facts(uint? item, int level = 75, bool running = false, string nick = "Альфа")
    {
        var bag = item is { } tid ? tid == 0 ? [] : new List<InventoryItem> { new(0, tid, 0, 1, null, null) } : null;
        QuestCard? Card(int id) => new(new QuestInfo(id, $"Гео {id}", 0, QuestGoals.Instant, 0, [], [])
            { RewardChoices = id >= 8390 && id < 8396 ? [[new(47435, 1)], [new(47443, 1)]] : null }) { ByNpc = id is >= 8390 and < 8396 };
        return new QueueFacts(_queue, null, null, level, new HashSet<int>(), new HashSet<int>(), new HashSet<int>(), Card, _ => null, _ => false, running, DateTime.UtcNow)
        {
            Nick = nick, ItemName = t => t switch { 47435 => "Амулет", 47443 => "Идол", > 14030 and < 14061 => $"Том {t - 14030}", _ => null },
            Prepared = PreparedQuests.Links([Geo], [], level, bag),
            Circle = id => Geo.Has(id) ? new CircleView(Geo, Geo.Chain!.At(bag, [], level), q => $"NPC {q}", running) : null,
        };
    }

    private JObject Row(QueueFacts f, bool open = false) => (JObject)QueueJson.Build(f, open ? [8397] : [])["rows"]![0]!;
    private QueueCell Cell(QueueFacts f, Dictionary<int, uint>? refused = null) => QueueJson.Status(f, _queue.State.Rows[0], refused);

    // Бот видел круг с тома 9: раньше — «позади», 10 перескочили
    [Fact]
    public void Row_ShowsTome_Left_NowAndNext()
    {
        foreach (var tome in new[] { 9, 11, 12 })
            _queue.Passed("Альфа", tome);

        var row = Row(Facts(14042), open: true);

        Assert.Equal((Geo.Title, "queued", 12, 30), ((string?)row["name"], (string?)row["state"], (int)row["n"]!, (int)row["of"]!));
        Assert.Equal("том 12 из 30 · осталось 7–19, обычно 12 · сейчас: отдать «Том 12» — NPC 8359", (string?)row["why"]);
        Assert.Equal("dddddddddnda" + new string('n', 18), (string?)row["segs"]);
        Assert.Equal([("начало круга — NPC 8397", "done"), ("тома 1–8 позади", "done"), ("тома 9, 11 — пройдены", "done"), ("том 10 — перескочили", "next"),
            ("том 12 — NPC 8359", "act"), ("дальше том 13 (50 %), 14 (30 %) или 15 (20 %)", "next"), ("награда — NPC 8378", "next")],
            row["links"]!.Select(l => ((string)l["name"]!, (string)l["s"]!)));
    }

    // Перезапуск: что прошёл, не знаем — без выдумок
    [Fact]
    public void Row_AfterRestart_AllBehind()
        => Assert.Equal(["начало круга — NPC 8397", "тома 1–11 позади", "том 12 — NPC 8359"], Row(Facts(14042), open: true)["links"]!.Select(l => (string)l["name"]!).Take(3));

    [Theory]
    [InlineData(14067u, 75, "queued", "начало круга · сейчас: отдать")]
    [InlineData(14125u, 75, "queued", "все тома пройдены · сейчас: ")]
    [InlineData(null, 75, "wait", "игра ещё грузит сумку заданий")]
    [InlineData(14067u, 60, "wait", "ждёт 70 уровня")]
    [InlineData(14067u, 106, "wait", "уровень выше 105")]
    public void Row_States(uint? item, int level, string kind, string why)
    {
        var f = Facts(item, level) with { ItemName = t => $"предмет {t}" };
        Assert.Equal(kind, (string?)Row(f)["state"]);
        Assert.StartsWith(why, (string?)Row(f)["why"]);
    }

    [Fact]
    public void Row_RunningAndStuck()
    {
        _queue.Doing("Альфа", "отдать том 12", null);
        Assert.Equal("act", (string?)Row(Facts(14042, running: true))["state"]);
        _queue.MarkStuck(8397, "том 12 — не дойти", DateTime.UtcNow, false, true);
        Assert.Equal(("stuck", "застряла: том 12 — не дойти"), Row(Facts(14042, running: true)) is var r ? ((string?)r["state"], (string?)r["why"]) : default);
    }

    // Группа: у каждого свой том; дошедший ждёт на финале, его держат остальные; кто не может — помогает
    [Fact]
    public void Cells_OwnTome_FinalWaits_Helpers()
    {
        var today = new Dictionary<int, uint> { [8397] = 21 };
        _queue.Doing("Дельта", "помогаю", ("stuck", "не может", "том 3 — не дойти"));
        var cells = new[] { Cell(Facts(14042)), Cell(Facts(14125)), Cell(Facts(14067), today), Cell(Facts(14067, 60)), Cell(Facts(14033, running: true, nick: "Дельта")) };

        Assert.Equal([("queued", "том 12"), ("queued", "ждёт на финале"), ("help", "сегодня уже прошёл"), ("help", "мал уровень"), ("stuck", "не может")],
            cells.Select(c => (c.Kind, c.Text)));
        Assert.Equal([true, false, false, false], QueueJson.Holders(cells).Take(4));
        Assert.Null(QueueJson.LinkIndex(Facts(14042), _queue.State.Rows[0]));
    }

    // Награда на выбор: кнопки видны заранее, на финале без выбора строка ждёт; выбор отмечен
    [Fact]
    public void Reward_ButtonsAndWait()
    {
        Assert.Null(Row(Facts(14042))["picks"]);
        var pick = Row(Facts(14042, 95))["picks"]![0]!;
        Assert.Equal(["Амулет", "Идол"], pick["options"]!.Select(o => (string)o["name"]!));
        Assert.Equal(("queued", "wait"), ((string?)Row(Facts(14042, 95))["state"], (string?)Row(Facts(14125, 95))["state"]));
        Assert.Equal("ждёт выбора", Cell(Facts(14125, 95)).Text);

        _queue.Choose(Geo.Chain!.RewardPick("Альфа", 95, [], Facts(0).Card)! with { Id = 47443 }, i => $"{i}");

        Assert.Equal([false, true], Row(Facts(14125, 95))["picks"]![0]!["options"]!.Select(o => (bool)o["picked"]!));
        Assert.Equal("ждёт на финале", Cell(Facts(14125, 95)).Text);
    }
}
