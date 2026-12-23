using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.Brain;
using Notes.Core.Logging;
using Notes.Core.Profiles;
using Notes.Core.Settings;
using Notes.Core.Travel;
using Notes.Core.World;
using Notes.Tests.Fakes;
using Xunit;

namespace Notes.Tests.Brain;

/// <summary>
/// Бафы в работе: посреди чужого похода — остановиться, бафнуть, поход дальше к той же цели; ждать значок; паузы после неудач; узнать
/// значок одним кастом; не лезть в чужие дела.
/// </summary>
public class PartyBuffBehaviorTests
{
    private const int Aura = 10, Icon = 65;
    private const uint Me = 0x100, Beta = 0x200;
    private const string ToGoal = "drive (100,0; 0,0; h 0,0) — цели";

    private readonly FakeWorld _world = new() { Name = "Бафер", Wid = Me, MyBuffs = [] };
    private readonly FakeActions _actions = new();
    private readonly List<LogEntry> _log = [];
    private readonly Walker _walker = new();
    private readonly Above _above = new();
    private readonly PartyBuffBehavior _buffs = new();
    private readonly BotSettings _settings = new();
    private readonly BotBrain _brain;

    // Что делает игра после каста: по умолчанию баф ложится на цель (в цели — кто выделен)
    private Action<uint> _lands;

    private sealed class ListSink(List<LogEntry> entries) : ILogSink
    {
        public void Write(LogEntry entry) => entries.Add(entry);
    }

    // Как задания: ведут перса к цели, пока ход у них
    private sealed class Walker : IBehavior
    {
        public Func<BrainContext, bool>? Do;
        public string Name => "ходок";
        public string? Status => null;
        public bool Tick(BrainContext c) => Do?.Invoke(c) ?? DriveWalk.To(c, new Position(100, 0, 0), new DriveOptions { What = "цели" });
        public void OnOutcome(BrainContext c, ActionOutcome outcome) { }
        public void Reset() { }
    }

    // Дело важнее бафов
    private sealed class Above : IBehavior
    {
        public bool Takes;
        public string Name => "лечение пати";
        public string? Status => null;
        public bool Tick(BrainContext c) => Takes;
        public void OnOutcome(BrainContext c, ActionOutcome outcome) { }
        public void Reset() { }
    }

    public PartyBuffBehaviorTests()
    {
        _world.AddSkill(Aura);
        _lands = wid =>
        {
            if (wid == Me)
                _world.MyBuffs = [.. _world.MyBuffs!, Icon];
            else if (_world.TargetWid == wid)
                Seen(wid, Icon);
        };
        _settings.Buffs.Enabled = true;
        _settings.Buffs.Rows = [new BuffRow { SkillId = Aura, SkillName = "Аура", Buff = Icon, Where = BuffWhere.Each }];
        var runner = new ActionRunner(new GameControl(_actions, driver: new FakeDriver(_actions, _world)), NullLogger.Instance);
        var context = new BrainContext(runner, new ClassSkills(), new Logger { MinLevel = LogLevel.Debug }.AddSink(new ListSink(_log)).For("мозг"), new Random(1))
            { Settings = _settings, Land = FakeLand.Flat() };
        _brain = new BotBrain(context, [_above, _buffs, _walker], _walker);
    }

    private BuffRow Row => _settings.Buffs.Rows[0];

    private void Mate(params int[] buffs)
    {
        _world.Party = new PartyInfo(Me, [new PartyMember(Me, "", 10, 0, 0, 0, 0, null), new PartyMember(Beta, "Бета", 10, 100, 100, 0, 0, null)]);
        _world.Players.Clear();
        _world.Players.Add(new PlayerInfo(Beta, Beta, "Бета", new Position(10, 0, 0)) { Buffs = buffs });
    }

    private void Seen(uint wid, int buff)
    {
        var i = _world.Players.FindIndex(p => p.Wid == wid);
        _world.Players[i] = _world.Players[i] with { Buffs = [.. _world.Players[i].Buffs!, buff] };
    }

    private void Tick(int count = 1)
    {
        for (var i = 0; i < count; i++)
        {
            var before = _actions.Calls.Count;
            // Перезарядка — один снимок: дальше скилл снова готов
            _brain.Tick(_world.Wait(0.25).Snapshot());
            _world.SetCooldown(Aura, 0);
            foreach (var call in _actions.Calls.Skip(before).ToList())
                if (_actions.Refuse.Any(call.StartsWith) || !_selects && call.StartsWith("select"))
                    continue;
                else if (call.StartsWith("select "))
                    _world.TargetWid = Convert.ToUInt32(call.Split(' ')[1], 16);
                else if (call == "unselect")
                    _world.TargetWid = 0;
                else if (call.StartsWith("cast ") && _accepts)
                {
                    _world.SetCooldown(Aura, 3000);
                    _lands(Convert.ToUInt32(call.Split(' ')[2], 16));
                }
        }
    }

