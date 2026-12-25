using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Brain.Develop;
using Notes.Core.Settings;
using Notes.Core.World;
using Xunit;

namespace Notes.Tests.Brain;

// Своя раскачка: ровно по прямой к целям игрока. Пример — 20-й уровень, свои 14/5/5/71 (сила, ловкость, выносливость, интеллект), 20 свободных
public sealed class StatPlanTests
{
    private static readonly int[] Own20 = [14, 5, 5, 71];

    private static StatGoal Goal(int level, int strength, int agility, int vitality, int energy)
        => new() { Level = level, Strength = strength, Agility = agility, Vitality = vitality, Energy = energy };

    private static StatGoal Start(int level, int[] v) => Goal(level, v[0], v[1], v[2], v[3]);

    private static StatNow Now(int level, params int[] v)
        => new(level, new HostStats(v[2], v[3], v[0], v[1]), StatBuild.Total(level) - v.Sum());

    private static int[] Values(HostStats s) => [s.Strength, s.Agility, s.Vitality, s.Energy];

    private static int[] After(int[] own, StatPlan plan) => own.Zip(Values(plan.Add), (a, b) => a + b).ToArray();

    // Уровень за уровнем, каждый раз — новый расчёт (как после перезапуска)
    private static int[] Walk(StatGoal[] goals, int[] own, int from, IEnumerable<int> levels)
        => levels.Aggregate(own, (now, level) => After(now, new StatPlan(goals, Start(from, own), Now(level, now))));

    [Fact]
    public void Even_ExactAtGoal_RestStaysFree()
    {
        StatGoal[] goals = [Goal(70, 39, 5, 5, 210)];
        var plan = new StatPlan(goals, null, Now(20, Own20));

        Assert.Null(plan.Problem);
        Assert.Equal("хватает, свободными останутся 106", plan.Goals.Single().Text);
        // 20 свободных на старте разом не уходят
        Assert.Equal([0, 0, 0, 0], Values(plan.Add));
        Assert.Equal("На 21-м вложу: интеллект +2", plan.Next);
        Assert.Equal([26, 5, 5, 140], Walk(goals, Own20, 20, Enumerable.Range(20, 26)));
        Assert.Equal([39, 5, 5, 210], Walk(goals, Own20, 20, Enumerable.Range(20, 51)));
        Assert.Equal([39, 5, 5, 210], Values(plan.Steps().Last().Stats));
    }

    [Fact]
    public void SeveralGoals_EachExact()
    {
        StatGoal[] goals = [Goal(60, 60, 10, 100, 120), Goal(40, 60, 5, 20, 80)];
        var steps = new StatPlan(goals, null, Now(20, Own20)).Steps().ToDictionary(s => s.Level, s => Values(s.Stats));

        Assert.Equal([60, 5, 20, 80], steps[40]);
        // До 40-го выносливость шла к 20, дальше — к 100
        Assert.Equal([60, 7, 60, 100], steps[50]);
        Assert.Equal([60, 10, 100, 120], steps[60]);
    }

    // Пропустил уровни (бот стоял) — догоняет прямую сразу; перескочил саму цель — добирает её
    [Fact]
    public void SkippedLevels_CatchesUp()
    {
        StatGoal[] goals = [Goal(70, 39, 5, 5, 210)];

        Assert.Equal(Walk(goals, Own20, 20, Enumerable.Range(20, 21)), Walk(goals, Own20, 20, [40]));
        Assert.Equal([39, 5, 5, 210], Walk(goals, Own20, 20, [72]));
    }

    // Вложил руками в силу сверх прямой: она ждёт, на уровне цели всё равно ровно
    [Fact]
    public void InvestedByHand_StillExactAtGoal()
    {
        StatGoal[] goals = [Goal(70, 39, 5, 5, 210)];
        int[] byHand = [34, 5, 5, 71];
        var next = new StatPlan(goals, Start(20, Own20), Now(21, byHand)).Add;

        Assert.Equal([0, 0, 0, 2], Values(next));
        Assert.Equal([39, 5, 5, 210],
            Enumerable.Range(21, 50).Aggregate(byHand, (own, level) => After(own, new StatPlan(goals, Start(20, Own20), Now(level, own)))));
    }

    [Fact]
    public void AboveGoal_NotTouched_OthersGo()
    {
        StatGoal[] goals = [Goal(30, 10, 25, 5, 71)];
        var plan = new StatPlan(goals, null, Now(20, Own20));

        Assert.Equal(new StatGoalLine(goals[0], "сила уже 14", DevelopNoteKind.Waiting), plan.Goals.Single());
        Assert.Null(plan.Problem);
        Assert.Equal([14, 25, 5, 71], Values(plan.Steps().Last().Stats));
    }

