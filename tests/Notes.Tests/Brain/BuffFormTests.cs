using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.Brain;
using Notes.Core.Logging;
using Notes.Core.Profiles;
using Notes.Core.Settings;
using Notes.Core.World;
using Notes.Tests.Fakes;
using Xunit;

namespace Notes.Tests.Brain;

/// <summary>Бафы и облик: выйти из тигра или лисы ради бафа «только в человеке», наложить все и вернуться.</summary>
public class BuffFormTests
{
    private const int Roar = 82, Blood = 111, Frenzy = 188, Tiger = 112, Fox = 312, Life = 307;
    private const int RoarIcon = 144, BloodIcon = 145, FrenzyIcon = 146, LifeIcon = 147, TigerIcon = 47, FoxIcon = 75;
    private const uint Me = 0x100, Wolf = 0x80000001;

    // Скилл → его значок: каст кладёт значок, превращение — переключает
    private static readonly Dictionary<int, int> Icons = new()
        { [Roar] = RoarIcon, [Blood] = BloodIcon, [Frenzy] = FrenzyIcon, [Life] = LifeIcon, [Tiger] = TigerIcon, [Fox] = FoxIcon };

    private readonly FakeWorld _world = new() { Name = "Бафер", Wid = Me, MyBuffs = [TigerIcon], Mp = 500, MaxMp = 500 };
    private readonly FakeActions _actions = new();
    private readonly List<LogEntry> _log = [];
    private readonly PartyBuffBehavior _buffs = new();
    private readonly Below _below = new();
    private readonly BotSettings _settings = new();
    private readonly BotBrain _brain;
    private bool _shifts = true;
    // Через сколько ходов после нажатия меняется значок облика
    private int _lag;
    private readonly List<(int At, int Icon)> _late = [];
    private int _now;

    private sealed class ListSink(List<LogEntry> entries) : ILogSink
    {
        public void Write(LogEntry entry) => entries.Add(entry);
    }

    // Те, кто ниже: сколько ходов им досталось
    private sealed class Below : IBehavior
    {
        public int Turns;
        public string Name => "ниже";
        public string? Status => null;
        public bool Tick(BrainContext c) { Turns++; return false; }
        public void OnOutcome(BrainContext c, ActionOutcome outcome) { }
        public void Reset() { }
    }

    public BuffFormTests()
    {
        Learn(Tiger, 3, 40);
        Learn(Roar, 1, 50);
        _settings.Buffs.Enabled = true;
        _settings.Buffs.ManaFloor = 0;
        _settings.Buffs.Rows = [Row(Roar)];
        var skills = new ClassSkills
        {
            Forms = [new FormSkills { Icon = TigerIcon, Skills = [518, Tiger] }, new FormSkills { Icon = FoxIcon, Skills = [656, Fox] }],
        };
        var runner = new ActionRunner(new GameControl(_actions, driver: new FakeDriver(_actions, _world)), NullLogger.Instance);
        var context = new BrainContext(runner, skills, new Logger { MinLevel = LogLevel.Debug }.AddSink(new ListSink(_log)).For("мозг"), new Random(1))
            { Settings = _settings, Land = FakeLand.Flat() };
        _brain = new BotBrain(context, [_buffs, _below], _below);
    }

    private static BuffRow Row(int skill) => new() { SkillId = skill, SkillName = $"скилл {skill}", Buff = Icons[skill] };

    private void Learn(int skill, int? forms, float mana)
    {
        _world.AddSkill(skill, mana: mana);
        _world.Skills[_world.Skills.Count - 1] = _world.Skills[_world.Skills.Count - 1] with { Forms = forms };
    }

    // Игра: каст тратит ману, уходит на откат 3 с; в облике скилл «только человек» молча не принимает
    private void Tick(int count = 1)
    {
        for (var i = 0; i < count; i++)
        {
            var before = _actions.Calls.Count;
            _now++;
            foreach (var (_, icon) in _late.Where(l => l.At <= _now).ToList())
                Toggle(icon);
            _late.RemoveAll(l => l.At <= _now);
            _brain.Tick(_world.Wait(0.25).Snapshot());
            foreach (var skill in _world.Skills.ToList())
                _world.SetCooldown(skill.Id, Math.Max(0, skill.CooldownLeftMs - 250));
            foreach (var call in _actions.Calls.Skip(before).Where(c => c.StartsWith("cast ") && !_actions.Refuse.Any(c.StartsWith)).ToList())
                Accept(int.Parse(call.Split(' ')[1]));
        }
    }

