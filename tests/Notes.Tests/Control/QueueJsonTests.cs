using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using Notes.Core.Brain;
using Notes.Core.Control;
using Notes.Core.World;
using Xunit;

namespace Notes.Tests.Control;

/// <summary>Вкладка «Очередь»: состояния строк, когда бот стоит, полоска цепочки, звенья только у раскрытых, вне очереди.</summary>
public class QueueJsonTests
{
    private static readonly DateTime Now = new(2026, 12, 22, 12, 0, 0, DateTimeKind.Utc);
    private readonly QuestQueue _queue = new();
    private readonly Dictionary<int, QuestCard> _cards = [];
    private readonly HashSet<int> _done = [], _taken = [], _offered = [];
    private readonly Dictionary<int, string> _where = [];
    // Цепочка 1 → 2 → 3 → 4; 4 — в подземелье
    private readonly QuestChains _chains = new([new QuestLink(1, 2, [], 0, []), new QuestLink(2, 3, [], 0, []), new QuestLink(3, 4, [], 0, []), new QuestLink(4, 0, [], 0, [])]);

    public QueueJsonTests()
    {
        foreach (var id in new[] { 1, 2, 3, 4, 10, 20 })
            _cards[id] = new QuestCard(new QuestInfo(id, $"Задание {id}", 0, QuestGoals.Talk, 100, [], []) { GiverNpc = 100 }) { MinLevel = id == 20 ? 30 : 1 };
        _where[4] = "Волчья нора";
    }

    private QueueFacts Facts(bool running = false) => new(_queue, _chains, null, 20, _done, _taken, _offered,
        id => _cards.TryGetValue(id, out var c) ? c : null, id => _where.TryGetValue(id, out var w) ? w : null, name => name == "Задание 10", running, Now);

    private void Add(int id, bool chain = true)
        => _queue.Add(id, chain, row => row.Chain ? _chains.Path(row.Id, null, new HashSet<int>()).Links : [row.Id], i => i.ToString());

    private JObject Row(int index, params int[] open) => (JObject)QueueJson.Build(Facts(), open)["rows"]![index]!;

    [Fact]
    public void Chain_row_has_progress_and_stops_before_other_location()
    {
        Add(2);
        _done.Add(1);
        _offered.Add(2);

        var row = Row(0);

        Assert.Equal("dano", (string?)row["segs"]);
        Assert.Equal((2, 4, "queued", "можно взять"), ((int)row["n"]!, (int)row["of"]!, (string?)row["state"], (string?)row["why"]));
        Assert.Null(row["links"]);
    }

    // Подготовленный квест: в строке — взятый вариант и вариант нынешнего уровня, хоть добавляли другой номер; оба — не «вне очереди»
    [Fact]
    public void Prepared_row_shows_taken_and_current_variant()
    {
        Add(30, chain: false);
        _taken.Add(10);
        _offered.Add(20);
        var facts = Facts() with { Prepared = id => id is 10 or 20 or 30 ? [10, 20] : null };

        var row = (JObject)QueueJson.Build(facts, [30])["rows"]![0]!;

        Assert.Equal([10, 20], row["links"]!.Select(l => (int)l["id"]!));
        Assert.Equal((1, 2, "queued"), ((int)row["n"]!, (int)row["of"]!, (string?)row["state"]));
        Assert.StartsWith("«Задание 10»", (string?)row["why"]);
        Assert.False((bool)row["chain"]!);
        Assert.Empty(QueueJson.Outside(facts, [_cards[20].Quest], [_cards[10].Quest]).Available);
        // Старый сдан — дальше нынешний, если игра его ещё не дала
        Assert.Equal(20, QueueJson.CurrentLink(facts with { Done = new HashSet<int> { 10 }, Taken = new HashSet<int>() }, _queue.State.Rows[0]));
    }

    // Перезашёл, игра ещё грузит список заданий: что сделано, не знаем — и у «только это»; на сервере без таблицы — сделано
    [Theory]
    [InlineData(true, true, "wait")]
    [InlineData(true, false, "done")]
    [InlineData(false, true, "wait")]
    [InlineData(false, false, "done")]
    public void Chain_not_read_yet_is_not_done(bool chain, bool reading, string kind)
    {
        Add(2, chain);
        _done.Add(2);
        var facts = Facts() with { Chains = null, ChainsReading = reading };

        Assert.Equal(kind, QueueJson.Status(facts, _queue.State.Rows[0]).Kind);
        Assert.Equal(kind, (string?)QueueJson.Build(facts, [])["rows"]![0]!["state"]);
    }

    [Fact]
    public void Open_row_lists_links_with_states()
    {
        Add(2);
        _done.Add(1);

        var links = Row(0, 2)["links"]!.Select(l => (string?)l["s"]).ToArray();

        Assert.Equal(["done", "act", "next", "cut"], links);
    }

    [Fact]
    public void Stopped_bot_states_are_counted_by_page()
    {
        Add(20, chain: false);
        Add(10, chain: false);
        _taken.Add(10);

        Assert.Equal(("wait", "ждёт 30 уровня"), ((string?)Row(0)["state"], (string?)Row(0)["why"]));
        Assert.Equal("queued", (string?)Row(1)["state"]);
    }

    [Fact]
    public void Stuck_row_says_why_and_when()
    {
        Add(10, chain: false);
        _queue.MarkStuck(10, "не дойти", Now);

        Assert.Equal("stuck", (string?)Row(0)["state"]);
        Assert.StartsWith("застряла: не дойти, повтор в", (string?)Row(0)["why"]);
    }

