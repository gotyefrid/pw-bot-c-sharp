using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using Notes.App.Mvvm;
using Notes.Core.Brain.Develop;
using Notes.Core.Settings;
using Notes.Core.World;

namespace Notes.App.Panels;

/// <summary>
/// «Развитие»: галочка «Вкладывать очки сам»; как бот распределит очки — под вещи класса, остальное в выносливость
/// (<see cref="StatSheet"/>) — в окне «Подробнее» (только смотреть). Скиллы: галочка «Учить скиллы сам» и строка, что бот делает со скиллами (<see cref="SkillState"/>).
/// </summary>
public sealed class DevelopPanel : ObservableObject
{
    // График в окне «Подробнее»: размер области и отступы под подписи
    public const double ChartWidth = 470, ChartHeight = 150;
    private const double ChartLeft = 30, ChartRight = 8, ChartTop = 8, ChartBottom = 20;

    private readonly Func<BotSettings> _settings;
    private readonly Action _edited;
    private readonly Func<WorldState?> _world;
    private readonly Func<Func<InventoryItem, IEnumerable<string>>?> _addons;
    private readonly Func<bool> _running;
    private readonly Func<DevelopNote?> _note;
    private readonly Func<DevelopNote?> _skillNote;
    private readonly Func<(IReadOnlyList<GearInfo> All, Core.Profiles.RewardGearData Classes)?> _gear;
    private string? _shown;

    public DevelopPanel(Func<BotSettings> settings, Action edited, Func<WorldState?>? world = null,
        Func<Func<InventoryItem, IEnumerable<string>>?>? addons = null, Func<bool>? running = null, Func<DevelopNote?>? note = null,
        Func<DevelopNote?>? skillNote = null, Func<(IReadOnlyList<GearInfo> All, Core.Profiles.RewardGearData Classes)?>? gear = null)
    {
        _settings = settings;
        _edited = edited;
        _world = world ?? (() => null);
        _addons = addons ?? (() => null);
        _running = running ?? (() => false);
        _note = note ?? (() => null);
        _skillNote = skillNote ?? (() => null);
        _gear = gear ?? (() => null);
        Refresh();
    }

    /// <summary>Строка характеристики: числа текстом («—» — не знаем), полоски «свои» и «свои с прибавкой» в долях итога.</summary>
    public sealed record StatRow(string Name, Brush Color, string Game, string Own, string Target, string Add, bool Adds, string Final,
        double OwnPart, double ReachPart, string Progress);

    public sealed record LevelRow(string Level, string Strength, string Agility, string Vitality, string Energy, string Total, bool Current);

    public sealed record ChartLine(PointCollection Points, Brush Color, string Name, double LabelY);

    public bool AutoStats
    {
        get => _settings().Develop.AutoStats;
        set
        {
            if (value == _settings().Develop.AutoStats)
                return;
            _settings().Develop.AutoStats = value;
            _edited();
            OnPropertyChanged();
            Refresh();
        }
    }

    public bool AutoSkills
    {
        get => _settings().Develop.AutoSkills;
        set
        {
            if (value == _settings().Develop.AutoSkills)
                return;
            _settings().Develop.AutoSkills = value;
            _edited();
            OnPropertyChanged();
            Refresh();
        }
    }

    /// <summary>«Учить на каждом N-м уровне»; не число — прежнее.</summary>
    public string LearnEvery
    {
        get => _settings().Develop.LearnEvery.ToString();
        set
        {
            if (int.TryParse(value?.Trim(), out var n) && n != _settings().Develop.LearnEvery)
            {
                _settings().Develop.LearnEvery = n;
                _edited();
            }
            OnPropertyChanged();
            OnPropertyChanged(nameof(LearnEveryEnd));
            OnPropertyChanged(nameof(LearnEveryHint));
        }
    }

    /// <summary>Конец подписи после числа: «на каждом 5-м уровне», а при 1 — «на каждом уровне» (число — в поле).</summary>
    public string LearnEveryEnd => _settings().Develop.LearnEvery == 1 ? "уровне" : "-м уровне";

    /// <summary>Пример из введённого числа: «5, 10, 15, 20… следующий: 25».</summary>
    public string LearnEveryHint => Core.Brain.LearnSchedule.Example(_settings().Develop.LearnEvery, _world()?.Host.Level);

