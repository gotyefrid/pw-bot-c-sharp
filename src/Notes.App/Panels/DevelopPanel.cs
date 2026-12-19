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
/// «Развитие»: какой сценарий очков у персонажа — «не выбран» и сценарии его класса (класса ещё не знаем — все). Выбранный, которого
/// нет в файле или он другого класса, остаётся в списке с пометкой.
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

    /// <summary>Выбор в окне ← настройки (сменился персонаж).</summary>
    public void Rebind()
    {
        Fill();
        OnPropertyChanged(nameof(StatBuild));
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
        var all = Core.Brain.Develop.StatBuilds.Default.All;
        var chosen = _settings().Develop.StatBuild;
        var list = new List<BuildChoice> { new("", "Не выбран — очки не вкладывать") };
        list.AddRange(all.Where(b => _class is null || b.Class == _class).Select(b => new BuildChoice(b.Id, b.Name)));
        if (chosen.Length > 0 && list.All(c => c.Value != chosen))
            list.Add(new BuildChoice(chosen, all.FirstOrDefault(b => b.Id == chosen) is { } other ? $"{other.Name} — другой класс" : $"{chosen} — нет в файле"));
        if (list.SequenceEqual(StatBuilds))
            return;
        _syncing = true;
        try
        {
            StatBuilds.Clear();
            foreach (var choice in list)
                StatBuilds.Add(choice);
        }
        finally
        {
            _syncing = false;
        }
        OnPropertyChanged(nameof(StatBuild));
    }
}
