using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.Brain;
using Notes.Core.Brain.Quests;
using Notes.Core.GameFiles;
using Notes.Core.Logging;
using Notes.Core.Profiles;
using Notes.Core.Settings;
using Notes.Core.World;
using Notes.Tests.Fakes;
using Xunit;

namespace Notes.Tests.Brain;

/// <summary>
/// «Яшма» взята на прошлом уровне и висит, а перс вырос: сначала взятый вариант (камни — его уровня), потом нынешний. Каталог настоящий,
/// игра — поддельная: берёт, сдаёт, ждёт 600 с, продаёт, изготавливает и не даёт номер, пока взят один из пяти предыдущих уровней.
/// </summary>
public class PreparedTwoVariantsTests
{
    private const int VendorTid = 4445, MakerTid = 6637, GiverTid = 12970, TraderTid = 4447, FarTid = 5000;
    private static readonly PreparedQuest Jade = PreparedQuests.Embedded.For("comeback146").Single(q => q.Key == "jade");

    private readonly FakeWorld _world = new() { BagSlots = 30, Money = 3000000, Quests = [], AvailableQuests = [], NpcDialogOpen = false };
    private readonly FakeActions _actions = new() { Capabilities = Capabilities.All.Without(Capability.RemoteBuy, "тест") };
    private readonly BotSettings _settings = new();
    private readonly QuestQueue _queue = new();
    private readonly HashSet<int> _doneToday = [];
    private readonly List<string> _alerts = [];
    private string? _stopped;
    private IBotRunner? _brain;
    private int _seen;
    // Обычные задания «поговорить» в очереди вокруг «Яшмы»
    private const int Before = 1200, After = 1201;
    private bool _ordinary;
    // Строки «Яшмы» нет
    private bool _noJade;
    // Часть, которую торговец не принимает
    private int _refusedPart;

    public PreparedTwoVariantsTests()
    {
        _settings.Pet.Enabled = false;
        _settings.Potions.MpPercent = 0;
        _settings.Potions.HpPercent = 0;
        _world.AddSkill(_settings.Combat.AttackSkillId);
        Npc(VendorTid, 20);
        Npc(MakerTid, 40);
        Npc(TraderTid, 60);
        Npc(GiverTid, 80);
        Npc(FarTid, -300);
    }

    private void Npc(int tid, float x) => _world.Npcs.Add(
        new((uint)(0x5000 + tid), (uint)(0x5000 + tid), NpcKind.Npc, NpcState.Standing, 0, new Position(x, 0, 0), $"NPC {tid}", 0) { Tid = tid });

    private static int IdAt(int level) => Jade.VariantAt(level)!.IdAt(level)!.Value;
    private static QuestInfo Top(int id) => new(id, $"Безумный камень {id}", 0, QuestGoals.Parts, 0, [], []) { GiverNpc = GiverTid };
    private static QuestInfo Give(int id) => new(id + 1, $"Отдать {id}", id, QuestGoals.Collect, TraderTid, [], Jade.VariantOf(id)!.Items.Select(t => new QuestTarget(t, 1, null)).ToList());
    private static QuestInfo Reward(int id) => new(id + 2, $"Награда {id}", id, QuestGoals.Instant, GiverTid, [], []);

    private static QuestInfo Talk(int id) => new(id, $"Поговорить {id}", 0, QuestGoals.Talk, id == After ? FarTid : (uint)GiverTid, [], []) { GiverNpc = id == After ? FarTid : (uint)GiverTid };

    private static QuestCard? Card(int id)
        => id is Before or After ? new QuestCard(Talk(id)) { ByNpc = true }
            : Jade.VariantOf(id) is not null ? new QuestCard(Top(id)) { ByNpc = true, Frequency = 1, RecordsDone = false }
            : Jade.VariantOf(id - 1) is not null ? new QuestCard(Give(id - 1)) { ByNpc = true }
            : Jade.VariantOf(id - 2) is not null ? new QuestCard(Reward(id - 2)) { ByNpc = true, WaitSeconds = 600 } : null;

