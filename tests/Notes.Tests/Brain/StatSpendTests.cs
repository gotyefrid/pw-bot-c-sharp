using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Notes.Core.Actions;
using Notes.Core.Brain;
using Notes.Core.Brain.Develop;
using Notes.Core.GameFiles;
using Notes.Core.Logging;
using Notes.Core.Profiles;
using Notes.Core.Session;
using Notes.Core.Settings;
using Notes.Core.World;
using Notes.Tests.Fakes;
using Xunit;

namespace Notes.Tests.Brain;

// Кнопка «Вложить сейчас»
public sealed class StatSpendTests
{
    // Свои и свободные сходятся с уровнем: 44 + 5 + 19 + 7 + 5 = 80; топор 13-го — сила 20, ловкость 11
    private readonly FakeWorld _world = new() { Class = 4, Level = 13, StatPoints = 5, Stats = new HostStats(44, 5, 19, 7) };
    private readonly List<GearInfo> _gear =
        [new(1, "Топор", GearKind.Weapon, 0) { Group = 9, Level = 13, Classes = 1u << 4, Strength = 20, Agility = 11 }];
    private static readonly RewardGearData ClassGear = new() { HeavyArmor = [127], HeavyClasses = [4], ClassWeapons = new() { [4] = [9] } };
    private static readonly HostStats ByGear = new(0, 0, 1, 4);
    private readonly BotSettings _settings = new();
    private readonly List<LogEntry> _log = [];
    private readonly StatSpend _spend;
    // Одно на подключение: у кнопки и у каждого запуска бота
    private readonly StatHold _hold = new();
    private readonly List<HostStats> _sent = [];
    private AgentResult _answer = new(true, "");

    private sealed class ListSink(List<LogEntry> entries) : ILogSink
    {
        public void Write(LogEntry entry) => entries.Add(entry);
    }

    public StatSpendTests() => _spend = new StatSpend(new Logger().AddSink(new ListSink(_log)).For("окно"));

    private StatStep Step(WorldState w) => StatStep.Of(_settings.Develop, w, _ => [], () => _gear, ClassGear, "сервер");

    private void Look(double seconds = 0.5) => _spend.Look(_world.Wait(seconds).Snapshot(), Step, _hold);

    private void Settle()
    {
        Look();
        Look(3);
    }

    private Task Press(Func<string, bool>? confirm = null) => _spend.Press(confirm, (add, world) =>
    {
        _sent.Add(add);
        _hold.Sent(world, add.Strength + add.Agility + add.Vitality + add.Energy);
        return Task.FromResult(_answer);
    }, () => { });

    private void OwnPlan(params StatGoal[] goals)
    {
        (_settings.Develop.OwnPlan, _settings.Develop.StatGoals) = (true, [.. goals]);
        StatPlan.KeepStart(_settings.Develop, StatPlan.Now(_world.Snapshot(), _ => []), "сервер");
    }

    // Галочка выключена — вкладывает и её не трогает; старым снимком второй раз не нажать
    [Fact]
    public async Task ByGear_AutoOff_Invested_Once()
    {
        Settle();
        Assert.StartsWith("Сейчас вложу: сила +1, ловкость +4 — под вещи", _spend.Note.Text);

        await Press();
        Assert.Equal([ByGear], _sent);
        Assert.False(_settings.Develop.AutoStats);
        Assert.Equal(new DevelopNote("Вложено: сила +1, ловкость +4", DevelopNoteKind.Doing), _spend.Note);
        Assert.Contains(_log, e => e.Message.StartsWith("Вложено кнопкой: сила +1, ловкость +4"));
        var again = Press();
        Look(1);
        Look(3);
        await again;
        Assert.Single(_sent);
        Assert.StartsWith("Не вкладываю: прошлые очки могли уйти", _spend.Note.Text);

        (_world.StatPoints, _world.Stats) = (0, new HostStats(44, 5, 20, 11));
        Settle();
        await Press();
        Assert.Equal("Ничего не изменилось. Свободных очков нет", _spend.Note.Text);
        Look(61);
        Assert.Equal("Свободных очков нет", _spend.Note.Text);
        // Новый уровень — снова что вложить
        (_world.Level, _world.StatPoints) = (14, 5);
        Settle();
        Assert.StartsWith("Сейчас вложу: выносливость +5", _spend.Note.Text);
    }

