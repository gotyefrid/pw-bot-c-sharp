using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using Notes.App.Mvvm;
using Notes.Core.Brain.Develop;
using Notes.Core.Logging;
using Notes.Core.Session;
using Notes.Core.Settings;
using Notes.Core.World;

namespace Notes.App.Panels;

/// <summary>
/// «Развитие»: галочка «Вкладывать очки сам»; как бот распределит очки — под вещи класса, остальное в выносливость
/// (<see cref="StatSheet"/>) — в окне «Подробнее» (только смотреть); «Своя раскачка» — цели игрока, правятся в окне
/// (<see cref="StatPlanPanel"/>). Скиллы: галочка «Учить скиллы сам» и строка, что бот делает со скиллами (<see cref="SkillState"/>).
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
    private readonly Func<string, bool> _owns;
    private readonly Func<string> _server;
    private readonly Func<string, bool> _confirm;
    private readonly Func<HostStats, HostState, Task<AgentResult>> _invest;
    private readonly StatSpend _spend;
    private readonly Func<StatHold?> _hold;
    private string? _shown;
    // Окно «Своя раскачка» открыто
    private StatPlanPanel? _editing;

    public DevelopPanel(Func<BotSettings> settings, Action edited, Func<WorldState?>? world = null,
        Func<Func<InventoryItem, IEnumerable<string>>?>? addons = null, Func<bool>? running = null, Func<DevelopNote?>? note = null,
        Func<DevelopNote?>? skillNote = null, Func<(IReadOnlyList<GearInfo> All, Core.Profiles.RewardGearData Classes)?>? gear = null,
        Func<string, bool>? owns = null, Func<string>? server = null, Func<string, bool>? confirm = null,
        Func<HostStats, HostState, Task<AgentResult>>? invest = null, ILogger? log = null, Func<StatHold?>? hold = null)
    {
        _settings = settings;
        _edited = edited;
        _world = world ?? (() => null);
        _addons = addons ?? (() => null);
        _running = running ?? (() => false);
        _note = note ?? (() => null);
        _skillNote = skillNote ?? (() => null);
        _gear = gear ?? (() => null);
        _owns = owns ?? (_ => true);
        _server = server ?? (() => "");
        _confirm = confirm ?? (_ => true);
        _invest = invest ?? ((_, _) => Task.FromResult(new AgentResult(false, "клиент не подключён")));
        _hold = hold ?? (() => null);
        _spend = new StatSpend(log ?? NullLogger.Instance);
        Refresh();
    }

    /// <summary>Строка характеристики: числа текстом («—» — не знаем), полоски «свои» и «свои с прибавкой» в долях итога.</summary>
    public sealed record StatRow(string Name, Brush Color, string Game, string Own, string Target, string Add, bool Adds, string Final,
        double OwnPart, double ReachPart, string Progress);

    public sealed record LevelRow(string Level, string Strength, string Agility, string Vitality, string Energy, string Total, bool Current);

    public sealed record ChartLine(PointCollection Points, Brush Color, string Name, double LabelY);

    /// <summary>Отметка на графике: «вы здесь», уровень цели.</summary>
    public sealed record ChartMark(double X, string Text);

    public bool AutoStats
    {
        get => _settings().Develop.AutoStats;
        set
        {
            if (value == _settings().Develop.AutoStats || value && !Agreed(OwnPlan))
                return;
            _settings().Develop.AutoStats = value;
            _edited();
            OnPropertyChanged();
            Refresh();
        }
    }

    // Переключатель «Фулл-кон / Своя раскачка»: слушаем только включённую половину — погашенную WPF пишет и при смене вкладки,
    // в настройки прошлого персонажа
    public bool ByGear { get => !OwnPlan; set => Choose(value, own: false); }
    public bool OwnPlan { get => _settings().Develop.OwnPlan; set => Choose(value, own: true); }

    private void Choose(bool on, bool own)
    {
        if (!on || own == OwnPlan || !own && AutoStats && !Agreed(own: false))
            return;
        _settings().Develop.OwnPlan = own;
        _edited();
        Refresh();
    }

    // Накопленное уйдёт сразу и безвозвратно — спросить. Отказ — вернуть переключатели, когда WPF закончит со щелчком
    private bool Agreed(bool own)
    {
        var settings = _settings();
        var question = StatQuestions.Spend(settings.Develop, own, _world(), Character(), Sheet(), _server(), _running());
        if (question is null || _confirm(question) && ReferenceEquals(settings, _settings()))
            return true;
        System.Windows.Threading.Dispatcher.CurrentDispatcher.BeginInvoke(new Action(Rebind));
        return false;
    }

    // ---- «Вложить сейчас» ----

    public bool CanSpend => _spend.Ready;
    /// <summary>Что вложит кнопка, почему нельзя или чем кончилось; то же, что в строке бота, второй раз не пишем.</summary>
    public string SpendText => OwnPlan && _spend.Note.Text == Note ? "" : _spend.Note.Text;
    public bool HasSpendText => SpendText.Length > 0;
    public DevelopNoteKind SpendKind => _spend.Note.Kind;

    /// <summary>Вложить столько, сколько вложил бы бот; галочку не трогаем, без неё — спросить: вложенное не вернуть.</summary>
    public Task Spend()
        => _spend.Press(AutoStats ? null : _confirm, (add, world) => _invest(add, world.Host), Refresh);

    private StatSheet Sheet()
    {
        var gear = _gear();
        return StatSheet.Make(_settings().Develop, _world(), _addons(), _running(), _note(), gear?.All, gear?.Classes);
    }

    /// <summary>Подключён персонаж, чьи это настройки: раскачка — у каждого своя, общие настройки достались бы новым персонажам.</summary>
    public bool CanPlan { get; private set; }

    /// <summary>«К 70-му: сила 39, ловкость 5…» и остаток или нехватка — для карточки.</summary>
    public sealed record PlanLine(string Text, string State, DevelopNoteKind Kind);

    public IReadOnlyList<PlanLine> PlanLines { get; private set; } = [];
    public bool HasNoPlan => PlanLines.Count == 0;

    /// <summary>Правка целей в окне: в настройки уходит только по «Готово» — недописанное число бот не видит.</summary>
    public StatPlanPanel EditPlan()
    {
        var edited = _settings();
        return _editing = new StatPlanPanel(edited.Develop, _server(), () => ReferenceEquals(edited, _settings()), Character, goals =>
        {
            edited.Develop.StatGoals = goals;
            _edited();
            Refresh();
        });
    }

    public void EndEdit() => _editing = null;

    // Подключён чужой (настройки ещё прежнего) — как будто никого
    private StatNow? Character() => _world() is { } w && _owns(w.Host.Name) ? StatPlan.Now(w, _addons()) : null;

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
    /// <summary>Отметка «вы здесь» на графике; персонажа нет — пусто.</summary>
    public IReadOnlyList<ChartMark> ChartMarks { get; private set; } = [];
    public int ChartFrom => 1;
    public int ChartTo => StatSheet.MaxLevel;
    /// <summary>Последний столбец таблицы «по уровням».</summary>
    public string LevelsEnd => "всего";

    /// <summary>Выбор в окне ← настройки (сменился персонаж).</summary>
    public void Rebind()
    {
        OnPropertyChanged(nameof(AutoStats));
        OnPropertyChanged(nameof(OwnPlan));
        OnPropertyChanged(nameof(ByGear));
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
        var develop = _settings().Develop;
        CanPlan = _world() is { } world && _owns(world.Host.Name);
        var now = develop.OwnPlan ? Character() : null;
        if (CanPlan)
            StatPlan.KeepStart(develop, now, _server());
        PlanLines = !develop.OwnPlan ? []
            : now is null ? develop.StatGoals.Select(g => new PlanLine(PlanText(g), "", DevelopNoteKind.Idle)).ToList()
            : new StatPlan(develop.StatGoals, StatPlan.StartOf(develop, develop.StatGoals, now, _server()), now).Goals
                .Select(l => new PlanLine(PlanText(l.Goal), $"({l.Text})", l.Kind)).ToList();
        _editing?.Refresh();

        _spend.Look(CanPlan ? _world() : null, w =>
            StatStep.Of(develop, w, _addons(), () => _gear()?.All, _gear()?.Classes, _server()), _hold());
        var sheet = Sheet();
        var skill = !_settings().Develop.AutoSkills ? new DevelopNote("Выключено — скиллы учите сами", DevelopNoteKind.Idle)
            : !_running() ? new DevelopNote("Бот стоит — скиллы учу только в работе", DevelopNoteKind.Idle)
            : _skillNote() ?? new DevelopNote("Скиллы: жду своей очереди (вне боя и разговора с NPC)", DevelopNoteKind.Waiting);
        var key = string.Join("|", _spend.Ready, _spend.Note, develop.OwnPlan, CanPlan, string.Join(";", PlanLines), KeepMoneyHint, LearnEveryHint, skill.Text, skill.Kind, sheet.Problem, sheet.Level, sheet.Free, sheet.OwnUnknown, sheet.Next, sheet.Note,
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
        (Chart, ChartMarks) = Draw(sheet);
        OnPropertyChanged(string.Empty);
    }

    private static string PlanText(StatGoal g)
        => $"К {g.Level}-му: сила {g.Strength}, ловкость {g.Agility}, выносливость {g.Vitality}, интеллект {g.Energy} ";

    internal static readonly Dictionary<Stat, Brush> Colors = new()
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
    private static (IReadOnlyList<ChartLine>, IReadOnlyList<ChartMark>) Draw(StatSheet sheet)
    {
        if (!sheet.Floor.Known)
            return ([], []);
        var lines = Draw([.. Enumerable.Range(1, StatSheet.MaxLevel).Select(level => (level, StatSheet.Expected(level, sheet.Floor)))]);
        return (sheet.Lines.Select(l => lines[l.Stat] with { Name = l.Name.ToLowerInvariant() }).ToList(),
            sheet.Level is { } me ? [new ChartMark(ChartX(Math.Min(me, StatSheet.MaxLevel), 1, StatSheet.MaxLevel), $"{me} — вы здесь")] : []);
    }

    internal static double ChartX(int level, int from, int to)
        => ChartLeft + (level - from) / (double)Math.Max(1, to - from) * (ChartWidth - ChartLeft - ChartRight);

    /// <summary>Линия каждой характеристики по уровням <paramref name="steps"/> (подряд), без подписей.</summary>
    internal static Dictionary<Stat, ChartLine> Draw(IReadOnlyList<(int Level, HostStats Stats)> steps)
    {
        var (from, to) = (steps[0].Level, steps[steps.Count - 1].Level);
        var top = Math.Max(1, steps.Max(s => Colors.Keys.Max(stat => StatBuild.Of(s.Stats, stat))));
        double Y(int value) => ChartTop + (1 - value / (double)top) * (ChartHeight - ChartTop - ChartBottom);
        return Colors.ToDictionary(c => c.Key, c =>
        {
            var points = new PointCollection(steps.Select(s => new Point(ChartX(s.Level, from, to), Y(StatBuild.Of(s.Stats, c.Key)))));
            points.Freeze();
            return new ChartLine(points, c.Value, "", Y(StatBuild.Of(steps[steps.Count - 1].Stats, c.Key)) - 14);
        });
    }
}
