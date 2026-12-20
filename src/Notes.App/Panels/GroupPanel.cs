using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Notes.App.Mvvm;
using Notes.Core.Brain.Group;
using Notes.Core.Brain.Team;
using Notes.Core.Control;
using Notes.Core.Settings;

namespace Notes.App.Panels;

/// <summary>Цвета групп и состояний: по номеру (1 синий, 2 фиолетовый, 3 бирюзовый, 4 розовый, дальше по кругу) и по тону строки.</summary>
public static class GroupColors
{
    private static readonly Brush[] Palette = [Make("#4F6BED"), Make("#8E5BD9"), Make("#1B9AAA"), Make("#D6589F")];

    private static Brush Make(string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }

    public static Brush OfGroup(int id) => Palette[(Math.Max(1, id) - 1) % Palette.Length];

    private static readonly Brush Gray = Make("#6B7385"), Ok = Make("#2FA36B"), Blue = Make("#4F6BED"), Warn = Make("#D98B0B"), Red = Make("#E5484D");

    public static Brush OfTone(GroupTone tone) => tone switch
    {
        GroupTone.Ok => Ok, GroupTone.Blue => Blue, GroupTone.Warn => Warn, GroupTone.Red => Red, _ => Gray,
    };

    private static readonly Brush Idle = Make("#E4E8EF");

    /// <summary>Кружок связи, как на вкладке персонажа: серый — не подключён, красный — подключён и стоит, зелёный — работает.</summary>
    public static Brush Dot(bool connected, bool running) => running ? Ok : connected ? Red : Idle;
}

/// <summary>Участник группы в карточке.</summary>
public sealed class GroupMemberVm : ObservableObject
{
    private readonly Action<string> _open;
    private readonly Action<string> _openQuests;
    private readonly Action<string> _leader;
    private readonly Action<string> _remove;
    private bool _chosen, _thisTab;
    private string _text = "";
    private Brush _tone = GroupColors.OfTone(GroupTone.Gray), _dot = GroupColors.Dot(false, false);

    public GroupMemberVm(string nick, Action<string> open, Action<string> leader, Action<string> remove)
    {
        Nick = nick;
        _open = open;
        _leader = leader;
        _remove = remove;
        OpenCommand = new RelayCommand(() => _open(Nick));
        LeaderCommand = new RelayCommand(() => _leader(Nick));
        RemoveCommand = new RelayCommand(() => _remove(Nick));
    }

    public string Nick { get; }
    public ICommand OpenCommand { get; }
    public ICommand LeaderCommand { get; }
    public ICommand RemoveCommand { get; }

    public bool Chosen { get => _chosen; private set { if (SetProperty(ref _chosen, value)) OnPropertyChanged(nameof(CanBeLeader)); } }
    public bool CanBeLeader => !_chosen;
    public bool ThisTab { get => _thisTab; private set => SetProperty(ref _thisTab, value); }
    public string Text { get => _text; private set => SetProperty(ref _text, value); }
    public Brush Tone { get => _tone; private set => SetProperty(ref _tone, value); }
    public Brush Dot { get => _dot; private set => SetProperty(ref _dot, value); }

    public void Update(GroupMemberView view, bool thisTab)
    {
        Chosen = view.Chosen;
        ThisTab = thisTab;
        Text = view.Role is null ? view.Text : $"{view.Text} · {view.Role}";
        Tone = GroupColors.OfTone(view.Tone);
        Dot = GroupColors.Dot(view.Connected, view.Started);
    }
}

/// <summary>Нужный для «Добавить: + ник» свободный персонаж.</summary>
public sealed record AddChip(string Nick, ICommand Command);

/// <summary>Карточка одной группы.</summary>
public sealed class GroupCardVm : ObservableObject
{
    private readonly GroupPanel _panel;
    private string _title = "", _summary = "", _hint = "", _warning = "", _step = "", _startText = "Старт группы";
    private Brush _tone = GroupColors.OfTone(GroupTone.Gray);
    private bool _mine, _started, _keepLeader = true;
    private int _wait, _gather, _reviveWait;
    private TeamScope _scope;

