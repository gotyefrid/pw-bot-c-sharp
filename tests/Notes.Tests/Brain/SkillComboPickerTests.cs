using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Brain;
using Notes.Core.Settings;
using Notes.Core.World;
using Notes.Tests.Fakes;
using Xunit;

namespace Notes.Tests.Brain;

/// <summary>Выбор строки связки скиллов: сверху вниз первая подходящая, «ждать», повторы, условия.</summary>
public class SkillComboPickerTests
{
    private readonly FakeWorld _world = new();
    private readonly SkillComboPicker _picker = new();
    private readonly NpcInfo _mob;

    public SkillComboPickerTests()
    {
        _mob = _world.AddMob(0x80000001, "Волк", 5, hp: 100);
        _world.Replace(_mob, m => m with { MaxHp = 200 }); // 50 %
        _world.TargetWid = _mob.Wid;
    }

    private static ComboRow Row(int skill, params ComboCondition[] conditions)
        => new() { SkillId = skill, SkillName = $"с{skill}", Conditions = conditions.ToList() };

    private static ComboCondition Num(ComboCheck check, bool below, int value) => new() { Check = check, Below = below, Value = value };

    private static ComboCondition Skill(ComboCheck check, int skill) => new() { Check = check, SkillId = skill };

    private void Cool(int skill, int ms)
    {
        var i = _world.Skills.FindIndex(s => s.Id == skill);
        _world.Skills[i] = _world.Skills[i] with { CooldownLeftMs = ms };
    }

    private ComboChoice Pick(IReadOnlyList<ComboRow> rows, double fightSeconds = 0)
    {
        var w = _world.Snapshot();
        return _picker.Pick(rows, w, w.Npcs.Single(n => n.Wid == _mob.Wid), TimeSpan.FromSeconds(fightSeconds), w.Time);
    }

    private int? Picked(IReadOnlyList<ComboRow> rows, double fightSeconds = 0) => Pick(rows, fightSeconds).Row?.SkillId;

    private void Press(IReadOnlyList<ComboRow> rows)
    {
        var choice = Pick(rows);
        Assert.NotNull(choice.Row);
        _picker.Pressed(choice, _world.Snapshot().Time);
    }

    [Fact]
    public void TopReadyRowWins()
    {
        _world.AddSkill(1);
        _world.AddSkill(2);
        ComboRow[] rows = [Row(1), Row(2)];

        Assert.Equal(1, Picked(rows));
        Cool(1, 2000);
        Assert.Equal(2, Picked(rows));
    }

    [Fact]
    public void DisabledAndUnlearnedRowsAreSkipped()
    {
        _world.AddSkill(2);
        _world.AddSkill(3);
        var off = Row(2);
        off.Enabled = false;

        var choice = Pick([Row(1), off, Row(3)]);

        Assert.Equal(3, choice.Row?.SkillId);
        Assert.Equal(2, choice.Index);
        Assert.Contains(choice.Skipped, s => s.Contains("не изучен"));
    }

    [Fact]
    public void WaitRowStopsSearchWhileCooling()
    {
        _world.AddSkill(1, cooldownLeftMs: 1500);
        _world.AddSkill(2);
        var first = Row(1);
        first.WaitReady = true;

        var choice = Pick([first, Row(2)]);

        Assert.Null(choice.Row);
        Assert.Contains("жду «с1»", choice.Waiting);
    }

    [Fact]
    public void WaitRowWithFailedConditionIsSkipped()
    {
        // «Ждать» — только когда условия выполнены: HP моба 50 %, а строка — для добивания
        _world.AddSkill(1, cooldownLeftMs: 1500);
        _world.AddSkill(2);
        var finisher = Row(1, Num(ComboCheck.MobHp, below: true, 30));
        finisher.WaitReady = true;

        Assert.Equal(2, Picked([finisher, Row(2)]));
    }

    private static ComboRow Wait(int skill, params ComboCondition[] conditions)
    {
        var row = Row(skill, conditions);
        row.WaitReady = true;
        return row;
    }

