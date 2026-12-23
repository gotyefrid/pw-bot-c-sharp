using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using Notes.App.Mvvm;
using Notes.Core.Brain.Quests;
using Notes.Core.Settings;
using Notes.Core.World;

namespace Notes.App.Panels;

/// <summary>
/// Вкладка «Задания» публичной сборки: подготовленные квесты сервера (<see cref="PreparedQuests"/>) с переключателями, по порядку
/// каталога. Включённые — в настройках персонажа (<see cref="QuestSettings.Prepared"/>), при «Старт» из них собирается очередь.
/// Состояние строки решает ядро (<see cref="PreparedView"/>); окно только показывает.
/// </summary>
public sealed class PreparedPanel : ObservableObject
{
    private readonly Func<BotSettings> _settings;
    private readonly Action _edited;
    private readonly Func<string> _server;
    private readonly Func<PreparedFacts> _facts;
    private string _shownServer = "";
    private DateTime _refreshedAt;
    // Чаще не пересчитываем: снимки идут несколько раз в секунду
    private static readonly TimeSpan RefreshGap = TimeSpan.FromSeconds(1);

    /// <param name="facts">Что сейчас: снимок, бот работает, ответ игры «можно взять», заметки очереди, названия предметов.</param>
    public PreparedPanel(Func<BotSettings> settings, Action edited, Func<string> server, Func<PreparedFacts> facts)
    {
        (_settings, _edited, _server, _facts) = (settings, edited, server, facts);
    }

    public ObservableCollection<PreparedRow> Rows { get; } = [];

    public bool HasRows => Rows.Count > 0;

    /// <summary>Подпись под списком.</summary>
    public string Footer => _facts().Running ? "Пока ждёт награду, бот делает следующий квест. Включить или выключить — после «Стоп»"
        : "Бот сделает включённые квесты сверху вниз и остановится";

    /// <summary>
    /// Переключатели открыты, пока бот стоит: очередь собирается при «Старт», и на ходу переключатель не менял бы ни очередь, ни защиту
    /// камней от продажи и банка.
    /// </summary>
    public bool CanToggle => !_facts().Running;

    /// <summary>Новый снимок — пересчитать не чаще раза в секунду.</summary>
    public void Observe()
    {
        if (DateTime.UtcNow - _refreshedAt >= RefreshGap)
            Refresh();
    }

    /// <summary>Пересчитать строки (сменился персонаж, сервер, переключатель, бот встал).</summary>
    public void Refresh()
    {
        _refreshedAt = DateTime.UtcNow;
        var server = _server();
        if (server != _shownServer)
        {
            _shownServer = server;
            Rows.Clear();
            foreach (var quest in PreparedQuests.Embedded.For(server))
                Rows.Add(new PreparedRow(quest, Toggle));
            OnPropertyChanged(nameof(HasRows));
        }
        var facts = _facts();
        var on = _settings().Quests.Prepared;
        var checks = facts.Checks(Rows.SelectMany(r => facts.World is { } w ? PreparedQuests.Todo(r.Quest, w.Quests, w.Host.Level) : []).ToList());
        foreach (var row in Rows)
        {
            var enabled = on.Contains(row.Quest.Key, StringComparer.OrdinalIgnoreCase);
            row.Show(enabled, PreparedView.State(row.Quest, enabled, facts.World, facts.Running, checks, facts.Notes, facts.ItemName, facts.CanMake));
        }
        OnPropertyChanged(nameof(Footer));
        OnPropertyChanged(nameof(CanToggle));
    }

    private void Toggle(PreparedRow row, bool on)
    {
        if (!CanToggle)
        {
            Refresh();
            return;
        }
        var settings = _settings().Quests;
        var keys = settings.Prepared.Where(k => !string.Equals(k, row.Quest.Key, StringComparison.OrdinalIgnoreCase)).ToList();
        if (on)
            keys.Add(row.Quest.Key);
        settings.Prepared = keys;
        _edited();
        Refresh();
    }
}

/// <summary>Что знает окно сейчас — для строк вкладки «Задания».</summary>
public sealed record PreparedFacts(WorldState? World, bool Running, Func<IReadOnlyList<int>, IReadOnlyDictionary<int, uint>?> Checks,
    IReadOnlyDictionary<int, string> Notes, Func<uint, string?> ItemName, bool CanMake);

/// <summary>Строка вкладки «Задания»: переключатель, название с уровнями, состояние.</summary>
public sealed class PreparedRow : ObservableObject
{
    private readonly Action<PreparedRow, bool> _toggle;
    private bool _on;
    private string _text = "";
    private string? _hint;
    private PreparedTone _tone;

    public PreparedRow(PreparedQuest quest, Action<PreparedRow, bool> toggle) => (Quest, _toggle) = (quest, toggle);

    public PreparedQuest Quest { get; }
    public string Title => Quest.Title;
    /// <summary>Уровни квеста после названия: «(30-99)».</summary>
    public string? Level => Quest.LevelLabel;

    public bool On
    {
        get => _on;
        set
        {
            if (_on != value)
                _toggle(this, value);
        }
    }

    public string Text { get => _text; private set => SetProperty(ref _text, value); }
    public string? Hint { get => _hint; private set { if (SetProperty(ref _hint, value)) OnPropertyChanged(nameof(HasHint)); } }
    public bool HasHint => Hint is { Length: > 0 };
    /// <summary>Тон состояния для цвета: Off, Good, Warn, Now, Muted.</summary>
    public string Tone => _tone.ToString();

    internal void Show(bool on, PreparedState state)
    {
        SetProperty(ref _on, on, nameof(On));
        Text = state.Text;
        Hint = state.Hint;
        if (_tone != state.Tone)
        {
            _tone = state.Tone;
            OnPropertyChanged(nameof(Tone));
        }
    }
}
