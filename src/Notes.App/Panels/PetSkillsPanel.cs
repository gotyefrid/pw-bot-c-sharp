using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows.Input;
using System.Windows.Media;
using Notes.App.Mvvm;
using Notes.Core.Logging;
using Notes.Core.Settings;
using Notes.Core.World;

namespace Notes.App.Panels;

/// <summary>
/// Окно «Скиллы пета»: строки по порядку — скилл пета, условия, как часто (как у связки скиллов, но без «ждать»). Бот смотрит
/// строки сверху вниз и жмёт первую подходящую (<see cref="Core.Brain.PetSkillBehavior"/>). Строки — в настройках персонажа,
/// не общие. Скиллы на выбор — петов из всех клеток: строки годятся для разных петов. Строка правится в окне строки связки
/// (<see cref="ComboRowDraft"/>). О правке говорит модели окна (та сохраняет и отдаёт боту).
/// </summary>
public sealed class PetSkillsPanel : ObservableObject
{
    private const string NotOnPets = "нет у петов";

    private readonly Func<BotSettings> _settings;
    private readonly Func<WorldState?> _world;
    private readonly Func<int, ImageSource?> _icon;
    private readonly Func<IReadOnlyList<PickOption>> _buffs;
    private readonly ILogger _log;
    private readonly Action _edited;
    private ComboLine? _selectedRow;
    private ComboRowDraft? _editing;

    /// <param name="settings">Настройки текущего персонажа (меняются при смене персонажа).</param>
    /// <param name="world">Последний снимок; null — мир не читается (скиллы — только из строк, без иконок).</param>
    /// <param name="icon">Картинка иконки скилла; null — нет.</param>
    /// <param name="edited">Правка настроек из этого окна.</param>
    /// <param name="buffs">Бафы клиента — для условия «баф/дебаф у цели».</param>
    public PetSkillsPanel(Func<BotSettings> settings, Func<WorldState?> world, Func<int, ImageSource?> icon, ILogger log, Action edited,
        Func<IReadOnlyList<PickOption>> buffs)
    {
        _buffs = buffs;
        _settings = settings;
        _world = world;
        _icon = icon;
        _log = log;
        _edited = edited;
        AddRowCommand = new RelayCommand(AddRow, () => SkillChoices.Count > 0);
        EditRowCommand = new RelayCommand(EditSelected, () => SelectedRow is not null);
        RemoveRowCommand = new RelayCommand(RemoveRow, () => SelectedRow is not null);
        RowUpCommand = new RelayCommand(() => MoveRow(-1), () => SelectedRow is { } r && Rows.IndexOf(r) > 0);
        RowDownCommand = new RelayCommand(() => MoveRow(1), () => SelectedRow is { } r && Rows.IndexOf(r) is var i && i >= 0 && i < Rows.Count - 1);
    }

    private PetSettings Pet => _settings().Pet;

    /// <summary>Окно строки: показать черновик поверх окна скиллов пета (пока оно открыто); null — окна нет.</summary>
    public Action<ComboRowDraft>? EditRequested { get; set; }

    /// <summary>Строки по порядку.</summary>
    public ObservableCollection<ComboLine> Rows { get; } = new();

    public ICommand AddRowCommand { get; }
    public ICommand EditRowCommand { get; }
    public ICommand RemoveRowCommand { get; }
    public ICommand RowUpCommand { get; }
    public ICommand RowDownCommand { get; }

    public ComboLine? SelectedRow { get => _selectedRow; set => SetProperty(ref _selectedRow, value); }

    /// <summary>Скиллы петов из клеток (и для строки, и для проверок «скилл готов»); скиллы строк, которых нет ни у кого, — с пометкой.</summary>
    public ObservableCollection<ComboSkillChoice> SkillChoices { get; } = new();

    /// <summary>Строки в окне ← настройки персонажа (при запуске и смене персонажа).</summary>
    public void Load() => LoadRows();

    /// <summary>Новый снимок: скиллы петов и иконки (пересобираются, только если что-то поменялось).</summary>
    public void Observe() => LoadSkills();

    private void LoadRows(int? select = null)
    {
        var at = select ?? (SelectedRow is { } selected ? Rows.IndexOf(selected) : -1);
        Rows.Clear();
        var rows = Pet.Skills;
        for (var i = 0; i < rows.Count; i++)
            Rows.Add(new ComboLine(i + 1, rows[i], RowsEdited));
        LoadSkills(force: true);
        SelectedRow = at >= 0 && at < Rows.Count ? Rows[at] : null;
    }

    // Список скиллов ← снимок (скиллы петов всех клеток) и строки; пересобран — перечитать выбор в окне
    private void LoadSkills(bool force = false)
    {
        var world = _world();
        var known = world?.Pet?.Cages.SelectMany(c => c.Skills).ToList();
        var inGame = known is not null;
        var choices = ComboEditing.Skills(known, Pet.Skills)
            .Select(s => new ComboSkillChoice(s.Id, s.Name, inGame ? _icon(s.Id) : null, s.Missing, NotOnPets)).ToList();
        var changed = !choices.SequenceEqual(SkillChoices);
        if (changed)
        {
            SkillChoices.Clear();
            foreach (var choice in choices)
                SkillChoices.Add(choice);
        }
        if (!changed && !force)
            return;

        foreach (var line in Rows)
            line.Show(SkillChoices.FirstOrDefault(s => s.Id == line.Row.SkillId));
        _editing?.Reselect();
    }

    private void RowsEdited() => _edited();

    /// <summary>Править выбранную строку в её окне: скилл, условия, как часто (двойной щелчок по строке или карандаш).</summary>
    public void EditSelected()
    {
        if (SelectedRow is not { } line || EditRequested is not { } edit)
            return;

        var row = line.Row;
        var draft = new ComboRowDraft(Rows.IndexOf(line) + 1, row, SkillChoices, SkillChoices, edited =>
        {
            ComboEditing.Apply(row, edited);
            _log.Info($"Строка {Pet.Skills.IndexOf(row) + 1} скиллов пета изменена: {row.Title}, когда {ComboEditing.ConditionsText(row)}, "
                      + ComboEditing.RepeatText(row));
            line.Refresh();
            RowsEdited();
            LoadSkills();
            line.Show(SkillChoices.FirstOrDefault(s => s.Id == row.SkillId));
            return null;
        }, pet: true, buffs: _buffs);
        _editing = draft;
        try
        {
            edit(draft);
        }
        finally
        {
            _editing = null;
        }
    }

    // Новая строка в конце: скилл пета, которого ещё нет в строках (все есть — первый)
    private void AddRow()
    {
        var used = new HashSet<int>(Pet.Skills.Select(r => r.SkillId));
        var skill = SkillChoices.FirstOrDefault(s => !s.Missing && !used.Contains(s.Id)) ?? SkillChoices.FirstOrDefault();
        if (skill is null)
            return;

        Pet.Skills.Add(new ComboRow { SkillId = skill.Id, SkillName = skill.Name });
        RowsEdited();
        LoadRows(select: Pet.Skills.Count - 1);
    }

    private void RemoveRow()
    {
        if (SelectedRow is not { } line)
            return;
        var at = Rows.IndexOf(line);
        Pet.Skills.Remove(line.Row);
        RowsEdited();
        LoadRows(select: Math.Min(at, Pet.Skills.Count - 1));
    }

    private void MoveRow(int step)
    {
        if (SelectedRow is not { } line)
            return;
        var to = ComboEditing.Move(Pet.Skills, Pet.Skills.IndexOf(line.Row), step);
        if (to < 0)
            return;
        RowsEdited();
        LoadRows(select: to);
    }
}