    [Fact]
    public async Task OwnPlan_OnlyLine_RestStaysFree()
    {
        OwnPlan(new StatGoal { Level = 23, Strength = 39, Agility = 17, Vitality = 5, Energy = 5 });
        Settle();
        Assert.Equal("Сейчас вкладывать нечего: по своей раскачке для 13-го уровня всё вложено, свободные (5) ждут следующих. "
            + "На 14-м вложу: сила +2, ловкость +1", _spend.Note.Text);
        (_world.Level, _world.StatPoints) = (14, 10);
        Settle();
        await Press();
        Assert.Equal([new HostStats(0, 0, 2, 1)], _sent);
    }

    [Fact]
    public async Task Question_NumbersAndNo()
    {
        Settle();
        string? asked = null;
        await Press(q => (asked = q) is null);
        Assert.Empty(_sent);
        Assert.StartsWith("Вложить сейчас очки: 5.\n\nКуда: сила +1, ловкость +4 — под вещи", asked);
        await Press(_ => true);
        Assert.Single(_sent);
    }

    // Характеристики только что сменились: ждём после нажатия, отправляем один раз
    [Fact]
    public async Task NotSettled_WaitsAfterPress()
    {
        Look();
        var press = Press();
        Look(1);
        Assert.Contains("Жду пару секунд", _spend.Note.Text);
        await Press();
        Assert.Empty(_sent);
        Look(3);
        await press;
        Assert.Equal([ByGear], _sent);
    }

    // Пока ждали, числа стали другими — согласие было не на них; вышли из игры — не отправляем
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NotSettled_ChangedOrGone_NotSent(bool gone)
    {
        Look();
        var press = Press();
        if (gone)
            _spend.Look(null, Step, _hold);
        else
        {
            (_world.StatPoints, _world.Stats) = (0, new HostStats(44, 5, 20, 11));
            Settle();
        }
        await press;
        Assert.Empty(_sent);
    }

    // Вещь сменили, а характеристики ещё старые: не «не сходятся», а «жду»; пришли — сразу «вложу»
    [Fact]
    public void SumMismatch_FirstWaits()
    {
        _world.Stats = new HostStats(44, 5, 20, 7);
        Look();
        Assert.Contains("устоятся", _spend.Note.Text);
        Look(3);
        Assert.Contains("не сходятся", _spend.Note.Text);
        _world.Stats = new HostStats(44, 5, 19, 7);
        Look();
        Assert.StartsWith("Сейчас вложу", _spend.Note.Text);
    }

    // Нажали много раз подряд: одно вложение, пока игра думает, и после ответа тоже
    [Fact]
    public async Task ManyPresses_SentOnce()
    {
        Settle();
        var answer = new TaskCompletionSource<AgentResult>();
        Task Slow() => _spend.Press(null, (add, world) =>
        {
            _sent.Add(add);
            _hold.Sent(world, 5);
            return answer.Task;
        }, () => { });
        var first = Slow();
        for (var i = 0; i < 5; i++)
            await Slow();
        Assert.Equal("Вкладываю…", _spend.Note.Text);
        (_world.StatPoints, _world.Stats) = (0, new HostStats(44, 5, 20, 11));
        answer.SetResult(new AgentResult(true, ""));
        await first;
        Assert.Equal("Вложено: сила +1, ловкость +4", _spend.Note.Text);
        Look();
        Assert.Equal("Вложено: сила +1, ловкость +4", _spend.Note.Text);
        for (var i = 0; i < 5; i++)
            await Slow();
        Assert.Equal([ByGear], _sent);
        Assert.Equal("Ничего не изменилось. Свободных очков нет", _spend.Note.Text);
    }

    // Нельзя или нечего: причина, без вопроса и без отправки
    [Fact]
    public async Task Nothing_ReasonWithoutQuestion()
    {
        async Task Nothing(string why)
        {
            await Press(_ => throw new InvalidOperationException("вопроса быть не должно"));
            Assert.StartsWith("Ничего не изменилось", _spend.Note.Text);
            Assert.Contains(why, _spend.Note.Text);
            Assert.Empty(_sent);
        }

        _spend.Look(null, Step);
        await Nothing("когда персонаж в игре");
        Settle();
        _world.NpcDialogOpen = true;
        Look();
        await Nothing("открыт разговор с NPC");
        _world.NpcDialogOpen = false;
        _world.AddMob(7, "Волк", 3, targetWid: _world.Snapshot().Host.Wid);
        Look();
        await Nothing("идёт бой");
        // Бой кончился — причина больше не в силе
        _world.Npcs.Clear();
        Look();
        Assert.StartsWith("Сейчас вложу", _spend.Note.Text);
        OwnPlan(new StatGoal { Level = 23, Strength = 39, Agility = 17, Vitality = 5, Energy = 5 });
        Look();
        await Nothing("для 13-го уровня всё вложено, свободные (5) ждут следующих. На 14-м вложу: сила +2, ловкость +1");
    }