    [Fact]
    public void WaitRowsGoInTurn()
    {
        // «Ждать» на всех строках — строго по очереди 1 → 2 → 3 → 1, и ждём следующую, даже если готова другая
        _world.AddSkill(1);
        _world.AddSkill(2);
        _world.AddSkill(3);
        ComboRow[] rows = [Wait(1), Wait(2), Wait(3)];

        Assert.Equal(1, Picked(rows));
        Press(rows);
        Cool(1, 3000);
        Assert.Equal(2, Picked(rows));
        Press(rows);
        Cool(2, 3000);
        Assert.Equal(3, Picked(rows));
        Press(rows);
        Cool(3, 3000);

        // Все на перезарядке; первым освободился второй — но очередь у первого, ждём его
        Cool(2, 0);
        var choice = Pick(rows);
        Assert.Null(choice.Row);
        Assert.Contains("жду «с1»", choice.Waiting);
        Cool(1, 0);
        Assert.Equal(1, Picked(rows));
    }

    [Fact]
    public void QueueSkipsRowWithFailedCondition()
    {
        // У следующей по очереди не выполнено условие — очередь у следующей за ней
        _world.AddSkill(1);
        _world.AddSkill(2);
        _world.AddSkill(3);
        ComboRow[] rows = [Wait(1), Wait(2, Num(ComboCheck.MobHp, below: true, 30)), Wait(3)];

        Press(rows);
        Assert.Equal(3, Picked(rows));
    }

    [Fact]
    public void QueueStartsFromTopEachFight()
    {
        _world.AddSkill(1);
        _world.AddSkill(2);
        ComboRow[] rows = [Wait(1), Wait(2)];

        Press(rows);
        Assert.Equal(2, Picked(rows));
        _picker.NewFight();
        Assert.Equal(1, Picked(rows));
    }

    [Fact]
    public void RowsWithoutWaitKeepPriority()
    {
        // Без «ждать» — как раньше: верхняя готовая, хоть её только что жали
        _world.AddSkill(1);
        _world.AddSkill(2);
        ComboRow[] rows = [Row(1), Row(2)];

        Press(rows);
        Assert.Equal(1, Picked(rows));
    }

    [Fact]
    public void NumberConditions()
    {
        _world.AddSkill(1);
        _world.Hp = 100; // 20 %
        _world.Mp = 400; // 80 %

        Assert.Equal(1, Picked([Row(1, Num(ComboCheck.MobHp, below: true, 60))]));
        Assert.Null(Picked([Row(1, Num(ComboCheck.MobHp, below: false, 60))]));
        Assert.Equal(1, Picked([Row(1, Num(ComboCheck.MyHp, below: true, 30))]));
        Assert.Equal(1, Picked([Row(1, Num(ComboCheck.MyMp, below: false, 50))]));
        Assert.Equal(1, Picked([Row(1, Num(ComboCheck.Distance, below: true, 6))]));
        Assert.Null(Picked([Row(1, Num(ComboCheck.Distance, below: true, 4))]));
        Assert.Null(Picked([Row(1, Num(ComboCheck.FightSeconds, below: false, 10))], fightSeconds: 5));
        Assert.Equal(1, Picked([Row(1, Num(ComboCheck.FightSeconds, below: false, 10))], fightSeconds: 11));
    }

    private static ComboCondition Eq(ComboCheck check, int value) => new() { Check = check, Compare = ComboCompare.Equal, Value = value };

    [Fact]
    public void EqualForWholeNumber()
    {
        // Моб в 5 м, бой идёт 10 с
        _world.AddSkill(1);

        Assert.Equal(1, Picked([Row(1, Eq(ComboCheck.Distance, 5))]));
        Assert.Null(Picked([Row(1, Eq(ComboCheck.Distance, 4))]));
        Assert.Null(Picked([Row(1, Eq(ComboCheck.Distance, 6))]));
        Assert.Equal(1, Picked([Row(1, Eq(ComboCheck.FightSeconds, 10))], fightSeconds: 10));
        Assert.Equal("до моба = 5 м", Eq(ComboCheck.Distance, 5).Text);
    }