    private IBotRunner Brain
    {
        get
        {
            if (_brain is not null)
                return _brain;
            var vendor = new Vendor(VendorTid, "Торговец", new Position(20, 0, 0),
                Jade.Craft!.Chains.Select((c, i) => new ShopGood(2, "III", i, 72 + i, c.Tids[0], "яшма")).ToList()) { Service = 2673 };
            if (_ordinary)
                _queue.Add(Before, false, r => [r.Id], i => $"{i}");
            // Строка одна, номером любого уровня
            if (!_noJade)
                _queue.Add(Jade.Ids.First(), false, r => [r.Id], i => $"{i}");
            if (_ordinary)
                _queue.Add(After, false, r => [r.Id], i => $"{i}");
            _brain = BotModes.Create(BotMode.LevelUp,
                new ActionRunner(new GameControl(_actions, requests: new WorldRequests(), driver: new FakeDriver(_actions, _world) { Teleport = true }), NullLogger.Instance),
                new ClassSkills(), _settings, NullLogger.Instance, random: new Random(1),
                quests: new QuestGuide(new GuidePoints(new Dictionary<int, List<Position>> { [GiverTid] = [new Position(80, 0, 0)], [TraderTid] = [new Position(60, 0, 0)], [FarTid] = [new Position(-300, 0, 0)] }))
                {
                    Card = Card, Queue = _ => _queue, Prepared = [Jade], CanMake = true,
                    Makers = (_, _) => [new ServiceNpc(MakerTid, "Алхимик", new Position(40, 0, 0))],
                }, land: FakeLand.Flat(), alert: _alerts.Add, vendors: _ => [vendor]);
            _brain.StopRequested += reason => _stopped ??= reason;
            return _brain;
        }
    }

    private int Have(uint tid) => _world.Bag.Where(i => i.Tid == tid).Sum(i => i.Count);

    private void Change(uint tid, int by)
    {
        var have = Have(tid) + by;
        Assert.True(have >= 0, $"не хватает {tid}");
        _world.Bag.RemoveAll(i => i.Tid == tid);
        if (have > 0)
            _world.Bag.Add(new InventoryItem(Enumerable.Range(0, 99).First(n => _world.Bag.All(i => i.Slot != n)), tid, 0, have, null, null));
    }

    private void Stones(int level)
    {
        foreach (var tid in Jade.VariantAt(level)!.Items)
            Change(tid, 1);
    }

    private DateTimeOffset Now => new(DateTime.SpecifyKind(_world.Snapshot().Time, DateTimeKind.Utc));

    private void Take(int level, bool waiting = false)
    {
        var id = IdAt(level);
        _world.Quests = [.. _world.Quests!, Top(id), (waiting ? Reward(id) : Give(id)) with { TakenAt = Now }];
    }

    // Ответы игры «можно взять»: взят — 3, сегодня брали — 21, взят или сегодня брали один из пяти предыдущих уровней — 23
    private void Rules()
    {
        var level = _world.Level;
        bool Taken(int x) => _world.Quests!.Any(q => q.Id == x);
        // Перерос: ни один номер не даётся
        if (level > 99)
        {
            _world.AvailableQuests = [];
            foreach (var x in Jade.Ids)
                _actions.QuestCheckAnswers[x] = Taken(x) ? 3u : 8u;
            return;
        }
        var id = IdAt(level);
        bool Conflict(int x) => Enumerable.Range(1, 5).Any(n => IdAt(level - n) == x);
        _actions.QuestCheckAnswers.Clear();
        foreach (var other in Jade.Ids.Where(x => x != id))
            _actions.QuestCheckAnswers[other] = 8;
        _actions.QuestCheckAnswers[id] = Taken(id) ? 3u : _doneToday.Contains(id) ? 21u
            : Jade.Ids.Any(x => Conflict(x) && (Taken(x) || _doneToday.Contains(x))) ? 23u : 0u;
        _world.AvailableQuests = [Top(id), .. _ordinary ? new[] { Talk(Before), Talk(After) } : []];
    }

