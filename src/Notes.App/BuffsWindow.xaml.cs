using System.Windows;

namespace Notes.App;

/// <summary>Окно «Бафы — настройка». Правки сразу уходят в настройки персонажа — «Готово» только закрывает.</summary>
public partial class BuffsWindow : Window
{
    public BuffsWindow() => InitializeComponent();

    private void Done(object sender, RoutedEventArgs e) => Close();
}