    private void Accept(int id)
    {
        var skill = _world.Skills.First(s => s.Id == id);
        var shift = id is Tiger or Fox;
        if (shift ? !_shifts : skill.HumanOnly && InForm)
            return;
        _world.SetCooldown(id, 3000);
        _world.Mp -= (int)(skill.ManaCost ?? 0);
        if (!shift)
            _world.MyBuffs = [.. _world.MyBuffs!, Icons[id]];
        else if (_lag == 0)
            Toggle(Icons[id]);
        else
            _late.Add((_now + _lag, Icons[id]));
    }

    private void Toggle(int icon)
        => _world.MyBuffs = _world.MyBuffs!.Contains(icon) ? [.. _world.MyBuffs.Where(b => b != icon)] : [.. _world.MyBuffs, icon];

    private bool InForm => _world.MyBuffs!.Contains(TigerIcon) || _world.MyBuffs!.Contains(FoxIcon);
    private List<int> Casts => _actions.Calls.Where(c => c.StartsWith("cast ")).Select(c => int.Parse(c.Split(' ')[1])).ToList();
    private int Logged(string text) => _log.Count(e => e.Message.Contains(text));

    private void TickUntilHuman()
    {
        for (var i = 0; i < 40 && InForm; i++)
            Tick();
        Assert.False(InForm);
    }

    [Fact]
    public void Tiger_LeavesBuffsReturns()
    {
        _world.TargetWid = Wolf;
        Tick(40);

        Assert.Equal([Tiger, Roar, Tiger], Casts);
        // Превращение — без цели, баф — на себя; в цель никого не берём
        Assert.DoesNotContain(_actions.Calls, c => c.StartsWith("select"));
        Assert.Equal([$"cast {Tiger} 0", $"cast {Roar} {Me:X}", $"cast {Tiger} 0"], _actions.Calls.Where(c => c.StartsWith("cast")));
        Assert.True(InForm);
        Assert.Equal((1, 1), (Logged("выхожу из облика"), Logged("возвращаюсь в облик")));

        Tick(200);
        Assert.Equal(3, Casts.Count);
    }

    [Fact]
    public void Fox_SameWay()
    {
        _world.MyBuffs = [FoxIcon];
        _world.Skills.Clear();
        Learn(Fox, 3, 60);
        Learn(Life, 1, 50);
        _settings.Buffs.Rows = [Row(Life)];
        Tick(40);

        Assert.Equal([Fox, Life, Fox], Casts);
        Assert.Contains(FoxIcon, _world.MyBuffs!);
    }

    [Fact]
    public void TwoBuffs_OneLeave()
    {
        Learn(Blood, 1, 50);
        _settings.Buffs.Rows.Add(Row(Blood));
        Tick(60);

        Assert.Equal([Tiger, Roar, Blood, Tiger], Casts);
    }

    // Работает в обоих (3), только в облике (2) или маска не прочитана — превращения нет
    [Theory]
    [InlineData(3)]
    [InlineData(2)]
    [InlineData(null)]
    public void NotHumanOnly_CastsWithoutLeaving(int? forms)
    {
        Learn(Frenzy, forms, 50);
        _settings.Buffs.Rows = [Row(Frenzy)];
        Tick(40);

        Assert.Equal([Frenzy], Casts);
        Assert.True(InForm);
    }

    // Персонаж человек: в облик ради бафа не превращаемся и после него тоже
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void Human_NeverShifts(int forms)
    {
        _world.MyBuffs = [];
        Learn(Frenzy, forms, 50);
        _settings.Buffs.Rows = [Row(Frenzy)];
        Tick(40);

        Assert.Equal([Frenzy], Casts);
    }

