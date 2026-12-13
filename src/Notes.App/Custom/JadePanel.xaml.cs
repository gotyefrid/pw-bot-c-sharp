using System;
using System.ComponentModel;
using System.Globalization;
using System.Text;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Notes.App.Mvvm;
using Notes.Core.Custom.Jade;

namespace Notes.App.Custom;

/// <summary>
/// Вкладка «Квесты» режима «Автояшма»: состояние текущего запуска, план закупки и одна кнопка запуска.
/// Настроек нет: какую яшму докупать, сколько платить и как часто обновлять котобазу, бот решает сам.
/// </summary>
public partial class JadePanel : UserControl, INotifyPropertyChanged
{
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(0.75) };
    private Func<JadePanelStatus> _status = () => new JadePanelStatus();

    private string _statusText = "Ожидание";
    private string _planText = "План появится после запуска: котобаза обновится сама.";
    private string _hintText = "";
    private string _marketWarning = "";

    // Конструктор без параметров нужен дизайнеру WPF. В окне панель создаётся один раз
    // в CharacterTab и показывается через ContentControl, поэтому данные приходят из параметров.
    public JadePanel()
    {
        InitializeComponent();
    }

    public JadePanel(Func<JadePanelStatus> status, ICommand startCommand) : this()
    {
        _status = status;
        StartCommand = startCommand;
        DataContext = this;

        _timer.Tick += (_, _) => RefreshState();
        Loaded += (_, _) =>
        {
            RefreshState();
            _timer.Start();
        };
        Unloaded += (_, _) => _timer.Stop();
    }

    /// <summary>«Запустить автояшму»: команда вкладки персонажа (режим «Автояшма» и старт).</summary>
    public ICommand StartCommand { get; private set; } = new RelayCommand(() => { }, () => false);

    /// <summary>Строка состояния: этап режима или ожидание.</summary>
    public string Status => _statusText;

    /// <summary>План на текущий уровень: уровень яшмы и по цветам потолок/число предложений.</summary>
    public string PlanText => _planText;

    /// <summary>Подсказка, почему кнопка запуска недоступна; пусто — можно запускать.</summary>
    public string Hint => _hintText;

    public bool HasHint => _hintText.Length > 0;

    /// <summary>Последнее предупреждение котобазы; пусто — ошибок не было.</summary>
    public string MarketWarning => _marketWarning;

    public bool HasWarning => _marketWarning.Length > 0;

    public event PropertyChangedEventHandler? PropertyChanged;

    // Таймер 0,75 с: статус и план читаются у работающего поведения; скрытая вкладка не дёргает UI.
    private void RefreshState()
    {
        if (!IsVisible)
            return;

        JadePanelStatus state = _status();
        Set(ref _statusText, string.IsNullOrWhiteSpace(state.Mode) ? "Ожидание" : state.Mode, nameof(Status));
        Set(ref _planText, FormatPlan(state.Plan), nameof(PlanText));
        Set(ref _hintText, state.Hint ?? "", nameof(Hint));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasHint)));
        Set(ref _marketWarning, state.Warning ?? "", nameof(MarketWarning));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasWarning)));
    }

    private static string FormatPlan(JadeShoppingPlan? plan)
    {
        if (plan is null || plan.JadeLevel < 1)
            return "План появится после запуска: котобаза обновится сама.";

        var text = new StringBuilder();
        text.Append("Уровень яшмы: ").Append(plan.JadeLevel.ToString(CultureInfo.InvariantCulture));
        foreach (JadeItemPlan item in plan.Items)
        {
            text.Append('\n').Append(JadeIds.ColorTitle(item.Color)).Append(": ");
            if (item.AvgPrice == 0)
            {
                text.Append("нет предложений");
                continue;
            }

            text.Append("до ").Append(item.AvgPrice.ToString("N0", CultureInfo.CurrentCulture))
                .Append(", предложений ").Append(item.Offers.Count.ToString(CultureInfo.InvariantCulture));
        }
        return text.ToString();
    }

    private void Set(ref string field, string value, string name)
    {
        if (field == value)
            return;

        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}

/// <summary>Снимок состояния автояшмы для панели: этап, подсказка, предупреждение и план.</summary>
public sealed class JadePanelStatus
{
    public string Mode { get; init; } = "Ожидание";
    public string Hint { get; init; } = "";
    public string Warning { get; init; } = "";
    public JadeShoppingPlan? Plan { get; init; }
}