    [Fact]
    public void EqualForFractionComparesWholePart()
    {
        // HP моба 61 из 200 — 30,5 %: «= 30» да, «= 31» нет (не округляем); в логе — целая часть
        _world.AddSkill(1);
        _world.Replace(_mob, m => m with { Hp = 61 });

        Assert.Equal(1, Picked([Row(1, Eq(ComboCheck.MobHp, 30))]));
        var choice = Pick([Row(1, Eq(ComboCheck.MobHp, 31))]);
        Assert.Null(choice.Row);
        Assert.Contains(choice.Skipped, s => s.Contains("«HP моба = 31%» (сейчас 30)"));
        Assert.Equal(1, Picked([Row(1, Eq(ComboCheck.FightSeconds, 7))], fightSeconds: 7.9));
    }

    [Fact]
    public void PetDistanceToTarget()
    {
        // Моб в 5 м по X, пет в 2 м — между ними 3 м
        _world.AddSkill(1);
        _world.SetPet(0);

        Assert.Equal(1, Picked([Row(1, Num(ComboCheck.PetDistance, below: true, 4))]));
        Assert.Null(Picked([Row(1, Num(ComboCheck.PetDistance, below: true, 2))]));
        Assert.Equal(1, Picked([Row(1, Num(ComboCheck.PetDistance, below: false, 2))]));
    }

    [Fact]
    public void PetDistanceCountsHeight()
    {
        // Пет над мобом на 10 м: по плоскости рядом, на деле — нет
        _world.AddSkill(1);
        _world.SetPet(0);
        var pet = _world.Npcs.Single(n => n.Wid == FakeWorld.PetWid);
        _world.Replace(pet, p => p with { Position = new Position(5, 10, 0) });

        Assert.Null(Picked([Row(1, Num(ComboCheck.PetDistance, below: true, 5))]));
    }

    [Fact]
    public void NoPetMeansPetDistanceNotMet()
    {
        _world.AddSkill(1);
        _world.SetPet(0, summoned: false);

        var choice = Pick([Row(1, Num(ComboCheck.PetDistance, below: false, 0))]);

        Assert.Null(choice.Row);
        Assert.Contains(choice.Skipped, s => s.Contains("пета нет"));
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(2, true)]
    public void PetAttackersCountsMobsOnPet(int onPet, bool met)
    {
        // «бьют пета > 1»: считаются все мобы на пете, а не только наша цель (она пета не бьёт)
        _world.AddSkill(1);
        _world.SetPet(0);
        for (var i = 0; i < onPet; i++)
            _world.AddMob(0x80000010 + (uint)i, "Волк", 8, targetWid: FakeWorld.PetWid);

        var choice = Pick([Row(1, Num(ComboCheck.PetAttackers, below: false, 1))]);

        Assert.Equal(met ? 1 : (int?)null, choice.Row?.SkillId);
        if (!met)
            Assert.Contains(choice.Skipped, s => s.Contains($"«бьют пета > 1» (сейчас {onPet})"));
    }

    [Fact]
    public void PetAttackersEqualAndBelow()
    {
        _world.AddSkill(1);
        _world.SetPet(0);
        _world.AddMob(0x80000010, "Волк", 8, targetWid: FakeWorld.PetWid);

        Assert.Equal(1, Picked([Row(1, Eq(ComboCheck.PetAttackers, 1))]));
        Assert.Null(Picked([Row(1, Eq(ComboCheck.PetAttackers, 2))]));
        Assert.Equal(1, Picked([Row(1, Num(ComboCheck.PetAttackers, below: true, 2))]));
    }

