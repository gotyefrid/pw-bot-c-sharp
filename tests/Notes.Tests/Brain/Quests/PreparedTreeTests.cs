using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.Brain;
using Notes.Core.Brain.Quests;
using Notes.Core.GameFiles;
using Notes.Core.Logging;
using Notes.Core.Memory;
using Notes.Core.Profiles;
using Notes.Core.Settings;
using Notes.Core.World;
using Notes.Tests.Fakes;
using Xunit;

namespace Notes.Tests.Brain.Quests;

/// <summary>
/// Подготовленные квесты и последний рубеж на настоящем дереве заданий клиента 1.4.6: карточки читает настоящий читатель из записей
/// в памяти, а не тест, — так запрет видит родителя подзадания тем же путём, что в игре.
/// </summary>
public class PreparedTreeTests
{
    // Все варианты каталога и их подзадания — из файла заданий клиента 1.4.6 (глубже одного уровня у них нет; номера не всегда подряд)
    private const string Tree = "7320:7521,7522 7321:7523,7524 7322:7525,7526 7323:7527,7528 7324:7325,7326 7327:7328,7329 7330:7331,7332 7333:7334,7335 "
        + "7336:7337,7338 7339:7340,7341 7342:7343,7344 7345:7346,7347 7348:7349,7350 7351:7352,7353 7354:7355,7356 7357:7358,7359 "
        + "7360:7361,7362 7363:7364,7365 7366:7367,7368 7369:7370,7371 7372:7373,7374 7375:7376,7377 7378:7379,7380 7381:7382,7383 "
        + "7384:7385,7529 7386:7387,7388 7389:7390,7391 7392:7393,7394 7395:7396,7397 7398:7399,7400 7401:7402,7403 7404:7405,7406 "
        + "7407:7408,7409 7410:7411,7412 7413:7414,7415 7416:7417,7418 7419:7420,7421 7422:7423,7424 7425:7426,7427 7428:7429,7430 "
        + "7431:7432,7433 7434:7435,7436 7437:7438,7439 7440:7441,7442 7443:7444,7445 7446:7447,7448 7449:7450,7451 7452:7453,7454 "
        + "7455:7456,7457 7458:7459,7460 7461:7462,7463 7464:7465,7466 7467:7468,7469 7470:7471,7472 7473:7474,7475 7476:7477,7478 "
        + "7479:7480,7481 7482:7483,7484 7485:7486,7487 7488:7489,7490 7491:7492,7493 7494:7495,7496 7497:7498,7499 7500:7501,7502 "
        + "7503:7504,7505 7506:7507,7508 7509:7510,7511 7512:7513,7514 7515:7516,7517 7518:7519,7520";
    // Чужие по соседству: верхнее и его подзадания
    private const string Foreign = "7300:7316,7317 7301:7318,7319";

    private const int Quest = 7345, HandIn = 7346, Reward = 7347;
    private const uint Giver = 12970, Trader = 4461;

    private static readonly ProfileData Profile = new ProfileCatalog().Load("comeback146").Data;
    private const uint BasePointer = 0x009B_3EEC, Lists = 0x0A00_0000, Buckets = 0x0B00_0000, Nodes = 0x0C00_0000, Records = 0x2000_0000;
    private const uint BasePtr = 0x1000_0000, Game = 0x1001_0000, Host = 0x1002_0000, Book = 0x1005_0000;
    private readonly MemoryImage _memory = new();
    private readonly Dictionary<int, uint> _at = [];
    private readonly WorldReader _reader;

    public PreparedTreeTests()
    {
        // Перс с пустым журналом
        _memory.WriteUInt32(BasePointer, BasePtr);
        _memory.WriteUInt32(BasePtr + Profile.Base.Game, Game);
        _memory.Map(Host, 0x2000);
        _memory.WriteUInt32(Game + Profile.Host.Struct, Host);
        _memory.WriteUInt32(Host + Profile.Host.Quests, Book);
        _memory.Map(Book, 0x20);
        foreach (var (top, parts) in Parse(Tree).Concat(Parse(Foreign)))
        {
            Record(top, 0);
            foreach (var part in parts)
                Record(part, _at[top]);
        }
        // Полная таблица игры: у каждой записи своя корзина
        var q = Profile.Quests;
        _memory.Map(Lists, 0x100);
        _memory.WriteUInt32(Lists, Lists);
        _memory.WriteUInt32(Lists + q.Table, Buckets);
        _memory.WriteUInt32(Lists + q.Table + 4, Buckets + (uint)_at.Count * 4);
        _memory.WriteUInt32(Lists + q.TableCount, (uint)_at.Count);
        _memory.Map(Buckets, _at.Count * 4);
        foreach (var (id, i) in _at.Keys.Select((id, i) => (id, i)))
        {
            var node = Nodes + (uint)i * 0x10;
            _memory.Map(node, 0x10);
            _memory.WriteUInt32(Buckets + (uint)i * 4, node);
            _memory.WriteUInt32(node + q.TableNodeId, (uint)id);
            _memory.WriteUInt32(node + q.TableNodeTemplate, _at[id]);
        }
        _reader = new WorldReader(_memory, new GameRoots(_memory, BasePointer, Profile, questLists: Lists), Profile);
    }

    private static IEnumerable<(int Top, int[] Parts)> Parse(string tree)
        => tree.Split(' ').Select(t => t.Split(':')).Select(t => (int.Parse(t[0]), t[1].Split(',').Select(int.Parse).ToArray()));