    public GroupCardVm(GroupPanel panel, int id)
    {
        _panel = panel;
        Id = id;
        Badge = id.ToString();
        Color = GroupColors.OfGroup(id);
        StartStopCommand = new RelayCommand(() => _panel.Run(new GroupRequest(_started ? GroupDo.Stop : GroupDo.Start, Id, "", [], 0)));
        DisbandCommand = new RelayCommand(() => _panel.Disband(Id));
    }

    public int Id { get; }
    public string Badge { get; }
    public Brush Color { get; }
    public ObservableCollection<GroupMemberVm> Members { get; } = [];
    public ObservableCollection<AddChip> Addable { get; } = [];
    public bool HasAddable => Addable.Count > 0;
    public ICommand StartStopCommand { get; }
    public ICommand DisbandCommand { get; }

    public string Title { get => _title; private set => SetProperty(ref _title, value); }
    public string Summary { get => _summary; private set => SetProperty(ref _summary, value); }
    public Brush Tone { get => _tone; private set => SetProperty(ref _tone, value); }
    public string Hint { get => _hint; private set { if (SetProperty(ref _hint, value)) OnPropertyChanged(nameof(HasHint)); } }
    /// <summary>Прикидка общего шага заданий; пусто — в заданиях меньше двух.</summary>
    public string Step { get => _step; private set { if (SetProperty(ref _step, value)) OnPropertyChanged(nameof(HasStep)); } }
    public bool HasStep => _step.Length > 0;
    public bool HasHint => _hint.Length > 0;
    public string Warning { get => _warning; private set { if (SetProperty(ref _warning, value)) OnPropertyChanged(nameof(HasWarning)); } }
    public bool HasWarning => _warning.Length > 0;
    public string StartText { get => _startText; private set => SetProperty(ref _startText, value); }
    public bool IsStarted => _started;
    public bool Mine { get => _mine; private set => SetProperty(ref _mine, value); }

    /// <summary>«Возвращать лидерство само»: выбранному лидеру — после вылета; выключено — только по «лидером».</summary>
    public bool KeepLeader
    {
        get => _keepLeader;
        set
        {
            if (value == _keepLeader)
                return;
            _keepLeader = value;
            OnPropertyChanged();
            _panel.Run(new GroupRequest(GroupDo.KeepLeader, Id, "", [], 0, value));
        }
    }

    /// <summary>«Задания группы»: положение списка (0 — любые, 1 — нужные большинству, 2 — только общие) — сразу в книгу.</summary>
    public int ScopeIndex
    {
        get => (int)_scope;
        set
        {
            var scope = TeamScopes.Valid((TeamScope)value);
            if (value < 0 || scope == _scope)
                return;
            _scope = scope;
            OnPropertyChanged();
            _panel.Run(new GroupRequest(GroupDo.Scope, Id, "", [], 0, Scope: scope));
        }
    }

    /// <summary>«Сбор перед боем, м»: правка в поле — сразу в книгу.</summary>
    public int GatherRadius
    {
        get => _gather;
        set
        {
            if (value == _gather || value <= 0)
                return;
            _gather = value;
            OnPropertyChanged();
            _panel.Run(new GroupRequest(GroupDo.Gather, Id, "", [], 0, Meters: value));
        }
    }

    /// <summary>«Ждать воскрешения, с»: правка в поле — сразу в книгу (0 — не ждать).</summary>
    public int ReviveWaitSeconds
    {
        get => _reviveWait;
        set
        {
            if (value == _reviveWait || value < 0)
                return;
            _reviveWait = value;
            OnPropertyChanged();
            _panel.Run(new GroupRequest(GroupDo.Revive, Id, "", [], 0, Seconds: value));
        }
    }

    /// <summary>«Ждать вылетевшего, мин»: правка в поле — сразу в книгу.</summary>
    public int WaitMinutes
    {
        get => _wait;
        set
        {
            if (value == _wait || value <= 0)
                return;
            _wait = value;
            OnPropertyChanged();
            _panel.Run(new GroupRequest(GroupDo.Wait, Id, "", [], value));
        }
    }