    [Fact]
    public void PetAttackersSkipsMobsOnUsReturningAndDead()
    {
        // Бьёт перса, убегает домой, мёртвый — не в счёт; на пете на деле один
        _world.AddSkill(1);
        _world.SetPet(0);
        _world.AddMob(0x80000010, "Волк", 8, targetWid: FakeWorld.PetWid);
        _world.AddMob(0x80000011, "Волк", 8, targetWid: FakeWorld.HostWid);
        var running = _world.AddMob(0x80000012, "Волк", 8, targetWid: FakeWorld.PetWid);
        _world.Replace(running, m => m with { Returning = true });
        _world.AddMob(0x80000013, "Волк", 8, targetWid: FakeWorld.PetWid, state: NpcState.Dead);

        Assert.Equal(1, Picked([Row(1, Eq(ComboCheck.PetAttackers, 1))]));
    }

    [Fact]
    public void NoPetMeansPetAttackersNotMet()
    {
        // Даже «бьют пета < 1» без пета — не выполнено: считать некого
        _world.AddSkill(1);
        _world.SetPet(0, summoned: false);

        var choice = Pick([Row(1, Num(ComboCheck.PetAttackers, below: true, 1))]);

        Assert.Null(choice.Row);
        Assert.Contains(choice.Skipped, s => s.Contains("«бьют пета < 1» (пета нет)"));

        _world.Pet = null;
        Assert.Null(Picked([Row(1, Num(ComboCheck.PetAttackers, below: true, 1))]));
    }

    [Fact]
    public void MyAttackersCountsMobsOnMe()
    {
        // «бьют меня > 1»: все живые мобы с целью «перс», не только наша цель; на пете, убегающий домой, мёртвый — не в счёт
        _world.AddSkill(1);
        _world.SetPet(0);
        _world.AddMob(0x80000010, "Волк", 8, targetWid: FakeWorld.HostWid);
        _world.AddMob(0x80000011, "Волк", 8, targetWid: FakeWorld.PetWid);
        var running = _world.AddMob(0x80000012, "Волк", 8, targetWid: FakeWorld.HostWid);
        _world.Replace(running, m => m with { Returning = true });
        _world.AddMob(0x80000013, "Волк", 8, targetWid: FakeWorld.HostWid, state: NpcState.Dead);

        var choice = Pick([Row(1, Num(ComboCheck.MyAttackers, below: false, 1))]);
        Assert.Null(choice.Row);
        Assert.Contains(choice.Skipped, s => s.Contains("«бьют меня > 1» (сейчас 1)"));

        _world.AddMob(0x80000014, "Волк", 8, targetWid: FakeWorld.HostWid);
        Assert.Equal(1, Picked([Row(1, Num(ComboCheck.MyAttackers, below: false, 1))]));
        Assert.Equal(1, Picked([Row(1, Eq(ComboCheck.MyAttackers, 2))]));
    }

    [Fact]
    public void PetDistanceFollowsTheTarget()
    {
        // Цель сменилась — расстояние до новой
        _world.AddSkill(1);
        _world.SetPet(0);
        var far = _world.AddMob(0x80000002, "Медведь", 30, hp: 100);
        var w = _world.Snapshot();

        var choice = _picker.Pick([Row(1, Num(ComboCheck.PetDistance, below: true, 5))], w, w.Npcs.Single(n => n.Wid == far.Wid),
            TimeSpan.Zero, w.Time);

        Assert.Null(choice.Row);
    }

    [Fact]
    public void AllConditionsMustHold()
    {
        _world.AddSkill(1);
        var row = Row(1, Num(ComboCheck.MobHp, below: true, 60), Num(ComboCheck.Distance, below: true, 4));

        var choice = Pick([row]);

        Assert.Null(choice.Row);
        Assert.Contains(choice.Skipped, s => s.Contains("до моба < 4 м"));
    }

    [Fact]
    public void UnknownValueIsNotMet()
    {
        // Максимум MP на сервере не найден, HP моба не читается — условие не выполнено, а не «всегда»
        _world.AddSkill(1);
        _world.MaxMp = null;
        _world.Replace(_mob, m => m with { MaxHp = 0 });

        Assert.Null(Picked([Row(1, Num(ComboCheck.MyMp, below: true, 100))]));
        var choice = Pick([Row(1, Num(ComboCheck.MobHp, below: true, 100))]);
        Assert.Null(choice.Row);
        Assert.Contains(choice.Skipped, s => s.Contains("неизвестно"));
    }