    [Fact]
    public void Done_chain_row_says_done_until_bot_removes_it()
    {
        Add(1);
        _done.UnionWith([1, 2, 3]);

        // Звено 4 — в другой локации: цепочка кончается перед ним
        Assert.Equal(("wait", "дальше «Задание 4» в другой локации (Волчья нора) — добавьте его отдельной строкой"), ((string?)Row(0)["state"], (string?)Row(0)["why"]));
    }

    [Fact]
    public void Outside_lists_available_and_taken_not_in_queue_with_chain_place()
    {
        Add(1);
        var quests = _cards.Values.Select(c => c.Quest).ToList();

        var (available, taken) = QueueJson.Outside(Facts(), quests.Where(q => q.Id is 3 or 10 or 20), quests.Where(q => q.Id == 20));

        // 3 — звено строки 1, уже в очереди; 20 взято — только в «Взято»
        Assert.Equal([10], available.Select(a => (int)a["id"]!));
        Assert.Equal([20], taken.Select(t => (int)t["id"]!));
        _queue.Clear();
        var (again, _) = QueueJson.Outside(Facts(), quests.Where(q => q.Id == 3), []);
        Assert.Equal((3, 4), ((int)again[0]!["n"]!, (int)again[0]!["of"]!));
    }

    // Повторяемое из списка сданных (64250 «Рудокоп») — не «сделано»: бот после «Старт» будет его делать
    [Fact]
    public void Repeatable_in_done_list_is_not_done_on_page()
    {
        _cards[64250] = new QuestCard(new QuestInfo(64250, "Рудокоп", 0, QuestGoals.Talk, 100, [], []) { GiverNpc = 100 }) { CanRedo = true, RecordsDone = true };
        var done = QueueFacts.DoneOf([new QuestDone(64250, false), new QuestDone(1, false), new QuestDone(2, true)], _queue, "Альфа",
            id => QuestQueue.ByJournal(_cards.TryGetValue(id, out var c) ? c : null));

        Assert.Equal([1], done);
    }