    public void Update(GroupViewModel view, GroupInfo info, string? currentNick, IReadOnlyList<FreeCharacter> free)
    {
        Title = $"ГРУППА {Id} · {info.Members.Count}";
        Summary = view.Summary;
        Tone = GroupColors.OfTone(view.Tone);
        Hint = view.Hint ?? "";
        Warning = view.Warning ?? "";
        Step = view.Step ?? "";
        _started = view.Started;
        StartText = view.Started ? "Стоп группы" : "Старт группы";
        OnPropertyChanged(nameof(IsStarted));
        if (_keepLeader != info.KeepLeader)
        {
            _keepLeader = info.KeepLeader;
            OnPropertyChanged(nameof(KeepLeader));
        }

        Mine = currentNick is not null && info.Members.Any(m => string.Equals(m, currentNick, StringComparison.OrdinalIgnoreCase));
        if (_gather != info.GatherRadius)
        {
            _gather = info.GatherRadius;
            OnPropertyChanged(nameof(GatherRadius));
        }
        if (_scope != TeamScopes.Valid(info.Scope))
        {
            _scope = TeamScopes.Valid(info.Scope);
            OnPropertyChanged(nameof(ScopeIndex));
        }
        if (_reviveWait != info.ReviveWaitSeconds)
        {
            _reviveWait = info.ReviveWaitSeconds;
            OnPropertyChanged(nameof(ReviveWaitSeconds));
        }
        if (_wait != view.WaitMinutes)
        {
            _wait = view.WaitMinutes;
            OnPropertyChanged(nameof(WaitMinutes));
        }

        // Состав — по порядку книги; новые вставляем, ушедших убираем
        for (var i = Members.Count - 1; i >= 0; i--)
            if (!info.Members.Contains(Members[i].Nick, StringComparer.OrdinalIgnoreCase))
                Members.RemoveAt(i);
        for (var i = 0; i < view.Members.Count; i++)
        {
            var m = view.Members[i];
            var at = Members.ToList().FindIndex(x => string.Equals(x.Nick, m.Nick, StringComparison.OrdinalIgnoreCase));
            if (at < 0)
            {
                Members.Insert(Math.Min(i, Members.Count), new GroupMemberVm(m.Nick, _panel.OpenTab, _panel.MakeLeader, _panel.Remove));
                at = Math.Min(i, Members.Count - 1);
            }
            else if (at != i)
                Members.Move(at, i);
            Members[i].Update(m, currentNick is not null && string.Equals(m.Nick, currentNick, StringComparison.OrdinalIgnoreCase));
        }

        // «Добавить:» — свободные того же сервера, пока в группе меньше десяти
        var want = info.Members.Count >= GroupBook.MaxSize ? [] : free.Where(f => f.Server == info.Server).Select(f => f.Nick).ToList();
        if (!want.SequenceEqual(Addable.Select(a => a.Nick)))
        {
            Addable.Clear();
            foreach (var nick in want)
                Addable.Add(new AddChip(nick, new RelayCommand(() => _panel.Run(new GroupRequest(GroupDo.Add, Id, nick, [], 0)))));
            OnPropertyChanged(nameof(HasAddable));
        }
    }
}

/// <summary>Строка карточки «Новая группа»: свободный персонаж, галочка и «лидер».</summary>
public sealed class PickVm : ObservableObject
{
    private readonly GroupPanel _panel;
    private bool _checked, _leader;
    private string? _why;

    public PickVm(GroupPanel panel, string nick, string server, string? why = null)
    {
        _panel = panel;
        Nick = nick;
        Server = server;
        _why = why;
    }

    public string Nick { get; }
    public string Server { get; }
    public Brush Dot { get; private set; } = GroupColors.Dot(false, false);

    /// <summary>Почему отметить нельзя («персонаж не выбран», «другой сервер»); null — можно.</summary>
    public string? Why { get => _why; set { if (SetProperty(ref _why, value)) { OnPropertyChanged(nameof(Enabled)); OnPropertyChanged(nameof(HasWhy)); } } }
    public bool Enabled => _why is null;
    public bool HasWhy => _why is not null;

    public bool IsChecked
    {
        get => _checked;
        set
        {
            if (SetProperty(ref _checked, value))
                _panel.PicksChanged();
        }
    }

    public bool IsLeader
    {
        get => _leader;
        set
        {
            if (!SetProperty(ref _leader, value) || !value)
                return;
            // «лидер» у неотмеченного — он и отмечается
            if (!_checked)
                IsChecked = true;
            _panel.SetLeader(this);
        }
    }

