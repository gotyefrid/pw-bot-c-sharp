using System.Windows;

namespace Notes.App;

/// <summary>Окно «Ограничения скиллов». Правки сразу уходят в настройки персонажа — «Готово» только закрывает.</summary>
public partial class SkillLimitsWindow : Window
{
    public SkillLimitsWindow() => InitializeComponent();

    private void Done(object sender, RoutedEventArgs e) => Close();
}