    private void Server()
    {
        for (; _seen < _actions.Calls.Count; _seen++)
        {
            var call = _actions.Calls[_seen].Split(' ');
            switch (call[0])
            {
                case "npc-hello": _world.NpcDialogOpen = true; break;
                case "npc-back": _world.NpcDialogOpen = false; break;
                case "buy":
                    foreach (var x in call.Skip(1).Select(g => g.Split('@', 'x')))
                    {
                        Change(uint.Parse(x[0]), int.Parse(x[2]));
                        _world.Money -= 530 * int.Parse(x[2]);
                    }
                    break;
                case "make":
                    var (recipe, count) = (int.Parse(call[1].Split('x')[0]), int.Parse(call[1].Split('x')[1]));
                    var chain = Jade.Craft!.Chains.First(c => c.Recipes.Contains(recipe));
                    var from = chain.Recipes.ToList().IndexOf(recipe);
                    Change(chain.Tids[from], -3 * count);
                    Change(chain.Tids[from + 1], count);
                    break;
                case "accept-task":
                    var id = int.Parse(call[1]);
                    if (id is Before or After)
                    {
                        _world.Quests = [.. _world.Quests!, Talk(id) with { TakenAt = Now }];
                        break;
                    }
                    Assert.Equal(0u, _actions.QuestCheckAnswers[id]);
                    _doneToday.Add(id);
                    _world.Quests = [.. _world.Quests!, Top(id), Give(id) with { TakenAt = Now }];
                    break;
                case "return-task":
                    var part = int.Parse(call[1]);
                    if (part is Before or After)
                    {
                        _world.Quests = _world.Quests!.Where(q => q.Id != part).ToList();
                        break;
                    }
                    if (part == _refusedPart)
                        break;
                    if (Jade.VariantOf(part - 1) is { } given)
                    {
                        foreach (var tid in given.Items)
                            Change(tid, -1);
                        _world.Quests = [.. _world.Quests!.Where(q => q.Id != part), Reward(part - 1) with { TakenAt = Now }];
                    }
                    else
                        _world.Quests = _world.Quests!.Where(q => q.Id != part && q.Id != part - 2).ToList();
                    break;
            }
        }
        Rules();
    }

    // До остановки бота или пока не выполнится условие
    private void Run(Func<bool>? until = null)
    {
        for (var i = 0; i < 8000 && _stopped is null && until?.Invoke() != true; i++)
        {
            Server();
            Brain.Tick(_world.Wait(0.5).Snapshot());
        }
        Server();
    }

    private List<string> Calls(string prefix) => _actions.Calls.Where(c => c.StartsWith(prefix)).Select(c => c.Split(' ')[0] == "buy" ? "buy" : c.Trim()).ToList();
    private int Bought => (3000000 - (int)_world.Money!) / 530;
    private bool Accepted(int level) => _actions.Calls.Any(c => c.StartsWith($"accept-task {IdAt(level)}"));
    private bool Returned(int id) => _actions.Calls.Any(c => c.StartsWith($"return-task {id}"));

    private int At(string call) => _actions.Calls.FindIndex(c => c.StartsWith(call));

    // «Яшма» между двумя обычными: камни — только когда до неё дошла очередь, 10 минут отданы третьей строке, потом награда
    [Fact]
    public void Order_StonesAfterFirstRow_WaitGivenToThird()
    {
        _world.Level = 40;
        _ordinary = true;

        Run();

        var (reward, stones) = (At($"return-task {IdAt(40) + 2}"), At($"return-task {IdAt(40) + 1}"));
        Assert.InRange(At("buy"), At($"return-task {Before}"), stones);
        Assert.InRange(At($"return-task {After}"), stones, reward);
        Assert.Empty(_queue.State.Rows);
        Assert.Single(Calls("buy"));
    }

