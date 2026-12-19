using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows.Input;
using Notes.App.Mvvm;
using Notes.Core.Brain;
using Notes.Core.Profiles;
using Notes.Core.Settings;
using Notes.Core.World;

namespace Notes.App.Panels;

/// <summary>
/// Карточка «Лечение пати» (лекарь в заданиях группой): строки «скилл + порог HP» сверху вниз, как связка — бот берёт первую
/// подходящую (<see cref="PartyHeal"/>). Своих строк нет — бот лечит строками сервера, они показаны текстом. Видна, когда у перса
/// выучен лечащий или воскрешающий скилл сервера или уже есть свои строки.
/// </summary>
public sealed class HealPanel : ObservableObject
{
    private readonly Func<BotSettings> _settings;
    private readonly Func<WorldState?> _world;
    private readonly Func<ServerProfile> _profile;
    private readonly Action _edited;
    private bool _visible;

    public HealPanel(Func<BotSettings> settings, Func<WorldState?> world, Func<ServerProfile> profile, Action edited)
    {
        _settings = settings;
        _world = world;
        _profile = profile;
        _edited = edited;
        AddRowCommand = new RelayCommand(AddRow);
        TakeDefaultsCommand = new RelayCommand(TakeDefaults, () => Heal.Rows.Count == 0 && Skills.Heal.Count > 0);
    }

    private PartyHealSettings Heal => _settings().PartyHeal;
    private ClassSkills Skills => _profile().Data.Skills;

    public ObservableCollection<HealLine> Rows { get; } = new();

    /// <summary>
    /// Скиллы на выбор: выученные, кроме атак и проклятий (лечащие сервера — первыми); скилл строки, которого у перса нет или
    /// который бьёт врага, — с пометкой.
    /// </summary>
    public ObservableCollection<PickOption> SkillChoices { get; } = new();

    public ICommand AddRowCommand { get; }
    public ICommand TakeDefaultsCommand { get; }

    /// <summary>Своих строк нет — чем лечит бот (строки сервера); есть — null.</summary>
    public string? DefaultsText => Heal.Rows.Count > 0 ? null
        : Skills.Heal.Count == 0 ? "Своих строк нет — бот не лечит"
        : "Своих строк нет — бот лечит строками сервера: " + string.Join("; ", Skills.Heal.Select(h => $"{SkillName(h.Skill)} — ниже {h.Below} %"));

    /// <summary>Своих строк нет — бот лечит строками сервера.</summary>
    public bool UsesDefaults => Heal.Rows.Count == 0;

    public bool Visible { get => _visible; private set => SetProperty(ref _visible, value); }

    /// <summary>Строки ← настройки (при запуске и смене персонажа).</summary>
    public void Load()
    {
        LoadSkills();
        Rows.Clear();
        foreach (var row in Heal.Rows)
            Rows.Add(new HealLine(row, SkillChoices, RowEdited, Remove));
        Refresh();
    }

    /// <summary>Новый снимок: список скиллов (если поменялся) и видна ли карточка.</summary>
    public void Observe()
    {
        if (LoadSkills())
            foreach (var line in Rows)
                line.Reselect();
        Refresh();
    }

    // Список скиллов ← снимок и строки; true — пересобран
    private bool LoadSkills()
    {
        var learned = _world()?.Skills ?? [];
        var heal = new HashSet<int>(Skills.Heal.Select(h => h.Skill));
        var usable = learned.Where(s => !s.Kind.HitsEnemy()).ToList();
        var choices = usable.OrderBy(s => heal.Contains(s.Id) ? 0 : 1).Select(s => new PickOption(s.Id.ToString(), SkillName(s.Id))).ToList();
        foreach (var row in Heal.Rows.Where(r => !usable.Any(s => s.Id == r.SkillId)).GroupBy(r => r.SkillId).Select(g => g.First()))
            choices.Add(new PickOption(row.SkillId.ToString(), learned.Any(s => s.Id == row.SkillId) ? $"{row.Title} — бьёт врага, не лечит" : $"{row.Title} — не выучен"));
        if (choices.SequenceEqual(SkillChoices))
            return false;
        SkillChoices.Clear();
        foreach (var choice in choices)
            SkillChoices.Add(choice);
        return true;
    }

    private void Refresh()
    {
        var learned = _world()?.Skills;
        Visible = Heal.Rows.Count > 0
                  || learned is not null && learned.Any(s => Skills.Heal.Any(h => h.Skill == s.Id) || Skills.Revive.Contains(s.Id));
        OnPropertyChanged(nameof(DefaultsText));
        OnPropertyChanged(nameof(UsesDefaults));
    }

    private string SkillName(int id)
        => _world()?.Skill(id)?.Name is { Length: > 0 } name ? $"«{name}»" : $"скилл {id}";

    // Новая строка: первый выученный лечащий скилл сервера, нет — первый выученный
    private void AddRow()
    {
        if (SkillChoices.FirstOrDefault(c => !c.Text.EndsWith("не выучен", StringComparison.Ordinal) && !c.Text.EndsWith("не лечит", StringComparison.Ordinal)) is not { } skill)
            return;
        Heal.Rows.Add(new HealRow { SkillId = int.Parse(skill.Name), SkillName = skill.Text.Trim('«', '»') });
        _edited();
        Load();
    }

    // Строки сервера — в свои, чтобы поправить
    private void TakeDefaults()
    {
        Heal.Rows.AddRange(PartyHeal.Rows(Heal, Skills).Select(r => new HealRow { SkillId = r.SkillId, SkillName = _world()?.Skill(r.SkillId)?.Name ?? "", Below = r.Below }));
        _edited();
        Load();
    }

    private void Remove(HealLine line)
    {
        Heal.Rows.Remove(line.Row);
        _edited();
        Load();
    }

    private void RowEdited()
    {
        _edited();
        Refresh();
    }
}

/// <summary>Строка лечения в карточке: скилл, порог HP участника, включена ли.</summary>
public sealed class HealLine : ObservableObject
{
    private readonly Action _edited;

    public HealLine(HealRow row, ObservableCollection<PickOption> choices, Action edited, Action<HealLine> remove)
    {
        Row = row;
        Choices = choices;
        _edited = edited;
        RemoveCommand = new RelayCommand(() => remove(this));
    }

    public HealRow Row { get; }
    public ObservableCollection<PickOption> Choices { get; }
    public ICommand RemoveCommand { get; }

    public string Skill
    {
        get => Row.SkillId.ToString();
        set
        {
            if (value is null || !int.TryParse(value, out var id) || id == Row.SkillId)
                return;
            Row.SkillId = id;
            Row.SkillName = Choices.FirstOrDefault(c => c.Name == value)?.Text.Trim('«', '»') ?? "";
            _edited();
        }
    }

    public int Below
    {
        get => Row.Below;
        set
        {
            var below = Math.Max(1, Math.Min(100, value));
            if (below == Row.Below)
                return;
            Row.Below = below;
            _edited();
        }
    }

    public bool Enabled
    {
        get => Row.Enabled;
        set
        {
            if (value == Row.Enabled)
                return;
            Row.Enabled = value;
            _edited();
        }
    }

    /// <summary>Список скиллов пересобран — окно сбросило выбор: показать снова.</summary>
    public void Reselect() => OnPropertyChanged(nameof(Skill));
}
