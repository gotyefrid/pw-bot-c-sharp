using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using Notes.App.Mvvm;
using Notes.Core.Brain;
using Notes.Core.Brain.Develop;
using Notes.Core.Settings;
using Notes.Core.World;

namespace Notes.App.Panels;

/// <summary>
/// Окно «Ограничения скиллов»: бот учит все скиллы класса, кроме строк таблицы — «0» не учить, число — не выше. Строки — в настройках
/// персонажа (<see cref="DevelopSettings.SkillLimits"/>), правки уходят сразу. Выбор скилла — из скиллов класса персонажа (из игры).
/// «Добавить все» — остальные скиллы класса с нынешним уровнем. Фильтр по названию только прячет строки.
/// </summary>
public sealed class SkillLimitsPanel : ObservableObject
{
    private readonly Func<BotSettings> _settings;
    private readonly Action _edited;
    private readonly Func<WorldState?> _world;
    private readonly Func<int, IReadOnlyList<TeachSkill>> _classSkills;
    private readonly Func<int, ImageSource?> _image;
    private IReadOnlyList<TeachSkill> _skills = [];
    private string? _picked;
    private string? _pickedText;
    private int _newMax;
    private string _filter = "";

    public SkillLimitsPanel(Func<BotSettings> settings, Action edited, Func<WorldState?> world,
        Func<int, IReadOnlyList<TeachSkill>> classSkills, Func<int, ImageSource?> image)
    {
        (_settings, _edited, _world, _classSkills, _image) = (settings, edited, world, classSkills, image);
        Add = new RelayCommand(AddPicked, () => Picked is not null);
        AddAll = new RelayCommand(AddMissing, () => Missing is null);
        RemoveAll = new RelayCommand(ClearLimits, () => _settings().Develop.SkillLimits.Count > 0);
        CollectionViewSource.GetDefaultView(Rows).Filter = row => Matches(((Row)row).Name);
        Remove = new RelayCommand<Row>(row =>
        {
            if (row is null)
                return;
            _settings().Develop.SkillLimits.Remove(row.Limit);
            _edited();
            // Только эта строка: таблица заново — прокрутка прыгнет в начало
            Rows.Remove(row);
            FillChoices(_world());
            OnPropertyChanged(string.Empty);
        });
    }

    public sealed class Row(SkillLimitsPanel owner, SkillLimit limit, ImageSource? icon, string learned) : ObservableObject
    {
        public SkillLimit Limit => limit;
        public ImageSource? Icon => icon;
        public string Name => limit.Name.Length > 0 ? limit.Name : $"скилл {limit.Skill}";
        public string Learned => learned;

        public int MaxLevel
        {
            get => limit.MaxLevel;
            set
            {
                value = Math.Max(0, Math.Min(99, value));
                if (value == limit.MaxLevel)
                    return;
                limit.MaxLevel = value;
                owner._edited();
                OnPropertyChanged();
                OnPropertyChanged(nameof(Meaning));
            }
        }

        public string Meaning => limit.MaxLevel == 0 ? "не учить" : $"не выше {limit.MaxLevel}";
    }

    public ObservableCollection<Row> Rows { get; } = new();
    public ObservableCollection<PickOption> Choices { get; } = new();
    public ICommand Add { get; }
    public ICommand AddAll { get; }
    public ICommand RemoveAll { get; }
    public ICommand Remove { get; }

    /// <summary>Вопрос перед «Удалить все» — поверх окна таблицы, а не главного: ставит тот, кто открыл окно.</summary>
    public IDialogs? Dialogs { get; set; }

    /// <summary>ID выбранного скилла (<see cref="PickOption.Name"/>).</summary>
    public string? Picked
    {
        get => _picked;
        set => SetProperty(ref _picked, value);
    }

    /// <summary>Подпись выбранного: её пишет список, а сбрасывать надо вместе с выбором — иначе после «Добавить» останется прежний скилл.</summary>
    public string? PickedText
    {
        get => _pickedText;
        set => SetProperty(ref _pickedText, value);
    }

    public int NewMax
    {
        get => _newMax;
        set => SetProperty(ref _newMax, Math.Max(0, Math.Min(99, value)));
    }

    /// <summary>Часть названия: в таблице видны только подходящие строки. На настройки и «Добавить все» не влияет.</summary>
    public string Filter
    {
        get => _filter;
        set
        {
            if (!SetProperty(ref _filter, value))
                return;
            CollectionViewSource.GetDefaultView(Rows).Refresh();
            OnPropertyChanged(nameof(NothingFound));
        }
    }

    private bool Matches(string name) => name.IndexOf(_filter.Trim(), StringComparison.CurrentCultureIgnoreCase) >= 0;