    private void Record(int id, uint parent)
    {
        var at = _at[id] = Records + (uint)_at.Count * 0x1000;
        _memory.Map(at, 0x600);
        _memory.WriteUInt32(at + Profile.Quests.Id, (uint)id);
        _memory.WriteUInt32(at + Profile.Quests.Parent, parent);
    }

    private void Set(int id, uint offset, uint value) => _memory.WriteUInt32(_at[id] + offset, value);

    [Fact]
    public void Tree_CoversWholeCatalog()
        => Assert.Equal(PreparedQuests.Embedded.For("comeback146").SelectMany(q => q.Ids).OrderBy(i => i), Parse(Tree).Select(t => t.Top).OrderBy(i => i));

    [Fact]
    public void EveryPartOfEveryVariant_PassesGate()
    {
        var gate = QuestGate.Edition(true, "comeback146");

        Assert.All(Parse(Tree), t => Assert.All(t.Parts.Prepend(t.Top), id => Assert.Null(gate.Refusal(id, _reader.ReadQuestCard))));
        Assert.Equal(210, Parse(Tree).Sum(t => 1 + t.Parts.Length));
    }

    [Fact]
    public void ForeignQuestsAndParts_Refused()
    {
        var gate = QuestGate.Edition(true, "comeback146");

        Assert.All(Parse(Foreign).SelectMany(t => t.Parts.Prepend(t.Top)),
            id => Assert.Equal($"задание {id} не из списка подготовленных квестов", gate.Refusal(id, _reader.ReadQuestCard)));
    }

    // Проба 23.12: 7345 взято, камни в сумке, а сдать 7346 рубеж не дал. Весь остаток квеста — мозгом, через рубеж и настоящие карточки
    [Fact]
    public void TakenQuest_HandsInBothParts()
    {
        var q = Profile.Quests;
        Set(Quest, q.GiverNpc, Giver);
        Set(HandIn, q.Goal, QuestGoals.Collect);
        Set(HandIn, q.AwardNpc, Trader);
        // Просит 5 камней 2 ур., они в сумке
        uint[] stones = [5293, 5300, 5307, 5314, 5321];
        const uint items = 0x3000_0000;
        _memory.Map(items, 0x200);
        for (var i = 0u; i < stones.Length; i++)
        {
            _memory.WriteUInt32(items + i * q.ItemSize, stones[i]);
            _memory.WriteUInt32(items + i * q.ItemSize + q.ItemNeed, 1);
        }
        Set(HandIn, q.ItemCount, (uint)stones.Length);
        Set(HandIn, q.Items, items);
        Set(Reward, q.Goal, QuestGoals.Instant);
        Set(Reward, q.AwardNpc, Giver);
        Set(Reward, q.WaitTime, 600);
        // Обе части сдают NPC
        foreach (var part in new[] { HandIn, Reward })
            _memory.WriteBytes(_at[part] + q.FinishType, [1]);
        QuestInfo Journal(int id) => _reader.ReadQuestCard(id)!.Quest;

        var world = new FakeWorld { Level = 41, BagSlots = 30, Money = 10000, AvailableQuests = [], Quests = [Journal(Quest), Journal(HandIn)] };
        world.Bag.AddRange(stones.Select((tid, i) => new InventoryItem(i, tid, 0, 1, null, null)));
        var settings = new BotSettings();
        settings.Pet.Enabled = false;
        settings.Potions.MpPercent = 0;
        world.AddSkill(settings.Combat.AttackSkillId);
        foreach (var tid in new[] { Giver, Trader })
            world.Npcs.Add(new NpcInfo(0x5000 + tid, 0x5000 + tid, NpcKind.Npc, NpcState.Standing, 0, new Position(3, 0, 0), $"NPC {tid}", 0) { Tid = (int)tid });
        var gate = QuestGate.Edition(true, "comeback146");
        var actions = new FakeActions { Gate = gate, Cards = _reader.ReadQuestCard };
        var queue = new QuestQueue();
        queue.Add(Quest, false, r => [r.Id], id => $"{id}");
        var brain = BotModes.Create(BotMode.LevelUp,
            new ActionRunner(new GameControl(actions, requests: new WorldRequests(), driver: new FakeDriver(actions, world)), NullLogger.Instance),
            new ClassSkills(), settings, NullLogger.Instance, random: new Random(1),
            quests: new QuestGuide(GuidePoints.Empty)
            {
                Card = _reader.ReadQuestCard, Queue = queue, Gate = gate, Prepared = PreparedQuests.Embedded.For("comeback146"),
            }, land: FakeLand.Flat());
        string? stopped = null;
        brain.StopRequested += reason => stopped ??= reason;
        void Until(string call, int ticks = 40)
        {
            for (var i = 0; i < ticks && !actions.Calls.Contains(call); i++)
                brain.Tick(world.Wait(0.5).Snapshot());
            Assert.True(actions.Calls.Contains(call), $"нет «{call}»: {brain.Status}; {string.Join(", ", actions.Calls)}");
        }

        Until($"return-task {HandIn}");
        world.Quests = [Journal(Quest), Journal(Reward) with { TakenAt = world.Time }];
        // 600 с ожидания: не сдаёт раньше и не останавливается как «делать нечего»
        for (var i = 0; i < 297; i++)
            brain.Tick(world.Wait(2).Snapshot());
        Assert.DoesNotContain($"return-task {Reward}", actions.Calls);
        Assert.Null(stopped);
        Until($"return-task {Reward}");
    }
}
