using System;
using System.Linq;
using Notes.Core.Memory;
using Notes.Core.Profiles;
using Notes.Core.World;
using Xunit;

namespace Notes.Tests.World;

/// <summary>Сданные задания и полная таблица заданий (раскладка comeback146) — на «бумажной» памяти.</summary>
public class QuestDoneTests
{
    private static readonly ProfileData Profile = new ProfileCatalog().Load("comeback146").Data;
    private const uint BasePointer = 0x009B_3EEC, Lists = 0x0A00_0000;
    private const uint BasePtr = 0x1000_0000, Game = 0x1001_0000, Host = 0x1002_0000, Book = 0x1005_0000, Done = 0x1006_0000;
    private readonly MemoryImage _memory = new();

    public QuestDoneTests()
    {
        _memory.WriteUInt32(BasePointer, BasePtr);
        _memory.WriteUInt32(BasePtr + Profile.Base.Game, Game);
        _memory.Map(Host, 0x2000);
        _memory.WriteUInt32(Game + Profile.Host.Struct, Host);
        _memory.WriteUInt32(Host + Profile.Host.Quests, Book);
        _memory.Map(Book, 0x20);
    }

    private WorldReader Reader(ProfileData? profile = null)
        => new(_memory, new GameRoots(_memory, BasePointer, profile ?? Profile, questLists: Lists), profile ?? Profile);

    // Список сданных: ushort сколько, дальше записи (номер, пометки)
    private void DoneList(int count, params (ushort Id, byte Flags)[] entries)
    {
        var q = Profile.Quests;
        _memory.WriteUInt32(Book + q.Done, Done);
        _memory.Map(Done, 0x100);
        _memory.WriteBytes(Done, BitConverter.GetBytes((ushort)count));
        for (var i = 0; i < entries.Length; i++)
        {
            var at = Done + q.DoneEntries + (uint)i * q.DoneSize;
            _memory.WriteBytes(at, BitConverter.GetBytes(entries[i].Id));
            _memory.WriteBytes(at + q.DoneFlags, [entries[i].Flags]);
        }
    }

    [Fact]
    public void Empty_list_is_empty()
    {
        DoneList(0);

        Assert.Empty(Reader().ReadQuestsDone()!);
    }

    [Fact]
    public void Several_with_failed_one()
    {
        DoneList(3, (13, 0), (1177, 0), (3430, 1));

        Assert.Equal([new QuestDone(13, false), new QuestDone(1177, false), new QuestDone(3430, true)], Reader().ReadQuestsDone());
    }

    [Fact]
    public void Garbage_count_gives_empty_list()
    {
        DoneList(60000, (13, 0));

        Assert.Empty(Reader().ReadQuestsDone()!);
    }

    [Fact]
    public void Without_address_in_profile_nothing_is_read()
    {
        var json = new ProfileCatalog().ReadJson("comeback146");
        var profile = ProfileJson.Parse(json
            .Replace("\"done\": \"0xC\"", "\"done\": \"\"")
            .Replace("\"table\": \"0x28\"", "\"table\": \"\""));

        Assert.Null(Reader(profile).ReadQuestsDone());
        Assert.Null(Reader(profile).ReadQuestTable());
    }