    // Денег нет: причина у строки, ход у следующей; появились — оживает сама
    [Fact]
    public void NoMoney_NextRowGoes_ThenComesAlive()
    {
        _world.Level = 40;
        _ordinary = true;
        _world.Money = 100;
        string? note = null;

        Run(() =>
        {
            note ??= _queue.Notes.Values.FirstOrDefault(n => n.Contains("монет"));
            return _actions.Calls.Any(c => c.StartsWith($"accept-task {After}"));
        });
        Assert.Empty(Calls("buy"));
        Assert.Equal("нужно 2 650 монет, есть 100", note);
        _world.Money = 3000000;
        Run();

        Assert.True(Returned(IdAt(40) + 2));
    }

    // Квеста нет в очереди — ни покупки, ни взятия
    [Fact]
    public void NotInQueue_NothingBoughtOrTaken()
    {
        _world.Level = 40;
        (_ordinary, _noJade) = (true, true);

        Run();

        Assert.True(Returned(After));
        Assert.Empty(Calls("buy"));
        Assert.False(Accepted(40));
    }

    // Соседние уровни вместе нельзя: доделывает старый своими камнями, потом берёт и делает новый
    [Theory]
    [InlineData(79, 81, 45, 135)]
    [InlineData(40, 41, 5, 15)]
    public void OldTaken_ThenNew(int old, int level, int oldStones, int newStones)
    {
        _world.Level = level;
        Take(old);

        Run(() => Returned(IdAt(old) + 1));
        Assert.Equal(oldStones, Bought);
        Run();

        Assert.True(Returned(IdAt(old) + 2));
        Assert.True(Accepted(level));
        Assert.True(Returned(IdAt(level) + 2));
        Assert.Equal(oldStones + newStones, Bought);
        Assert.Equal(2, Calls("buy").Count);
        Assert.Empty(_world.Bag);
    }

    // Уровни дальше пяти — игра даёт оба: камни на оба одним походом, готовые камни старого в крафт для нового не идут
    [Theory]
    [InlineData(false, 45 + 135)]
    [InlineData(true, 135)]
    public void BothAllowed_OneTrip_OldStonesKept(bool oldStonesReady, int bought)
    {
        _world.Level = 81;
        Take(75);
        if (oldStonesReady)
            Stones(75);

        Run();

        Assert.True(Returned(IdAt(75) + 2));
        Assert.True(Returned(IdAt(81) + 2));
        Assert.Single(Calls("buy"));
        Assert.Equal(bought, Bought);
        Assert.Empty(_world.Bag);
    }

    // На оба денег нет — сначала старому
    [Fact]
    public void BothAllowed_MoneyForOldOnly()
    {
        _world.Level = 81;
        _world.Money = 45 * 530;
        Take(75);

        Run();

        Assert.True(Returned(IdAt(75) + 2));
        Assert.False(Accepted(81));
        Assert.Equal(0, _world.Money);
        Assert.Contains("нужно 71 550 монет, есть 0", _stopped);
    }

    // Старый ждёт награду: камней ему не покупаем; новый — только когда игра его даст
    [Fact]
    public void OldWaitsReward_NewAfterIt()
    {
        _world.Level = 81;
        Take(79, waiting: true);

        Run(() => Returned(IdAt(79) + 2));
        Assert.Empty(Calls("buy"));
        Run();

        Assert.True(Returned(IdAt(81) + 2));
        Assert.Equal(135, Bought);
    }

    // Старый не принимают — застрял, новый (игра его даёт) бот всё равно делает
    [Fact]
    public void OldRefused_NewDone()
    {
        _world.Level = 81;
        Take(75);
        Stones(75);
        _refusedPart = IdAt(75) + 1;

        Run(() => Returned(IdAt(81) + 2));

        Assert.Null(_stopped);
        Assert.True(Returned(IdAt(81) + 2));
        // Камни старого остались ему
        Assert.All(Jade.VariantAt(75)!.Items, t => Assert.Equal(1, Have(t)));
    }

