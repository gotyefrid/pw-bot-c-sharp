using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows.Media;
using Notes.App.Mvvm;
using Notes.Core.Brain.Develop;
using Notes.Core.Settings;

namespace Notes.App.Panels;

/// <summary>
/// Окно «Своя раскачка»: цели по уровням, хватает ли очков, что вложу, график и таблица — тем же расчётом, что и бот
/// (<see cref="StatPlan"/>). Правится черновик: в настройки он уходит по «Готово» (<see cref="Apply"/>).
/// </summary>
public sealed class StatPlanPanel : ObservableObject
{
    /// <summary>Строка целей: числа — как напечатаны.</summary>
    public sealed class GoalRow(StatPlanPanel owner, StatGoal goal) : ObservableObject
    {
        private string _level = goal.Level.ToString(), _strength = goal.Strength.ToString(), _agility = goal.Agility.ToString(),
            _vitality = goal.Vitality.ToString(), _energy = goal.Energy.ToString();

        public string Level { get => _level; set => Put(ref _level, value); }
        public string Strength { get => _strength; set => Put(ref _strength, value); }
        public string Agility { get => _agility; set => Put(ref _agility, value); }
        public string Vitality { get => _vitality; set => Put(ref _vitality, value); }
        public string Energy { get => _energy; set => Put(ref _energy, value); }

        /// <summary>«К 70-му: очков ровно хватает».</summary>
        public string State { get; private set; } = "";
        public DevelopNoteKind Kind { get; private set; }

        private void Put(ref string field, string value)
        {
            field = value;
            owner.Refresh();
        }

        internal void Show(string state, DevelopNoteKind kind)
        {
            (State, Kind) = (state, kind);
            OnPropertyChanged(nameof(State));
            OnPropertyChanged(nameof(Kind));
        }

        /// <summary>Цель строки; null — не везде числа.</summary>
        internal StatGoal? Goal()
        {
            var values = new[] { Level, Strength, Agility, Vitality, Energy }
                .Select(t => int.TryParse(t.Trim(), out var n) && n is >= 0 and <= StatGoal.MaxValue ? n : -1).ToArray();
            return values.Contains(-1) ? null
                : new StatGoal { Level = values[0], Strength = values[1], Agility = values[2], Vitality = values[3], Energy = values[4] };
        }
    }

    private readonly DevelopSettings _settings;
    private readonly string _server;
    private readonly Func<bool> _sameCharacter;
    private readonly Func<StatNow?> _now;
    private readonly Action<List<StatGoal>> _apply;
    private string? _shown;

    public StatPlanPanel(DevelopSettings settings, string server, Func<bool> sameCharacter, Func<StatNow?> now, Action<List<StatGoal>> apply)
    {
        (_settings, _server, _sameCharacter, _now, _apply) = (settings, server, sameCharacter, now, apply);
        Add = new RelayCommand(AddRow);
        Remove = new RelayCommand<GoalRow>(row =>
        {
            Rows.Remove(row!);
            Refresh();
        });
        foreach (var goal in settings.StatGoals.Count > 0 ? settings.StatGoals : [First()])
            Rows.Add(new GoalRow(this, goal));
        Refresh();
    }

    public ObservableCollection<GoalRow> Rows { get; } = [];
    public RelayCommand Add { get; }
    public RelayCommand<GoalRow> Remove { get; }
    /// <summary>Последнюю строку не убрать.</summary>
    public bool CanRemove => Rows.Count > 1;

    public Brush StrengthColor => DevelopPanel.Colors[Stat.Strength];
    public Brush AgilityColor => DevelopPanel.Colors[Stat.Agility];
    public Brush VitalityColor => DevelopPanel.Colors[Stat.Vitality];
    public Brush EnergyColor => DevelopPanel.Colors[Stat.Energy];

    public string NowText { get; private set; } = "";
    public string? Next { get; private set; }
    public bool HasNext => Next is not null;
    public string? Problem { get; private set; }
    public bool HasProblem => Problem is not null;
    public bool CanApply { get; private set; }

    public bool HasPlan => Chart.Count > 0;
    public IReadOnlyList<DevelopPanel.ChartLine> Chart { get; private set; } = [];
    public IReadOnlyList<DevelopPanel.ChartMark> ChartMarks { get; private set; } = [];
    public int ChartFrom { get; private set; }
    public int ChartTo { get; private set; }
    public IReadOnlyList<DevelopPanel.LevelRow> Levels { get; private set; } = [];
    public string LevelsEnd => "свободно";