    // Из игры: сделал задание руками, окно «Задания» не открывал — игра держит его в «Доступных», и страница предлагала «+ В очередь».
    // Остаются: не сданное, проваленное, повторяемое, дневное и то, что в сданные не пишется
    [Theory]
    [InlineData("comeback146")]
    [InlineData("comeback136")]
    [InlineData("pwclassic136")]
    public void Done_quest_leaves_available_but_repeatable_stays(string server)
    {
        var profile = new ProfileCatalog().Load(server).Data;
        var q = profile.Quests;
        const uint pointers = 0x0B10_0000, records = 0x0D00_0000;
        var memory = new MemoryImage();
        memory.WriteUInt32(BasePointer, BasePtr);
        memory.WriteUInt32(BasePtr + profile.Base.Game, Game);
        memory.Map(Host, 0x2000);
        memory.WriteUInt32(Game + profile.Host.Struct, Host);
        memory.WriteUInt32(Host + profile.Host.Quests, Book);
        memory.Map(Book, 0x20);
        memory.WriteUInt32(Book + q.Done, Done);
        memory.Map(Done, 0x100);
        memory.Map(Lists, 0x200);
        memory.WriteUInt32(Lists, Lists);
        memory.Map(pointers, 0x40);

        // Номер, «пишется в сданные», «можно снова», «раз в день»; сданы все, кроме 2; 3 — провалено
        var quests = new (ushort Id, byte Records, byte Redo, uint Daily)[] { (1, 1, 0, 0), (2, 1, 0, 0), (3, 1, 0, 0), (4, 1, 1, 0), (5, 1, 0, 1), (6, 0, 0, 0) };
        memory.WriteUInt32(Lists + q.Available, pointers);
        memory.WriteUInt32(Lists + q.Available + 4, pointers + (uint)quests.Length * 4);
        for (var i = 0u; i < quests.Length; i++)
        {
            var (id, record, redo, daily) = quests[i];
            var at = records + i * 0x1000;
            memory.Map(at, 0x600);
            memory.WriteUInt32(pointers + i * 4, at);
            memory.WriteUInt32(at + q.Id, id);
            memory.WriteBytes(at + q.RecordsDone, [record]);
            memory.WriteBytes(at + q.CanRedo, [redo]);
            memory.WriteUInt32(at + q.Frequency, daily);
        }
        var reader = new WorldReader(memory, new GameRoots(memory, BasePointer, profile, questLists: Lists), profile);
        Assert.Equal([1, 2, 3, 4, 5, 6], reader.ReadAvailableQuests()!.Select(a => a.Id));

        var done = quests.Where(x => x.Id != 2).ToList();
        memory.WriteBytes(Done, BitConverter.GetBytes((ushort)done.Count));
        for (var i = 0; i < done.Count; i++)
        {
            var at = Done + q.DoneEntries + (uint)i * q.DoneSize;
            memory.WriteBytes(at, BitConverter.GetBytes(done[i].Id));
            memory.WriteBytes(at + q.DoneFlags, [(byte)(done[i].Id == 3 ? 1 : 0)]);
        }

        Assert.Equal([2, 3, 4, 5, 6], reader.ReadAvailableQuests()!.Select(a => a.Id));
    }

    // Таблица из одной корзины: узлы подряд с номером и записью
    private void Table(params (uint Id, uint Template)[] records)
    {
        var q = Profile.Quests;
        const uint buckets = 0x0B00_0000, nodes = 0x0C00_0000;
        _memory.Map(Lists, 0x100);
        _memory.WriteUInt32(Lists, Lists);
        _memory.WriteUInt32(Lists + q.Table, buckets);
        _memory.WriteUInt32(Lists + q.Table + 4, buckets + 4);
        _memory.WriteUInt32(Lists + q.TableCount, (uint)records.Length);
        _memory.Map(buckets, 0x10);
        _memory.WriteUInt32(buckets, nodes);
        for (var i = 0u; i < records.Length; i++)
        {
            var node = nodes + i * 0x10;
            _memory.Map(node, 0x10);
            _memory.WriteUInt32(node, i + 1 < records.Length ? node + 0x10 : 0);
            _memory.WriteUInt32(node + q.TableNodeId, records[i].Id);
            _memory.WriteUInt32(node + q.TableNodeTemplate, records[i].Template);
        }
    }

    // Из игры: перезашёл, а бот прочитал таблицу посреди загрузки — цепочка из одного звена, «сдал» вместо «можно взять» до перезапуска
    [Fact]
    public void Half_loaded_table_is_not_taken_and_read_again_later()
    {
        var q = Profile.Quests;
        const uint first = 0x0D00_0000, second = 0x0D00_1000;
        foreach (var (at, id) in new[] { (first, 22359u), (second, 22360u) })
        {
            _memory.Map(at, 0x600);
            _memory.WriteUInt32(at + q.Id, id);
        }
        var reader = Reader();
        Table((22359, first));
        _memory.WriteUInt32(Lists + q.TableCount, 2);

        Assert.Null(reader.ReadQuestTable());
        Assert.Null(reader.ReadQuestLinks());
        Assert.Null(reader.ReadQuestCard(22360));

        Table((22359, first), (22360, second));

        Assert.Equal([22359, 22360], reader.ReadQuestLinks()!.Select(l => l.Id));
        // Прошлый читатель после неудачи ждёт пару секунд: обход тяжёлый
        Assert.NotNull(Reader().ReadQuestCard(22360));
    }