    private bool _accepts = true, _selects = true;

    private int Casts => _actions.Calls.Count(c => c.StartsWith("cast"));
    private IEnumerable<string> Drives => _actions.Calls.Where(c => c.StartsWith("drive") && !c.EndsWith("стоять"));
    private int Logged(string text) => _log.Count(e => e.Message.Contains(text));

    [Fact]
    public void Off_NothingChanges()
    {
        _settings.Buffs.Enabled = false;
        Mate(7);
        Tick(20);
        Assert.Equal([ToGoal], _actions.Calls);
        Assert.Equal("Выключено", _buffs.View.Note);
        Assert.Equal(0, Logged("Бафы"));
    }

    // Идёт поход: нужда продержалась секунду — встал, себе, потом участнику (взяв в цель), цель вернул, поход дальше к той же цели
    [Fact]
    public void Walking_StopsBuffsAll_ThenSameGoal()
    {
        Mate(7);
        Tick(3);
        Assert.Equal([ToGoal], _actions.Calls);

        Tick(20);
        Assert.Equal([$"cast {Aura} {Me:X}", "select 200", $"cast {Aura} {Beta:X}", "unselect"],
            _actions.Calls.Where(c => !c.StartsWith("drive")));
        // Пока скилл на откате (между кастом себе и участнику) — идём
        Assert.Equal([ToGoal, ToGoal, ToGoal], Drives);
        Assert.Equal("Все бафы на месте", _buffs.View.Note);
        Assert.Equal(2, Logged("Бафы: остановил путь ради «Аура»"));
        Assert.Equal(1, Logged("Бафы: «Аура» → Бета — нет у: Бета (рядом 1)"));

        // Всё на месте — ни каста, ни остановки
        var calls = _actions.Calls.Count;
        Tick(240);
        Assert.Equal(calls, _actions.Calls.Count);
    }

    // По области — один каст со своим WID, цель не трогаем
    [Fact]
    public void Party_OneCast_NoSelect()
    {
        Row.Where = BuffWhere.Party;
        Mate(7);
        _lands = _ =>
        {
            _world.MyBuffs = [Icon];
            Seen(Beta, Icon);
        };
        Tick(20);
        Assert.Equal([$"cast {Aura} {Me:X}"], _actions.Calls.Where(c => !c.StartsWith("drive")));
    }

    // Не достал: одна строка в лог и 20 с паузы; третий раз подряд — 10 минут
    [Fact]
    public void NotReached_PausesThenLong()
    {
        Row.Where = BuffWhere.Party;
        Mate(7);
        _lands = _ => _world.MyBuffs = [Icon];
        Tick(4 * 15);
        Assert.Equal(1, Casts);
        Assert.Equal(1, Logged("не достал: Бета, 20 с не пробую"));
        Assert.Contains("не достаёт: Бета — снова через", _buffs.View.Note);

        Tick(4 * 60);
        Assert.Equal(3, Casts);
        Assert.Equal(1, Logged("не достал: Бета, 3-й раз подряд — 10 мин не пробую"));
        Tick(4 * 300);
        Assert.Equal(3, Casts);

        // Баф появился (дал другой) и кончился — неудачи забыты
        Seen(Beta, Icon);
        Tick(2);
        Mate(7);
        Tick(8);
        Assert.Equal(4, Casts);
    }

    // Игра каст не приняла (ни перезарядки, ни значка) или отказала в вызове — пауза, поход идёт дальше
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CastRefused_Pauses_WalkGoesOn(bool callFails)
    {
        _accepts = false;
        if (callFails)
            _actions.Refuse.Add("cast");
        Tick(4 * 14);
        Assert.Equal(1, Casts);
        Assert.Equal(1, Logged("Бафы: «Аура» — не прошло"));
        Assert.Contains("не прошло — снова через", _buffs.View.Note);
        Assert.Equal([ToGoal, ToGoal], Drives);
    }

    // Каст по участнику не прошёл — 20 с по нему и другим бафом не пробуем
    [Fact]
    public void MateRefused_OtherBuffWaitsToo()
    {
        _world.AddSkill(11);
        _settings.Buffs.Rows.Add(new BuffRow { SkillId = 11, SkillName = "Опека", Buff = 31, Where = BuffWhere.Each });
        _world.MyBuffs = [Icon, 31];
        _accepts = false;
        Mate(7);
        Tick(4 * 20);
        Assert.Equal([$"cast {Aura} {Beta:X}"], _actions.Calls.Where(c => c.StartsWith("cast")));
        Tick(4 * 6);
        Assert.Equal(2, Casts);
    }