    // Первая цель — то, что уже есть: пока игрок не впишет своё, бот ничего не вложит
    private StatGoal First() => _now() is { } now
        ? new StatGoal
        {
            Level = Math.Min(StatSheet.MaxLevel, now.Level + 10), Strength = now.Own.Strength, Agility = now.Own.Agility,
            Vitality = now.Own.Vitality, Energy = now.Own.Energy,
        }
        : new StatGoal
        {
            Level = StatSheet.MaxLevel, Strength = StatBuild.Start, Agility = StatBuild.Start, Vitality = StatBuild.Start, Energy = StatBuild.Start,
        };

    private void AddRow()
    {
        var goal = Rows[Rows.Count - 1].Goal() ?? First();
        goal.Level = Math.Min(StatSheet.MaxLevel, goal.Level + 10);
        Rows.Add(new GoalRow(this, goal));
        Refresh();
    }

    /// <summary>«Готово»: цели — в настройки персонажа; те же самые — начало прямой не меняется.</summary>
    public void Apply()
    {
        Refresh();
        if (CanApply)
            _apply(Rows.Select(r => r.Goal()!).ToList());
    }

    /// <summary>Пересчитать (правка, новый снимок).</summary>
    public void Refresh()
    {
        var goals = Rows.Select(r => r.Goal()).ToList();
        var now = _now();
        var same = _sameCharacter();
        var key = string.Join("|", Rows.Select(r => $"{r.Level}/{r.Strength}/{r.Agility}/{r.Vitality}/{r.Energy}")) + now + same;
        if (key == _shown)
            return;
        _shown = key;

        var full = goals.OfType<StatGoal>().ToList();
        CanApply = same && full.Count == goals.Count;
        (Next, Chart, ChartMarks, Levels) = (null, [], [], []);
        NowText = now is null ? "Свои характеристики пока не посчитать: персонаж не подключён, вещи ещё не прочитаны или числа не сходятся с уровнем"
            : $"Сейчас {now.Level} уровень: сила {now.Own.Strength}, ловкость {now.Own.Agility}, выносливость {now.Own.Vitality}, "
              + $"интеллект {now.Own.Energy}, свободно {now.Free}.";
        var plan = now is null ? null : new StatPlan(full, StatPlan.StartOf(_settings, full, now, _server), now);
        foreach (var row in Rows.Zip(goals, (r, g) => (Row: r, Goal: g)))
        {
            if (row.Goal is null)
                row.Row.Show($"Впишите числа от 0 до {StatGoal.MaxValue} во все поля", DevelopNoteKind.Problem);
            else if (plan?.Goals.First(l => ReferenceEquals(l.Goal, row.Goal)) is { } line)
                row.Row.Show($"К {line.Goal.Level}-му: {line.Text}", line.Kind);
            else
                row.Row.Show("", DevelopNoteKind.Idle);
        }
        Problem = !same ? "Персонаж сменился — закройте окно и откройте заново"
            : full.Count < goals.Count || plan?.Problem is not null ? "Исправьте отмеченную строку: по такому плану бот очки не вкладывает" : null;
        if (plan is not null && Problem is null)
            Show(plan, now!);
        OnPropertyChanged(string.Empty);
    }

    private void Show(StatPlan plan, StatNow now)
    {
        Next = plan.Done ? "Все цели пройдены — очки не вкладываю."
            : StatBuild.Text(plan.Add) is { Length: > 0 } add ? $"Сейчас вложу: {add}." : plan.Next + ".";
        var steps = plan.Steps();
        (ChartFrom, ChartTo) = (now.Level, steps[steps.Count - 1].Level);
        if (ChartTo == ChartFrom)
            return;
        Chart = DevelopPanel.Draw(steps).Values.ToList();
        var marks = plan.Goals.Select(g => g.Goal.Level).Where(l => l > ChartFrom && l <= ChartTo).ToList();
        ChartMarks = marks.Select(l => new DevelopPanel.ChartMark(DevelopPanel.ChartX(l, ChartFrom, ChartTo), l == ChartTo ? "" : l.ToString())).ToList();
        Levels = steps.Where(s => (s.Level - ChartFrom) % 10 == 0 || marks.Contains(s.Level)).Select(s =>
        {
            var v = s.Stats;
            return new DevelopPanel.LevelRow(s.Level.ToString(), v.Strength.ToString(), v.Agility.ToString(), v.Vitality.ToString(), v.Energy.ToString(),
                (StatBuild.Total(s.Level) - v.Strength - v.Agility - v.Vitality - v.Energy).ToString(), s.Level == now.Level);
        }).ToList();
    }
}