    // Запись не прочиталась — связей меньше, чем записей: не берём
    [Fact]
    public void Links_with_unread_record_are_not_taken()
    {
        var q = Profile.Quests;
        _memory.Map(0x0D00_0000, 0x600);
        _memory.WriteUInt32(0x0D00_0000 + q.Id, 22359);
        _memory.Map(0x0D00_1000, 0x600);
        Table((22359, 0x0D00_0000), (22360, 0x0D00_1000));
        Assert.Null(Reader().ReadQuestLinks());
    }

    // Между файлом заданий и заданиями сервера таблица стоит на месте: счётчик равен прочитанному
    [Fact]
    public void Card_of_quest_added_after_table_was_read()
    {
        var q = Profile.Quests;
        foreach (var (at, id) in new[] { (0x0D00_0000u, 22359u), (0x0D00_1000u, 60000u) })
        {
            _memory.Map(at, 0x600);
            _memory.WriteUInt32(at + q.Id, id);
        }
        var reader = Reader();
        Table((22359, 0x0D00_0000));
        Assert.Null(reader.ReadQuestCard(60000));
        Table((22359, 0x0D00_0000), (60000, 0x0D00_1000));
        Assert.NotNull(reader.ReadQuestCard(60000));
    }

    // Вход заново в том же процессе: записи на новых адресах, начало списка «всех» прежнее
    [Fact]
    public void Card_after_relogin_in_same_process()
    {
        var q = Profile.Quests;
        _memory.Map(0x0D00_0000, 0x600);
        _memory.WriteUInt32(0x0D00_0000 + q.Id, 22360);
        var reader = Reader();
        Table((22360, 0x0D00_0000));
        Assert.NotNull(reader.ReadQuestCard(22360));
        _memory.WriteUInt32(0x0D00_0000 + q.Id, 0);
        _memory.Map(0x0D00_1000, 0x600);
        _memory.WriteUInt32(0x0D00_1000 + q.Id, 22360);
        Table((22360, 0x0D00_1000));
        Assert.NotNull(reader.ReadQuestCard(22360));
    }

    // Карточку спрашивают чаще паузы между чтениями таблицы — пауза всё равно кончается
    [Theory]
    [InlineData(250)]
    [InlineData(1000)]
    public void Card_asked_often_while_table_loads_comes_back(int everyMs)
    {
        var q = Profile.Quests;
        _memory.Map(0x0D00_0000, 0x600);
        _memory.WriteUInt32(0x0D00_0000 + q.Id, 22360);
        var reader = Reader();
        Table((22360, 0x0D00_0000));
        Assert.NotNull(reader.ReadQuestCard(22360));
        // Прежняя запись удалена, таблица грузится: счётчик не сходится
        _memory.WriteUInt32(0x0D00_0000 + q.Id, 0);
        _memory.WriteUInt32(Lists + q.TableCount, 2);
        Assert.Null(reader.ReadQuestCard(22360));
        // Загрузилась
        _memory.Map(0x0D00_1000, 0x600);
        _memory.WriteUInt32(0x0D00_1000 + q.Id, 22360);
        Table((22360, 0x0D00_1000));
        QuestCard? card = null;
        for (var left = 10000; left > 0 && card is null; left -= everyMs)
        {
            System.Threading.Thread.Sleep(everyMs);
            card = reader.ReadQuestCard(22360);
        }
        Assert.NotNull(card);
    }

    // Задание, которое выдаёт сервер (нет среди «всех» и в журнале), — карточка по полной таблице
    [Fact]
    public void Card_of_quest_only_in_full_table_is_found()
    {
        var q = Profile.Quests;
        const uint record = 0x0D00_0000;
        Table((6037, record));
        _memory.Map(record, 0x600);
        _memory.WriteUInt32(record + q.Id, 6037);
        _memory.WriteBytes(record + q.Name, System.Text.Encoding.Unicode.GetBytes("Награда\0"));

        Assert.Equal("Награда", Reader().ReadQuestCard(6037)?.Quest.Name);
        Assert.Null(Reader().ReadQuestCard(6038));
    }