    // Окно перезапустили, бот не запускали: страница показывает сохранённые строки, порядок и выбор; сделанное — у каждого своё
    [Fact]
    public void Restored_queue_is_shown_before_start()
    {
        const string nick = "Альфа";
        var folder = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "notes-page-queue-" + Guid.NewGuid().ToString("N"));
        QuestQueue Launch()
        {
            var queues = new QuestQueues();
            queues.Keep(new Notes.Core.Brain.Group.GroupBook(new Notes.Core.Settings.GroupFile(folder)));
            return queues.OfCharacter("comeback146", nick);
        }
        try
        {
            var before = Launch();
            before.Add(10, false, r => [r.Id], i => $"{i}");
            before.Add(2, true, r => [r.Id], i => $"{i}");
            before.Move(2, 10, r => [r.Id], i => $"{i}");
            var pick = new QuestPick(nick, 2, 3) { Options = [3, 4] };
            before.Choose(pick, i => $"{i}");
            before.MarkAsked(nick, 2, done: true);
            before.MarkAsked("Бета", 3, done: true);

            var queue = Launch();
            var done = QueueFacts.DoneOf([new QuestDone(1, false)], queue, nick, _ => false);
            var facts = new QueueFacts(queue, _chains, null, 20, done, _taken, _offered, id => _cards.TryGetValue(id, out var c) ? c : null,
                _ => null, _ => false, false, Now) { Nick = nick };
            var rows = QueueJson.Build(facts, [2])["rows"]!;

            Assert.Equal([2, 10], rows.Select(r => (int)r["id"]!));
            Assert.Equal([pick], queue.State.Picks);
            Assert.Equal(["done", "done", "act", "next"], rows[0]!["links"]!.Select(l => (string?)l["s"]));
        }
        finally
        {
            System.IO.Directory.Delete(folder, recursive: true);
        }
    }

    // Взятое — ход цели; бот делает — ход цели вместо «делаю»
    [Fact]
    public void Taken_row_shows_goal_progress()
    {
        Add(10, chain: false);
        _taken.Add(10);
        var facts = Facts() with { Progress = id => id == 10 ? "Мотыль: 6 из 10" : null };

        Assert.Equal("«Задание 10»: Мотыль: 6 из 10", (string?)QueueJson.Build(facts, new HashSet<int>())["rows"]![0]!["why"]);
        Assert.Equal("Мотыль: 6 из 10", (string?)QueueJson.Build(facts with { Running = true, Doing = 10 }, new HashSet<int>())["rows"]![0]!["why"]);
    }

    // «Попутно» — шаги плана раньше главной строки, кроме текущего; плана с главной строкой нет — пусто
    [Fact]
    public void Along_is_what_plan_does_before_main_row()
    {
        Add(10, chain: false);
        Add(20, chain: false);
        QuestPlanStep Step(int id) => new(QuestStepKind.TurnIn, _cards[id].Quest, null, "");

        Assert.Equal("Задание 20 (30+)", QueueJson.Along(Facts(), [Step(1), Step(20), Step(10)], current: 1));
        Assert.Null(QueueJson.Along(Facts(), [Step(10), Step(20)], current: 10));
        Assert.Null(QueueJson.Along(Facts(), [Step(1)], current: 1));
    }

    // Блок «Персонажи»: что у участника в строке — сделано, взято, игра не даёт (не подходит — помогает), не его класс
    [Fact]
    public void Member_states()
    {
        Add(1);
        var row = _queue.State.Rows[0];

        _done.UnionWith([1, 2, 3]);
        Assert.Equal(("wait", "дальше «Задание 4» в другой локации (Волчья нора) — добавьте его отдельной строкой"), QueueJson.Member(Facts(), row));
        _done.Add(4);
        Assert.Equal(("done", "сделано"), QueueJson.Member(Facts(), row));

        _done.Clear();
        _taken.Add(1);
        Assert.Equal(("queued", "«Задание 1»: готово к сдаче"), QueueJson.Member(Facts(), row));

        _taken.Clear();
        Assert.Equal(("help", "«Задание 1»: уже сдано, повторить нельзя — помогает"), QueueJson.Member(Facts(), row, new Dictionary<int, uint> { [1] = 6 }));
        Assert.Equal(("wait", "«Задание 1»: журнал заданий полон"), QueueJson.Member(Facts(), row, new Dictionary<int, uint> { [1] = 4 }));
        Assert.Equal(("queued", "можно взять"), QueueJson.Member(Facts(), row, new Dictionary<int, uint> { [1] = 0 }));
        Assert.Equal([1], QueueJson.FirstLinks(Facts()));
    }

    [Fact]
    public void Member_other_class_helps()
    {
        var chains = new QuestChains([new QuestLink(7, 0, [], 0, [3])]);
        _queue.Add(7, false, r => [r.Id], i => i.ToString());
        var facts = Facts() with { Chains = chains, Class = 4 };

        Assert.Equal(("help", "не его класс — помогает"), QueueJson.Member(facts, _queue.State.Rows[0]));
    }

    // Из игры (23.12): задание о полёте у каждой расы своё; 31 и 33 — классов 3 и 4, за ними 32 и 34 без ограничения класса
    private static readonly QuestChains Races = new([new QuestLink(31, 0, [], 0, [3]), new QuestLink(32, 0, [31], 0, []),
        new QuestLink(33, 0, [], 0, [4]), new QuestLink(34, 0, [33], 0, [])]);

    private QueueFacts Of(int cls, params int[] offered)
    {
        foreach (var id in new[] { 31, 32, 33, 34 })
            _cards[id] = new QuestCard(new QuestInfo(id, $"Полёт {id}", 0, QuestGoals.Parts, 100, [], []) { GiverNpc = 100 });
        return Facts() with { Chains = Races, Class = cls, Offered = new HashSet<int>(offered) };
    }

    // «Доступные» группы — у всех участников: классовое задание игра предлагает не тому, чья страница
    [Fact]
    public void Outside_group_lists_available_of_every_member()
    {
        var (lead, mate) = (Of(3, 31, 10), Of(4, 33, 10));
        QuestInfo[] Offers(params int[] ids) => ids.Select(id => _cards[id].Quest).ToArray();

        var (available, _) = QueueJson.Outside(lead, Offers(31, 10), [], [(mate, [], Offers(33, 10))]);

        Assert.Equal([31, 33, 10], available.Select(a => (int)a["id"]!));
        // Место в цепочке — по тому, кому предложили
        Assert.Equal((1, 2), ((int)available[1]!["n"]!, (int)available[1]!["of"]!));
        Assert.Equal("можно взять", QueueJson.OutsideCell(mate, 33, 0).Text);
        Assert.Equal("не его класс", QueueJson.OutsideCell(lead, 33, 0).Text);

        // В очереди — из списка уходит; взял кто-то — строка только в «Взято»
        _queue.Add(33, true, r => Races.Path(r.Id, 3, new HashSet<int>()).Links, i => i.ToString());
        Assert.Equal([31, 10], QueueJson.Outside(lead, Offers(31, 10), [], [(mate, [], Offers(33, 10))]).Available.Select(a => (int)a["id"]!));
        var (rest, taken) = QueueJson.Outside(lead, Offers(31, 10), [], [(mate with { Taken = new HashSet<int> { 10 } }, Offers(10), [])]);
        Assert.Equal([31], rest.Select(a => (int)a["id"]!));
        Assert.Equal([10], taken.Select(a => (int)a["id"]!));
    }

    // «Рейс» после полёта строку не держит: полёт сдан — сделано; взял его сам — виден во «Взято», отдельной строкой добавить можно
    [Fact]
    public void Repurchase_leaves_row_and_is_seen_when_taken()
    {
        var flight = Of(3);
        var facts = flight with
        {
            Chains = new QuestChains([new QuestLink(31, 0, [], 0, [3]), new QuestLink(32, 0, [31], 0, []) { Repurchase = true }]),
            Done = new HashSet<int> { 31 }, Taken = new HashSet<int> { 32 },
        };
        _queue.Add(31, true, r => [r.Id], i => i.ToString());

        Assert.Equal("done", (string?)QueueJson.Build(facts, [])["rows"]![0]!["state"]);
        Assert.Equal([32], QueueJson.Outside(facts, [], [_cards[32].Quest]).Taken.Select(t => (int)t["id"]!));
        _queue.Add(32, false, r => [r.Id], i => i.ToString());
        Assert.Equal([31, 32], _queue.State.Rows.Select(r => r.Id));
    }

    // Строка чужой расы: он помогает — не «пока не даёт» по звену после неё, номер его звена строку не держит
    [Fact]
    public void Chain_row_of_other_race_is_not_mine()
    {
        var (lead, mate) = (Of(3, 31), Of(4, 33));
        _queue.Add(33, true, r => Races.Path(r.Id, 4, new HashSet<int>()).Links, i => i.ToString());
        var row = _queue.State.Rows[0];

        Assert.Equal(("help", "не его класс"), (QueueJson.Status(lead, row).Kind, QueueJson.Status(lead, row).Text));
        Assert.Null(QueueJson.LinkIndex(lead, row));
        Assert.Empty(QueueJson.FirstLinks(lead));
        Assert.Equal((0, 2), QueueJson.LinkIndex(mate, row));
        Assert.Equal("Полёт 33", QueueJson.GroupTitle([lead, mate], row)!.Value.Name);

        // Состояние строки — по тому, кому она нужна, а не по персонажу страницы
        var cells = new JArray(new[] { lead, mate }.Select(f => QueueJson.Status(f, row)).Select(c => new JObject { ["kind"] = c.Kind, ["text"] = c.Text, ["why"] = c.Why }));
        var view = (JObject)QueueJson.Build(lead, [])["rows"]![0]!;
        QueueJson.GroupState(view, cells, ["Альфа", "Бета"], "Альфа");
        Assert.Equal(("queued", "Бета: можно взять"), ((string?)view["state"], (string?)view["why"]));
        QueueJson.GroupState(view, cells, ["Альфа", "Бета"], "Бета");
        Assert.Equal("Бета: можно взять", (string?)view["why"]);
    }

    // Из игры (22.12): три сделанных «поговорить» в очереди показывались «взято» — у такого задания считать нечего, взято — значит готово
    [Fact]
    public void Taken_talk_quest_is_ready_to_hand_in()
    {
        Add(10, chain: false);
        _taken.Add(10);

        Assert.Equal(("queued", "«Задание 10»: готово к сдаче"), ((string?)Row(0)["state"], (string?)Row(0)["why"]));
    }

    // Из игры (22.12): в боте «Любовь без памяти», а в игре — «Потерянная память» (текущее подзадание). Имя строки и текстов — как в
    // журнале игры, родитель — рядом
    [Fact]
    public void Taken_quest_with_parts_shows_current_part()
    {
        var parent = new QuestInfo(23, "Любовь без памяти", 0, QuestGoals.Parts, 0, [], []);
        var part = new QuestInfo(84, "Потерянная память", 23, QuestGoals.Collect, 100, [], []);
        _cards[23] = new QuestCard(parent);
        Add(23, chain: false);
        _taken.Add(23);
        var facts = Facts() with { Current = id => QueueJson.CurrentPart([parent, part], id) };

        var row = (JObject)QueueJson.Build(facts, [])["rows"]![0]!;

        Assert.Equal(("Потерянная память", "Любовь без памяти"), ((string?)row["name"], (string?)row["partOf"]));
        Assert.StartsWith("«Потерянная память» (часть «Любовь без памяти»)", (string?)row["why"]);
        Assert.Null(QueueJson.CurrentPart([part], 84));
    }

    // Колонки участников во «Очереди»: коротко теми же словами и цветами, что «Все задания», полная причина — рядом
    [Fact]
    public void Status_short_words_tones_and_why()
    {
        Add(1);
        var row = _queue.State.Rows[0];

        Assert.Equal(("можно взять", "blue"), Short(QueueJson.Status(Facts(), row, new Dictionary<int, uint> { [1] = 0 })));
        Assert.Equal(("мал уровень", "red"), Short(QueueJson.Status(Facts(), row, new Dictionary<int, uint> { [1] = 7 })));
        Assert.Equal(("сдал", ""), Short(QueueJson.Status(Facts(), row, new Dictionary<int, uint> { [1] = 6 })));
        _taken.Add(1);
        Assert.Equal(("готово к сдаче", "ok"), Short(QueueJson.Status(Facts(), row)));
        Assert.Equal(("взято 6/10", "warn"), Short(QueueJson.Status(Facts() with { Progress = _ => "Мотыль: 6 из 10" }, row)));
        _taken.Clear();
        var failed = QueueJson.Status(Facts() with { Failed = new HashSet<int> { 1 } }, row);
        Assert.Equal(("провалено", "red", "«Задание 1»: провалено"), (failed.Text, failed.Tone, failed.Why));
        // На другом звене, чем группа, — номер звена
        _done.Add(1);
        Assert.Equal("можно взять · звено 2", QueueJson.Status(Facts(), row, new Dictionary<int, uint> { [2] = 0 }, groupLink: 3).Text);
    }

    private static (string, string) Short(QueueCell c) => (c.Text, c.Tone);

    // Кто держит строку: застрял, ждёт или отстал по стадии; сдавший и помогающий — нет
    [Fact]
    public void Holders_are_behind_or_waiting()
    {
        QueueCell Cell(string kind, string text) => new(kind, text, "", "");

        var holds = QueueJson.Holders([Cell("queued", "готово к сдаче"), Cell("queued", "взято 3/10"), Cell("done", "сдал"), Cell("wait", "мал уровень"), null]);

        Assert.Equal([false, true, false, true, false], holds);
    }

    // «Взято, не в очереди»: готовые к сдаче — первыми и с пометкой (бот их не сдаст, пока их нет в очереди)
    [Fact]
    public void Taken_outside_ready_first()
    {
        var kill = new QuestInfo(30, "Волки", 0, QuestGoals.Kill, 100, [], []);
        var talk = new QuestInfo(31, "Поговорить", 0, QuestGoals.Talk, 100, [], []);

        var (_, taken) = QueueJson.Outside(Facts(), [], [kill, talk]);

        Assert.Equal([31, 30], taken.Select(t => (int)t["id"]!));
        Assert.True((bool?)taken[0]!["ready"]);
        Assert.Null(taken[1]!["ready"]);
    }

    // Цепочка группы: отставший на звено — «… · звено 2 из 10», держит строку, в причине — кого дотягиваем; ушедшие вперёд — «впереди»
    [Fact]
    public void Lag_ShowsWhoIsBehindAndWhere()
    {
        QueueCell Cell(string text) => new("queued", text, "blue", text);
        var (cells, lagging) = QueueJson.Lag([Cell("можно взять"), Cell("взято"), null], [(5, 10), (1, 10), null], ["Альфа", "Бета", "Гамма"]);

        Assert.Equal(("help", "впереди · звено 6"), (cells[0]!.Kind, cells[0]!.Text));
        Assert.Equal("взято · звено 2 из 10", cells[1]!.Text);
        Assert.StartsWith("дотягиваем Бета: звено 2 из 10", cells[1]!.Why);
        Assert.Null(cells[2]);
        Assert.Equal([false, true, false], lagging);

        // Все на одном звене — никто не отстал
        var (same, none) = QueueJson.Lag([Cell("взято"), Cell("взято")], [(1, 10), (1, 10)], ["Альфа", "Бета"]);
        Assert.Equal("взято", same[0]!.Text);
        Assert.DoesNotContain(true, none);
    }

    // Категория — раздел окна «Задания» игры: номер, название, цвет; не знаем — метки нет, список не ломается
    [Fact]
    public void Category_ForPage_OrNothing()
    {
        var quest = new QuestInfo(5, "Склад", 0, QuestGoals.Talk, 0, [], []);
        var cat = QueueJson.Cat(new QuestCard(quest) { Category = new QuestCategory(107, "Функции", "#78FF78") })!;
        Assert.Equal((107, "Функции", "#78FF78"), ((int)cat["id"]!, (string)cat["name"]!, (string)cat["color"]!));
        Assert.Null(QueueJson.Cat(new QuestCard(quest)));
        Assert.Null(QueueJson.Cat(new QuestCard(quest) { Category = new QuestCategory(107) }));

        var rows = new JArray(new JObject { ["quest"] = 5 }, new JObject { ["quest"] = 6 }, new JObject { ["title"] = "без номера" });
        QueueJson.AddCats(rows, id => id == 5 ? new QuestCard(quest) { Category = new QuestCategory(107, "Функции") } : null, "quest");
        Assert.Equal("Функции", (string)rows[0]["cat"]!["name"]!);
        Assert.Null(rows[1]["cat"]);
        Assert.Null(rows[2]["cat"]);
    }

    // Ждёт выбора ветки — обведён только тот, чей выбор нужен; другая заметка — решают клетки
    [Fact]
    public void Fork_holds_only_who_must_choose()
    {
        Assert.Equal([false, true, false], QueueJson.ForkHolders("ждёт выбора игрока: Бета — «X» или «Y»", ["Альфа", "Бета", "Гамма"]));
        Assert.Null(QueueJson.ForkHolders("«X»: отложено у всей группы — Бета: мал уровень", ["Альфа", "Бета"]));
        Assert.Null(QueueJson.ForkHolders(null, ["Альфа"]));
    }

    // Слово клетки — по ходу цели, а не по тексту причины: в названии «Приготовить варенье» есть «готов», а набрано 3 из 10
    [Fact]
    public void Status_word_from_progress_not_from_title()
    {
        _cards[30] = new QuestCard(new QuestInfo(30, "Приготовить варенье", 0, QuestGoals.Kill, 100, [], []));
        Add(30, chain: false);
        _taken.Add(30);
        var row = _queue.State.Rows[0];

        Assert.Equal(("взято 3/10", "warn"), Short(QueueJson.Status(Facts() with { Progress = _ => "Ягода: 3 из 10" }, row)));
        Assert.Equal(("взято", ""), Short(QueueJson.Status(Facts(), row)));
        Assert.Equal(("готово к сдаче", "ok"), Short(QueueJson.Status(Facts() with { Progress = _ => "готов к сдаче" }, row)));
    }

    // Из игры (1.4.6): у «Магия готов» цель — предмет «Формулы племени готов» ×1. «Готов» в названии предмета — не готовность:
    // готово к сдаче только при ходе цели ровно «готов к сдаче», и на странице, и в клетке
    [Fact]
    public void Ready_is_exact_not_word_in_item_name()
    {
        var magic = new QuestInfo(13926, "Магия готов", 0, QuestGoals.Collect, 100, [], []);
        _cards[13926] = new QuestCard(magic);
        _taken.Add(13926);
        var notYet = Facts() with { Progress = _ => "Формулы племени готов: 0 из 1" };

        var done = Facts() with { Progress = _ => QueueFacts.ReadyText };
        Assert.Null(QueueJson.Outside(notYet, [], [magic]).Taken[0]!["ready"]);
        Assert.True((bool?)QueueJson.Outside(done, [], [magic]).Taken[0]!["ready"]);

        Add(13926, chain: false);
        Assert.Equal(("взято 0/1", "warn"), Short(QueueJson.Status(notYet, _queue.State.Rows[0])));
        Assert.Equal(("готово к сдаче", "ok"), Short(QueueJson.Status(done, _queue.State.Rows[0])));
    }

    // Из подзаданий, текущая часть «поговорить» (хода цели нет): последняя — после неё задание сдаётся, «готово к сдаче» (1766 →
    // 1862); не последняя — «взято», как в «Все задания» (99 → 101, дальше ещё пять частей)
    [Theory]
    [InlineData(true, "готово к сдаче")]
    [InlineData(false, "взято")]
    public void Parts_quest_with_talk_part_is_ready_only_at_last_part(bool last, string word)
    {
        var talk = new QuestInfo(41, "Поговорить с учителем", 40, QuestGoals.Talk, 100, [], []);
        var other = new QuestInfo(42, "Ещё часть", 40, QuestGoals.Kill, 100, [], []);
        var parent = new QuestInfo(40, "Просветление", 0, QuestGoals.Parts, 100, [], []);
        _cards[40] = new QuestCard(parent) { Parts = last ? [other, talk] : [talk, other] };
        _cards[41] = new QuestCard(talk);
        Add(40, chain: false);
        _taken.Add(40);
        var facts = Facts() with { Current = id => id == 40 ? talk : null };

        Assert.Equal(word, QueueJson.Status(facts, _queue.State.Rows[0]).Text);
        Assert.Equal(last, ((string?)QueueJson.Build(facts, [])["rows"]![0]!["why"])!.EndsWith("готово к сдаче"));
        _queue.Clear();
        Assert.Equal(last ? true : null, (bool?)QueueJson.Outside(facts, [], [parent]).Taken[0]!["ready"]);
    }

    // Моб и снаружи, и в норе: плашка есть, но звено цепочку не обрывает
    [Fact]
    public void Inside_is_only_a_mark_chain_goes_on()
    {
        Add(2);
        _where.Remove(4);
        var facts = Facts() with { Inside = id => id is 2 or 4 or 10 ? "Волчья нора" : null };

        var row = QueueJson.Build(facts, new HashSet<int> { 2 })["rows"]![0]!;

        Assert.Equal((null, "Волчья нора"), ((string?)row["other"], (string?)row["inside"]));
        Assert.Equal([null, "Волчья нора", null, "Волчья нора"], row["links"]!.Select(l => (string?)l["inside"]));
        Assert.DoesNotContain("o", (string?)row["segs"]);
        Assert.Equal("Волчья нора", (string?)QueueJson.Outside(facts, [_cards[10].Quest], []).Available[0]!["inside"]);
        Assert.Equal("Волчья нора", QueueJson.GroupTitle([facts], new QuestQueueRow(10, false))!.Value.Inside);
    }

    // ── Этапы одного квеста у группы (из игры 23.12: главный — на «Мастер полетов», остальные — на «Безумном волке») ──

    // Квест 50 из подзаданий: 51 «Безумный волк» (у волков, другая локация), 52 «Мастер полетов»
    private static readonly QuestInfo Parent = new(50, "Сяо Хуа и Сяо Цао", 0, QuestGoals.Parts, 0, [], []);
    private static readonly QuestInfo Wolf = new(51, "Безумный волк", 50, QuestGoals.Kill, 100, [], []);
    private static readonly QuestInfo Master = new(52, "Мастер полетов", 50, QuestGoals.Collect, 100, [], []);

    // Участник, взявший квест 50 и стоящий на подзадании part
    private QueueFacts OnPart(QuestInfo part, string? progress = QueueFacts.ReadyText)
    {
        _cards[50] = new QuestCard(Parent) { Parts = [Wolf, Master] };
        _cards[51] = new QuestCard(Wolf);
        _cards[52] = new QuestCard(Master);
        _where[51] = "Логово бешеных волков";
        return Facts() with { Taken = new HashSet<int> { 50 }, Current = id => id == 50 ? part : null, Progress = id => id == 50 ? progress : null };
    }

    [Fact]
    public void Taken_outside_by_stage_each_part_its_own_row()
    {
        var main = OnPart(Master);
        var mate = OnPart(Wolf);

        var (_, taken) = QueueJson.Outside(main, [], [Parent], [(mate, [Parent], [])]);

        Assert.Equal([("Мастер полетов", "50:52"), ("Безумный волк", "50:51")], taken.Select(t => ((string)t["name"]!, (string)t["key"]!)));
        Assert.All(taken, t => Assert.Equal((50, "Сяо Хуа и Сяо Цао"), ((int)t["id"]!, (string)t["partOf"]!)));
        // «Другая локация» — у подзадания с волками, а не у всего квеста
        Assert.Equal([null, "Логово бешеных волков"], taken.Select(t => (string?)t["other"]));
        // Готово к сдаче — у каждого этапа своё
        Assert.All(taken, t => Assert.True((bool?)t["ready"]));
        Assert.Null(QueueJson.Outside(main, [], [Parent], [(OnPart(Wolf, "Волк: 3 из 7"), [Parent], [])]).Taken[1]!["ready"]);

        // Клетки: кто на другом подзадании — приглушённо, где он
        var other = QueueJson.OutsideCell(mate, 50, 52);
        Assert.Equal(("part", "сейчас: Безумный волк"), (other.Kind, other.Text));
        Assert.Equal("готово к сдаче", QueueJson.OutsideCell(main, 50, 52).Text);
    }

    // Название строки очереди — от подзадания, и плашка — от него же, а не от всего квеста
    [Fact]
    public void Queue_row_mark_is_of_current_part()
    {
        var master = OnPart(Master);
        var wolf = OnPart(Wolf);
        _where[50] = "Логово бешеных волков";
        Add(50, chain: false);
        JToken Row(QueueFacts f) => QueueJson.Build(f with { Inside = id => id == 52 ? "Нора" : null }, new HashSet<int>())["rows"]![0]!;

        Assert.Equal(("Мастер полетов", null, "Нора"), ((string?)Row(master)["name"], (string?)Row(master)["other"], (string?)Row(master)["inside"]));
        Assert.Equal(("Безумный волк", "Логово бешеных волков", null), ((string?)Row(wolf)["name"], (string?)Row(wolf)["other"], (string?)Row(wolf)["inside"]));
    }

    // «+» у любой из строк этапов ставит квест целиком: строка в очереди одна, обе уходят из «Взято»
    [Fact]
    public void Add_from_any_stage_row_one_queue_row_both_leave_taken()
    {
        var main = OnPart(Master);
        var mate = OnPart(Wolf);
        var (_, taken) = QueueJson.Outside(main, [], [Parent], [(mate, [Parent], [])]);

        _queue.Add((int)taken[1]!["id"]!, false, row => [row.Id], i => i.ToString());
        // Вторая строка этапа — тот же квест: второй строки в очереди нет
        Assert.Throws<ControlException>(() => _queue.Add((int)taken[0]!["id"]!, false, row => [row.Id], i => i.ToString()));

        Assert.Equal([50], _queue.State.Rows.Select(r => r.Id));
        Assert.Empty(QueueJson.Outside(main, [], [Parent], [(mate, [Parent], [])]).Taken);
    }

    // Одинаковые названия разных подзаданий — разные этапы (сравнение по номерам)
    [Fact]
    public void Same_names_different_ids_are_different_stages()
    {
        var twin = new QuestInfo(53, "Безумный волк", 50, QuestGoals.Kill, 100, [], []);
        var main = OnPart(Wolf);
        _cards[53] = new QuestCard(twin);
        var mate = Facts() with { Taken = new HashSet<int> { 50 }, Current = id => id == 50 ? twin : null, Progress = _ => null };

        var (_, taken) = QueueJson.Outside(main, [], [Parent], [(mate, [Parent], []), (OnPart(Wolf), [Parent], [])]);

        Assert.Equal(["50:51", "50:53"], taken.Select(t => (string)t["key"]!).OrderBy(k => k));
        Assert.Equal("part", QueueJson.OutsideCell(mate, 50, 51).Kind);
    }

    // Строка очереди у группы: название — этап самого отставшего (с него группа начнёт), у остальных их этап — над статусом
    [Fact]
    public void Group_row_title_is_laggard_stage_others_labelled()
    {
        var main = OnPart(Master);
        var mate = OnPart(Wolf);
        Add(50, chain: false);
        var row = _queue.State.Rows[0];

        var title = QueueJson.GroupTitle([main, mate, null], row)!.Value;

        Assert.Equal(("Безумный волк", "Сяо Хуа и Сяо Цао", "Логово бешеных волков"), (title.Name, title.PartOf, title.Other));
        Assert.Equal(["Мастер полетов", null, null], title.Labels);
        // Все на одном — названия в клетках не повторяем
        Assert.All(QueueJson.GroupTitle([mate, OnPart(Wolf)], row)!.Value.Labels, Assert.Null);
        // Кто ещё не взял — раньше всех: название — сам квест
        Assert.Equal(("Сяо Хуа и Сяо Цао", null), QueueJson.GroupTitle([main, Facts()], row) is { } t ? (t.Name, t.PartOf) : default);
    }

    // Третий уровень подзаданий: у R — C1 и C2, у C2 — G1 и G2. Отстаёт тот, кто на C1, а не на G2, даже если тот стоит в группе
    // первым; G1 раньше G2
    [Fact]
    public void Group_row_title_orders_parts_by_full_tree_path()
    {
        var r = new QuestInfo(60, "Задание R", 0, QuestGoals.Parts, 0, [], []);
        var c1 = new QuestInfo(61, "C1", 60, QuestGoals.Kill, 100, [], []);
        var c2 = new QuestInfo(62, "C2", 60, QuestGoals.Parts, 0, [], []);
        var g1 = new QuestInfo(63, "G1", 62, QuestGoals.Kill, 100, [], []);
        var g2 = new QuestInfo(64, "G2", 62, QuestGoals.Kill, 100, [], []);
        _cards[60] = new QuestCard(r) { Parts = [c1, c2] };
        _cards[62] = new QuestCard(c2) { Parts = [g1, g2] };
        QueueFacts On(QuestInfo part) => Facts() with { Taken = new HashSet<int> { 60 }, Current = id => id == 60 ? part : null };
        Add(60, chain: false);
        var row = _queue.State.Rows[0];

        Assert.Equal("C1", QueueJson.GroupTitle([On(g2), On(c1)], row)!.Value.Name);
        Assert.Equal("G1", QueueJson.GroupTitle([On(g2), On(g1)], row)!.Value.Name);
        Assert.Equal(["G2", null], QueueJson.GroupTitle([On(g2), On(g1)], row)!.Value.Labels);
        Assert.Equal([1, 1], QueueJson.PartPath(On(g2), 60, g2));
    }

    private void Card(int id, string name, int min, int max = 0)
        => _cards[id] = new QuestCard(new QuestInfo(id, name, 0, QuestGoals.Kill, 100, [], []) { GiverNpc = 100 }) { MinLevel = min, MaxLevel = max };

    private void Leveled()
    {
        Card(101, "Высокий", 60);
        Card(102, "Средний", 21, 55);
        Card(103, "Низкий", 5, 150);
        Card(104, "Без уровня", 0);
    }

    // Порядок строк очереди — приоритет игрока: уровень показан, но не сортирует; добавление остальных строк не двигает
    [Fact]
    public void Queue_rows_keep_player_order_and_show_level()
    {
        Leveled();
        foreach (var id in new[] { 101, 103, 102, 104 })
            Add(id, chain: false);
        string?[][] Rows() => QueueJson.Build(Facts(), [])["rows"]!.Select(r => new[] { (string?)r["name"], (string?)r["lv"] }).ToArray();

        Assert.Equal([["Высокий", "(60+)"], ["Низкий", "(5+)"], ["Средний", "(21-55)"], ["Без уровня", null]], Rows());
        Add(2);
        Add(10, chain: false);
        Assert.Equal([101, 103, 102, 104, 2, 10], _queue.State.Rows.Select(r => r.Id));
        Assert.Equal(["Высокий", "Низкий", "Средний", "Без уровня"], Rows().Take(4).Select(r => r[0]));
    }

    // Звенья — в порядке прохождения, даже когда уровни идут не по возрастанию; варианты на развилке — по уровню
    [Fact]
    public void Links_in_chain_order_choices_by_level()
    {
        foreach (var (id, level) in new[] { (201, 30), (202, 10), (203, 50), (204, 40) })
            Card(id, $"Звено {id}", level);
        var chains = new QuestChains([new QuestLink(201, 202, [], 0, []), new QuestLink(202, 0, [], 0, []), new QuestLink(203, 0, [202], 0, []), new QuestLink(204, 0, [202], 0, [])]);
        _queue.Add(201, true, row => chains.Path(row.Id, null, new HashSet<int>()).Links, i => i.ToString());

        var row = QueueJson.Build(Facts() with { Chains = chains }, [201])["rows"]![0]!;

        Assert.Equal(["(30+)", "(10+)"], row["links"]!.Select(l => (string?)l["lv"]));
        Assert.Equal([204, 203], Assert.Single(row["picks"]!)["options"]!.Select(c => (int)c["id"]!));
        Assert.Null(row["choices"]);
    }

    // Вне очереди — от низких к высоким; готовые к сдаче — по-прежнему первыми
    [Fact]
    public void Outside_is_sorted_by_level()
    {
        Leveled();
        var quests = new[] { 101, 102, 103, 104 }.Select(id => _cards[id].Quest).ToList();

        var (available, _) = QueueJson.Outside(Facts(), quests, []);
        var (_, taken) = QueueJson.Outside(Facts() with { Progress = id => id == 101 ? QueueFacts.ReadyText : "Волк: 1 из 5" }, [], quests);

        Assert.Equal([104, 103, 102, 101], available.Select(a => (int)a["id"]!));
        Assert.Equal([null, "(5+)", "(21-55)", "(60+)"], available.Select(a => (string?)a["lv"]));
        Assert.Equal([101, 104, 103, 102], taken.Select(a => (int)a["id"]!));
    }

    // Подзадание без своих границ — с уровнем квеста, по которому его взяли
    [Fact]
    public void Part_shows_level_of_its_quest()
    {
        var facts = OnPart(Wolf);
        _cards[50] = _cards[50] with { MinLevel = 21, MaxLevel = 55 };
        Assert.Equal("(21-55)", (string?)QueueJson.Outside(facts, [], [Parent]).Taken[0]!["lv"]);
        Add(50, chain: false);

        Assert.Equal(("Безумный волк", "(21-55)"), ((string?)QueueJson.Build(facts, [])["rows"]![0]!["name"], (string?)QueueJson.Build(facts, [])["rows"]![0]!["lv"]));
        Assert.Equal("(21-55)", QueueJson.GroupTitle([facts], _queue.State.Rows[0])!.Value.Level);
    }

    // Подготовленный квест у группы: варианты разные — никто не «отстал на звено»; кому не по уровню или сегодня не дают — помогает и
    // строку не держит; название — этап того, кому она нужна
    [Fact]
    public void Prepared_group_cells_variants_are_not_links()
    {
        foreach (var (id, min) in new[] { (70, 30), (71, 45), (72, 52) })
            _cards[id] = new QuestCard(new QuestInfo(id, $"Камень {min}", 0, QuestGoals.Parts, 0, [], []) { GiverNpc = 100 }) { MinLevel = min, MaxLevel = min };
        Add(70, chain: false);
        var row = _queue.State.Rows[0];
        QueueFacts On(int level, int[] links, int[] taken, int[] offered) => Facts() with
        {
            Level = level, Taken = taken.ToHashSet(), Offered = offered.ToHashSet(), Prepared = id => id is 70 or 71 or 72 ? links : null, Current = id => taken.Contains(id) ? new QuestInfo(90, "Отдать", id, QuestGoals.Collect, 100, [], []) : null,
        };
        var crew = new[] { On(20, [70], [], [1]), On(45, [71], [], [1]), On(52, [71, 72], [71], [1]), On(52, [72], [], [1, 72]) };

        Assert.Equal([("help", "мал уровень"), ("help", "не дают"), ("queued", "взято"), ("queued", "можно взять")],
            crew.Select(f => QueueJson.Status(f, row, null, 71)).Select(c => (c.Kind, c.Text)));
        Assert.Equal([null, null, (0, 1), (0, 1)], crew.Select(f => QueueJson.LinkIndex(f, row)));
        Assert.Equal("Камень 52", QueueJson.GroupTitle(crew, row)!.Value.Name);
        // Бот стоит — ответ игры: сегодня уже был
        Assert.Equal(("help", "сдал"), QueueJson.Status(crew[3], row, new Dictionary<int, uint> { [72] = 6 }) is var c ? (c.Kind, c.Text) : default);
    }

    // Строку добавили одним номером, а делает бот вариант своего уровня: название и уровень — его, рядом — камни
    [Fact]
    public void Prepared_row_shows_current_variant_name_level_and_stones()
    {
        foreach (var (id, min) in new[] { (70, 20), (71, 30) })
            _cards[id] = new QuestCard(new QuestInfo(id, $"Камень {min}", 0, QuestGoals.Parts, 0, [], []) { GiverNpc = 100 }) { MinLevel = min, MaxLevel = min };
        Add(71, chain: false);
        _offered.Add(70);
        var facts = Facts() with { Prepared = id => id is 70 or 71 ? [70] : null, Stones = _ => "нужно 2 650 монет, есть 100" };
        JObject Of(QueueFacts f) => (JObject)QueueJson.Build(f, [])["rows"]![0]!;

        Assert.Equal((71, "Камень 20", "(20-20)", "нужно 2 650 монет, есть 100"),
            Of(facts) is var row ? ((int)row["id"]!, (string?)row["name"], (string?)row["lv"], (string?)row["stones"]) : default);
        Assert.EndsWith("· нужно 2 650 монет, есть 100", QueueJson.Status(facts, _queue.State.Rows[0]).Why);
        // Бот уже написал ту же причину — второй раз не пишем; не по уровню — камни ни к чему
        _queue.Notes = new Dictionary<int, string> { [71] = "нужно 2 650 монет, есть 100" };
        Assert.Null((string?)Of(facts with { Running = true })["stones"]);
        Assert.Null((string?)Of(facts with { Level = 10 })["stones"]);
    }
}
