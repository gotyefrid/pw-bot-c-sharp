using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using Notes.App.Mvvm;
using Notes.Core.Brain.Develop;
using Notes.Core.Settings;
using Notes.Core.World;

namespace Notes.App.Panels;

/// <summary>
/// «Развитие»: какие сценарии очков и скиллов у персонажа — «не выбран» и сценарии его класса (класса ещё не знаем — все). Выбранный,
/// которого нет в файле или он другого класса, остаётся в списке с пометкой.
/// </summary>
public sealed class DevelopPanel : ObservableObject
{
    private readonly Func<BotSettings> _settings;
    private readonly Action _edited;
    private bool _syncing;
    private int? _class;

    public DevelopPanel(Func<BotSettings> settings, Action edited)
    {
        _settings = settings;
        _edited = edited;
        Fill();
    }

    public sealed record BuildChoice(string Value, string Title);

    public ObservableCollection<BuildChoice> StatBuilds { get; } = new();
    public ObservableCollection<BuildChoice> SkillBuilds { get; } = new();

    // Пока список пересобирается — null: окно, сбросив выбор, перечитает его после пересборки (как у банок)
    public string? StatBuild
    {
        get => _syncing ? null : _settings().Develop.StatBuild;
        set
        {
            if (_syncing || value is null || value == _settings().Develop.StatBuild)
                return;
            _settings().Develop.StatBuild = value;
            _edited();
        }
    }

    public string? SkillBuild
    {
        get => _syncing ? null : _settings().Develop.SkillBuild;
        set
        {
            if (_syncing || value is null || value == _settings().Develop.SkillBuild)
                return;
            _settings().Develop.SkillBuild = value;
            _edited();
        }
    }

    /// <summary>Выбор в окне ← настройки (сменился персонаж).</summary>
    public void Rebind()
    {
        Fill();
        OnPropertyChanged(nameof(StatBuild));
        OnPropertyChanged(nameof(SkillBuild));
    }

    /// <summary>Класс персонажа ← снимок.</summary>
    public void Observe(WorldState w)
    {
        if (w.Host.Class == _class)
            return;
        _class = w.Host.Class;
        Fill();
    }

    private void Fill()
    {
        Fill(StatBuilds, nameof(StatBuild), "Не выбран — очки не вкладывать", _settings().Develop.StatBuild,
            Core.Brain.Develop.StatBuilds.Default.All.Select(b => (b.Id, b.Name, b.Class)));
        Fill(SkillBuilds, nameof(SkillBuild), "Не выбран — скиллы не учить", _settings().Develop.SkillBuild,
            Core.Brain.Develop.SkillBuilds.Default.All.Select(b => (b.Id, b.Name, b.Class)));
    }

    private void Fill(ObservableCollection<BuildChoice> target, string property, string none, string chosen, IEnumerable<(string Id, string Name, int Class)> builds)
    {
        var all = builds.ToList();
        var list = new List<BuildChoice> { new("", none) };
        list.AddRange(all.Where(b => _class is null || b.Class == _class).Select(b => new BuildChoice(b.Id, b.Name)));
        if (chosen.Length > 0 && list.All(c => c.Value != chosen))
            list.Add(new BuildChoice(chosen, all.FirstOrDefault(b => b.Id == chosen) is { Id: not null } other ? $"{other.Name} — другой класс" : $"{chosen} — нет в файле"));
        if (list.SequenceEqual(target))
            return;
        _syncing = true;
        try
        {
            target.Clear();
            foreach (var choice in list)
                target.Add(choice);
        }
        finally
        {
            _syncing = false;
        }
        OnPropertyChanged(property);
    }
}