    [Fact]
    public void MobEffectConditions()
    {
        // У моба «Усиленная магическая защита» — магический скилл не жмём, физический жмём
        _world.AddSkill(1);
        _world.Replace(_mob, m => m with { Effect = 4 });

        Assert.Null(Picked([Row(1, Num(ComboCheck.MobEffect, below: true, 4))]));
        Assert.Equal(1, Picked([Row(1, Num(ComboCheck.MobEffect, below: false, 4))]));
        Assert.Null(Picked([Row(1, Num(ComboCheck.MobEffect, below: false, MobEffects.Berserk))]));
        Assert.Equal(1, Picked([Row(1, Num(ComboCheck.MobEffect, below: false, 0))]));

        // Эффекта нет: «есть любой» — нет, «нет Берсерка» — да
        _world.Replace(_mob, m => m with { Effect = 0 });
        Assert.Null(Picked([Row(1, Num(ComboCheck.MobEffect, below: false, 0))]));
        Assert.Equal(1, Picked([Row(1, Num(ComboCheck.MobEffect, below: true, MobEffects.Berserk))]));
    }

    [Fact]
    public void MobEffectConditionText()
    {
        Assert.Equal("у моба нет «Усиленная магическая защита»", Num(ComboCheck.MobEffect, below: true, 4).Text);
        Assert.Equal("у моба есть любой эффект", Num(ComboCheck.MobEffect, below: false, 0).Text);
    }

    [Fact]
    public void TargetBuffConditions()
    {
        // «Яростный укус, пока у цели нет кровотечения»: дебаф висит — не жмём, спал — жмём
        _world.AddSkill(1);
        var noBleeding = new ComboCondition { Check = ComboCheck.TargetBuff, Below = true, Value = 17, BuffName = "Кровотечение" };
        _world.TargetBuffs = [18, 17];
        Assert.Null(Picked([Row(1, noBleeding)]));
        Assert.Equal(1, Picked([Row(1, new ComboCondition { Check = ComboCheck.TargetBuff, Below = false, Value = 17 })]));

        _world.TargetBuffs = [18];
        Assert.Equal(1, Picked([Row(1, noBleeding)]));
    }

    [Fact]
    public void TargetBuffUnknownIsNotMet()
    {
        // Бафы не читаются или моб не в цели — ни «есть», ни «нет» не выполнено; баф не выбран — тоже
        _world.AddSkill(1);
        var noBleeding = new ComboCondition { Check = ComboCheck.TargetBuff, Below = true, Value = 17, BuffName = "Кровотечение" };
        var choice = Pick([Row(1, noBleeding)]);
        Assert.Null(choice.Row);
        Assert.Contains("неизвестно для «у цели нет «Кровотечение»»", Assert.Single(choice.Skipped));

        _world.TargetBuffs = [];
        _world.TargetWid = 0;
        Assert.Null(Picked([Row(1, noBleeding)]));
        _world.TargetWid = _mob.Wid;
        Assert.Null(Picked([Row(1, new ComboCondition { Check = ComboCheck.TargetBuff, Below = true, Value = 0 })]));
    }

    [Fact]
    public void MyBuffConditions()
    {
        // Одна связка на оба облика: облик тигра — баф перса 75; человеческий скилл — без него, тигриный — с ним
        _world.AddSkill(1);
        _world.AddSkill(2);
        ComboRow[] rows =
        [
            Row(1, new ComboCondition { Check = ComboCheck.MyBuff, Below = true, Value = 75, BuffName = "Превращение зооморфа" }),
            Row(2, new ComboCondition { Check = ComboCheck.MyBuff, Below = false, Value = 75 }),
        ];
        _world.MyBuffs = [3];
        Assert.Equal(1, Picked(rows));

        _world.MyBuffs = [3, 75];
        Assert.Equal(2, Picked(rows));

        // Моба нет — условие не про моба, всё равно проверяется
        var w = _world.Snapshot();
        Assert.Equal(2, _picker.Pick(rows, w, null, TimeSpan.Zero, w.Time).Row?.SkillId);
    }