    // Старый не принимают, а новый из-за него игра не даёт — встаёт с причиной, ничего не покупает
    [Fact]
    public void OldRefused_NewConflicts_Stops()
    {
        _world.Level = 81;
        Take(79);
        Stones(79);
        _refusedPart = IdAt(79) + 1;

        Run();

        Assert.Empty(Calls("buy"));
        Assert.False(Accepted(81));
        Assert.Contains("несовместимо", _stopped);
    }

    // Вырос на ходу, старый взят: в строке появляется второе звено, строка та же
    [Fact]
    public void LevelUpWhileTaken_SameRowDoesBoth()
    {
        _world.Level = 40;
        Take(40);
        Run(() => Returned(IdAt(40) + 1));
        var edits = _queue.State.Edits;
        _world.Level = 41;
        Run();

        Assert.True(Returned(IdAt(40) + 2));
        Assert.True(Returned(IdAt(41) + 2));
        // Сделана одна строка, и бот её сам не правил
        Assert.Equal((1, edits), (_queue.DoneCount, _queue.State.Edits));
    }

    // Взят на 98 или 99 ур., стал 100: старый доделывает, дальше уровня нет — строка закрыта, и бот не ждёт
    [Theory]
    [InlineData(98)]
    [InlineData(99)]
    public void Outgrown_FinishesTaken_ThenRowCloses(int old)
    {
        _world.Level = 100;
        Take(old);

        Run();

        Assert.True(Returned(IdAt(old) + 2));
        Assert.Equal(135, Bought);
        Assert.Empty(_queue.State.Rows);
        Assert.Contains("сделано строк 1", _stopped);
    }

    // Уровень поднялся, пока старый ждёт награду: дальше пяти уровней — делает и новый
    [Fact]
    public void LevelUpWhileWaiting_DoesNewToo()
    {
        _world.Level = 75;
        Take(75, waiting: true);
        for (var i = 0; i < 4; i++)
        {
            Server();
            Brain.Tick(_world.Wait(0.5).Snapshot());
        }
        _world.Level = 81;
        Run();

        Assert.True(Returned(IdAt(75) + 2));
        Assert.True(Returned(IdAt(81) + 2));
        Assert.Equal(135, Bought);
    }

    // Старый взяли сегодня же — новый игра даст только завтра: стоп с причиной, без покупок
    [Fact]
    public void OldTakenToday_NewTomorrow()
    {
        _world.Level = 81;
        Take(79, waiting: true);
        _doneToday.Add(IdAt(79));

        Run();

        Assert.Empty(Calls("buy"));
        Assert.Contains("сегодня уже сделано", _stopped);
        Assert.Empty(_queue.State.Rows);
    }

    // Перезаход: журнал на время пустой, а игра отвечает «несовместимо» (старый взят) — строку не закрываем
    [Fact]
    public void Relog_EmptyJournal_KeepsRow()
    {
        _world.Level = 81;
        Take(79, waiting: true);
        _queue.Add(1179, false, r => [r.Id], i => $"{i}");
        var journal = _world.Quests!;
        _actions.QuestCheckAnswers[IdAt(81)] = 23;
        for (var i = 0; i < 4; i++)
            Brain.Tick(_world.Wait(0.5).Snapshot());
        _world.Quests = [];
        for (var i = 0; i < 20; i++)
            Brain.Tick(_world.Wait(0.5).Snapshot());

        Assert.Contains(_queue.State.Rows, r => Jade.VariantOf(r.Id) is not null);
        _world.Quests = journal;
        for (var i = 0; i < 8; i++)
            Brain.Tick(_world.Wait(0.5).Snapshot());
        Assert.Contains(_queue.State.Rows, r => Jade.VariantOf(r.Id) is not null);
    }
}