    // Игра не ответила, нажали ещё раз: очки могли уйти — «Ничего не изменилось» не пишем, секунды идут
    [Fact]
    public async Task PressedAgain_NoAnswer_NotNothing()
    {
        Settle();
        _answer = new AgentResult(false, "игра не ответила");
        await Press();
        Settle();
        await Press();
        Assert.Single(_sent);
        var before = _spend.Note.Text;
        Assert.StartsWith("Не вкладываю: прошлые очки могли уйти", before);
        Look(20);
        Assert.StartsWith("Не вкладываю: прошлые очки могли уйти", _spend.Note.Text);
        Assert.NotEqual(before, _spend.Note.Text);
        // И в бою: прошлые очки всё ещё могут уйти
        _world.AddMob(7, "Волк", 3, targetWid: _world.Snapshot().Host.Wid);
        Look();
        Assert.Contains("идёт бой", _spend.Note.Text);
        Assert.DoesNotContain("Ничего не изменилось", _spend.Note.Text);
    }

    // Вкладка отключилась, пока ждали ответа: очки уже отправлены
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DisconnectedWhileSending_NotNothing(bool reconnected)
    {
        Settle();
        var answer = new TaskCompletionSource<AgentResult>();
        var press = _spend.Press(null, (_, world) =>
        {
            _hold.Sent(world, 5);
            return answer.Task;
        }, () => { });
        if (reconnected)
            _spend.Look(_world.Wait(0.5).Snapshot(), Step, new StatHold());
        else
            _spend.Look(null, Step);
        answer.SetResult(new AgentResult(false, "игра не ответила"));
        await press;
        Assert.StartsWith("Очки вложить не вышло: игра не ответила", _spend.Note.Text);
        Assert.DoesNotContain("Ничего не изменилось", _spend.Note.Text);
    }

    // Отказ до отправки — точно ничего не изменилось
    [Fact]
    public async Task Refused_NothingChanged()
    {
        Settle();
        await _spend.Press(null, (_, _) => Task.FromResult(new AgentResult(false, "клиент не подключён")), () => { });
        Assert.StartsWith("Ничего не изменилось: клиент не подключён", _spend.Note.Text);
    }

    // Пока висел вопрос, бот вложил сам
    [Fact]
    public async Task ChangedWhileAsking_NotSent()
    {
        Settle();
        await Press(_ =>
        {
            (_world.StatPoints, _world.Stats) = (0, new HostStats(44, 5, 20, 11));
            Look();
            return true;
        });
        Assert.Empty(_sent);
        Assert.Contains("нажмите ещё раз", _spend.Note.Text);
    }

    // Неудача на виду вместе с тем, что кнопка вложит теперь
    [Fact]
    public async Task Failed_ShownAndLogged()
    {
        Settle();
        _answer = new AgentResult(false, "нет ответа");
        await Press();
        Settle();
        Assert.StartsWith("Очки вложить не вышло: нет ответа. Не вкладываю: прошлые очки могли уйти", _spend.Note.Text);
        Assert.Equal(DevelopNoteKind.Problem, _spend.Note.Kind);
        Assert.Contains(_log, e => e.Level == LogLevel.Warning && e.Message.Contains("нет ответа"));
    }

    // Вопрос ещё на экране — не «Вкладываю…»
    [Fact]
    public async Task Asking_NotSpendingYet()
    {
        Settle();
        await Press(_ =>
        {
            Look();
            Assert.StartsWith("Сейчас вложу", _spend.Note.Text);
            return false;
        });
    }

    [Fact]
    public void Fight_OrNpcWindow_Waits()
    {
        Settle();
        _world.NpcDialogOpen = true;
        Look();
        Assert.Contains("открыт разговор с NPC", _spend.Note.Text);
        _world.NpcDialogOpen = false;
        _world.AddMob(7, "Волк", 3, targetWid: _world.Snapshot().Host.Wid);
        Look();
        Assert.Contains("бой", _spend.Note.Text);
        _world.Npcs.Clear();
        Look();
    }

