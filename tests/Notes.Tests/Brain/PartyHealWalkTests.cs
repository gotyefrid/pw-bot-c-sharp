using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.Brain;
using Notes.Core.Brain.Follow;
using Notes.Core.GameFiles;
using Notes.Core.Logging;
using Notes.Core.Profiles;
using Notes.Core.Settings;
using Notes.Core.Travel;
using Notes.Core.World;
using Notes.Tests.Fakes;
using Xunit;

namespace Notes.Tests.Brain;

/// <summary>
/// Лекарь посреди чужого похода (задания ведут перса к своей цели): по земле — остановить, лечить или воскресить, поход — дальше к той же
/// цели; прежняя цель возвращается. Посреди разговора с NPC — не уходить.
/// </summary>
public class PartyHealWalkTests
{
    private const int Heal = 115, Prayer = 18;
    private const string ToGoal = "drive (100,0; 0,0; h 0,0) — цели", ToMaster = "drive (60,0; 0,0; h 0,0) дальность 3 — Мастер";

    private readonly FakeWorld _world = new() { Name = "Жрец", Wid = 0x100, Hp = 500, MaxHp = 500, OpenWaypoints = [7] };
    private readonly FakeActions _actions = new();
    private readonly List<LogEntry> _log = [];
    private readonly LeaderBoard _leaders = new();
    private readonly Walker _walker = new();
    private readonly List<HealDefault> _rows = [new HealDefault { Skill = Heal, Below = 50 }];
    private BotBrain _brain;

    private sealed class ListSink(List<LogEntry> entries) : ILogSink
    {
        public void Write(LogEntry entry) => entries.Add(entry);
    }

    // Как задания: ведут перса к цели, пока ход у них
    private sealed class Walker : IBehavior
    {
        public Position Goal = new(100, 0, 0);
        public string Name => "ходок";
        public string? Status => null;
        public bool Tick(BrainContext c) => DriveWalk.To(c, Goal, new DriveOptions { What = "цели" });
        public void OnOutcome(BrainContext c, ActionOutcome outcome) { }
        public void Reset() { }
    }

    public PartyHealWalkTests()
    {
        _world.AddSkill(Heal);
        _world.AddSkill(Prayer);
        _brain = Brain(_walker);
    }

    // Лекарь и под ним — тот, кому нужен ход
    private BotBrain Brain(IBehavior main)
    {
        var masters = new List<TeleportMaster> { new(4000, "Мастер", new Position(60, 0, 0), [new TeleportPoint(2, 7, "У цели", new Position(1980, 0, 0), 200)]) };
        var runner = new ActionRunner(new GameControl(_actions, driver: new FakeDriver(_actions, _world)), NullLogger.Instance);
        var context = new BrainContext(runner, new ClassSkills { Heal = _rows, Revive = [Prayer] },
            new Logger { MinLevel = LogLevel.Debug }.AddSink(new ListSink(_log)).For("мозг"), new Random(1))
            { Settings = new BotSettings(), Land = FakeLand.Flat(), Masters = _ => masters };
        return new BotBrain(context, [new PartyHealBehavior(_leaders, _ => true), main], main);
    }

    private void Mate(int hp, float x) => _world.Party = new PartyInfo(_world.Wid,
        [new PartyMember(_world.Wid, "", 10, 0, 0, 0, 0, null), new PartyMember(0x200, "Бета", 10, hp, 1000, 100, 100, new Position(x, 0, 0))]);

    private static PartyMember Member(uint wid, string nick, int hp, float x) => new(wid, nick, 10, hp, 1000, 100, 100, new Position(x, 0, 0));

    // Разговор с NPC, как у «Следовать» и телепорта: подход водителем
    private sealed class Dealer(int npc) : IBehavior
    {
        private readonly NpcDeal _deal = NpcDeal.Task(npc, 1, true, "взять");
        public DealStep Last;
        public string? Failed => _deal.Failed;
        public string Name => "разговор";
        public string? Status => null;
        public bool Tick(BrainContext c)
        {
            if (Last == DealStep.Going)
                Last = _deal.Tick(c);
            return true;
        }
        public void OnOutcome(BrainContext c, ActionOutcome outcome) { }
        public void Reset() { }
    }

    private int Casts(int skill) => _actions.Calls.Count(c => c.StartsWith($"cast {skill} "));