    // Бой: ждём конца, даже когда бафать в бою разрешено
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Fight_WaitsForEnd(bool inCombat)
    {
        _settings.Buffs.InCombat = inCombat;
        _world.AddMob(Wolf, "Волк", 3, targetWid: Me);
        Tick(40);
        Assert.Empty(Casts);

        _world.Npcs.Clear();
        Tick(40);
        Assert.Equal([Tiger, Roar, Tiger], Casts);
    }

    // Выход 40 + баф 50 + возврат 40
    [Theory]
    [InlineData(129, 0)]
    [InlineData(130, 3)]
    public void Mana_ForWholeTripOrNothing(int mana, int casts)
    {
        _world.Mp = mana;
        Tick(40);

        Assert.Equal(casts, Casts.Count);
        Assert.True(InForm);
    }

    // Напали, пока человек: сначала облик, баф — после боя
    [Fact]
    public void AttackedWhileHuman_ReturnsInFight()
    {
        _settings.Buffs.InCombat = true;
        TickUntilHuman();
        _world.AddMob(Wolf, "Волк", 3, targetWid: Me);
        Tick(24);
        Assert.Equal([Tiger, Tiger], Casts);
        Assert.True(InForm);

        // Вернулись — снова выходим не раньше чем через 30 с
        _world.Npcs.Clear();
        Tick(4 * 20);
        Assert.Equal(2, Casts.Count);
        Tick(4 * 20);
        Assert.Equal([Tiger, Tiger, Tiger, Roar, Tiger], Casts);
    }

    // Игра не выпускает: бафа не жмём, 20 с пауза, третий раз — 10 минут и одна строка; ход у остальных
    [Fact]
    public void LeaveRefused_PausesThenLong()
    {
        _shifts = false;
        Tick(4 * 120);

        Assert.Equal([Tiger, Tiger, Tiger], Casts);
        Assert.Equal((1, 0), (Logged("не вышел из облика 3-й раз"), Logged("возвращаюсь")));
        Assert.True(_below.Turns > 4 * 90, $"ходов ниже {_below.Turns}");
    }

    // Не пускает обратно: три попытки с паузами, строка в лог, потом раз в 10 минут; отпустило — вернулся
    [Fact]
    public void ReturnRefused_KeepsTryingRarely()
    {
        TickUntilHuman();
        _shifts = false;
        Tick(4 * 120);
        Assert.Equal([Tiger, Roar, Tiger, Tiger, Tiger], Casts);
        Assert.Equal(1, Logged("не вернулся в облик 3-й раз"));

        _shifts = true;
        Tick(4 * 600);
        Assert.Equal(6, Casts.Count);
        Assert.True(InForm);
    }

    // Порог маны проверен до выхода: выход уронил процент ниже — баф всё равно кладём
    [Fact]
    public void ManaFloor_CheckedOnlyBeforeLeaving()
    {
        _settings.Buffs.ManaFloor = 30;
        _world.Mp = 145;
        Tick(4 * 120);
        Assert.Empty(Casts);

        _world.Mp = 160;
        Tick(4 * 120);
        Assert.Equal([Tiger, Roar, Tiger], Casts);
    }

    // На второй баф и возврат маны не хватает — возвращаемся без него
    [Fact]
    public void Mana_ForReturnIsKept()
    {
        Learn(Blood, 1, 50);
        _settings.Buffs.Rows.Add(Row(Blood));
        _world.Mp = 175;
        Tick(4 * 60);

        Assert.Equal([Tiger, Roar, Tiger], Casts);
        Assert.True(InForm);
    }

    // Игра приняла, а значок опоздал на 5 с: выход — долг цел, возврат — второго нажатия нет
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LateIcon_NoSecondPress_DebtKept(bool onLeave)
    {
        if (onLeave)
            _lag = 20;
        else
            TickUntilHuman();
        while (!_world.MyBuffs!.Contains(RoarIcon))
            Tick();
        _lag = onLeave ? 0 : 20;
        Tick(4 * 60);

        Assert.Equal([Tiger, Roar, Tiger], Casts);
        Assert.True(InForm);
        Assert.Equal(0, Logged("не вернулся"));
    }

