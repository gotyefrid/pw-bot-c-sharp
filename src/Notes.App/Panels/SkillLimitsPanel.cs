using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows.Input;
using System.Windows.Media;
using Notes.App.Mvvm;
using Notes.Core.Brain.Develop;
using Notes.Core.Settings;
using Notes.Core.World;

namespace Notes.App.Panels;

/// <summary>
/// Окно «Ограничения скиллов»: бот учит все скиллы класса, кроме строк таблицы — «0» не учить, число — не выше. Строки — в настройках
/// персонажа (<see cref="DevelopSettings.SkillLimits"/>), правки уходят сразу. Выбор скилла — из скиллов класса персонажа (из игры).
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

    public SkillLimitsPanel(Func<BotSettings> settings, Action edited, Func<WorldState?> world,
        Func<int, IReadOnlyList<TeachSkill>> classSkills, Func<int, ImageSource?> image)
    {
        (_settings, _edited, _world, _classSkills, _image) = (settings, edited, world, classSkills, image);
        Add = new RelayCommand(AddPicked, () => Picked is not null);
        Remove = new RelayCommand<Row>(row =>
        {
            if (row is null)
                return;
            _settings().Develop.SkillLimits.Remove(row.Limit);
            Changed();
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
    public ICommand Remove { get; }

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

    /// <summary>Скиллов класса нет (персонаж не подключён или описания не прочитаны) — почему нечего выбрать.</summary>
    public string? Missing { get; private set; }
    public bool HasMissing => Missing is not null;
    public bool Empty => Rows.Count == 0;

    /// <summary>Подпись кнопки в карточке.</summary>
    public string Title => _settings().Develop.SkillLimits.Count is var n and > 0 ? $"Ограничения… ({n})" : "Ограничения…";

    /// <summary>Таблица и выбор ← настройки и снимок (открыли окно, сменился персонаж).</summary>
    public void Observe()
    {
        var w = _world();
        var skills = _skills = w?.Host.Class is { } cls ? _classSkills(cls) : [];
        Missing = w?.Host.Class is null ? "Подключите персонажа — список скиллов класса берётся из игры"
            : skills.Count == 0 ? "Список скиллов класса не прочитан: описания скиллов ещё грузятся или на этом сервере не найдены" : null;
        string Learned(int id) => w?.LearnedSkill(id) is { Level: > 0 } s ? $"сейчас ур. {s.Level}" : w is null ? "" : "не выучен";

        var limits = _settings().Develop.SkillLimits;
        Rows.Clear();
        foreach (var limit in limits)
            Rows.Add(new Row(this, limit, _image(limit.Skill), Learned(limit.Skill)));
        Choices.Clear();
        foreach (var skill in skills.Where(s => limits.All(l => l.Skill != s.Id)).OrderBy(s => s.Name, StringComparer.CurrentCulture))
            Choices.Add(new PickOption(skill.Id.ToString(), Learned(skill.Id) is { Length: > 0 } learned ? $"{skill.Name} — {learned}" : skill.Name, _image(skill.Id)));
        Picked = PickedText = null;
        OnPropertyChanged(string.Empty);
    }

    private void AddPicked()
    {
        if (_skills.FirstOrDefault(s => s.Id.ToString() == Picked) is not { } pick)
            return;
        _settings().Develop.SkillLimits.Add(new SkillLimit { Skill = pick.Id, Name = pick.Name, MaxLevel = NewMax });
        Changed();
    }

    private void Changed()
    {
        _edited();
        Observe();
    }
}