    [Fact]
    public void MyBuffUnknownIsNotMet()
    {
        // Бафы перса не читаются — ни «есть», ни «нет»; баф не выбран — тоже
        _world.AddSkill(1);
        var human = new ComboCondition { Check = ComboCheck.MyBuff, Below = true, Value = 75, BuffName = "Превращение зооморфа" };
        var choice = Pick([Row(1, human)]);
        Assert.Null(choice.Row);
        Assert.Contains("неизвестно для «у меня нет «Превращение зооморфа»» (мои бафы не читаются)", Assert.Single(choice.Skipped));

        _world.MyBuffs = [];
        Assert.Equal(1, Picked([Row(1, human)]));
        Assert.Null(Picked([Row(1, new ComboCondition { Check = ComboCheck.MyBuff, Below = true, Value = 0 })]));
    }

    [Fact]
    public void MyBuffConditionText()
    {
        Assert.Equal("у меня есть «Превращение зооморфа»",
            new ComboCondition { Check = ComboCheck.MyBuff, Below = false, Value = 75, BuffName = "Превращение зооморфа" }.Text);
        Assert.Equal("у меня нет баф 75", Num(ComboCheck.MyBuff, below: true, 75).Text);
    }

    [Fact]
    public void TargetBuffConditionText()
    {
        Assert.Equal("у цели нет «Кровотечение»",
            new ComboCondition { Check = ComboCheck.TargetBuff, Below = true, Value = 17, BuffName = "Кровотечение" }.Text);
        Assert.Equal("у цели есть баф 17", Num(ComboCheck.TargetBuff, below: false, 17).Text);
        Assert.Equal("у цели нет (баф не выбран)", Num(ComboCheck.TargetBuff, below: true, 0).Text);
    }

    [Fact]
    public void SkillConditions()
    {
        _world.AddSkill(1);
        _world.AddSkill(2, cooldownLeftMs: 1000);

        Assert.Null(Picked([Row(1, Skill(ComboCheck.SkillReady, 2))]));
        Assert.Equal(1, Picked([Row(1, Skill(ComboCheck.SkillCooling, 2))]));
        Cool(2, 0);
        Assert.Equal(1, Picked([Row(1, Skill(ComboCheck.SkillReady, 2))]));
    }

    [Fact]
    public void LastSkillChains()
    {
        // «После 1 — 2»: строка 2 выше, но ждёт, пока последним нажат 1
        _world.AddSkill(1);
        _world.AddSkill(2);
        ComboRow[] rows = [Row(2, Skill(ComboCheck.LastSkill, 1)), Row(1)];

        Assert.Equal(1, Picked(rows));
        Press(rows);
        Assert.Equal(2, Picked(rows));
        Press(rows);
        Assert.Equal(1, Picked(rows));

        _picker.NewFight();
        Assert.Equal(1, Picked(rows));
    }

    [Fact]
    public void RowWithoutChiOrManaIsSkipped()
    {
        _world.Chi = 30;
        _world.Mp = 10;
        _world.AddSkill(1, chi: 100);
        _world.AddSkill(2, mana: 20);
        _world.AddSkill(3, chi: 30, mana: 10);

        var choice = Pick([Row(1), Row(2), Row(3)]);

        Assert.Equal(3, choice.Row?.SkillId);
        Assert.Equal([1, 2], choice.Lacking);
        Assert.Equal(["«с1» — мало ярости: 30 из 100", "«с2» — мало маны: 10 из 20"], choice.Skipped);
    }

    [Fact]
    public void WaitRowWithoutChiGivesTurnToNext()
    {
        // «Ждать» — только перезарядку: ярость на месте не ждём, очередь — следующей строке
        _world.Chi = 0;
        _world.AddSkill(1, chi: 100);
        _world.AddSkill(2);
        ComboRow[] rows = [Row(1), Row(2)];
        foreach (var row in rows)
            row.WaitReady = true;

        Assert.Equal(2, Picked(rows));
    }