    private void Tick(int count = 1)
    {
        for (var i = 0; i < count; i++)
        {
            var before = _actions.Calls.Count;
            _brain.Tick(_world.Wait(0.25).Snapshot());
            // Цель клиент ставит сразу
            foreach (var call in _actions.Calls.Skip(before))
                if (call.StartsWith("select ") && !_actions.Refuse.Any(call.StartsWith))
                    _world.TargetWid = Convert.ToUInt32(call.Split(' ')[1], 16);
                else if (call == "unselect")
                    _world.TargetWid = 0;
        }
    }

    private IEnumerable<string> Drives => _actions.Calls.Where(c => c.StartsWith("drive") && !c.EndsWith("стоять"));

    // Перс идёт: на прошлом снимке был в другом месте
    private void Walk(float x)
    {
        _world.Position = new Position(x, 0, 0);
        Tick();
    }

    [Fact]
    public void Walking_WoundedNear_StopsStandsHeals_ThenSameGoal()
    {
        Mate(1000, 10);
        Tick();
        Walk(1);
        Assert.Equal([ToGoal], Drives);

        Mate(300, 10);
        Walk(2);
        // Встал и взял участника в цель — но кастовать рано: «стоять» ещё не дошло до сервера
        Assert.EndsWith("стоять", _actions.Calls[_actions.Calls.Count - 2]);
        Assert.Equal("select 200", _actions.Calls.Last());
        Tick();
        Assert.DoesNotContain(_actions.Calls, c => c.StartsWith("cast"));
        Tick(3);
        Assert.Equal($"cast {Heal} 200", _actions.Calls.Last());

        // Каст идёт — с места не сходим; вылечил — тот же поход дальше
        Tick(4);
        Assert.Equal($"cast {Heal} 200", _actions.Calls.Last());
        _world.SetCooldown(Heal, 3000);
        Mate(1000, 10);
        Tick(3);
        Assert.Equal([ToGoal, ToGoal], Drives);
        Assert.Equal(0u, _world.TargetWid);
    }

    [Fact]
    public void Walking_DeadFar_GoesToBodyOnFoot_Revives_ThenSameGoal()
    {
        Mate(1000, 60);
        Tick();

        Mate(0, 60);
        Tick();
        Assert.StartsWith("drive (60,0; 0,0; h 0,0) — трупу Бета", _actions.Calls.Last());
        Assert.Equal("Жрец", _leaders.Reviver("Бета", _world.Time));

        Walk(50);
        Tick(4);
        Assert.Equal($"cast {Prayer} 200", _actions.Calls.Last());

        _world.SetCooldown(Prayer, 3000);
        Mate(200, 60);
        Tick();
        _world.SetCooldown(Heal, 3000);
        Tick(3);
        Assert.Equal(ToGoal, Drives.Last());
    }

    // В воздухе — так же: зависнуть, вылечить, лететь дальше
    [Fact]
    public void Flying_HoversHeals_ThenFliesOn()
    {
        _world.Flying = true;
        Mate(1000, 10);
        Tick();
        var trip = Drives.Single();
        Assert.Contains("воздух", trip);

        Mate(300, 10);
        Tick(5);
        Assert.Equal($"cast {Heal} 200", _actions.Calls.Last());
        Assert.Single(Drives);

        _world.SetCooldown(Heal, 3000);
        Mate(1000, 10);
        Tick(3);
        Assert.Equal([trip, trip], Drives);
        Assert.DoesNotContain("fly-toggle", _actions.Calls);
    }

    // Бой шёл с мобом: каст — только когда в цели участник, потом в цели снова моб
    [Fact]
    public void MobInTarget_MateSelectedForCast_MobIsBack()
    {
        var mob = _world.AddMob(0x80000001, "Волк", 5);
        _world.TargetWid = mob.Wid;
        Mate(300, 10);
        Tick(2);
        Assert.Equal(["select 200", $"cast {Heal} 200"], _actions.Calls);

        _world.SetCooldown(Heal, 3000);
        Mate(1000, 10);
        Tick(2);
        Assert.Equal($"select {mob.Wid:X}", _actions.Calls[2]);
        Assert.Equal(mob.Wid, _world.TargetWid);
    }