    // Пустой список значков, а участник не выделяется (игра молчит или отказывает) — 5 с, и ход снова у заданий
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CannotSelectToCheck_GivesUp(bool callFails)
    {
        _selects = false;
        if (callFails)
            _actions.Refuse.Add("select");
        _world.MyBuffs = [Icon];
        Mate();
        var turns = 0;
        _walker.Do = _ =>
        {
            turns++;
            return false;
        };
        Tick(4 * 120);
        Assert.True(turns > 4 * 80, $"ходов у заданий {turns} из {4 * 120}");
        Assert.DoesNotContain("Смотрю бафы", _buffs.View.Note);
    }

    // Игра молча не приняла каст, а на нас напали: ход у боя через ~2 с, а не через 8
    [Fact]
    public void CastNotStarted_FightGetsTurnSoon()
    {
        _accepts = false;
        var turns = 0;
        _walker.Do = _ =>
        {
            turns++;
            return false;
        };
        while (Casts == 0)
            Tick();
        _world.AddMob(0x80000001, "Волк", 3, targetWid: Me);
        turns = 0;
        Tick(9);
        Assert.InRange(turns, 1, 3);
        Assert.Equal(1, Logged("Бафы: «Аура» — не прошло, 20 с не пробую"));
    }

    // Каст идёт долго (в игре виден только кастуемый скилл) — не обрываем; значок есть, а скилл ещё кастуется — следующий баф ждёт
    [Fact]
    public void LongCast_IsNotDropped_NextWaitsForItsEnd()
    {
        _walker.Do = _ => false;
        _world.AddSkill(11);
        _settings.Buffs.Rows.Add(new BuffRow { SkillId = 11, SkillName = "Опека", Buff = 31 });
        _accepts = false;
        while (Casts == 0)
            Tick();
        _world.CastingSkillId = Aura;
        Tick(4 * 4);
        Assert.Equal((1, 0), (Casts, Logged("не прошло")));

        _world.SetCooldown(Aura, 5000);
        _world.MyBuffs = [Icon];
        Tick(4 * 5);
        Assert.Equal(1, Casts);
        _world.CastingSkillId = 0;
        Tick(4);
        Assert.Equal($"cast 11 {Me:X}", _actions.Calls.Last());
        Assert.Equal(0, Logged("не прошло"));
    }

    // Номер скилла остался от сорванного каста — ждём не дольше самого долгого каста, а не вечно
    [Fact]
    public void StuckCastingSkill_DoesNotHoldBuffsForever()
    {
        _walker.Do = _ => false;
        _world.CastingSkillId = 115;
        Tick(4 * 15);
        Assert.Equal((0, "Жду: кастую"), (Casts, _buffs.View.Note));
        Tick(4 * 10);
        Assert.Equal(1, Casts);
    }

    // Других баферов не ждём: шестой в пати бафает, как только секунду видит, что значка нет
    [Theory]
    [InlineData(BuffWhere.Party)]
    [InlineData(BuffWhere.Each)]
    public void SixthInParty_BuffsAtOnce(BuffWhere where)
    {
        Row.Where = where;
        uint[] before = [0x51, 0x52, 0x53, 0x54, 0x55];
        _world.Party = new PartyInfo(before[0], [.. before.Append(Me).Select(w => new PartyMember(w, "П" + w, 10, 100, 100, 0, 0, null))]);
        _world.Players.AddRange(before.Select(w => new PlayerInfo(w, w, "П" + w, new Position(5, 0, 0)) { Buffs = [Icon] }));
        _world.MyBuffs = [Icon];
        _walker.Do = _ => false;
        Tick(8);
        Assert.Equal(0, Casts);

        _world.MyBuffs = [];
        Tick(6);
        Assert.Equal([$"cast {Aura} {Me:X}"], _actions.Calls.Where(c => c.StartsWith("cast")));
    }

    // Участник не выделяется (или толкают) — не держать ход вечно
    [Fact]
    public void CannotSelect_GivesUp()
    {
        _world.MyBuffs = [Icon];
        _actions.Refuse.Add("select");
        Mate(7);
        Tick(4 * 15);
        Assert.Equal(0, Casts);
        Assert.Equal(1, Logged("не пробую"));
        Assert.Equal(ToGoal, Drives.Last());
        Assert.False(_actions.Calls.Last().EndsWith("стоять"));
    }