    /// <summary>Запас денег на ремонт и банки: пусто — по уровню персонажа.</summary>
    public string KeepMoney
    {
        get => _settings().Develop.KeepMoney?.ToString() ?? "";
        set
        {
            int? keep = int.TryParse(value?.Trim().Replace(" ", ""), out var n) ? Math.Max(0, n) : null;
            if (keep != _settings().Develop.KeepMoney)
            {
                _settings().Develop.KeepMoney = keep;
                _edited();
                OnPropertyChanged(nameof(KeepMoneyHint));
            }
            // Поле — как сохранено: не число или слишком большое — пусто (по уровню), «-5» — 0
            OnPropertyChanged();
        }
    }

    /// <summary>«пусто — по уровню: 2 000» (уровень ещё не знаем — без числа).</summary>
    public string KeepMoneyHint => _settings().Develop.KeepMoney is not null ? "своё число"
        : _world()?.Host.Level is { } level ? $"пусто — по уровню: {Core.Brain.DevelopBehavior.AutoKeepMoney(level):N0}" : "пусто — по уровню персонажа";

    /// <summary>Строка под галочкой скиллов: что бот учит, на что копит или почему не учит.</summary>
    public string SkillState { get; private set; } = "";
    public DevelopNoteKind SkillKind { get; private set; }

    // ---- как бот распределит очки ----

    /// <summary>Расчёт есть: класс и требования вещей известны.</summary>
    public bool HasPlan { get; private set; }
    /// <summary>Персонаж подключён: есть «сейчас».</summary>
    public bool HasNow { get; private set; }
    public string Title { get; private set; } = "";
    /// <summary>«сила 300 · ловкость 150 · выносливость 85 · интеллект 5».</summary>
    public string Goal { get; private set; } = "";
    public string? Problem { get; private set; }
    public bool HasProblem => Problem is not null;
    public bool HasOwnNote => OwnNote is not null;
    public bool HasNext => Next is not null || PerLevel is not null;
    public string Now { get; private set; } = "";
    public string? OwnNote { get; private set; }
    public string? Next { get; private set; }
    public string? PerLevel { get; private set; }
    public string Note { get; private set; } = "";
    public DevelopNoteKind NoteKind { get; private set; }
    public IReadOnlyList<StatRow> Rows { get; private set; } = [];
    public IReadOnlyList<LevelRow> Levels { get; private set; } = [];
    public IReadOnlyList<ChartLine> Chart { get; private set; } = [];
    /// <summary>Отметка «вы здесь» на графике; NaN — персонажа нет.</summary>
    public double ChartMarkX { get; private set; } = double.NaN;
    public bool HasChartMark => !double.IsNaN(ChartMarkX);
    public string ChartMarkText { get; private set; } = "";

    /// <summary>Выбор в окне ← настройки (сменился персонаж).</summary>
    public void Rebind()
    {
        OnPropertyChanged(nameof(AutoStats));
        OnPropertyChanged(nameof(AutoSkills));
        OnPropertyChanged(nameof(KeepMoney));
        OnPropertyChanged(nameof(LearnEvery));
        Refresh();
    }

    /// <summary>Персонаж ← снимок.</summary>
    public void Observe(WorldState w) => Refresh();