    // Себя цель не требует, а чужой каст (бой бьёт моба) не срываем сменой цели
    [Fact]
    public void Self_NoSelect_OwnFightCast_TargetIsKept()
    {
        _world.Hp = 100;
        Tick();
        Assert.Equal([$"cast {Heal} 100"], _actions.Calls);

        _world.SetCooldown(Heal, 3000);
        _world.Hp = 500;
        Tick();
        _world.SetCooldown(Heal, 0);
        _world.Casting = true;
        Mate(300, 10);
        Tick(3);
        Assert.DoesNotContain("select 200", _actions.Calls);
    }

    // Раненый уходит с той же скоростью: 10 с — и ход снова у заданий, 20 с за ним не ходим
    [Fact]
    public void WoundedKeepsAway_ChaseIsLimited()
    {
        Mate(300, 30);
        Tick();
        Assert.Contains("— Бета", Drives.Last());

        for (var i = 1; i <= 44; i++)
        {
            Mate(300, 30 + i);
            Walk(i);
        }
        Assert.Contains(_log, e => e.Message.StartsWith("Не догнал Бета за 10 с"));
        Assert.Equal(ToGoal, Drives.Last());

        Tick(60);
        Assert.Equal(ToGoal, Drives.Last());
    }

    // Посреди разговора с NPC к раненому не уходим (пришлось бы здороваться заново), с места — лечим
    [Fact]
    public void Talking_DoesNotLeave_ButHealsOnSpot()
    {
        _world.NpcDialogOpen = true;
        Mate(300, 30);
        Tick(2);
        Assert.DoesNotContain(_actions.Calls, c => c.Contains("Бета"));

        Mate(300, 10);
        Tick(3);
        Assert.Contains($"cast {Heal} 200", _actions.Calls);
    }

    // Задания шли к мастеру телепортации: подход к раненому телепорт не бросает — после него снова к мастеру, решение прежнее
    [Fact]
    public void WalkingToTeleportMaster_RideIsKept()
    {
        _walker.Goal = new Position(2000, 0, 0);
        Mate(1000, 30);
        Tick(2);
        Assert.Equal(ToMaster, Drives.Last());

        Mate(300, 30);
        Tick();
        Assert.Contains("— Бета", Drives.Last());
        Mate(1000, 30);
        Tick(2);

        Assert.Equal(ToMaster, Drives.Last());
        Assert.Single(_log, e => e.Message.StartsWith("Путь к цели"));
        Assert.DoesNotContain(_log, e => e.Message.StartsWith("Телепорт: "));
    }

    // Каст проходит, а погибший не встаёт (без бота, не принимает): два раза за смерть с паузой, между ними и потом ход у заданий.
    // Встал — лечим сразу; погиб снова — снова воскрешаем
    [Fact]
    public void ReviveNotAccepted_TwoTriesPerDeath()
    {
        void Minutes(int count)
        {
            for (var i = 0; i < count * 240; i++)
            {
                var before = Casts(Prayer);
                Tick();
                _world.SetCooldown(Prayer, Casts(Prayer) > before ? 1000 : 0);
            }
        }

        Mate(0, 10);
        Minutes(5);
        Assert.Equal(2, Casts(Prayer));
        Assert.Equal(ToGoal, Drives.Last());
        Assert.Null(_leaders.Reviver("Бета", _world.Time));

        Mate(100, 10);
        Tick(6);
        Assert.Equal(1, Casts(Heal));
        _world.SetCooldown(Heal, 3000);
        Tick();
        Mate(0, 10);
        Minutes(1);
        Assert.Equal(4, Casts(Prayer));
    }

    // Клиент отказал в вызове (каст или цель) — пауза на участника, а не попытка каждый ход
    [Theory]
    [InlineData("cast")]
    [InlineData("select")]
    public void CallRefused_MateIsPaused_TurnIsFree(string call)
    {
        _actions.Refuse.Add($"{call} ");
        Mate(300, 10);
        Tick(8);
        Assert.Single(_actions.Calls, c => c.StartsWith(call));
        Assert.Contains(_log, e => e.Message.StartsWith("Бета: игра не приняла"));
        Assert.Equal(ToGoal, Drives.Last());

        Tick(60);
        Assert.Single(_actions.Calls, c => c.StartsWith(call));
        Tick(30);
        Assert.Equal(2, _actions.Calls.Count(c => c.StartsWith(call)));
    }

    // Не прошёл один скилл — другой по тому же участнику сразу не пробуем: дело в участнике
    [Fact]
    public void CastTimesOut_OtherSkillWaitsToo()
    {
        _world.AddSkill(Heal + 1);
        _rows.Add(new HealDefault { Skill = Heal + 1, Below = 50 });
        _brain = Brain(_walker);
        Mate(300, 10);
        Tick(80);
        Assert.Equal((1, 0), (Casts(Heal), Casts(Heal + 1)));
        Assert.Equal(ToGoal, Drives.Last());
    }