    [Fact]
    public void WhyNot()
    {
        _spend.Look(null, Step);
        Assert.Contains("когда персонаж в игре", _spend.Note.Text);
        OwnPlan();
        Settle();
        Assert.Contains("нет ни одной цели", _spend.Note.Text);
        _world.StatPoints = 0;
        Settle();
        Assert.Equal("Свободных очков нет", _spend.Note.Text);
    }

    // ---- бот работает ----

    private readonly FakeActions _actions = new();

    private IBotRunner Brain(BotMode mode)
    {
        _settings.Target.KillMobs = false;
        _settings.Pet.Enabled = false;
        _settings.Potions.MpPercent = 0;
        return BotModes.Create(mode, new ActionRunner(new GameControl(_actions), NullLogger.Instance), new ClassSkills(), _settings,
            NullLogger.Instance, random: new Random(1), quests: new QuestGuide(new GuidePoints(new Dictionary<int, List<Position>>())),
            catalog: () => new GearCatalog(_ => null, _ => [], _ => 0, All: () => _gear), rewardGear: ClassGear, statHold: _hold);
    }

    private IEnumerable<string> Stats => _actions.Calls.Where(c => c.StartsWith("stats"));

    private Task<AgentResult> Order(IBotRunner brain, HostState from)
        => brain.Part<StatOrderBehavior>()!.Order(new AddStatsAction(0, 0, 1, 4, from, _hold));

    private void Tick(IBotRunner brain, int times = 1)
    {
        for (var i = 0; i < times; i++)
            brain.Tick(_world.Wait(0.5).Snapshot());
    }

    [Theory]
    [InlineData(BotMode.FarmMobs)]
    [InlineData(BotMode.GatherResources)]
    [InlineData(BotMode.Clicker)]
    [InlineData(BotMode.LevelUp)]
    [InlineData(BotMode.Follow)]
    public void Running_EveryMode_AutoOff(BotMode mode)
    {
        var brain = Brain(mode);
        var done = Order(brain, _world.Snapshot().Host);
        Tick(brain);
        Assert.Equal(["stats 0 0 1 4"], Stats);
        Assert.False(done.IsCompleted);
        (_world.StatPoints, _world.Stats) = (0, new HostStats(44, 5, 20, 11));
        Tick(brain);
        Assert.True(done.Result.Ok);
    }

    // Нажали, когда бот уже вкладывает сам, — и наоборот: очки уходят один раз
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Running_WithAuto_Once(bool botFirst)
    {
        _settings.Develop.AutoStats = true;
        var brain = Brain(BotMode.LevelUp);
        var from = _world.Snapshot().Host;
        Tick(brain, botFirst ? 7 : 6);
        Assert.Equal(botFirst ? 1 : 0, Stats.Count());
        var done = Order(brain, from);
        Tick(brain, 3);
        Assert.Single(Stats);
        (_world.StatPoints, _world.Stats) = (0, new HostStats(44, 5, 20, 11));
        Tick(brain, 10);
        Assert.Single(Stats);
        Assert.Equal(!botFirst, done.Result.Ok);
    }

    // Кнопка при стоящем боте — свой исполнитель, как у ClientConnection.Act
    private Task PressIdle() => _spend.Press(null, (add, world) =>
    {
        var runner = new ActionRunner(new GameControl(_actions), NullLogger.Instance);
        var sent = runner.Submit(new Owner(), new AddStatsAction(add.Vitality, add.Energy, add.Strength, add.Agility, world.Host, _hold), world);
        return Task.FromResult(new AgentResult(false, sent.Outcome?.Details ?? "игра не ответила"));
    }, () => { });

    private sealed class Owner : IActionOwner
    {
        public string Name => "окно";
    }

    // Своя раскачка: вложить 3, свободных 10 — повтор сервер бы принял
    private void Lagging()
    {
        OwnPlan(new StatGoal { Level = 23, Strength = 39, Agility = 17, Vitality = 5, Energy = 5 });
        (_world.Level, _world.StatPoints) = (14, 10);
        _settings.Develop.AutoStats = true;
    }

    private const int PauseTicks = 125;

