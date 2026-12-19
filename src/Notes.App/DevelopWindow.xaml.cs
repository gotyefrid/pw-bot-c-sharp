using System.Windows;

namespace Notes.App;

/// <summary>Окно «Подробнее» из «Общее → Развитие»: как бот распределит очки. Только смотреть.</summary>
public partial class DevelopWindow : Window
{
    public DevelopWindow() => InitializeComponent();

    private void Done(object sender, RoutedEventArgs e) => Close();
}
