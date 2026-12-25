using System;
using System.Windows;
using System.Windows.Threading;
using Notes.App.Panels;

namespace Notes.App;

/// <summary>Окно «Ограничения скиллов». Правки сразу уходят в настройки персонажа — «Готово» только закрывает.</summary>
public partial class SkillLimitsWindow : Window
{
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };

    public SkillLimitsWindow()
    {
        InitializeComponent();
        // Персонаж подключился или отключился при открытом окне — кнопка и подсказка меняются сами
        _timer.Tick += (_, _) => (DataContext as SkillLimitsPanel)?.Refresh();
        _timer.Start();
        Closed += (_, _) =>
        {
            _timer.Stop();
            if (DataContext is SkillLimitsPanel panel)
                panel.Filter = "";
        };
    }

    private void Done(object sender, RoutedEventArgs e) => Close();
}