    // Вызов завис (отказ, но в очереди игры остался) или ответа нет: ни бот, ни кнопка минуту не повторяют
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Running_NoAnswer_NobodyRepeats(bool hung)
    {
        Lagging();
        if (hung)
            _actions.Refuse.Add("stats");
        var brain = Brain(BotMode.LevelUp);
        var from = _world.Snapshot().Host;
        var done = brain.Part<StatOrderBehavior>()!.Order(new AddStatsAction(0, 0, 2, 1, from, _hold));
        Tick(brain, 20);
        Assert.False(done.Result.Ok);
        var again = brain.Part<StatOrderBehavior>()!.Order(new AddStatsAction(0, 0, 2, 1, from, _hold));
        Tick(brain, 10);
        Assert.Contains("прошлые очки могли уйти", again.Result.Text);
        Assert.Equal(["stats 0 0 2 1"], Stats);
        // Пауза прошла, числа прежние — бот пробует снова
        Tick(brain, PauseTicks);
        Assert.Equal(2, Stats.Count());
    }

    // Зависший вызов всё-таки выполнился: дальше — от новых чисел, второй раз те же очки не уходят
    [Fact]
    public void Running_LateSpent_NotRepeated()
    {
        Lagging();
        _actions.Refuse.Add("stats");
        var brain = Brain(BotMode.LevelUp);
        Tick(brain, 10);
        Assert.Single(Stats);
        (_world.StatPoints, _world.Stats) = (7, new HostStats(44, 5, 21, 8));
        Tick(brain, 1);
        Assert.Null(_hold.Why(_world.Snapshot()));
        Tick(brain, PauseTicks);
        Assert.Single(Stats);
    }

    [Fact]
    public async Task Idle_Hung_ButtonWaits()
    {
        Lagging();
        _actions.Refuse.Add("stats");
        Settle();
        await PressIdle();
        Settle();
        Assert.Contains("прошлые очки могли уйти", _spend.Note.Text);
        await PressIdle();
        Assert.Single(Stats);
        Look(60);
        Assert.StartsWith("Сейчас вложу", _spend.Note.Text);
        await PressIdle();
        Assert.Equal(2, Stats.Count());
    }

    // Пауза переживает «Стоп» и «Старт»: бот → кнопка и новый запуск, кнопка → бот
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Hold_SurvivesStopAndStart(bool botFirst)
    {
        Lagging();
        _actions.Refuse.Add("stats");
        if (botFirst)
        {
            var first = Brain(BotMode.LevelUp);
            Tick(first, 10);
            first.Reset();
        }
        else
        {
            Settle();
            await PressIdle();
        }
        Assert.Single(Stats);

        Settle();
        await PressIdle();
        var next = Brain(BotMode.LevelUp);
        Tick(next, 20);
        Assert.Single(Stats);
        Tick(next, PauseTicks);
        Assert.True(Stats.Count() >= 2);
    }

    // Пока ждали ответа, вырос уровень: +5 свободных — не «не вышло»
    [Fact]
    public void LevelUpWhileWaiting_Confirmed()
    {
        var brain = Brain(BotMode.LevelUp);
        var done = Order(brain, _world.Snapshot().Host);
        Tick(brain);
        (_world.Level, _world.StatPoints) = (14, 5);
        Tick(brain);
        Assert.False(done.IsCompleted);
        _world.Stats = new HostStats(44, 5, 20, 11);
        Tick(brain);
        Assert.True(done.Result.Ok);
    }

    // Окно NPC открыто — ждёт, как бот; не дождалась — отказ с причиной, и очки потом не уходят
    [Fact]
    public void Running_NpcWindow_WaitsThenRefuses()
    {
        var brain = Brain(BotMode.Clicker);
        _world.NpcDialogOpen = true;
        var done = Order(brain, _world.Snapshot().Host);
        Tick(brain, 3);
        Assert.False(done.IsCompleted);
        brain.Part<StatOrderBehavior>()!.Cancel("не дождались");
        Assert.Equal(new AgentResult(false, "открыт разговор с NPC"), done.Result);
        _world.NpcDialogOpen = false;
        Tick(brain, 3);
        Assert.Empty(Stats);
        done = Order(brain, _world.Snapshot().Host);
        Tick(brain);
        Assert.Single(Stats);
    }

    [Fact]
    public void Running_Stopped_Answered()
    {
        var brain = Brain(BotMode.LevelUp);
        var done = Order(brain, _world.Snapshot().Host);
        brain.Reset();
        Assert.False(done.Result.Ok);
        Assert.Empty(Stats);
    }
}