    [Fact]
    public void UnknownChiIsNotChecked()
    {
        // Сервер не показывает ярость перса или стоимость скилла — решит игра
        _world.AddSkill(1, chi: 100);
        Assert.Equal(1, Picked([Row(1)]));

        _world.Chi = 0;
        _world.Skills[0] = _world.Skills[0] with { ChiCost = null };
        Assert.Equal(1, Picked([Row(1)]));
    }

    [Fact]
    public void OncePerFight()
    {
        _world.AddSkill(1);
        _world.AddSkill(2);
        var opener = Row(1);
        opener.Repeat = ComboRepeat.OncePerFight;
        ComboRow[] rows = [opener, Row(2)];

        Press(rows);
        Assert.Equal(2, Picked(rows));

        _picker.NewFight();
        Assert.Equal(1, Picked(rows));
    }

    [Fact]
    public void IntervalCountsAcrossFights()
    {
        _world.AddSkill(1);
        _world.AddSkill(2);
        var buff = Row(1);
        buff.Repeat = ComboRepeat.Interval;
        buff.IntervalSeconds = 30;
        ComboRow[] rows = [buff, Row(2)];

        Press(rows);
        _picker.NewFight();
        _world.Wait(29);
        Assert.Equal(2, Picked(rows));
        _world.Wait(2);
        Assert.Equal(1, Picked(rows));
    }

    private static ComboRow Sword() => new() { SkillId = CombatSettings.NormalAttack, SkillName = CombatSettings.NormalAttackName };

    [Fact]
    public void NormalAttackRowIsAlwaysReadyAndFillsCooldowns()
    {
        _world.AddSkill(1, cooldownLeftMs: 3000);
        ComboRow[] rows = [Row(1), Sword()];

        Assert.Equal(CombatSettings.NormalAttack, Picked(rows));

        Cool(1, 0);
        Assert.Equal(1, Picked(rows));
    }

    // «Обычная атака» первой строкой: начать с неё, потом скиллы ниже; через 5 с — снова она
    [Fact]
    public void NormalAttackOnTop_StartsFightThenLetsSkillsGo()
    {
        _world.AddSkill(1);
        ComboRow[] rows = [Sword(), Row(1)];

        Assert.Equal(CombatSettings.NormalAttack, Picked(rows));
        Press(rows);
        _world.Wait(1);
        Assert.Equal(1, Picked(rows));
        _world.Wait(5);
        Assert.Equal(CombatSettings.NormalAttack, Picked(rows));

        _picker.NewFight();
        Assert.Equal(CombatSettings.NormalAttack, Picked(rows));
    }

    // Обычная атака между скиллами «последним был» не сбивает: старый переключатель тоже не сбивал
    [Fact]
    public void NormalAttackDoesNotCountAsLastSkill()
    {
        _world.AddSkill(1);
        _world.AddSkill(2, cooldownLeftMs: 3000);
        ComboRow[] rows = [Row(2, Skill(ComboCheck.LastSkill, 1)), Row(1), Sword()];

        Press(rows);
        Cool(1, 3000);
        Press(rows);
        Cool(2, 0);

        Assert.Equal(1, _picker.LastSkill);
        Assert.Equal(2, Picked(rows));
    }

    [Fact]
    public void PetHasNoNormalAttackRow()
    {
        var w = _world.Snapshot();

        var choice = SkillComboPicker.ForPet().Pick([Sword()], w, null, TimeSpan.Zero, w.Time);

        Assert.Null(choice.Row);
    }

    [Fact]
    public void CleanDropsEmptyAndClamps()
    {
        var rows = ComboRow.Clean([null, new ComboRow { SkillId = 0 }, new ComboRow { SkillId = 5, IntervalSeconds = 0, Conditions = null! }]);

        var row = Assert.Single(rows);
        Assert.Equal(1, row.IntervalSeconds);
        Assert.Empty(row.Conditions);
    }
}