    /// <summary>Скиллы класса или уровни не прочитаны (персонаж не подключён, описания грузятся) — почему нечего выбрать и добавить.</summary>
    public string? Missing { get; private set; }
    public bool HasMissing => Missing is not null;
    public bool Empty => Rows.Count == 0;
    public bool NothingFound => !Empty && !Rows.Any(r => Matches(r.Name));

    public string AddAllHint => Missing
        ?? "Добавить остальные скиллы класса: изученные — с нынешним уровнем, неизученные — с 0. Бот не будет их учить, пока не поднимете уровень. Строки, которые уже стоят, не меняются";

    /// <summary>Подпись кнопки в карточке.</summary>
    public string Title => _settings().Develop.SkillLimits.Count is var n and > 0 ? $"Ограничения… ({n})" : "Ограничения…";

    /// <summary>Таблица и выбор ← настройки и снимок (открыли окно, сменился персонаж).</summary>
    public void Observe()
    {
        var w = _world();
        _skills = w?.Host.Class is { } cls ? _classSkills(cls) : [];
        Missing = WhyMissing(w, _skills);
        Rows.Clear();
        foreach (var limit in _settings().Develop.SkillLimits)
            Rows.Add(new Row(this, limit, _image(limit.Skill), Learned(w, limit.Skill)));
        FillChoices(w);
        OnPropertyChanged(string.Empty);
        CommandManager.InvalidateRequerySuggested();
    }

    /// <summary>Пока окно открыто: персонаж подключился, отключился или скиллы дочитались — показать заново; иначе ничего не трогать.</summary>
    public void Refresh()
    {
        var w = _world();
        if (WhyMissing(w, w?.Host.Class is { } cls ? _classSkills(cls) : []) != Missing)
            Observe();
    }

    // Ни одного скилла у персонажа не бывает: пустой список — ещё не прочитан, а не «всё не выучено»
    private static string? WhyMissing(WorldState? w, IReadOnlyList<TeachSkill> skills)
        => w?.Host.Class is null ? "Подключите персонажа — список скиллов класса берётся из игры"
            : skills.Count == 0 ? "Список скиллов класса не прочитан: описания скиллов ещё грузятся или на этом сервере не найдены"
            : w.Skills.Count == 0 ? "Уровни скиллов персонажа ещё не прочитаны — подождите, пока он войдёт в мир" : null;

    private static string Learned(WorldState? w, int id)
        => w?.LearnedSkill(id) is { Level: > 0 } s ? $"сейчас ур. {s.Level}" : w is null || w.Skills.Count == 0 ? "" : "не выучен";

    private void FillChoices(WorldState? w)
    {
        var limited = new HashSet<int>(_settings().Develop.SkillLimits.Select(l => l.Skill));
        Choices.Clear();
        foreach (var skill in _skills.Where(s => !limited.Contains(s.Id)).OrderBy(s => s.Name, StringComparer.CurrentCulture))
            Choices.Add(new PickOption(skill.Id.ToString(), Learned(w, skill.Id) is { Length: > 0 } learned ? $"{skill.Name} — {learned}" : skill.Name, _image(skill.Id)));
        Picked = PickedText = null;
    }

    private void AddMissing()
    {
        // Уровни — из снимка на момент нажатия: персонаж мог отключиться, а бот — выучить ещё
        Observe();
        if (Missing is not null || _world() is not { } w)
            return;
        var limits = _settings().Develop.SkillLimits;
        limits.AddRange(DevelopBehavior.MissingLimits(_skills, limits, w));
        Changed();
    }

    private void ClearLimits()
    {
        var limits = _settings().Develop.SkillLimits;
        if (Dialogs?.AskYesNo($"Удалить все ограничения (строк: {limits.Count})?\n\nБот снова сможет учить все скиллы. Вернуть выставленные пределы не получится.") != true)
            return;
        // Пока спрашивали, в клиент мог войти другой персонаж: удаляли не его строки
        if (!ReferenceEquals(limits, _settings().Develop.SkillLimits))
            return;
        limits.Clear();
        Changed();
    }

    private void AddPicked()
    {
        if (_skills.FirstOrDefault(s => s.Id.ToString() == Picked) is not { } pick)
            return;
        // Первой: таблица строится заново с начала, в конце сотен строк новую не видно
        _settings().Develop.SkillLimits.Insert(0, new SkillLimit { Skill = pick.Id, Name = pick.Name, MaxLevel = NewMax });
        // Новая строка не должна остаться спрятанной
        if (!Matches(pick.Name))
            Filter = "";
        Changed();
    }

    private void Changed()
    {
        _edited();
        Observe();
    }
}