    public void SetLeaderQuiet(bool value) => SetProperty(ref _leader, value, nameof(IsLeader));

    public void SetDot(bool connected)
    {
        Dot = GroupColors.Dot(connected, false);
        OnPropertyChanged(nameof(Dot));
    }
}

/// <summary>
/// Вкладка «Группа»: все группы окна (одни и те же на любой вкладке персонажа; группа этого персонажа первая) и карточка «Новая
/// группа». Одна модель на окно. Состояние обновляется раз в секунду (<see cref="GroupService.Views"/>); все действия идут через
/// <see cref="GroupService.Run"/> — ту же команду, что получает агент.
/// </summary>
public sealed class GroupPanel : ObservableObject
{
    private readonly GroupService _controller;
    private readonly IDialogs _dialogs;
    private readonly Func<string?> _current;
    private readonly Action<string> _open;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private bool _attention, _hasGroups, _canCreate;
    private string _createText = "", _freeText = "";
    private bool _showPicks;

    public GroupPanel(GroupService controller, IDialogs dialogs, Func<string?> currentNick, Action<string> openTab)
    {
        _controller = controller;
        _dialogs = dialogs;
        _current = currentNick;
        _open = openTab;
        CreateCommand = new RelayCommand(Create, () => _canCreate);
        _timer.Tick += (_, _) =>
        {
            _controller.ReportExpiredLeaves();
            Refresh();
        };
        _timer.Start();
        Refresh();
    }

    public ObservableCollection<GroupCardVm> Cards { get; } = [];
    public ObservableCollection<PickVm> Picks { get; } = [];
    public ICommand CreateCommand { get; }

    /// <summary>Красная точка на слове «Группа»: кто-то вылетел или у сторожа есть предупреждение.</summary>
    public bool Attention { get => _attention; private set => SetProperty(ref _attention, value); }

    public bool HasGroups { get => _hasGroups; private set => SetProperty(ref _hasGroups, value); }

    /// <summary>Подпись под списком в «Новой группе»: «отметьте от двух персонажей» или «Альфа ♛ и Бета».</summary>
    public string CreateText { get => _createText; private set => SetProperty(ref _createText, value); }

    /// <summary>Вместо списка — почему новую группу собрать нельзя (меньше двух свободных).</summary>
    public string FreeText { get => _freeText; private set { if (SetProperty(ref _freeText, value)) OnPropertyChanged(nameof(HasFreeText)); } }

    public bool HasFreeText => _freeText.Length > 0;
    public bool ShowPicks { get => _showPicks; private set => SetProperty(ref _showPicks, value); }
    public string NextNumber => $"Собрать группу {NextId()}";

    private int NextId() => Enumerable.Range(1, int.MaxValue).First(i => Cards.All(c => c.Id != i));

    internal void OpenTab(string nick) => _open(nick);

    internal void MakeLeader(string nick) => Run(new GroupRequest(GroupDo.Leader, 0, nick, [], 0));

    internal void Remove(string nick)
    {
        var group = _controller.Book.Of(nick);
        if (group is null)
            return;
        if (_dialogs.AskYesNo(GroupQuestions.Remove(group, nick, _controller.StateOf(nick).Connected)))
            Run(new GroupRequest(GroupDo.Remove, 0, nick, [], 0));
    }

    internal void Disband(int id)
    {
        if (_controller.Book.ById(id) is { } group && _dialogs.AskYesNo(GroupQuestions.Disband(group)))
            Run(new GroupRequest(GroupDo.Disband, id, "", [], 0));
    }

    /// <summary>Действие из окна: команда та же, что у агента; отказ — сообщением.</summary>
    internal void Run(GroupRequest request)
    {
        try
        {
            _controller.Run(request, "Окно");
        }
        catch (ControlException e)
        {
            _dialogs.Tell(e.Message);
        }

        Refresh();
    }

    private void Create()
    {
        var checkedPicks = Picks.Where(p => p.IsChecked && p.Enabled).ToList();
        var leader = checkedPicks.FirstOrDefault(p => p.IsLeader) ?? checkedPicks[0];
        var nicks = new[] { leader.Nick }.Concat(checkedPicks.Where(p => p != leader).Select(p => p.Nick)).ToList();
        foreach (var pick in Picks)
            pick.IsChecked = false;
        Run(new GroupRequest(GroupDo.Create, 0, "", nicks, 0));
    }