    // Уходят двое, и самый раненый меняется каждые 5 с: предел 10 с — на всех вместе
    [Fact]
    public void TwoWoundedKeepAway_ChaseIsLimitedForBoth()
    {
        var chasing = 0;
        for (var i = 0; i < 240; i++)
        {
            var beta = i / 20 % 2 == 0;
            _world.Party = new PartyInfo(_world.Wid, [Member(_world.Wid, "", 500, i),
                Member(0x200, "Бета", beta ? 300 : 350, i + 30), Member(0x300, "Гамма", beta ? 350 : 300, i + 30)]);
            Walk(i);
            if (Drives.Last() != ToGoal)
                chasing++;
        }
        // Минута: 10 с за ними, 20 с по заданию, и ещё раз
        Assert.InRange(chasing, 60, 90);
        Assert.Contains(_log, e => e.Message.StartsWith("Не догнал Бета"));
        Assert.Contains(_log, e => e.Message.StartsWith("Не догнал Гамма"));
    }

    // Вылечил одного — перезарядка пошла, но каст ещё идёт: второго — когда кончится, и с места до тех пор не сходим
    [Fact]
    public void SecondHealWaitsForEndOfFirstCast()
    {
        _world.AddSkill(Heal + 1);
        _rows.Add(new HealDefault { Skill = Heal + 1, Below = 50 });
        _brain = Brain(_walker);
        Mate(300, 10);
        Tick(8);
        Assert.Equal(1, Casts(Heal));

        _world.CastingSkillId = Heal;
        _world.SetCooldown(Heal, 30000);
        var calls = _actions.Calls.Count;
        Tick(8);
        Assert.Equal(0, Casts(Heal + 1));
        Assert.DoesNotContain(_actions.Calls.Skip(calls), c => c.StartsWith("drive"));

        _world.CastingSkillId = 0;
        Tick(8);
        Assert.Equal(1, Casts(Heal + 1));
    }

    private void AddNpc(float x) => _world.Npcs.Add(new NpcInfo(0x80103F91, 0x80103F91, NpcKind.Npc, NpcState.Standing, 0, new Position(x, 0, 0), "Старейшина", 0) { Tid = 2206 });

    // Снижались к NPC задания и по дороге лечили: поход прерван, а не «не довёл» — снова к NPC, а не откладывать его на 5 мин
    [Fact]
    public void FlyingDownToQuestNpc_HealsAndGoesOnToNpc()
    {
        _world.Flying = true;
        _world.Quests = [new QuestInfo(1204, "Дело", 0, QuestGoals.Kill, 2206, [new QuestTarget(1000, 10, 10)], [])];
        _world.AvailableQuests = [];
        AddNpc(30);
        _brain = Brain(new QuestBehavior(new QuestGuide(new GuidePoints(new Dictionary<int, List<Position>>()))));
        _world.Position = new Position(20, 12, 0);
        Mate(1000, 30);
        Tick(2);
        var trip = Drives.Single();
        Assert.Contains("Старейшина", trip);

        _world.Position = new Position(28, 12, 0);
        Mate(300, 30);
        Tick(6);
        Assert.Equal(1, Casts(Heal));
        _world.SetCooldown(Heal, 3000);
        Mate(1000, 30);
        Tick(80);
        Assert.Equal([trip, trip], Drives);
        Assert.DoesNotContain(_log, e => e.Message.Contains("делаю другие"));
    }

    // То же в разговоре «Следовать» и телепорта: прерванный подлёт — не «не долететь»
    [Fact]
    public void FlyingToDealNpc_HealsAndGoesOnToNpc()
    {
        _world.Flying = true;
        _actions.Refuse.Add("talk ");
        AddNpc(12);
        var dealer = new Dealer(2206);
        _brain = Brain(dealer);
        Mate(1000, 10);
        Tick(2);
        Assert.Single(Drives);

        Mate(300, 10);
        Tick(6);
        Assert.Equal(1, Casts(Heal));
        _world.SetCooldown(Heal, 3000);
        Mate(1000, 10);
        Tick(4);
        Assert.Null(dealer.Failed);
        Assert.Equal(2, Drives.Count());
    }
}