    /// <summary>Пересчитать «как распределит» (снимок, настройки, строка бота); не изменилось — окно не трогаем.</summary>
    public void Refresh()
    {
        var gear = _gear();
        var sheet = StatSheet.Make(_settings().Develop, _world(), _addons(), _running(), _note(), gear?.All, gear?.Classes);
        var skill = !_settings().Develop.AutoSkills ? new DevelopNote("Выключено — скиллы учите сами", DevelopNoteKind.Idle)
            : !_running() ? new DevelopNote("Бот стоит — скиллы учу только в работе", DevelopNoteKind.Idle)
            : _skillNote() ?? new DevelopNote("Скиллы: жду своей очереди (вне боя и разговора с NPC)", DevelopNoteKind.Waiting);
        var key = string.Join("|", KeepMoneyHint, LearnEveryHint, skill.Text, skill.Kind, sheet.Problem, sheet.Level, sheet.Free, sheet.OwnUnknown, sheet.Next, sheet.Note,
            string.Join(";", sheet.Lines), string.Join(";", sheet.Levels));
        if (key == _shown)
            return;
        _shown = key;

        (SkillState, SkillKind) = (skill.Text, skill.Kind);
        HasPlan = sheet.Floor.Known;
        HasNow = sheet.Level is not null;
        Title = HasPlan ? StatSheet.Title : "";
        Problem = sheet.Problem;
        Note = sheet.Note.Text;
        NoteKind = sheet.Note.Kind;
        Goal = string.Join(" · ", sheet.Lines.Select(l => $"{l.Name.ToLowerInvariant()} {l.Final}"));
        Now = sheet.Level is { } level ? $"{level}-й уровень · свободных очков: {sheet.Free ?? 0}" : "";
        OwnNote = sheet.OwnUnknown ? "Свойства надетых вещей ещё не прочитаны — своих (без вещей) пока не знаю" : null;
        Next = sheet.Next is { } next ? $"Следующие очки пойдут: {next}" : null;
        PerLevel = sheet.PerLevel is { } step ? $"Дальше каждый уровень (5 очков) — примерно {step}" : null;
        Rows = sheet.Lines.Select(Row).ToList();
        Levels = sheet.Levels.Select(l => new LevelRow(l.Current ? $"{l.Level} — вы здесь" : l.Level.ToString(), l.Strength.ToString(),
            l.Agility.ToString(), l.Vitality.ToString(), l.Energy.ToString(), l.Total.ToString(), l.Current)).ToList();
        (Chart, ChartMarkX, ChartMarkText) = Draw(sheet);
        OnPropertyChanged(string.Empty);
    }

    private static readonly Dictionary<Stat, Brush> Colors = new()
    {
        [Stat.Strength] = Frozen("#4F6BED"), [Stat.Agility] = Frozen("#1B9AAA"), [Stat.Vitality] = Frozen("#8E5BD9"), [Stat.Energy] = Frozen("#9AA3B4"),
    };

    private static Brush Frozen(string color)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
        brush.Freeze();
        return brush;
    }

    private static string Text(int? value) => value?.ToString() ?? "—";

    private static StatRow Row(StatLine l)
    {
        var final = Math.Max(1, l.Final);
        var own = l.Own ?? 0;
        var add = l.Add ?? 0;
        return new StatRow(l.Name, Colors[l.Stat], Text(l.Game), Text(l.Own), Text(l.Target), add > 0 ? $"+{add}" : l.Add is null ? "" : "—",
            add > 0, l.Final.ToString(), Math.Min(1, own / (double)final), Math.Min(1, (own + add) / (double)final),
            l.Own is null ? $"{l.Final}" : add > 0 ? $"{own} +{add} / {l.Final}" : $"{own} / {l.Final}");
    }

    // Линии характеристик по уровням 1…105 и отметка уровня персонажа
    private static (IReadOnlyList<ChartLine>, double, string) Draw(StatSheet sheet)
    {
        if (!sheet.Floor.Known)
            return ([], double.NaN, "");
        var all = Enumerable.Range(1, StatSheet.MaxLevel).Select(level => StatSheet.Expected(level, sheet.Floor)).ToList();
        var top = Math.Max(1, all.Max(s => Math.Max(Math.Max(s.Strength, s.Agility), Math.Max(s.Vitality, s.Energy))));
        double X(int level) => ChartLeft + (level - 1) / (double)(StatSheet.MaxLevel - 1) * (ChartWidth - ChartLeft - ChartRight);
        double Y(int value) => ChartTop + (1 - value / (double)top) * (ChartHeight - ChartTop - ChartBottom);
        var lines = sheet.Lines.Select(l =>
        {
            var points = new PointCollection(all.Select((s, i) => new Point(X(i + 1), Y(Core.Brain.Develop.StatBuild.Of(s, l.Stat)))));
            points.Freeze();
            return new ChartLine(points, Colors[l.Stat], l.Name.ToLowerInvariant(), Y(l.Final) - 14);
        }).ToList();
        return sheet.Level is { } level ? (lines, X(Math.Min(level, StatSheet.MaxLevel)), $"{level} — вы здесь") : (lines, double.NaN, "");
    }
}