    // Баф снова нужен сразу после возврата — 30 с в облике
    [Fact]
    public void AfterReturn_StaysInFormForAWhile()
    {
        Tick(40);
        Assert.Equal(3, Casts.Count);
        _world.MyBuffs = [TigerIcon];
        Tick(4 * 15);
        Assert.Equal(3, Casts.Count);
        Assert.Contains("в облике — выйду через", _buffs.View.Note);

        Tick(4 * 30);
        Assert.Equal(6, Casts.Count);
    }

    // Умер человеком — после воскрешения в облик вернётся
    [Fact]
    public void Death_KeepsDebt()
    {
        TickUntilHuman();
        Tick();
        _world.Hp = 0;
        Tick(8);
        _world.Hp = 400;
        Tick(60);

        Assert.Equal(2, Casts.Count(id => id == Tiger));
        Assert.True(InForm);
    }

    // Ждём облик, а на нас напали: ход у боя
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void WaitingForm_FightGetsTurn(bool leaving)
    {
        _shifts = !leaving;
        while (Casts.Count(id => id == Tiger) < 1)
            Tick();
        if (!leaving)
        {
            Tick();
            _shifts = false;
        }
        _world.AddMob(Wolf, "Волк", 3, targetWid: Me);
        while (!leaving && Casts.Count(id => id == Tiger) < 2)
            Tick();
        var turns = _below.Turns;
        Tick(8);

        Assert.InRange(_below.Turns - turns, 7, 8);
    }

    // Вызов превращения не ушёл — баф в облике не жмём
    [Fact]
    public void LeaveCallFails_BuffIsNotPressed()
    {
        _actions.Refuse.Add($"cast {Tiger}");
        Tick(40);

        Assert.DoesNotContain(Roar, Casts);
    }

    // Тело занято или кончилась мана — возврат ждёт сколько нужно, попыткой не считается
    [Fact]
    public void Return_WaitsForBodyAndMana()
    {
        TickUntilHuman();
        while (!_world.MyBuffs!.Contains(RoarIcon))
            Tick();
        _world.Mp = 10;
        Tick(4 * 30);
        Assert.Equal([Tiger, Roar], Casts);
        Assert.Equal(1, Logged("вернусь позже — мало маны"));
        _world.Mp = 500;
        _world.Gather = new GatherProgress(true, 0, 5000);
        Tick(4 * 30);
        Assert.Equal([Tiger, Roar], Casts);

        _world.Gather = null;
        Tick(8);
        Assert.Equal([Tiger, Roar, Tiger], Casts);
    }

    [Fact]
    public void PlayerReturnedHimself_NoDebt()
    {
        TickUntilHuman();
        Tick();
        _world.MyBuffs = [TigerIcon, RoarIcon];
        Tick(4);
        // И вышел сам — бот не вмешивается
        _world.MyBuffs = [RoarIcon];
        Tick(40);

        Assert.Equal(1, Casts.Count(id => id == Tiger));
    }

    // Бафы выключили, пока человек, — облик всё равно вернём
    [Fact]
    public void TurnedOffWhileHuman_StillReturns()
    {
        TickUntilHuman();
        _settings.Buffs.Enabled = false;
        Tick(40);

        Assert.Equal([Tiger, Tiger], Casts);
    }

    [Fact]
    public void Stop_StaysHuman_SaysSo()
    {
        TickUntilHuman();
        _brain.Reset();
        Assert.Equal(1, Logged("стоп — остаюсь человеком"));

        _world.MyBuffs = [RoarIcon];
        Tick(40);
        Assert.Equal([Tiger], Casts);
    }

    // Значок бафа неизвестен: значок облика, вернувшегося во время каста, — не он
    [Fact]
    public void LearningIcon_IgnoresFormIcon()
    {
        _settings.Buffs.Rows[0].Buff = 0;
        TickUntilHuman();
        while (!Casts.Contains(Roar))
            Tick();
        _world.MyBuffs = [RoarIcon, TigerIcon];
        Tick(12);

        Assert.True(_buffs.TryTake(out var skill, out var buff));
        Assert.Equal((Roar, RoarIcon), (skill, buff));
    }
}