    [Fact]
    public void UnknownIcon_LearnedByOneCast()
    {
        Row.Buff = 0;
        _world.MyBuffs = [7];
        Tick(20);
        Assert.Equal(1, Casts);
        Assert.True(_buffs.TryTake(out var skill, out var buff));
        Assert.Equal((Aura, Icon), (skill, buff));
        Assert.False(_buffs.TryTake(out _, out _));
        Assert.Equal("Все бафы на месте", _buffs.View.Note);
    }

    // Ни одного нового значка или два сразу — не угадываем и больше не кастуем
    [Theory]
    [InlineData]
    [InlineData(34, 44)]
    public void UnknownIcon_NotOne_AsksToChoose(params int[] icons)
    {
        Row.Buff = 0;
        _lands = _ => _world.MyBuffs = [.. icons];
        Tick(4 * 120);
        Assert.Equal(1, Casts);
        Assert.False(_buffs.TryTake(out _, out _));
        Assert.Equal("«Аура»: значок не определился — выбери в окне", _buffs.View.Note);
        Assert.Equal(1, Logged("значок не определился"));
    }

    // Участник вернулся в видимость с пустым списком: взять в цель и посмотреть; баф у него есть — каста и остановки нет
    [Fact]
    public void EmptyIcons_CheckedBySelect_NoCast()
    {
        var mob = _world.AddMob(0x80000001, "Волк", 50);
        _world.TargetWid = mob.Wid;
        _world.MyBuffs = [Icon];
        Mate();
        Tick(2);
        Assert.Equal(Beta, _world.TargetWid);
        Seen(Beta, Icon);
        Tick(4);
        Assert.Equal(mob.Wid, _world.TargetWid);
        Assert.Equal(0, Casts);
        Assert.Single(Drives);

        // Ушёл и вернулся пустым, а бафов и правда нет — проверили и бафнули
        _world.Players.Clear();
        Tick();
        Mate();
        Tick(20);
        Assert.Equal($"cast {Aura} {Beta:X}", _actions.Calls.Last(c => c.StartsWith("cast")));
        Assert.Equal(1, Casts);
        Assert.Equal(mob.Wid, _world.TargetWid);
    }

    [Fact]
    public void Busy_Waits_ThenCasts()
    {
        _walker.Do = _ => false;
        _world.NpcDialogOpen = true;
        Tick(12);
        Assert.Equal((0, "Жду: разговор с NPC"), (Casts, _buffs.View.Note));
        Assert.Equal(1, Logged("Бафы: жду — Жду: разговор с NPC"));
        _world.NpcDialogOpen = false;
        _world.Casting = true;
        Tick(4);
        Assert.Equal((0, "Жду: кастую"), (Casts, _buffs.View.Note));
        _world.Casting = false;
        _world.Sitting = true;
        Tick(4);
        Assert.Equal((0, "Жду: медитирую"), (Casts, _buffs.View.Note));
        _world.Sitting = false;
        _world.Gather = new GatherProgress(true, 0, 5000);
        Tick(4);
        Assert.Equal((0, "Жду: копаю"), (Casts, _buffs.View.Note));
        _world.Gather = null;
        Tick(4);
        Assert.Equal(1, Casts);
    }

    // Лечение важнее: ход у него — ждём и говорим кого
    [Fact]
    public void HigherBehaviorTakesTurn_NoteSaysWho()
    {
        _above.Takes = true;
        Tick(8);
        Assert.Equal((0, "Жду: лечение пати"), (Casts, _buffs.View.Note));
        _above.Takes = false;
        Tick(12);
        Assert.Equal(1, Casts);
    }

    [Fact]
    public void Attacked_WaitsForEnd_UnlessAllowed()
    {
        _walker.Do = _ => false;
        _world.AddMob(0x80000001, "Волк", 3, targetWid: Me);
        Tick(12);
        Assert.Equal((0, "Бой — бафну после"), (Casts, _buffs.View.Note));
        _settings.Buffs.InCombat = true;
        Tick(4);
        Assert.Equal(1, Casts);
    }

    // Умер и встал — бафов нет, накладывает заново
    [Fact]
    public void RevivedWithoutBuffs_CastsAgain()
    {
        _walker.Do = _ => false;
        Tick(12);
        Assert.Equal(1, Casts);
        _world.Hp = 0;
        _world.MyBuffs = [];
        Tick();
        Assert.Equal("Персонаж мёртв", _buffs.View.Note);
        _world.Hp = 100;
        Tick(12);
        Assert.Equal(2, Casts);
    }
}