    [Fact]
    public void Links_cap_previous_and_drop_wild_next()
    {
        var q = Profile.Quests;
        const uint good = 0x0D00_0000, award = 0x0D00_2000;
        Table((1357, good));
        _memory.Map(good, 0x600);
        _memory.WriteUInt32(good + q.Id, 1357);
        // Мусорное число предыдущих — берём не больше 20; следующее больше номера задания — нет
        _memory.WriteUInt32(good + q.PreviousCount, 1000);
        for (var i = 0u; i < 20; i++)
            _memory.WriteUInt32(good + q.Previous + i * 4, 100 + i);
        _memory.WriteUInt32(good + q.LeastPrevious, 2);
        _memory.WriteUInt32(good + q.Award, award);
        _memory.Map(award, 0x40);
        _memory.WriteUInt32(award + q.AwardNextQuest, 70000);

        var link = Assert.Single(Reader().ReadQuestLinks()!);

        Assert.Equal((1357, 0, 20, 100, 2), (link.Id, link.Next, link.Previous.Count, link.Previous[0], link.LeastPrevious));
    }

    // Из игры: «Рейс» за 20000 даёт ту же вещь, что задание о полёте, — повторная покупка. Другая вещь (обмен камней), бесплатное
    // или одноразовое — обычное звено
    [Theory]
    [InlineData(12791, 20000, 1, true)]
    [InlineData(3637, 20000, 1, false)]
    [InlineData(12791, 0, 1, false)]
    [InlineData(12791, 20000, 0, false)]
    public void Links_mark_repurchase_of_same_reward(int item, int money, byte redo, bool expected)
    {
        var q = Profile.Quests;
        const uint flight = 0x0D00_0000, again = 0x0D00_1000, awards = 0x0E00_0000;
        Table((731, flight), (7709, again));
        _memory.Map(awards, 0x3000);
        void Quest(uint at, uint id, uint award, int tid)
        {
            _memory.Map(at, 0x600);
            _memory.WriteUInt32(at + q.Id, id);
            _memory.WriteUInt32(at + q.Award, award);
            _memory.WriteUInt32(award + q.AwardChoiceCount, 1);
            _memory.WriteUInt32(award + q.AwardChoices, award + 0x800);
            _memory.WriteUInt32(award + 0x800 + q.AwardChoiceItemCount, 1);
            _memory.WriteUInt32(award + 0x800 + q.AwardChoiceItems, award + 0xC00);
            _memory.WriteUInt32(award + 0xC00, (uint)tid);
        }
        Quest(flight, 731, awards, 12791);
        Quest(again, 7709, awards + 0x1000, item);
        _memory.WriteUInt32(again + q.PreviousCount, 1);
        _memory.WriteUInt32(again + q.Previous, 731);
        _memory.WriteUInt32(again + q.NeedMoney, (uint)money);
        _memory.WriteBytes(again + q.CanRedo, [redo]);

        var links = Reader().ReadQuestLinks()!.ToDictionary(l => l.Id);

        Assert.Equal((false, expected), (links[731].Repurchase, links[7709].Repurchase));
    }

    [Fact]
    public void Table_reads_all_buckets_and_survives_ring_in_chain()
    {
        // Две корзины: в первой — два узла, во второй узел ссылается сам на себя (кольцо)
        var q = Profile.Quests;
        const uint buckets = 0x0B00_0000, a = 0x0C00_0000, b = 0x0C00_0100, ring = 0x0C00_0200;
        _memory.Map(Lists, 0x100);
        _memory.WriteUInt32(Lists, Lists);
        _memory.WriteUInt32(Lists + q.Table, buckets);
        _memory.WriteUInt32(Lists + q.Table + 4, buckets + 8);
        _memory.WriteUInt32(Lists + q.TableCount, 3);
        _memory.Map(buckets, 0x10);
        _memory.WriteUInt32(buckets, a);
        _memory.WriteUInt32(buckets + 4, ring);
        foreach (var (node, next, id, template) in new[] { (a, b, 1177u, 0x0D00_0000u), (b, 0u, 1204u, 0x0D00_1000u), (ring, ring, 3430u, 0x0D00_2000u) })
        {
            _memory.Map(node, 0x10);
            _memory.WriteUInt32(node, next);
            _memory.WriteUInt32(node + q.TableNodeId, id);
            _memory.WriteUInt32(node + q.TableNodeTemplate, template);
        }

        var table = Reader().ReadQuestTable()!;

        Assert.Equal([(1177, 0x0D00_0000u), (1204, 0x0D00_1000u), (3430, 0x0D00_2000u)], table.OrderBy(t => t.Key).Select(t => (t.Key, t.Value)));
    }
}