    [Fact]
    public void Problems_NothingInvested()
    {
        void Bad(string text, params StatGoal[] goals)
        {
            var plan = new StatPlan(goals, Start(20, Own20), Now(25, Own20));
            Assert.Contains(text, plan.Problem);
            Assert.Equal([0, 0, 0, 0], Values(plan.Add));
            Assert.Empty(plan.Steps());
        }

        // 30-й: очков 165
        Bad("не хватает очков: 1", Goal(30, 85, 5, 5, 71));
        Bad("уровень повторяется", Goal(30, 20, 5, 5, 71), Goal(30, 20, 5, 5, 71));
        Bad("не выше 105", Goal(106, 20, 5, 5, 71));
        // Ближняя цель хорошая, дальняя — нет
        Bad("не хватает очков", Goal(30, 40, 5, 5, 71), Goal(40, 500, 5, 5, 71));
        // Сила 80 к 30-му останется и на 31-м: обе сразу не выйдут
        Bad("не хватает очков", Goal(30, 80, 5, 5, 71), Goal(31, 14, 5, 80, 71));
        Bad("нет ни одной цели");
    }

    [Fact]
    public void ExactPoints_Fits()
        => Assert.Equal("очков ровно хватает", new StatPlan([Goal(30, 84, 5, 5, 71)], null, Now(20, Own20)).Goals.Single().Text);

    // Прошедшие цели — пусть и повторяются, и невыполнимы — новым не мешают
    [Fact]
    public void PassedGoals_DoNotMatter()
    {
        StatGoal[] goals = [Goal(10, 900, 5, 5, 5), Goal(10, 5, 5, 5, 5), Goal(22, 900, 5, 5, 5), Goal(30, 24, 5, 5, 71)];
        var plan = new StatPlan(goals, Start(20, Own20), Now(25, Own20));

        Assert.Null(plan.Problem);
        Assert.Equal(["уже пройден", "уже пройден", "уже пройден"], plan.Goals.Take(3).Select(g => g.Text));
        Assert.Equal([5, 0, 0, 0], Values(plan.Add));
    }

    [Fact]
    public void AllPassed_Done()
    {
        Assert.True(new StatPlan([Goal(10, 50, 5, 5, 71)], null, Now(20, Own20)).Done);
        // Позади и невыполнима — не добираем и позже, когда очки накопятся
        var plan = new StatPlan([Goal(21, 900, 5, 5, 71)], Start(20, Own20), Now(105, Own20));
        Assert.True(plan.Done);
        Assert.Equal([0, 0, 0, 0], Values(plan.Add));
        Assert.False(new StatPlan([Goal(30, 14, 5, 5, 71)], null, Now(20, Own20)).Done);
    }

    // Любые выполнимые цели: назад не идём, больше очков не тратим, на уровне цели — ровно
    [Fact]
    public void RandomGoals_NoOverspend_NoStepBack_Exact()
    {
        var random = new Random(7);
        for (var n = 0; n < 200; n++)
        {
            var goals = new List<StatGoal>();
            var (level, values) = (20, Own20);
            while (goals.Count < 3)
            {
                level += random.Next(1, 28);
                values = values.ToArray();
                for (var left = random.Next(0, StatBuild.Total(level) - values.Sum() + 1); left > 0; left--)
                    values[random.Next(4)]++;
                goals.Add(Start(level, values));
            }
            var own = Own20;
            for (var at = 20; at <= level; at++)
            {
                var plan = new StatPlan(goals, Start(20, Own20), Now(at, own));
                Assert.Null(plan.Problem);
                Assert.All(Values(plan.Add), v => Assert.True(v >= 0));
                own = After(own, plan);
                Assert.True(own.Sum() <= StatBuild.Total(at));
                if (goals.FirstOrDefault(g => g.Level == at) is { } goal)
                    Assert.Equal(Values(goal.Stats), own);
            }
        }
    }

    // Начало прямой живёт в настройках: то же после перезапуска, новое — когда сменили цели, забыто — в «Авто»
    [Fact]
    public void Start_KeptInSettings()
    {
        var settings = new BotSettings();
        settings.Develop.OwnPlan = true;
        settings.Develop.StatGoals = [Goal(70, 39, 5, 5, 210)];
        StatPlan.KeepStart(settings.Develop, null);
        Assert.Null(settings.Develop.StatStart);
        StatPlan.KeepStart(settings.Develop, Now(20, Own20));

        var again = SettingsJson.Parse(SettingsJson.Serialize(settings)).Develop;
        StatPlan.KeepStart(again, Now(25, 16, 5, 5, 84));
        Assert.Equal((20, 14, 71), (again.StatStart!.Level, again.StatStart.Strength, again.StatStart.Energy));

        again.StatGoals = [Goal(70, 40, 5, 5, 210)];
        StatPlan.KeepStart(again, Now(25, 16, 5, 5, 84));
        Assert.Equal((25, 16, 84), (again.StatStart!.Level, again.StatStart.Strength, again.StatStart.Energy));

        again.OwnPlan = false;
        StatPlan.KeepStart(again, Now(25, 16, 5, 5, 84));
        Assert.Null(again.StatStart);
    }

    // Старый файл — «Авто»
    [Fact]
    public void OldSettings_Auto()
    {
        var develop = SettingsJson.Parse("""{ "develop": { "autoStats": true } }""").Develop;
        Assert.True(develop.AutoStats);
        Assert.False(develop.OwnPlan);
        Assert.Empty(develop.StatGoals);
        Assert.Empty(SettingsJson.Parse("""{ "develop": { "statGoals": null } }""").Develop.StatGoals);
    }
}