    internal void SetLeader(PickVm leader)
    {
        foreach (var pick in Picks.Where(p => p != leader && p.IsLeader))
            pick.SetLeaderQuiet(false);
        PicksChanged();
    }

    internal void PicksChanged()
    {
        var plan = GroupLayout.PlanNew(Picks.Where(p => p.Server.Length > 0).Select(p => new NewGroupPick(p.Nick, p.Server, p.IsChecked, p.IsLeader)).ToList());
        foreach (var pick in Picks.Where(p => p.Server.Length > 0))
            pick.Why = plan.Why.TryGetValue(pick.Nick, out var why) ? why : null;
        // Лидер — один: выбранный среди отмеченных, иначе первый отмеченный
        foreach (var pick in Picks.Where(p => p.Server.Length > 0))
            pick.SetLeaderQuiet(plan.Leader is not null && string.Equals(pick.Nick, plan.Leader, StringComparison.OrdinalIgnoreCase) && pick.IsChecked);
        _canCreate = plan.CanCreate;
        CreateText = plan.Text;
        CommandManager.InvalidateRequerySuggested();
    }

    /// <summary>Пересобрать карточки по текущему состоянию (раз в секунду и после действий).</summary>
    public void Refresh()
    {
        var current = _current();
        var views = _controller.Views();
        var free = _controller.Free();

        // Карточки: группа этого персонажа первая, дальше по номерам
        var ordered = GroupLayout.Order(views.Select(v => v.Info), current);
        var order = ordered.Select(g => views.First(v => v.Info.Id == g.Id)).ToList();
        for (var i = Cards.Count - 1; i >= 0; i--)
            if (order.All(v => v.Info.Id != Cards[i].Id))
                Cards.RemoveAt(i);
        for (var i = 0; i < order.Count; i++)
        {
            var (info, view) = order[i];
            var at = Cards.ToList().FindIndex(c => c.Id == info.Id);
            if (at < 0)
            {
                Cards.Insert(Math.Min(i, Cards.Count), new GroupCardVm(this, info.Id));
                at = Math.Min(i, Cards.Count - 1);
            }
            else if (at != i)
                Cards.Move(at, i);
            Cards[i].Update(view, info, current, free);
        }

        Attention = views.Any(v => v.View.Attention);
        HasGroups = Cards.Count > 0;
        RefreshPicks(free, current);
        OnPropertyChanged(nameof(NextNumber));
    }

    private void RefreshPicks(IReadOnlyList<FreeCharacter> free, string? current)
    {
        var named = free.Select(f => f.Nick).ToList();
        for (var i = Picks.Count - 1; i >= 0; i--)
            if (Picks[i].Server.Length > 0 && !named.Contains(Picks[i].Nick, StringComparer.OrdinalIgnoreCase))
                Picks.RemoveAt(i);
        foreach (var f in free)
        {
            var pick = Picks.FirstOrDefault(p => string.Equals(p.Nick, f.Nick, StringComparison.OrdinalIgnoreCase));
            if (pick is null)
            {
                pick = new PickVm(this, f.Nick, f.Server);
                // Персонаж этой вкладки, если свободен, отмечен заранее
                Picks.Add(pick);
                if (current is not null && string.Equals(f.Nick, current, StringComparison.OrdinalIgnoreCase))
                    pick.IsChecked = true;
            }

            pick.SetDot(f.Connected);
        }

        // «Новый персонаж» — вкладки, где персонаж не выбран: показываем неактивной строкой
        foreach (var stale in Picks.Where(p => p.Server.Length == 0).ToList())
            Picks.Remove(stale);
        for (var i = 0; i < _controller.Unnamed(); i++)
            Picks.Add(new PickVm(this, "Новый персонаж", "", "персонаж не выбран"));

        ShowPicks = free.Count >= GroupBook.MinSize;
        FreeText = GroupLayout.FreeText(free.Select(f => f.Nick).ToList(), Cards.Count > 0);
        PicksChanged();
    }
}
