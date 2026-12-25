using System.Windows;
using Notes.App.Panels;

namespace Notes.App;

/// <summary>Окно «Своя раскачка»: цели уходят в настройки по «Готово», закрыли иначе — ничего не меняется.</summary>
public partial class StatPlanWindow : Window
{
    public StatPlanWindow() => InitializeComponent();

    private void Done(object sender, RoutedEventArgs e)
    {
        var panel = (StatPlanPanel)DataContext;
        panel.Apply();
        if (panel.CanApply)
            Close();
    }
}
